#!/usr/bin/env bash
# Railway Cron Job entrypoint for Multi-Agent-Trade daily forward paper-trading cycle.
# Schedule: 30 23 * * 1-5 (UTC) — 19:30 EDT / 18:30 EST, after Tiingo EOD finalization.
# Reads ALL secrets and config directly from environment variables (Railway Variables).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PYTHON_BIN="${PYTHON_BIN:-${REPO_ROOT}/python/.venv/bin/python}"
INGEST_CLI="${REPO_ROOT}/python/ingestion_service/cli.py"
CLI_PROJECT="${REPO_ROOT}/src/ResearchPlatform.Cli/ResearchPlatform.Cli.csproj"

is_truthy() {
  local val="${1:-}"
  val="$(echo "${val}" | tr '[:upper:]' '[:lower:]' | xargs)"
  [[ "${val}" == "1" || "${val}" == "true" || "${val}" == "yes" || "${val}" == "on" ]]
}

require_env() {
  local name="$1"
  if [[ -z "${!name:-}" ]]; then
    echo "ERROR: Required environment variable '${name}' is missing or empty." >&2
    exit 1
  fi
}

is_local_url() {
  local url="${1:-}"
  [[ "${url}" =~ ^https?://(localhost|localhost\.localdomain|127\.0\.0\.1|\[::1\]|0\.0\.0\.0)([:/]|$) ]]
}

# 1. Validate required environment variables BEFORE any network call or DB write (never prints values).
require_env "RESEARCH_DB_PATH"
require_env "TIINGO_API_KEY"
require_env "FINNHUB_API_KEY"

FORWARD_ARM="${FORWARD_ARM:-A4}"
FORWARD_QUANT_ARM="${FORWARD_QUANT_ARM:-A1}"
FORWARD_WEEKLY_ONLY="${FORWARD_WEEKLY_ONLY:-1}"
FORWARD_DRY_RUN="${FORWARD_DRY_RUN:-0}"
FORWARD_STUB_LLM="${FORWARD_STUB_LLM:-0}"
ENABLE_MACRO_RSS="${ENABLE_MACRO_RSS:-1}"
TIINGO_LOOKBACK_DAYS="${TIINGO_LOOKBACK_DAYS:-10}"
TIINGO_MAX_RETRIES="${TIINGO_MAX_RETRIES:-3}"
TIINGO_RETRY_DELAY_SECONDS="${TIINGO_RETRY_DELAY_SECONDS:-300}"
NEWS_LOOKBACK_DAYS="${NEWS_LOOKBACK_DAYS:-3}"

if ! is_truthy "${FORWARD_STUB_LLM}"; then
  export LLM_REQUIRE_LIVE="1"
  export LLM_PROVIDER="${LLM_PROVIDER:-openai_compatible}"
  norm_provider="$(echo "${LLM_PROVIDER}" | tr '[:upper:]-' '[:lower:]_' | xargs)"
  require_env "LLM_MODEL"
  if [[ "${norm_provider}" == "openai_compatible" ]]; then
    require_env "LLM_BASE_URL"
    if ! is_local_url "${LLM_BASE_URL}"; then
      require_env "LLM_API_KEY"
      require_env "LLM_INPUT_USD_PER_1M"
      require_env "LLM_OUTPUT_USD_PER_1M"
    fi
  else
    require_env "LLM_INPUT_USD_PER_1M"
    require_env "LLM_OUTPUT_USD_PER_1M"
  fi
fi

# 2. Compute US trading date (America/New_York) and canonical UTC as_of cutoff.
NY_DATE="${FORWARD_NY_DATE:-$(TZ=America/New_York date +%Y-%m-%d)}"
AS_OF_UTC="${FORWARD_AS_OF_UTC:-${NY_DATE}T23:30:00Z}"

# 3. Skip weekends and NYSE full-day holidays cleanly (exit 0).
set +e
DAY_INFO="$("${PYTHON_BIN}" "${INGEST_CLI}" check-trading-day --date "${NY_DATE}")"
CHK_RC=$?
set -e
if [[ "${CHK_RC}" -eq 10 ]]; then
  echo "INFO: Skipping non-trading day (${NY_DATE}): ${DAY_INFO}"
  exit 0
elif [[ "${CHK_RC}" -ne 0 ]]; then
  echo "ERROR: check-trading-day failed for ${NY_DATE} (exit ${CHK_RC})." >&2
  exit "${CHK_RC}"
fi

# 4. Prepare temporary CSV files (cleaned up on exit) and ensure DB directory exists.
TMP_DIR="$(mktemp -d)"
trap 'rm -rf "${TMP_DIR}"' EXIT
BARS_CSV="${TMP_DIR}/tiingo_bars.csv"
NEWS_CSV="${TMP_DIR}/daily_news.csv"

mkdir -p "$(dirname "${RESEARCH_DB_PATH}")"

# Choose published CLI DLL (never fall back to 'dotnet run' when RESEARCH_CLI_DLL is set or no SDK exists).
run_cli() {
  if [[ -n "${RESEARCH_CLI_DLL:-}" ]]; then
    if [[ ! -f "${RESEARCH_CLI_DLL}" ]]; then
      echo "ERROR: RESEARCH_CLI_DLL is set to '${RESEARCH_CLI_DLL}', but that file does not exist." >&2
      exit 1
    fi
    dotnet "${RESEARCH_CLI_DLL}" "$@"
  elif [[ -f "${REPO_ROOT}/cli/ResearchPlatform.Cli.dll" ]]; then
    dotnet "${REPO_ROOT}/cli/ResearchPlatform.Cli.dll" "$@"
  elif [[ -f "${CLI_PROJECT}" ]] && dotnet --list-sdks 2>/dev/null | grep -q .; then
    dotnet run --no-build --project "${CLI_PROJECT}" -- "$@"
  else
    echo "ERROR: ResearchPlatform.Cli.dll not found and no .NET SDK is available for 'dotnet run'. Set RESEARCH_CLI_DLL to the published CLI DLL path (e.g. /app/cli/ResearchPlatform.Cli.dll)." >&2
    exit 1
  fi
}

cd "${REPO_ROOT}"

# 5. Migrate database idempotently.
echo "INFO: Migrating DB at ${RESEARCH_DB_PATH}..."
run_cli migrate --db "${RESEARCH_DB_PATH}"

# 6. Fetch & import Tiingo EOD bars (retries up to TIINGO_MAX_RETRIES on trading days).
echo "INFO: Fetching Tiingo EOD bars for ${NY_DATE}..."
"${PYTHON_BIN}" "${INGEST_CLI}" fetch-bars \
  --date "${NY_DATE}" \
  --out "${BARS_CSV}" \
  --lookback-days "${TIINGO_LOOKBACK_DAYS}" \
  --max-retries "${TIINGO_MAX_RETRIES}" \
  --retry-delay-seconds "${TIINGO_RETRY_DELAY_SECONDS}"

echo "INFO: Importing Tiingo EOD bars..."
run_cli import-bars --db "${RESEARCH_DB_PATH}" --csv "${BARS_CSV}"

# 7. Verify all 4 ETFs have a bar for NY_DATE in SQLite before running forward-run.
echo "INFO: Verifying all 4 ETFs have bar date ${NY_DATE}..."
"${PYTHON_BIN}" "${INGEST_CLI}" verify-db-bars --db "${RESEARCH_DB_PATH}" --date "${NY_DATE}"

# 8. Fetch & import Finnhub + optional official Fed/BLS/Treasury RSS news idempotently.
echo "INFO: Fetching Finnhub + macro RSS news (enable_macro_rss=${ENABLE_MACRO_RSS})..."
"${PYTHON_BIN}" "${INGEST_CLI}" fetch-news \
  --date "${NY_DATE}" \
  --out "${NEWS_CSV}" \
  --lookback-days "${NEWS_LOOKBACK_DAYS}" \
  --enable-macro-rss "${ENABLE_MACRO_RSS}"

if [[ "$(wc -l < "${NEWS_CSV}")" -gt 1 ]]; then
  echo "INFO: Importing news items..."
  run_cli import-news --db "${RESEARCH_DB_PATH}" --csv "${NEWS_CSV}"
else
  echo "INFO: No new news items returned for window ending ${NY_DATE}."
fi

# 9. Invoke daily forward paper-trading cycle.
FWD_ARGS=(
  forward-run
  --db "${RESEARCH_DB_PATH}"
  --as-of "${AS_OF_UTC}"
  --expected-date "${NY_DATE}"
  --arm "${FORWARD_ARM}"
  --quant-arm "${FORWARD_QUANT_ARM}"
)
if is_truthy "${FORWARD_WEEKLY_ONLY}"; then
  FWD_ARGS+=(--weekly-only)
fi
if is_truthy "${FORWARD_DRY_RUN}"; then
  FWD_ARGS+=(--dry-run)
fi
if is_truthy "${FORWARD_STUB_LLM}"; then
  FWD_ARGS+=(--stub-llm)
fi

echo "INFO: Running forward-run (arm=${FORWARD_ARM}, quant=${FORWARD_QUANT_ARM}, weekly_only=${FORWARD_WEEKLY_ONLY}, dry_run=${FORWARD_DRY_RUN}, stub_llm=${FORWARD_STUB_LLM})..."
run_cli "${FWD_ARGS[@]}"
