#!/usr/bin/env bash
# Single-container Railway entrypoint:
# - Runs ResearchPlatform.McpServer in Streamable HTTP mode on 0.0.0.0:${PORT:-8080}
# - Runs a lightweight weekday UTC scheduler (default 23:30 UTC) guarded by flock
#   so daily_forward_cycle.sh never overlaps and shares the same /data SQLite volume (WAL mode).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MCP_DLL="${RESEARCH_MCP_DLL:-${REPO_ROOT}/mcp/ResearchPlatform.McpServer.dll}"
MCP_TRANSPORT="${MCP_TRANSPORT:-http}"
ENABLE_DAILY_SCHEDULER="${ENABLE_DAILY_SCHEDULER:-1}"
DAILY_SCHEDULE_UTC_HHMM="${DAILY_SCHEDULE_UTC_HHMM:-2330}"
LOCK_FILE="${DAILY_LOCK_FILE:-/tmp/mat_daily_forward.lock}"
STAMP_FILE="${DAILY_STAMP_FILE:-${RESEARCH_DB_PATH:-/data/research_platform.db}.last_scheduled_utc_date}"

is_truthy() {
  local val="${1:-}"
  val="$(echo "${val}" | tr '[:upper:]' '[:lower:]' | xargs)"
  [[ "${val}" == "1" || "${val}" == "true" || "${val}" == "yes" || "${val}" == "on" ]]
}

if [[ ! -f "${MCP_DLL}" ]]; then
  echo "ERROR: MCP server DLL not found at '${MCP_DLL}'. Set RESEARCH_MCP_DLL." >&2
  exit 1
fi

SCHED_PID=""
MCP_PID=""

cleanup() {
  set +e
  if [[ -n "${SCHED_PID}" ]] && kill -0 "${SCHED_PID}" 2>/dev/null; then
    kill "${SCHED_PID}" 2>/dev/null || true
    wait "${SCHED_PID}" 2>/dev/null || true
  fi
  if [[ -n "${MCP_PID}" ]] && kill -0 "${MCP_PID}" 2>/dev/null; then
    kill "${MCP_PID}" 2>/dev/null || true
    wait "${MCP_PID}" 2>/dev/null || true
  fi
}
trap cleanup SIGTERM SIGINT EXIT

scheduler_loop() {
  echo "INFO: Daily forward scheduler started (weekdays >= ${DAILY_SCHEDULE_UTC_HHMM} UTC; stamp=${STAMP_FILE})."
  while true; do
    local dow utc_date utc_hhmm last_date=""
    dow="$(date -u +%u)"       # 1=Mon .. 7=Sun
    utc_date="$(date -u +%Y-%m-%d)"
    utc_hhmm="$(date -u +%H%M)"

    if [[ -f "${STAMP_FILE}" ]]; then
      last_date="$(cat "${STAMP_FILE}" 2>/dev/null || true)"
    fi

    if [[ "${dow}" -le 5 && "${utc_hhmm}" -ge "${DAILY_SCHEDULE_UTC_HHMM}" && "${last_date}" != "${utc_date}" ]]; then
      mkdir -p "$(dirname "${STAMP_FILE}")"
      echo "INFO: Triggering scheduled daily_forward_cycle.sh for ${utc_date} (UTC ${utc_hhmm})..."
      set +e
      flock -n "${LOCK_FILE}" bash "${REPO_ROOT}/scripts/daily_forward_cycle.sh"
      local rc=$?
      set -e
      if [[ "${rc}" -eq 0 ]]; then
        printf '%s\n' "${utc_date}" > "${STAMP_FILE}"
        echo "INFO: Scheduled daily_forward_cycle.sh completed cleanly for ${utc_date}."
      else
        echo "ERROR: Scheduled daily_forward_cycle.sh exited with code ${rc} for ${utc_date} (will NOT stop MCP server)." >&2
        # Record stamp to avoid tight retry loop spamming paid APIs on repeated failure.
        printf '%s\n' "${utc_date}" > "${STAMP_FILE}"
      fi
    fi

    sleep 30
  done
}

# Start HTTP MCP server first so startup errors (e.g. missing MCP_AUTH_TOKEN) fail fast cleanly.
echo "INFO: Starting ResearchPlatform.McpServer (transport=${MCP_TRANSPORT}, port=${PORT:-8080})..."
dotnet "${MCP_DLL}" --transport "${MCP_TRANSPORT}" &
MCP_PID=$!

# Brief grace check so missing MCP_AUTH_TOKEN fails immediately without launching scheduler.
sleep 1
if ! kill -0 "${MCP_PID}" 2>/dev/null; then
  wait "${MCP_PID}"
  exit $?
fi

if is_truthy "${ENABLE_DAILY_SCHEDULER}"; then
  scheduler_loop &
  SCHED_PID=$!
else
  echo "INFO: Daily forward scheduler disabled (ENABLE_DAILY_SCHEDULER=${ENABLE_DAILY_SCHEDULER})."
fi

# Wait on MCP server; if it terminates, trap cleans up scheduler and propagates exit status.
wait "${MCP_PID}"
exit $?
