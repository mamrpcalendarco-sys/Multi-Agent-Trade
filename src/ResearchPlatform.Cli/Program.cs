using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Application.Services;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Infrastructure.Csv;
using ResearchPlatform.Infrastructure.Persistence;
using ResearchPlatform.Infrastructure.Python;

namespace ResearchPlatform.Cli;

/// <summary>
/// Operator CLI for Multi-Agent-Trade (research &amp; simulated paper trading ONLY).
/// Manual Kill Switch reset lives strictly here and is never exposed to MCP or LLM tools.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            var command = args[0].Trim().ToLowerInvariant();
            if (command == "kill-switch")
            {
                if (args.Length < 2)
                {
                    throw new ArgumentException("Missing kill-switch action. Use: status, trigger, or reset.");
                }

                var action = args[1].Trim().ToLowerInvariant();
                var ksOpts = ParseOptions(args.Skip(2).ToArray());
                return await RunKillSwitchCommandAsync(action, ksOpts).ConfigureAwait(false);
            }

            var opts = ParseOptions(args.Skip(1).ToArray());
            return command switch
            {
                "migrate" => await RunMigrateAsync(opts).ConfigureAwait(false),
                "import-bars" => await RunImportBarsAsync(opts).ConfigureAwait(false),
                "import-news" => await RunImportNewsAsync(opts).ConfigureAwait(false),
                "backtest" => await RunBacktestAsync(opts).ConfigureAwait(false),
                "compare" => await RunCompareAsync(opts).ConfigureAwait(false),
                "forward-run" => await RunForwardRunAsync(opts).ConfigureAwait(false),
                "portfolio" => await RunPortfolioAsync(opts).ConfigureAwait(false),
                "decision-log" => await RunDecisionLogAsync(opts).ConfigureAwait(false),
                "llm-smoke-test" => await RunLlmSmokeTestAsync(opts).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'. Run with --help to see available commands.")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {SecretRedactor.Redact(ex.Message, CollectConfiguredSecrets())}");
            return 1;
        }
    }

    private static string?[] CollectConfiguredSecrets()
    {
        var secrets = new List<string?>
        {
            Environment.GetEnvironmentVariable("LLM_API_KEY"),
            Environment.GetEnvironmentVariable("OPENAI_COMPATIBLE_API_KEY"),
            Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
            Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"),
            Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
        };

        var baseUrl = Environment.GetEnvironmentVariable("LLM_BASE_URL");
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                foreach (var part in uri.UserInfo.Split(':', StringSplitOptions.RemoveEmptyEntries))
                {
                    secrets.Add(part);
                    var decoded = Uri.UnescapeDataString(part);
                    if (!string.Equals(decoded, part, StringComparison.Ordinal))
                    {
                        secrets.Add(decoded);
                    }
                }
            }

            if (!string.IsNullOrEmpty(uri.Query) && uri.Query.Length > 1)
            {
                var q = uri.Query[1..];
                secrets.Add(q);
                var decodedQ = Uri.UnescapeDataString(q);
                if (!string.Equals(decodedQ, q, StringComparison.Ordinal))
                {
                    secrets.Add(decodedQ);
                }
            }
        }

        return secrets.ToArray();
    }

    private static async Task<int> RunLlmSmokeTestAsync(Dictionary<string, string?> opts)
    {
        var hasDb = opts.TryGetValue("db", out var dbPath) && !string.IsNullOrWhiteSpace(dbPath);
        if (hasDb)
        {
            var ctx = await CreateContextAsync(dbPath!.Trim(), forceStubLlm: false).ConfigureAwait(false);
            var guard = new LlmBudgetGuard(ctx.LlmCostRepo);
            var (allowed, _, _, blockReason) = await guard.CheckBudgetAsync().ConfigureAwait(false);
            var nowUtc = UtcTimestamp.NormalizeUtc(DateTimeOffset.UtcNow);
            if (!allowed)
            {
                var blocked = new LlmSmokeTestResult(
                    Ok: false,
                    Provider: "budget-guard",
                    EndpointHost: "budget-guard",
                    Model: "budget-guard",
                    InputUsdPer1M: 0m,
                    OutputUsdPer1M: 0m,
                    QuickBaseUrlVerified: false,
                    DeepBaseUrlVerified: false,
                    ToolCallingOk: false,
                    ToolCallingDetail: string.Empty,
                    StructuredOutputOk: false,
                    StructuredOutputDetail: string.Empty,
                    InputTokens: 0,
                    OutputTokens: 0,
                    CostUsd: 0m,
                    Errors: [blockReason!]);
                await ctx.LlmCostRepo.AppendCostEntryAsync(new LlmCostLedgerEntry(
                    Guid.NewGuid(), null, "SMOKE_TEST", nowUtc, "budget-guard", "budget-guard",
                    "smoke-test-v1", "INVALID", 0m, IsStub: false, nowUtc,
                    "budget-guard", 0m, 0m)).ConfigureAwait(false);
                WriteJson(blocked);
                return 1;
            }

            var adapter = new PythonTradingAgentsAdapter(forceStub: false);
            var report = await adapter.RunSmokeTestAsync().ConfigureAwait(false);
            await ctx.LlmCostRepo.AppendCostEntryAsync(new LlmCostLedgerEntry(
                Guid.NewGuid(), null, "SMOKE_TEST", nowUtc, report.Provider, report.Model,
                "smoke-test-v1", report.Ok ? "OK" : "INVALID", report.CostUsd, IsStub: false,
                UtcTimestamp.NormalizeUtc(DateTimeOffset.UtcNow),
                report.EndpointHost, report.InputUsdPer1M, report.OutputUsdPer1M)).ConfigureAwait(false);
            WriteJson(report);
            return report.Ok ? 0 : 1;
        }

        var standalone = new PythonTradingAgentsAdapter(forceStub: false);
        var standaloneReport = await standalone.RunSmokeTestAsync().ConfigureAwait(false);
        WriteJson(standaloneReport);
        return standaloneReport.Ok ? 0 : 1;
    }

    private static async Task<int> RunMigrateAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);
        await using var conn = await ctx.ConnectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        var version = Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
        WriteJson(new { status = "ok", db_path = dbPath, schema_version = version });
        return 0;
    }

    private static async Task<int> RunImportBarsAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var csvPath = RequireOption(opts, "csv");
        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);
        var bars = await new CsvMarketDataProvider(csvPath).ReadBarsAsync().ConfigureAwait(false);
        var res = await ctx.DataRepo.IngestMarketBarsAsync(bars).ConfigureAwait(false);
        WriteJson(new { status = "ok", entity = "market_bars", csv = csvPath, result = res });
        return 0;
    }

    private static async Task<int> RunImportNewsAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var csvPath = RequireOption(opts, "csv");
        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);
        var items = await new CsvNewsDataProvider(csvPath).ReadNewsAsync().ConfigureAwait(false);
        var res = await ctx.DataRepo.IngestNewsItemsAsync(items).ConfigureAwait(false);
        WriteJson(new { status = "ok", entity = "news_items", csv = csvPath, result = res });
        return 0;
    }

    private static async Task<int> RunBacktestAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var arm = TradingUniverse.ParseArmCode(RequireOption(opts, "arm"));
        var from = ParseDate(RequireOption(opts, "from"), "--from");
        var to = ParseDate(RequireOption(opts, "to"), "--to");
        var quantArm = opts.TryGetValue("quant-arm", out var qRaw) && !string.IsNullOrWhiteSpace(qRaw)
            ? TradingUniverse.ParseArmCode(qRaw)
            : ExperimentArm.A1Momentum;
        var forceStub = opts.ContainsKey("stub-llm");

        var ctx = await CreateContextAsync(dbPath, forceStub).ConfigureAwait(false);
        var result = await ctx.BacktestEngine.RunAsync(arm, from, to, a4QuantArm: quantArm).ConfigureAwait(false);
        WriteJson(result);
        return 0;
    }

    private static async Task<int> RunCompareAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var from = ParseDate(RequireOption(opts, "from"), "--from");
        var to = ParseDate(RequireOption(opts, "to"), "--to");
        var includeA2 = opts.ContainsKey("include-a2");
        var quantArm = opts.TryGetValue("quant-arm", out var qRaw) && !string.IsNullOrWhiteSpace(qRaw)
            ? TradingUniverse.ParseArmCode(qRaw)
            : ExperimentArm.A1Momentum;
        var forceStub = opts.ContainsKey("stub-llm");

        var ctx = await CreateContextAsync(dbPath, forceStub).ConfigureAwait(false);
        var report = await new ExperimentComparisonService(ctx.BacktestEngine)
            .CompareAllArmsAsync(from, to, includeA2, quantArm)
            .ConfigureAwait(false);
        WriteJson(report);
        return 0;
    }

    private static async Task<int> RunForwardRunAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var asOfUtc = UtcTimestamp.ParseExplicitOffsetUtc(RequireOption(opts, "as-of"));
        var arm = opts.TryGetValue("arm", out var aRaw) && !string.IsNullOrWhiteSpace(aRaw)
            ? TradingUniverse.ParseArmCode(aRaw)
            : ExperimentArm.A4QuantPlusLlm;
        var quantArm = opts.TryGetValue("quant-arm", out var qRaw) && !string.IsNullOrWhiteSpace(qRaw)
            ? TradingUniverse.ParseArmCode(qRaw)
            : ExperimentArm.A1Momentum;
        DateOnly? expectedDate = opts.TryGetValue("expected-date", out var eRaw) && !string.IsNullOrWhiteSpace(eRaw)
            ? ParseDate(eRaw, "--expected-date")
            : null;
        var executeOrders = !opts.ContainsKey("dry-run");
        var weeklyOnly = opts.ContainsKey("weekly-only");
        var forceStub = opts.ContainsKey("stub-llm");
        var armUsesLlm = arm == ExperimentArm.A3TradingAgentsOnly || arm == ExperimentArm.A4QuantPlusLlm;
        var requireLiveLlm = !forceStub && (armUsesLlm || IsTruthyEnv("LLM_REQUIRE_LIVE"));

        if (requireLiveLlm)
        {
            ValidateLiveLlmEnvironment();
        }

        var ctx = await CreateContextAsync(dbPath, forceStub, requireLiveLlm).ConfigureAwait(false);
        var runner = new DailyForwardRunner(
            ctx.DataRepo,
            ctx.DecisionLogService,
            ctx.DecisionLogRepo,
            ctx.RiskLogRepo,
            ctx.OutcomeRepo,
            ctx.PortfolioRepo,
            ctx.KillSwitchRepo,
            ctx.LlmCostRepo,
            ctx.ExecutionEngine,
            ctx.LlmService,
            ctx.XgBoostGenerator);

        var report = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: asOfUtc,
            Arm: arm,
            A4QuantArm: quantArm,
            ExpectedTradingDate: expectedDate,
            ExecuteOrders: executeOrders,
            WeeklyRebalanceOnly: weeklyOnly)).ConfigureAwait(false);
        WriteJson(report);
        return report.HaltedBeforeDecision ? 2 : 0;
    }

    private static async Task<int> RunPortfolioAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var accountId = opts.TryGetValue("account", out var acc) && !string.IsNullOrWhiteSpace(acc)
            ? acc.Trim()
            : ExecutionEngine.DefaultAccountId;

        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);
        var account = await ctx.PortfolioRepo.GetOrCreateAccountAsync(accountId, BacktestEngine.InitialCapitalUsd).ConfigureAwait(false);
        var positions = await ctx.PortfolioRepo.GetPositionsAsync().ConfigureAwait(false);
        var brokerPositions = await ctx.Broker.GetBrokerPositionsAsync().ConfigureAwait(false);
        var reconciliation = await ctx.ExecutionEngine.ReconcilePositionsAsync().ConfigureAwait(false);
        var ks = await ctx.KillSwitchRepo.GetKillSwitchStateAsync().ConfigureAwait(false);
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);
        var daySpend = await ctx.LlmCostRepo.GetUtcDaySpendAsync(today).ConfigureAwait(false);
        var monthSpend = await ctx.LlmCostRepo.GetUtcMonthSpendAsync(today.Year, today.Month).ConfigureAwait(false);

        WriteJson(new
        {
            mode = "SIMULATED_PAPER_TRADING_ONLY",
            account,
            positions,
            broker_positions = brokerPositions,
            reconciliation,
            kill_switch = ks,
            llm_budget = new
            {
                utc_day_spend_usd = daySpend,
                daily_cap_usd = LlmBudgetGuard.HardDailyCapUsd,
                utc_month_spend_usd = monthSpend,
                monthly_cap_usd = LlmBudgetGuard.HardMonthlyCapUsd
            }
        });
        return 0;
    }

    private static async Task<int> RunDecisionLogAsync(Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var limit = opts.TryGetValue("limit", out var lRaw) && !string.IsNullOrWhiteSpace(lRaw)
            ? Math.Clamp(int.Parse(lRaw, CultureInfo.InvariantCulture), 1, 200)
            : 20;

        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);
        if (opts.TryGetValue("run-id", out var rRaw) && !string.IsNullOrWhiteSpace(rRaw))
        {
            var runId = Guid.Parse(rRaw.Trim());
            var run = await ctx.DecisionLogRepo.GetDecisionRunAsync(runId).ConfigureAwait(false);
            if (run is null)
            {
                WriteJson(new { found = false, run_id = runId });
                return 1;
            }

            var signals = await ctx.DecisionLogRepo.GetSignalsForRunAsync(runId).ConfigureAwait(false);
            var intents = await ctx.RiskLogRepo.GetTradeIntentsForRunAsync(runId).ConfigureAwait(false);
            var decisions = await ctx.RiskLogRepo.GetRiskDecisionsForRunAsync(runId).ConfigureAwait(false);
            var outcomes = await ctx.OutcomeRepo.GetOutcomesForRunAsync(runId).ConfigureAwait(false);
            WriteJson(new { found = true, run, signals, trade_intents = intents, risk_decisions = decisions, outcomes });
            return 0;
        }

        var runs = await ctx.DecisionLogRepo.GetDecisionRunsAsOfRangeAsync().ConfigureAwait(false);
        WriteJson(new { total = runs.Count, runs = runs.TakeLast(limit).Reverse().ToArray() });
        return 0;
    }

    private static async Task<int> RunKillSwitchCommandAsync(string action, Dictionary<string, string?> opts)
    {
        var dbPath = ResolveDbPath(opts);
        var ctx = await CreateContextAsync(dbPath, forceStubLlm: true).ConfigureAwait(false);

        switch (action)
        {
            case "status":
            {
                var state = await ctx.KillSwitchRepo.GetKillSwitchStateAsync().ConfigureAwait(false);
                var events = await ctx.KillSwitchRepo.GetKillSwitchEventsAsync().ConfigureAwait(false);
                WriteJson(new { state, events });
                return 0;
            }
            case "trigger":
            {
                var reason = RequireOption(opts, "reason");
                var op = opts.TryGetValue("operator", out var opVal) && !string.IsNullOrWhiteSpace(opVal) ? opVal.Trim() : "operator";
                await ctx.KillSwitchRepo.ActivateKillSwitchAsync("MANUAL_OPERATOR_TRIGGER", reason, op).ConfigureAwait(false);
                var state = await ctx.KillSwitchRepo.GetKillSwitchStateAsync().ConfigureAwait(false);
                WriteJson(new { status = "activated", state });
                return 0;
            }
            case "reset":
            {
                // Manual operator CLI ONLY — never exposed via MCP or LLM.
                var op = RequireOption(opts, "operator");
                var reason = RequireOption(opts, "reason");
                await ctx.KillSwitchRepo.ResetKillSwitchManuallyAsync(op, reason).ConfigureAwait(false);
                var state = await ctx.KillSwitchRepo.GetKillSwitchStateAsync().ConfigureAwait(false);
                WriteJson(new { status = "reset", state });
                return 0;
            }
            default:
                throw new ArgumentException($"Unknown kill-switch action '{action}'. Use: status, trigger, or reset.");
        }
    }

    private static async Task<AppContextBundle> CreateContextAsync(string dbPath, bool forceStubLlm, bool requireLiveLlm = false)
    {
        var fullPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connStr = new SqliteConnectionStringBuilder { DataSource = fullPath, Pooling = false }.ToString();
        var factory = new SqliteConnectionFactory(connStr);
        var migrator = new SqliteSchemaMigrator(factory);
        await migrator.MigrateAsync().ConfigureAwait(false);

        var dataRepo = new SqlitePointInTimeDataRepository(factory);
        var decisionLogRepo = new SqliteDecisionLogRepository(factory);
        var outcomeRepo = new SqliteOutcomeRepository(factory);
        var expRepo = new SqliteExperimentRepository(factory);
        var riskLogRepo = new SqliteRiskLogRepository(factory);
        var orderRepo = new SqliteOrderRepository(factory);
        var portfolioRepo = new SqlitePortfolioRepository(factory);
        var killSwitchRepo = new SqliteKillSwitchRepository(factory);
        var broker = new SqliteSimulatedBroker(factory);
        var llmCostRepo = new SqliteLlmCostRepository(factory);

        var decisionLogService = new DecisionLogService(dataRepo, decisionLogRepo);
        var executionEngine = new ExecutionEngine(killSwitchRepo, riskLogRepo, orderRepo, portfolioRepo, broker);
        var budgetGuard = new LlmBudgetGuard(llmCostRepo);
        var llmAdapter = new PythonTradingAgentsAdapter(forceStub: forceStubLlm, requireLive: requireLiveLlm);
        var llmService = new LlmAssessmentService(llmAdapter, llmCostRepo, budgetGuard);
        var xgBoost = new PythonXgBoostSignalGenerator();
        var backtestEngine = new BacktestEngine(
            dataRepo,
            decisionLogService,
            outcomeRepo,
            expRepo,
            xgBoost,
            llmService,
            new BacktestRiskRuleAdapter());

        return new AppContextBundle(
            factory, migrator, dataRepo, decisionLogRepo, outcomeRepo, riskLogRepo,
            portfolioRepo, killSwitchRepo, broker, llmCostRepo,
            decisionLogService, executionEngine, llmService, xgBoost, backtestEngine);
    }

    private static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected positional argument '{token}'. Options must use --name value.");
            }

            var key = token[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                dict[key] = args[++i];
            }
            else
            {
                dict[key] = null;
            }
        }

        return dict;
    }

    private static string ResolveDbPath(Dictionary<string, string?> opts)
    {
        if (opts.TryGetValue("db", out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        var envDb = Environment.GetEnvironmentVariable("RESEARCH_DB_PATH");
        if (!string.IsNullOrWhiteSpace(envDb))
        {
            return envDb.Trim();
        }

        throw new ArgumentException("Missing required option '--db' (or environment variable RESEARCH_DB_PATH).");
    }

    private static bool IsTruthyEnv(string name)
    {
        var raw = (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim().ToLowerInvariant();
        return raw is "1" or "true" or "yes" or "on";
    }

    private static void ValidateLiveLlmEnvironment()
    {
        var provider = (Environment.GetEnvironmentVariable("LLM_PROVIDER") ?? PythonTradingAgentsAdapter.DefaultProvider)
            .Trim()
            .ToLowerInvariant()
            .Replace("-", "_", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(provider))
        {
            provider = PythonTradingAgentsAdapter.DefaultProvider;
        }

        var baseUrl = (Environment.GetEnvironmentVariable("LLM_BASE_URL") ?? string.Empty).Trim();
        var model = (Environment.GetEnvironmentVariable("LLM_MODEL") ?? string.Empty).Trim();
        var apiKey = (Environment.GetEnvironmentVariable("LLM_API_KEY") ?? string.Empty).Trim();
        var rawInPrice = (Environment.GetEnvironmentVariable("LLM_INPUT_USD_PER_1M") ?? string.Empty).Trim();
        var rawOutPrice = (Environment.GetEnvironmentVariable("LLM_OUTPUT_USD_PER_1M") ?? string.Empty).Trim();

        var missing = new List<string>();
        var isLocal = false;

        if (provider == "openai_compatible")
        {
            if (string.IsNullOrEmpty(baseUrl))
            {
                missing.Add("LLM_BASE_URL");
            }
            else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                     || (uri.Scheme is not ("http" or "https"))
                     || string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new InvalidOperationException("Invalid LLM_BASE_URL: must be an http:// or https:// URL with a non-empty hostname.");
            }
            else
            {
                var host = uri.Host.Trim().ToLowerInvariant();
                isLocal = host is "localhost" or "localhost.localdomain" or "127.0.0.1" or "::1" or "0.0.0.0"
                    || host.EndsWith(".localhost", StringComparison.Ordinal);
            }

            if (!isLocal && string.IsNullOrEmpty(apiKey))
            {
                missing.Add("LLM_API_KEY");
            }
        }
        else
        {
            var nativeKeyEnv = provider switch
            {
                "openai" => "OPENAI_API_KEY",
                "anthropic" => "ANTHROPIC_API_KEY",
                "google" => "GOOGLE_API_KEY",
                _ => null
            };
            var nativeKey = nativeKeyEnv is not null ? (Environment.GetEnvironmentVariable(nativeKeyEnv) ?? string.Empty).Trim() : string.Empty;
            if (string.IsNullOrEmpty(apiKey) && string.IsNullOrEmpty(nativeKey))
            {
                missing.Add(nativeKeyEnv is not null ? $"LLM_API_KEY (or {nativeKeyEnv})" : "LLM_API_KEY");
            }
        }

        if (string.IsNullOrEmpty(model))
        {
            missing.Add("LLM_MODEL");
        }

        if (!isLocal)
        {
            if (string.IsNullOrEmpty(rawInPrice))
            {
                missing.Add("LLM_INPUT_USD_PER_1M");
            }
            else if (!decimal.TryParse(rawInPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var inP) || inP < 0m)
            {
                throw new InvalidOperationException("Invalid LLM_INPUT_USD_PER_1M: must be a non-negative number.");
            }

            if (string.IsNullOrEmpty(rawOutPrice))
            {
                missing.Add("LLM_OUTPUT_USD_PER_1M");
            }
            else if (!decimal.TryParse(rawOutPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var outP) || outP < 0m)
            {
                throw new InvalidOperationException("Invalid LLM_OUTPUT_USD_PER_1M: must be a non-negative number.");
            }
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Live LLM mode required (no silent stub fallback). Missing required environment variable(s): {string.Join(", ", missing)}. " +
                "Pass --stub-llm only for offline tests.");
        }
    }

    private static string RequireOption(Dictionary<string, string?> opts, string name)
    {
        if (!opts.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing required option '--{name}'.");
        }

        return value.Trim();
    }

    private static DateOnly ParseDate(string raw, string optionName)
    {
        if (!DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new ArgumentException($"Invalid date '{raw}' for {optionName}; expected yyyy-MM-dd.");
        }

        return date;
    }

    private static void WriteJson<T>(T value) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    private static void PrintUsage()
    {
        Console.Out.WriteLine("""
            Multi-Agent-Trade Operator CLI (Research & Simulated Paper Trading ONLY)

            Commands:
              migrate       --db <path>
              import-bars   --db <path> --csv <path>
              import-news   --db <path> --csv <path>
              backtest      --db <path> --arm <A0_SPY|A0_EW|A1|A2|A3|A4> --from <yyyy-MM-dd> --to <yyyy-MM-dd> [--quant-arm A1|A2] [--stub-llm]
              compare       --db <path> --from <yyyy-MM-dd> --to <yyyy-MM-dd> [--include-a2] [--quant-arm A1|A2] [--stub-llm]
              forward-run   --db <path> --as-of <ISO-8601-UTC> [--arm A0_SPY|A0_EW|A1|A2|A3|A4] [--quant-arm A1|A2] [--expected-date yyyy-MM-dd] [--weekly-only] [--dry-run] [--stub-llm]
              portfolio     --db <path> [--account paper-default]
              decision-log  --db <path> [--run-id <uuid>] [--limit 20]
              llm-smoke-test [--db <path>]
              kill-switch status  --db <path>
              kill-switch trigger --db <path> --reason <text> [--operator <name>]
              kill-switch reset   --db <path> --operator <name> --reason <text>
            """);
    }

    private sealed record AppContextBundle(
        SqliteConnectionFactory ConnectionFactory,
        SqliteSchemaMigrator Migrator,
        SqlitePointInTimeDataRepository DataRepo,
        SqliteDecisionLogRepository DecisionLogRepo,
        SqliteOutcomeRepository OutcomeRepo,
        SqliteRiskLogRepository RiskLogRepo,
        SqlitePortfolioRepository PortfolioRepo,
        SqliteKillSwitchRepository KillSwitchRepo,
        SqliteSimulatedBroker Broker,
        SqliteLlmCostRepository LlmCostRepo,
        DecisionLogService DecisionLogService,
        ExecutionEngine ExecutionEngine,
        LlmAssessmentService LlmService,
        PythonXgBoostSignalGenerator XgBoostGenerator,
        BacktestEngine BacktestEngine);
}
