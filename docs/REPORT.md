# Multi-Agent-Trade — Implementation & Verification Report

**Date:** 2026-12-31  
**Scope:** Quantitative Research & Simulated Paper-Trading Platform (`docs/TDD.md`, `docs/PLAN.md`, Milestones M0–M4)  
**Branch:** `main`  
**Mode:** Research and **simulated paper trading ONLY** (zero real-money execution, zero live broker or exchange integration).

---

## 1. What Works (M0–M4)

### Architecture & Projects (`MultiAgentTrade.sln`)
Clean Architecture implemented in `.NET 10` (`net10.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`):

| Layer / Project | Path | Purpose |
| --- | --- | --- |
| Domain | `src/ResearchPlatform.Domain/` | Pure entities, value objects, strict UTC timestamp parsing, SHA-256 content hashing, secret redaction, `TechnicalIndicators`, `MomentumStrategy` (`A1`), `SignalAggregator` (`A3`/`A4`), `RiskRules`, `PerformanceMetricsCalculator`, `LlmVerdictEvaluator`. |
| Application | `src/ResearchPlatform.Application/` | Ports (`IMarketDataProvider`, `INewsDataProvider`, `IPointInTimeDataRepository`, `IDecisionLogRepository`, `IQuantSignalGenerator`, `IOutcomeRepository`, `IExperimentRepository`, `IKillSwitchReader`/`IKillSwitchStore`/`IManualKillSwitchAdmin`, `IRiskLogRepository`, `IOrderRepository`, `IPortfolioRepository`, `ISimulatedBroker`, `ILlmCostRepository`, `ILlmAssessmentProvider`) and services (`DataIngestionService`, `DecisionLogService`, `BacktestEngine`, `ExecutionEngine`, `LlmBudgetGuard`, `LlmAssessmentService`, `ExperimentComparisonService`, `DailyForwardRunner`). |
| Infrastructure | `src/ResearchPlatform.Infrastructure/` | RFC-4180 CSV providers (`CsvMarketDataProvider`, `CsvNewsDataProvider`), versioned SQLite persistence (`Microsoft.Data.Sqlite`), `EnvironmentSecretProvider`, isolated Python bridges (`PythonXgBoostSignalGenerator`, `PythonTradingAgentsAdapter`). |
| MCP Server | `src/ResearchPlatform.McpServer/` | Official C# MCP SDK (`ModelContextProtocol` `2.5.0`) over `stdio` transport; all `ILogger` logs routed strictly to `stderr`; exposes **exact 6 `TDD §12` tools** only. |
| Operator CLI | `src/ResearchPlatform.Cli/` | Standalone operator console for migrations, CSV ingestion, backtests, comparisons, `llm-smoke-test`, daily forward paper runs, portfolio/log inspection, and manual Kill Switch management. |
| Python Services | `python/xgboost_service/`, `python/trading_agents_service/` | Isolated Python `3.12.16` venv (`python/.venv`) strictly for walk-forward `XGBoost` (`A2`) and `TradingAgents v0.7.1` news-only assessments (`A3`/`A4`). |

### Milestone Commit History
- `1f5f813` — **M0:** Point-in-time data ingestion, `SnapshotManifest`, system-set `ingested_at`, `PRAGMA recursive_triggers = ON`, append-only decision log, and locked M1–M4 plan.
- `688fda8` — **M1:** Event-driven daily backtester (weekly ISO-week rebalance, next-open fills, `5 bps` primary & `15 bps` sensitivity costs), `A0_SPY`, `A0_EW`, `A1` (126d momentum), `A2` (walk-forward Python `XGBoost` with purging=5 & embargo=5), PIT restatement fixes, and look-ahead tests.
- `2f81086` — **M2:** Deterministic `RiskRules`, persistent `Kill Switch` (DD >= 15%, reconciliation mismatch, 3 consecutive execution errors, manual trigger; **manual reset only**), idempotent `ExecutionEngine`, and `SqliteSimulatedBroker`.
- `c2cced3` — **M3:** `TradingAgents v0.7.1` news-only adapter, `point_in_time_local` vendor routing, LangChain token-cost callback with conservative fallback pricing, `yfinance` profile lookup suppression, hard `1.00 USD/day` and `20.00 USD/month` budget guard with concurrency lock, `A3`/`A4` `SignalAggregator`, `LlmVerdictEvaluator`, C# MCP Server, and Antigravity plugin/skill configuration.
- `b3207ba` — **M4:** `DailyForwardRunner`, `ResearchPlatform.Cli`, end-to-end integration tests (`ForwardRunnerAndCliM4Tests`), and `docs/REPORT.md`.
- `52c63b1` — Default `openai_compatible` LLM provider (`LLM_BASE_URL`, `LLM_API_KEY`, `LLM_MODEL`), explicit `LLM_INPUT_USD_PER_1M`/`LLM_OUTPUT_USD_PER_1M` pricing, migration `006_M4_LlmEndpointAndPricingMetadata`, `llm-smoke-test` command, and fake loopback server tests.
- *(this commit)* — Compact watermark `SnapshotManifest` (`as_of`, `max_bar_ingested_at`, `bar_count`, `manifest_sha256` for append-only `market_bars`; full keys/hashes for `news_items`), `A0_SPY`/`A0_EW` buy-and-hold liquidation fix, consistent total-return adjusted-OHLC basis (`SimBook`, stops, adjusted ATR, `XGBoost` `atr_20_ratio`), regression tests, verified Tiingo EOD 2016–2025 backtest metrics, and doc alignment.

### Database Schema Migrations (SQLite)
Every connection enforces `PRAGMA foreign_keys = ON;` and `PRAGMA recursive_triggers = ON;` (`SqliteConnectionFactory`). Append-only tables carry `BEFORE UPDATE` and `BEFORE DELETE` triggers that block `UPDATE`, `DELETE`, and `INSERT OR REPLACE`:

1. `001_M0_Initial` — `market_bars`, `news_items`, `decision_runs`, `signals` (+ `schema_migrations`).
2. `002_M0_SnapshotManifestAndIngestedAt` — `input_snapshot_manifest_json` on `decision_runs`, system-set `ingested_at` on `market_bars`/`news_items`, append-only triggers across all 5 M0 tables.
3. `003_M1_BacktestAndOutcomes` — isolated offline `outcomes` and `experiment_runs` (+ 4 append-only triggers).
4. `004_M2_RiskExecutionAndBroker` — `trade_intents`, `risk_decisions`, `orders`, `kill_switch_events` (+ 8 append-only triggers), plus mutable state tables `portfolio_accounts`, `positions`, `broker_positions`.
5. `005_M3_LlmBudgetAndForwardRuns` — `llm_cost_ledger` (+ 2 append-only triggers).
6. `006_M4_LlmEndpointAndPricingMetadata` — adds `endpoint_host`, `input_usd_per_1m`, and `output_usd_per_1m` columns to `llm_cost_ledger`.

### Hard Safety & Reproducibility Guarantees Verified
- **Point-in-time integrity & compact manifest:** All timestamps require explicit UTC offsets (`Z` or `±HH:MM`), are stored in fixed 28-char UTC format, and queries return only the latest revision with `available_at <= as_of`. Because `market_bars` is append-only (UPDATE/DELETE blocked by SQLite triggers), `decision_runs.input_snapshot_manifest_json` stores a **compact watermark + hash** (`as_of`, `max_bar_ingested_at`, `bar_count`, `manifest_sha256`, and optional scope filters `symbols`/`from_date`/`to_date`) reconstructed via `available_at <= as_of AND ingested_at <= max_bar_ingested_at`; `news_items` retain full exact keys and content hashes. Backdated/restated rows ingested later cannot alter historical `DecisionRun` reconstruction.
- **Total-return price basis (`SimBook`, signals, sizing, stops):** Ratio-scaled total-return adjusted OHLC (`scale = adjusted_close / close`) is used consistently across `A1`/`A2` signals, `XGBoost` `atr_20_ratio`, `PositionSizingPolicy` (`2 * ATR(20)`), daily stop checks, `SimBook` fills at next adjusted open, and close mark-to-market valuation so dividends for `SPY`, `TLT`, and `EFA` are captured accurately and ex-dividend raw drops cannot trigger false stops.
- **Assumed trading costs:** Backtests report uniform **assumed** transaction costs of **`5 bps` per side** (primary assumption) and **`15 bps` per side** (sensitivity assumption).
- **Non-bypassable Risk Engine:** `ExecutionEngine.ExecuteApprovedIntentAsync` requires a persisted `TradeIntent` and an approved `RiskDecision` matching `Symbol`, `RunId`, and direction (`Buy`/`Sell`), enforces single-side-per-intent, idempotency keys, cash sufficiency (no implicit leverage/margin), pre-execution reconciliation, and 3-error Kill Switch activation.
- **Locked risk limits (`RiskRules`):** Max `30%`/ETF, max `100%` total exposure (Long/Flat only), max `1%` risk to `2 * ATR(20)` stop per trade, `10%` DD entry halt (exits allowed), `15%` DD Kill Switch (freezes all positions including stops), stale data blocks new entries (exits allowed).
- **Isolated MCP surface (`ResearchPlatform.McpServer`):** Exposes **only** `run_backtest`, `compare_experiments`, `get_quant_signal`, `run_llm_assessment`, `get_portfolio`, and `get_decision_log`. DI omits `ExecutionEngine`, `ISimulatedBroker`, `IKillSwitchStore`, and `IManualKillSwitchAdmin` (`SqliteKillSwitchRepository` is bound strictly as `IKillSwitchReader`).
- **Default OpenAI-compatible provider & hard LLM budget caps (`LlmBudgetGuard`):** Default `LLM_PROVIDER=openai_compatible` configured strictly via `LLM_BASE_URL`, `LLM_API_KEY` (optional for keyless loopback endpoints), `LLM_MODEL`, `LLM_INPUT_USD_PER_1M`, and `LLM_OUTPUT_USD_PER_1M`. Both `quick` and `deep` TradingAgents tiers are pinned and verified against `LLM_BASE_URL` with zero silent fallback to `api.openai.com` or `OPENAI_API_KEY`. Every assessment and `llm_cost_ledger` entry records `endpoint_host` (host[:port] only, never userinfo/path/query), `model`, `input_usd_per_1m`, and `output_usd_per_1m`. Caps (`1.00 USD/day` and `20.00 USD/month` UTC) are enforced inside a `SemaphoreSlim` critical section before every provider call.
- **LLM aggregation & Verdict Gate:**
  - `A4`: LLM multiplier (`SUPPORT=1.0`, `CAUTION=0.5`, `OPPOSE=0.0`, `TIMEOUT/INVALID=0.0`) applies **only** to positive weight increases (`w_curr + mult * (w_quant - w_curr)`). Never initiates trades or blocks exits/reductions.
  - `A3`: `SUPPORT=full`, `CAUTION=half`, `OPPOSE=0`, `TIMEOUT/INVALID=keep current`.
  - Verdict Gate (`LlmVerdictEvaluator`): Requires `>= 180` calendar days **and** `>= 30` LLM-scaled entries; otherwise returns `INCONCLUSIVE`. `KEEP` requires net Sharpe `>= quant + 0.2`, MaxDrawdown not worse, and rejected 5d mean return `<` approved 5d mean return. `REMOVE` requires both net return and net Sharpe lower than quant arm. **Statistical caveat:** Passing `KEEP` at the 6-month / 30-entry threshold is **not** statistically conclusive; it only justifies continuing paper-trading research, **not** deploying real money.
- **Secret hygiene:** API keys come exclusively from environment variables (`LLM_API_KEY`, `OPENAI_COMPATIBLE_API_KEY`, `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `GOOGLE_API_KEY`) and are scrubbed via `SecretRedactor` (C#) and `redact_secrets` (Python), including any password embedded in `LLM_BASE_URL`.

### Pinned Tooling & Dependencies
- **.NET SDK:** `10.0.115` (`net10.0`)
  - `Microsoft.Data.Sqlite`: `10.0.16`
  - `Microsoft.Extensions.Hosting`: `10.0.16`
  - `ModelContextProtocol`: `2.5.0`
  - `Microsoft.NET.Test.Sdk`: `17.14.1`
  - `xunit`: `2.9.3`
  - `xunit.runner.visualstudio`: `3.1.0` (`Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`), `3.1.4` (`McpServer.Tests`)
- **Python:** `3.12.16` (`python/.venv`)
  - `python/xgboost_service/requirements.txt`: exact `==` pins (`xgboost==3.5.0`, `numpy==2.6.0`, `scikit-learn==1.10.0`, `pytest==9.2.0`, etc.)
  - `python/trading_agents_service/requirements.txt`: exact `==` pins (`pandas==3.1.2`, etc.) plus `tradingagents @ git+https://github.com/TauricResearch/TradingAgents.git@c4544913a14ed3df5f1ed7b9e8483270ce20682a` (`v0.7.1`, final Python release before upstream moved to TypeScript in `v1.0.0`).

---

## 2. Real Verified Test Results

All test suites below were executed directly against the final codebase on Linux (`net10.0`, `Python 3.12.16`).

> **Important disclaimer:** All automated tests use synthetic data labelled `synthetic_test_only` (`is_synthetic_data = true`) or the minimal sample CSVs under `fixtures/`. **No real market performance claims or investment conclusions are drawn from test runs.**

### Clean `.NET` Build
```bash
dotnet build MultiAgentTrade.sln --no-incremental
```
- **Result:** `Build succeeded. 0 Warning(s), 0 Error(s)` across all 9 projects (`Domain`, `Application`, `Infrastructure`, `McpServer`, `Cli`, and all 4 test projects).

### Full `.NET` Test Suite
```bash
dotnet test MultiAgentTrade.sln --no-build --verbosity minimal
```

| Test Assembly | Passed | Failed | Skipped | Total | Duration |
| --- | ---: | ---: | ---: | ---: | --- |
| `ResearchPlatform.Domain.Tests` | 132 | 0 | 0 | 132 | 178 ms |
| `ResearchPlatform.Application.Tests` | 13 | 0 | 0 | 13 | 235 ms |
| `ResearchPlatform.McpServer.Tests` | 2 | 0 | 0 | 2 | 2 s |
| `ResearchPlatform.Infrastructure.Tests` | 45 | 0 | 0 | 45 | 43 s |
| **Total `.NET`** | **192** | **0** | **0** | **192** | — |

### Full Python `pytest` Suites
```bash
python/.venv/bin/pytest python/xgboost_service/tests python/trading_agents_service/tests -v
```

| Suite | Passed | Failed | Total |
| --- | ---: | ---: | ---: |
| `python/xgboost_service/tests/test_xgboost_service.py` | 5 | 0 | 5 |
| `python/trading_agents_service/tests/test_trading_agents_service.py` | 10 | 0 | 10 |
| **Total Python** | **15** | **0** | **15** (`7.05s`) |

*(Note: `dotnet test` prints a benign VSTest notice regarding `VSTEST_ARTIFACTS_DIRECTORY` due to `Microsoft.NET.Test.Sdk 17.14.1` running on VSTest `18.0.2`; zero warnings/errors are emitted.)*

### Verified Real-Data Backtest Results (`tiingo_eod`, 2016-01-01 to 2025-12-31)
Executed on `12,064` Tiingo EOD daily bars (`3,016` per ETF: `SPY`, `TLT`, `GLD`, `EFA`; `2015-01-02` to `2026-12-30`; DST-aware US close `available_at`; `0` OHLCV violations; `0` unexpected missing weekdays; `IsSyntheticData = false`). Default strategy/risk/XGBoost parameters unchanged; `2,513` trading days / `3,649` calendar days. Compact manifests kept `data/research_platform.db` at **`8.0 MB`** (down from **`1.7 GB`** before compaction; `268–288 bytes` per manifest).

| Arm | Assumed Cost (bps) | Net Return | Annualized Sharpe | Max Drawdown | Turnover | Trading Costs (USD) | Decision Runs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `A0_SPY` | 5 | `+299.57%` (`2.99572`) | `0.8619` | `33.70%` (`0.336999`) | `0.9995` | `$49.98` | `1` |
| `A0_SPY` | 15 | `+299.17%` (`2.99173`) | `0.8614` | `33.70%` (`0.336999`) | `0.9985` | `$149.78` | `1` |
| `A0_EW` | 5 | `+175.77%` (`1.757658`) | `1.0247` | `23.30%` (`0.232975`) | `0.9995` | `$49.98` | `1` |
| `A0_EW` | 15 | `+175.67%` (`1.756716`) | `1.0239` | `23.29%` (`0.232903`) | `0.9985` | `$149.78` | `1` |
| `A1` | 5 | `+69.28%` (`0.692814`) | `0.8761` | `9.09%` (`0.090878`) | `121.0534` | `$7,811.99` | `655` |
| `A1` | 15 | `+49.99%` (`0.499934`) | `0.6817` | `10.45%` (`0.104517`) | `121.0662` | `$21,987.05` | `655` |
| `A2` | 5 | `+23.18%` (`0.231785`) | `0.4092` | `10.94%` (`0.109358`) | `156.6122` | `$8,945.79` | `608` |
| `A2` | 15 | `+5.33%` (`0.053262`) | `0.1222` | `12.45%` (`0.124474`) | `156.6372` | `$24,734.76` | `608` |

**`A1` turnover finding (`121.05` total-return; `122.79` prior raw-price run):** Not a rebalance/stop bug. Over 10 years, `A1` executes `521` weekly Friday rebalances plus `134` mid-week stop-exit-only runs (`655` total; `153` mid-week stop exits: `EFA=38`, `GLD=40`, `SPY=39`, `TLT=36`). In the prior raw-price decomposition (`127.78` turnover), ~`89.9%` came from `entry_from_flat` (`62.86`) + `stop_exit` (`52.28`) due to the locked tight `2 * ATR(20)` stop resetting every week and triggering mid-week followed by Friday re-entry while 126d momentum stayed `LONG`; `signal_exit_to_flat` contributed `9.37` (`7.3%`), and weekly ATR-sizing/drift adjustments contributed only `3.27` (`2.6%`). *(These historical backtests are for research evaluation only and make no live trading claims.)*

---

## 3. What Is Stubbed, Unverified, Known Caveats, and User Actions Needed

### Needs User Action Before Live Forward Research
1. **LLM Endpoint & API Credentials (currently stubbed when unconfigured):** No external paid LLM API calls were executed during build/test. When `LLM_BASE_URL` and `LLM_API_KEY` are unset under the default `openai_compatible` provider, `python/trading_agents_service/adapter.py` runs in a clearly labelled deterministic stub mode (`is_stub = true`, `endpoint_host = "stub"`, `model = "stub-no-api-key"`, `cost_usd = 0.0`).
   - Full `TradingAgentsGraph` routing (both `quick` and `deep` tiers), explicit `LLM_INPUT_USD_PER_1M` / `LLM_OUTPUT_USD_PER_1M` token cost tracking, remote missing-price fail-loud validation, secret redaction, `endpoint_host`/`model`/price ledger persistence, and `llm-smoke-test` (tool calling + `PortfolioDecision` structured output) are verified against fake loopback OpenAI-compatible servers in both Python and `.NET`. End-to-end execution against your real remote/local model remains unverified until you run `llm-smoke-test` against it.
2. **Historical Market Data (Resolved) vs. Point-in-Time News (Open):** Historical daily raw OHLCV + `adjClose` data (`SPY`, `TLT`, `GLD`, `EFA`, `2015-01-02` to `2026-12-30`, `12,064` bars) is now sourced from **Tiingo EOD REST API** (`source = tiingo_eod`, personal research use only). Point-in-time news CSVs with accurate explicit-UTC `available_at` timestamps remain open and must be supplied before live `A3`/`A4` forward evaluation.
3. **6-Month Forward Paper-Trading Horizon:** Evaluating the `TDD §10` LLM Verdict Gate requires `>= 180` calendar days **and** `>= 30` LLM-scaled entries of actual forward paper trading. Until that sample is collected, `compare_experiments` / `LlmVerdictEvaluator` correctly returns `INCONCLUSIVE`. Even when `KEEP` is met at 6 months / 30 entries, it is **not** statistically conclusive — it only justifies continuing paper-trading research, **not** deploying real money.
4. **Antigravity MCP Server Connection:** The workspace plugin config (`.agents/plugins/multi-agent-trade/mcp_config.json`) uses `--no-build` intentionally so MSBuild stdout never corrupts stdio JSON-RPC framing. Build once first, and for global registration across workspaces, add an absolute-path entry to `~/.gemini/config/mcp_config.json` (see Section 4).

### Known Non-Blocking Engineering Caveats (from Independent Verifiers)
- **Cross-repository SQLite transaction atomicity:** `ExecutionEngine` writes to `orders`, `positions`, and `portfolio_accounts` across separate repository connections rather than one shared SQLite transaction. Acceptable for single-operator paper trading; harden if scaling to concurrent writers.
- **Broker-side idempotency table:** `SqliteSimulatedBroker` relies on `ExecutionEngine` checking the append-only `orders` table for `idempotency_key` rather than maintaining its own independent broker-side idempotency table.
- **Single-account `positions` schema:** `positions` and `broker_positions` are keyed by `symbol` (single simulated paper account `paper-default`).
- **`OrderRecord` cross-field check:** `OrderRecord` does not currently assert `FillPrice.HasValue` iff `Status == OrderStatus.Filled`.
- **`Mean5dReturnRejected` / `Mean5dReturnApproved` in `BacktestEngine`:** Currently aggregates `Outcome.WasRejected` across both LLM rejections and Risk Engine rejections (plus `FLAT` rows) rather than isolating LLM-only entry rejections. Review raw `trade_intents`, `risk_decisions`, and `signals` when auditing borderline Verdict Gate results.
- **MCP read-side nuances:** `get_portfolio` calls `GetOrCreateAccountAsync` (creates the default simulated account row if run on an empty DB) and uses `DateTimeOffset.UtcNow` directly; standalone `run_llm_assessment` MCP calls log to `llm_cost_ledger` without creating a `decision_runs` row.
- **Test package version alignment:** `McpServer.Tests` pins `xunit.runner.visualstudio` `3.1.4`, while the other three test projects pin `3.1.0`.

---

## 4. Exact Operator Commands

Run commands from the repository root (`/home/antigravity/Ermia-Ar/Multi-Agent-Trade` or your local clone).

### A. Initial Setup (`.NET 10` + Pinned Python Venv)
```bash
dotnet build MultiAgentTrade.sln --no-incremental

python3 -m venv python/.venv
python/.venv/bin/pip install --upgrade pip
python/.venv/bin/pip install -r python/xgboost_service/requirements.txt
python/.venv/bin/pip install -r python/trading_agents_service/requirements.txt
```

### B. Initialize Database & Import CSV Data
Required CSV headers:
- **Market bars (`import-bars`):** `symbol,date,open,high,low,close,volume,adjusted_close,available_at,source`  
  (`available_at` must include explicit `Z` or `±HH:MM` offset; `date` is `yyyy-MM-dd`.)
- **News items (`import-news`):** `id,published_at,available_at,source,symbols,title,content,url`  
  (`symbols` semicolon-separated, e.g. `SPY;TLT`; `content_hash` column is **rejected** because the system computes it.)

```bash
DB=data/research_platform.db

dotnet run --no-build --project src/ResearchPlatform.Cli -- migrate --db "$DB"
dotnet run --no-build --project src/ResearchPlatform.Cli -- import-bars --db "$DB" --csv fixtures/market_bars.csv
dotnet run --no-build --project src/ResearchPlatform.Cli -- import-news --db "$DB" --csv fixtures/news_items.csv
```

### C. Run Backtests & Comparative Experiments (`A0`–`A4`)
```bash
# Single arm backtest (reports both 5 bps primary and 15 bps sensitivity)
dotnet run --no-build --project src/ResearchPlatform.Cli -- backtest \
  --db "$DB" --arm A1 --from 2020-01-02 --to 2025-12-31

# Walk-forward Python XGBoost arm A2
dotnet run --no-build --project src/ResearchPlatform.Cli -- backtest \
  --db "$DB" --arm A2 --from 2020-01-02 --to 2025-12-31

# Full side-by-side comparison + LLM Verdict Gate (add --stub-llm when no endpoint/key is set)
dotnet run --no-build --project src/ResearchPlatform.Cli -- compare \
  --db "$DB" --from 2020-01-02 --to 2025-12-31 --include-a2 --quant-arm A1 --stub-llm
```

### D. Daily Forward Paper-Trading Cycle & LLM Smoke Test
The default provider is `openai_compatible` (`LLM_PROVIDER=openai_compatible`). Configure only via environment variables (never commit keys):

```bash
# Example 1: Local keyless OpenAI-compatible server (Ollama, vLLM, LM Studio, llama.cpp)
export LLM_BASE_URL="http://localhost:11434/v1"
export LLM_MODEL="qwen2.5:14b"
export LLM_INPUT_USD_PER_1M="0"
export LLM_OUTPUT_USD_PER_1M="0"
unset LLM_API_KEY

# Example 2: Remote OpenAI-compatible endpoint (explicit pricing REQUIRED; fails loudly if unset)
export LLM_BASE_URL="https://api.example.com/v1"
export LLM_MODEL="your-model-id"
export LLM_API_KEY="your-key-here"
export LLM_INPUT_USD_PER_1M="0.15"
export LLM_OUTPUT_USD_PER_1M="0.60"
```

Verify that both `quick` and `deep` tiers hit `LLM_BASE_URL` and that the model supports TradingAgents' `get_news` tool calling and `PortfolioDecision` structured output:
```bash
dotnet run --no-build --project src/ResearchPlatform.Cli -- llm-smoke-test --db "$DB"
# Or standalone Python check:
python/.venv/bin/python python/trading_agents_service/cli.py --smoke-test
```

Run a post-close daily cycle (checks reconciliation, freezes PIT snapshot, checks stale data, evaluates stops daily, rebalances weekly if `--weekly-only` is passed, runs RiskEngine + simulated execution, and back-fills settled outcomes for past runs):
```bash
dotnet run --no-build --project src/ResearchPlatform.Cli -- forward-run \
  --db "$DB" \
  --as-of "$(date -u +%Y-%m-%dT22:00:00Z)" \
  --arm A4 \
  --quant-arm A1 \
  --weekly-only
```
*(Omit `--stub-llm` when running live against your configured endpoint; add `--stub-llm` for offline deterministic runs; add `--dry-run` to evaluate without submitting simulated orders.)*

Example weekday post-close `crontab -e` entry (22:15 UTC, after US market close):
```cron
15 22 * * 1-5 cd /path/to/Multi-Agent-Trade && dotnet run --no-build --project src/ResearchPlatform.Cli -- forward-run --db data/research_platform.db --as-of "$(date -u +\%Y-\%m-\%dT22:00:00Z)" --arm A4 --quant-arm A1 --weekly-only >> data/forward_run.log 2>&1
```

### E. Inspect Portfolio, Decision Log & Manage Kill Switch (Manual CLI Only)
```bash
# Portfolio, reconciliation, Kill Switch status, and UTC LLM spend
dotnet run --no-build --project src/ResearchPlatform.Cli -- portfolio --db "$DB"

# Decision log summary or single run details
dotnet run --no-build --project src/ResearchPlatform.Cli -- decision-log --db "$DB" --limit 20
dotnet run --no-build --project src/ResearchPlatform.Cli -- decision-log --db "$DB" --run-id <RUN_UUID>

# Kill Switch (reset is operator CLI ONLY — never exposed to MCP or LLM)
dotnet run --no-build --project src/ResearchPlatform.Cli -- kill-switch status  --db "$DB"
dotnet run --no-build --project src/ResearchPlatform.Cli -- kill-switch trigger --db "$DB" --operator "ermia" --reason "manual inspection"
dotnet run --no-build --project src/ResearchPlatform.Cli -- kill-switch reset   --db "$DB" --operator "ermia" --reason "verified clean reconciliation"
```

### F. Connect the `.NET` MCP Server & Antigravity Skill
The workspace already includes:
- `.agents/plugins/multi-agent-trade/plugin.json`
- `.agents/plugins/multi-agent-trade/mcp_config.json`
- `.agents/skills/multi-agent-trade-research/SKILL.md`

For reliable connection from **any** working directory in your local Antigravity instance, build once and add this entry to `~/.gemini/config/mcp_config.json` (replacing `/abs/path/to/Multi-Agent-Trade`):
```json
{
  "mcpServers": {
    "multi-agent-trade-research": {
      "command": "dotnet",
      "args": [
        "/abs/path/to/Multi-Agent-Trade/src/ResearchPlatform.McpServer/bin/Debug/net10.0/ResearchPlatform.McpServer.dll"
      ],
      "env": {
        "RESEARCH_DB_PATH": "/abs/path/to/Multi-Agent-Trade/data/research_platform.db"
      }
    }
  }
}
```
Exposed read/research tools (`TDD §12`): `run_backtest`, `compare_experiments`, `get_quant_signal`, `run_llm_assessment`, `get_portfolio`, `get_decision_log`.
