using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Application.Services;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Risk;
using ResearchPlatform.Infrastructure.Persistence;

namespace ResearchPlatform.Infrastructure.Tests;

/// <summary>
/// M4 end-to-end integration tests for DailyForwardRunner and ResearchPlatform.Cli.
/// Uses strictly SYNTHETIC TEST DATA (source = "synthetic_test_only").
/// Zero real performance claims are drawn from these tests.
/// </summary>
public sealed class ForwardRunnerAndCliM4Tests
{
    [Fact]
    public async Task DailyForwardRunner_RunsA4Cycle_PersistsSnapshotSignalsIntentsAndFillsPaperOrder()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();
        var bars = BacktestM1IntegrationTests.GenerateSyntheticUniverseBars(tradingDays: 160);
        await db.DataRepository.IngestMarketBarsAsync(bars);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var evalDate = dates[^1];
        var asOfUtc = new DateTimeOffset(evalDate.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);

        var news = new NewsItem(
            "n-m4-1",
            asOfUtc.AddHours(-2),
            asOfUtc.AddHours(-1),
            "synthetic_test_only",
            ["SPY"],
            "Steady liquidity",
            "ETF flows normal.");
        await db.DataRepository.IngestNewsItemsAsync([news]);

        var (runner, deps) = BuildRunner(db, new FixedStubLlmProvider("SUPPORT"));
        var report = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: asOfUtc,
            Arm: ExperimentArm.A4QuantPlusLlm,
            A4QuantArm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: evalDate,
            ExecuteOrders: true));

        Assert.False(report.HaltedBeforeDecision);
        Assert.NotNull(report.RunId);
        Assert.True(report.Reconciliation.IsMatched);
        Assert.Empty(report.StaleSymbols);
        Assert.False(report.KillSwitchState.IsActive);
        Assert.True(report.SignalsPersisted > 0);
        Assert.NotEmpty(report.Intents);
        Assert.Contains(report.Intents, i => i.Approved && i.OrderStatus == OrderStatus.Filled);

        var reconstructed = await db.DecisionLogService.ReconstructDecisionAsync(report.RunId!.Value);
        Assert.True(reconstructed.IsHashMatch);

        var signals = await db.DecisionLogRepository.GetSignalsForRunAsync(report.RunId.Value);
        Assert.Contains(signals, s => s.Type == SignalType.Quant);
        Assert.Contains(signals, s => s.Type == SignalType.Llm && s.RawOutput is not null && s.RawOutput.Contains("STUB", StringComparison.Ordinal));

        var postRecon = await deps.ExecutionEngine.ReconcilePositionsAsync();
        Assert.True(postRecon.IsMatched);
    }

    [Fact]
    public async Task DailyForwardRunner_StaleDataBlocksNewEntry_ButAllowsStopLossExit()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();
        var bars = BacktestM1IntegrationTests.GenerateSyntheticUniverseBars(tradingDays: 160);
        await db.DataRepository.IngestMarketBarsAsync(bars);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var latestDate = dates[^1];
        var nextExpectedDate = latestDate.AddDays(1);
        var asOfUtc = new DateTimeOffset(nextExpectedDate.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);

        var (runner, deps) = BuildRunner(db, new FixedStubLlmProvider("SUPPORT"));

        // Seed an existing SPY position with a StopPrice ABOVE latest close so daily-close stop triggers.
        var spyLatestClose = bars.Where(b => b.Symbol == "SPY" && b.Date == latestDate).Single().Close;
        var pos = new PositionRecord("SPY", 10m, spyLatestClose, spyLatestClose + 5m, asOfUtc.AddDays(-1));
        await deps.PortfolioRepo.GetOrCreateAccountAsync(ExecutionEngine.DefaultAccountId, 90_000m);
        await deps.PortfolioRepo.UpsertPositionAsync(pos);
        await using (var conn = await db.ConnectionFactory.CreateOpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO broker_positions (symbol, quantity, average_price, updated_at)
                VALUES ('SPY', '10', @avg, @ts);
                """;
            cmd.Parameters.AddWithValue("@avg", spyLatestClose.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@ts", asOfUtc.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync();
        }

        // All symbols are stale relative to nextExpectedDate.
        var report = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: asOfUtc,
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: nextExpectedDate,
            ExecuteOrders: true));

        Assert.Equal(4, report.StaleSymbols.Count);

        var spyIntent = Assert.Single(report.Intents, i => i.Symbol == "SPY");
        Assert.True(spyIntent.Approved);
        Assert.Equal(0m, spyIntent.ApprovedWeight);
        Assert.Equal(OrderStatus.Filled, spyIntent.OrderStatus); // Stop-loss exit allowed!

        var nonSpyBuys = report.Intents.Where(i => i.Symbol != "SPY" && i.ProposedWeight > i.CurrentWeight).ToArray();
        Assert.NotEmpty(nonSpyBuys);
        Assert.All(nonSpyBuys, i =>
        {
            Assert.False(i.Approved);
            Assert.Contains(RiskRules.RuleStaleData, i.ViolatedRules);
            Assert.Null(i.OrderId);
        });
    }

    [Fact]
    public async Task DailyForwardRunner_ReconciliationMismatch_HaltsBeforeDecisionAndActivatesKillSwitch()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();
        var bars = BacktestM1IntegrationTests.GenerateSyntheticUniverseBars(tradingDays: 140);
        await db.DataRepository.IngestMarketBarsAsync(bars);
        var evalDate = bars.Select(b => b.Date).Max();
        var asOfUtc = new DateTimeOffset(evalDate.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);

        // Inject rogue broker position without matching internal position.
        await using (var conn = await db.ConnectionFactory.CreateOpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO broker_positions (symbol, quantity, average_price, updated_at)
                VALUES ('SPY', '99', '500', '2026-01-05T22:00:00.0000000Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var (runner, _) = BuildRunner(db, new FixedStubLlmProvider("SUPPORT"));
        var report = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: asOfUtc,
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: evalDate,
            ExecuteOrders: true));

        Assert.True(report.HaltedBeforeDecision);
        Assert.Null(report.RunId);
        Assert.False(report.Reconciliation.IsMatched);
        Assert.True(report.KillSwitchState.IsActive);
        Assert.Equal("RECONCILIATION_MISMATCH", report.KillSwitchState.TriggerType);
    }

    [Fact]
    public async Task DailyForwardRunner_BackfillsSettledOutcomesForPastApprovedAndRejectedIntents()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();
        var bars = BacktestM1IntegrationTests.GenerateSyntheticUniverseBars(tradingDays: 185);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var t0 = dates[^25];

        // Delay GLD's t0 bar so GLD is stale at t0 (creating a rejected intent) while SPY/EFA are fresh (approved).
        var adjustedBars = bars.Select(b =>
            b.Symbol == "GLD" && b.Date == t0
                ? new MarketBar(b.Symbol, b.Date, b.Open, b.High, b.Low, b.Close, b.Volume, b.AdjustedClose, b.AvailableAtUtc.AddDays(1), b.Source)
                : b).ToArray();
        await db.DataRepository.IngestMarketBarsAsync(adjustedBars);

        var (runner, _) = BuildRunner(db, new FixedStubLlmProvider("SUPPORT"));

        var report1 = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: new DateTimeOffset(t0.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero),
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: t0,
            ExecuteOrders: true));
        Assert.Contains(report1.Intents, i => i.Approved);
        Assert.Contains(report1.Intents, i => !i.Approved && i.Symbol == "GLD" && i.ViolatedRules.Contains(RiskRules.RuleStaleData));
        Assert.Equal(0, report1.OutcomesBackfilled);

        // Advance >= 20 trading days so 1d, 5d, and 20d outcomes all settle before immutable insert.
        var t1 = dates[^1];
        var report2 = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: new DateTimeOffset(t1.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero),
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: t1,
            ExecuteOrders: false));

        Assert.True(report2.OutcomesBackfilled >= 2);
        var outcomes = await db.OutcomeRepository.GetOutcomesForRunAsync(report1.RunId!.Value);
        Assert.Contains(outcomes, o => !o.WasRejected);
        Assert.Contains(outcomes, o => o.WasRejected && o.Symbol == "GLD");
        Assert.All(outcomes, o =>
        {
            Assert.NotNull(o.Return1d);
            Assert.NotNull(o.Return5d);
            Assert.NotNull(o.Return20d);
        });
    }

    [Fact]
    public async Task OperatorCli_EndToEnd_MigrateImportBacktestCompareForwardPortfolioDecisionLogAndKillSwitch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mat_cli_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "research.db");
        var barsCsv = Path.Combine(tempDir, "bars.csv");
        var newsCsv = Path.Combine(tempDir, "news.csv");

        try
        {
            var bars = BacktestM1IntegrationTests.GenerateSyntheticUniverseBars(tradingDays: 160);
            var sbBars = new StringBuilder();
            sbBars.AppendLine("symbol,date,open,high,low,close,volume,adjusted_close,available_at,source");
            foreach (var b in bars)
            {
                sbBars.AppendLine(string.Join(',',
                    b.Symbol,
                    b.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    b.Open.ToString(CultureInfo.InvariantCulture),
                    b.High.ToString(CultureInfo.InvariantCulture),
                    b.Low.ToString(CultureInfo.InvariantCulture),
                    b.Close.ToString(CultureInfo.InvariantCulture),
                    b.Volume.ToString(CultureInfo.InvariantCulture),
                    b.AdjustedClose.ToString(CultureInfo.InvariantCulture),
                    b.AvailableAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    b.Source));
            }
            await File.WriteAllTextAsync(barsCsv, sbBars.ToString(), Encoding.UTF8);

            var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
            var dLast = dates[^1];
            var sbNews = new StringBuilder();
            sbNews.AppendLine("id,published_at,available_at,source,symbols,title,content,url");
            sbNews.AppendLine($"cli-n-1,{dLast:yyyy-MM-dd}T15:00:00Z,{dLast:yyyy-MM-dd}T15:05:00Z,synthetic_test_only,SPY,Steady tape,ETF flows normal.,");
            await File.WriteAllTextAsync(newsCsv, sbNews.ToString(), Encoding.UTF8);

            var cliDll = typeof(ResearchPlatform.Cli.Program).Assembly.Location;

            // 1. migrate
            var (code, stdout, stderr) = await RunCliAsync(cliDll, "migrate", "--db", dbPath);
            Assert.Equal(0, code);
            Assert.Contains("\"schema_version\": 6", stdout);
            Assert.True(string.IsNullOrWhiteSpace(stderr));

            // 2. import-bars & import-news
            (code, stdout, _) = await RunCliAsync(cliDll, "import-bars", "--db", dbPath, "--csv", barsCsv);
            Assert.Equal(0, code);
            Assert.Contains("\"market_bars\"", stdout);

            (code, stdout, _) = await RunCliAsync(cliDll, "import-news", "--db", dbPath, "--csv", newsCsv);
            Assert.Equal(0, code);
            Assert.Contains("\"news_items\"", stdout);

            // 3. backtest
            (code, stdout, _) = await RunCliAsync(cliDll, "backtest", "--db", dbPath, "--arm", "A1", "--from", dates[135].ToString("yyyy-MM-dd"), "--to", dLast.ToString("yyyy-MM-dd"), "--stub-llm");
            Assert.Equal(0, code);
            Assert.Contains("\"Primary5Bps\"", stdout);
            Assert.Contains("\"Sensitivity15Bps\"", stdout);

            // 4. compare
            (code, stdout, _) = await RunCliAsync(cliDll, "compare", "--db", dbPath, "--from", dates[135].ToString("yyyy-MM-dd"), "--to", dLast.ToString("yyyy-MM-dd"), "--stub-llm");
            Assert.Equal(0, code);
            Assert.Contains("\"LlmVerdict\"", stdout);

            // 5. forward-run
            (code, stdout, _) = await RunCliAsync(cliDll, "forward-run", "--db", dbPath, "--as-of", $"{dLast:yyyy-MM-dd}T22:00:00Z", "--arm", "A4", "--quant-arm", "A1", "--expected-date", dLast.ToString("yyyy-MM-dd"), "--stub-llm");
            Assert.Equal(0, code);
            Assert.Contains("\"RunId\"", stdout);
            Assert.Contains("\"HaltedBeforeDecision\": false", stdout);

            // 6. portfolio
            (code, stdout, _) = await RunCliAsync(cliDll, "portfolio", "--db", dbPath);
            Assert.Equal(0, code);
            Assert.Contains("SIMULATED_PAPER_TRADING_ONLY", stdout);

            // 7. decision-log
            (code, stdout, _) = await RunCliAsync(cliDll, "decision-log", "--db", dbPath, "--limit", "5");
            Assert.Equal(0, code);
            Assert.Contains("\"runs\"", stdout);

            // 8. kill-switch trigger -> status -> reset
            (code, stdout, _) = await RunCliAsync(cliDll, "kill-switch", "trigger", "--db", dbPath, "--reason", "e2e test halt", "--operator", "qa");
            Assert.Equal(0, code);
            Assert.Contains("\"IsActive\": true", stdout);

            (code, stdout, _) = await RunCliAsync(cliDll, "kill-switch", "status", "--db", dbPath);
            Assert.Equal(0, code);
            Assert.Contains("e2e test halt", stdout);

            (code, stdout, _) = await RunCliAsync(cliDll, "kill-switch", "reset", "--db", dbPath, "--operator", "qa", "--reason", "verified clear");
            Assert.Equal(0, code);
            Assert.Contains("\"IsActive\": false", stdout);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DailyForwardRunner_WeeklyOnly_RebalancesOnHolyThursdayBeforeGoodFriday()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        // Build 150 weekdays ending on Holy Thursday 2026-04-02 (Good Friday is 2026-04-03).
        var targetDates = new List<DateOnly>();
        var cursor = new DateOnly(2026, 4, 2);
        while (targetDates.Count < 150)
        {
            if (cursor.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                targetDates.Add(cursor);
            }
            cursor = cursor.AddDays(-1);
        }
        targetDates.Reverse();

        var bars = new List<MarketBar>();
        foreach (var sym in TradingUniverse.Symbols)
        {
            decimal price = 100m;
            foreach (var d in targetDates)
            {
                var avail = new DateTimeOffset(d.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);
                bars.Add(new MarketBar(sym, d, price, price + 1m, price - 0.5m, price + 0.5m, 1_000_000, price + 0.5m, avail, "synthetic_test_only"));
                price += 0.5m;
            }
        }
        await db.DataRepository.IngestMarketBarsAsync(bars);

        var (runner, _) = BuildRunner(db, new FixedStubLlmProvider("SUPPORT"));
        var holyThursday = new DateOnly(2026, 4, 2);
        var reportThursday = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: new DateTimeOffset(holyThursday.ToDateTime(new TimeOnly(23, 30)), TimeSpan.Zero),
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: holyThursday,
            ExecuteOrders: true,
            WeeklyRebalanceOnly: true));

        // Must rebalance on Holy Thursday 2026-04-02 instead of skipping for non-Friday!
        Assert.NotEmpty(reportThursday.Intents);
        Assert.Contains(reportThursday.Intents, i => i.Approved && i.OrderStatus == OrderStatus.Filled);

        // Add normal week through Thursday 2026-04-09 (Friday 2026-04-10 is open) -> must HOLD (no rebalance).
        var extraDates = new[] { new DateOnly(2026, 4, 6), new DateOnly(2026, 4, 7), new DateOnly(2026, 4, 8), new DateOnly(2026, 4, 9) };
        var extraBars = new List<MarketBar>();
        foreach (var sym in TradingUniverse.Symbols)
        {
            decimal price = 175.5m;
            foreach (var d in extraDates)
            {
                var avail = new DateTimeOffset(d.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);
                extraBars.Add(new MarketBar(sym, d, price, price + 1m, price - 0.5m, price + 0.5m, 1_000_000, price + 0.5m, avail, "synthetic_test_only"));
                price += 0.5m;
            }
        }
        await db.DataRepository.IngestMarketBarsAsync(extraBars);

        var regularThursday = new DateOnly(2026, 4, 9);
        var reportRegularThursday = await runner.RunDailyCycleAsync(new DailyForwardRunOptions(
            AsOfUtc: new DateTimeOffset(regularThursday.ToDateTime(new TimeOnly(23, 30)), TimeSpan.Zero),
            Arm: ExperimentArm.A1Momentum,
            ExpectedTradingDate: regularThursday,
            ExecuteOrders: true,
            WeeklyRebalanceOnly: true));

        Assert.Empty(reportRegularThursday.Intents);
    }

    [Fact]
    public async Task OperatorCli_ForwardRun_A4WithoutStubLlmAndMissingEnv_FailsLoudlyWithoutSilentStub()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mat_cli_liveguard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.db");

        try
        {
            var cliDll = typeof(ResearchPlatform.Cli.Program).Assembly.Location;
            var (code, _, stderr) = await RunCliAsync(
                cliDll,
                "forward-run",
                "--db", dbPath,
                "--as-of", "2026-04-02T23:30:00Z",
                "--arm", "A4",
                "--quant-arm", "A1",
                "--dry-run");

            Assert.Equal(1, code);
            Assert.Contains("no silent stub fallback", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("LLM_BASE_URL", stderr, StringComparison.Ordinal);
            Assert.Contains("LLM_MODEL", stderr, StringComparison.Ordinal);
            Assert.False(File.Exists(dbPath)); // Failed loudly BEFORE creating/writing DB
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OperatorCli_UsesResearchDbPathEnvVar_WhenDbOptionOmitted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mat_cli_envdb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "railway_env.db");

        try
        {
            var cliDll = typeof(ResearchPlatform.Cli.Program).Assembly.Location;
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cliDll);
            psi.ArgumentList.Add("migrate");
            psi.Environment["RESEARCH_DB_PATH"] = dbPath;

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI process.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            Assert.True(proc.ExitCode == 0, $"CLI failed: {stderr}");
            Assert.Contains(dbPath, stdout, StringComparison.Ordinal);
            Assert.Contains("\"schema_version\": 6", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(dbPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static (DailyForwardRunner Runner, RunnerDeps Deps) BuildRunner(TempSqliteDatabase db, ILlmAssessmentProvider llmProvider)
    {
        var riskLogRepo = new SqliteRiskLogRepository(db.ConnectionFactory);
        var orderRepo = new SqliteOrderRepository(db.ConnectionFactory);
        var portfolioRepo = new SqlitePortfolioRepository(db.ConnectionFactory);
        var killSwitchRepo = new SqliteKillSwitchRepository(db.ConnectionFactory);
        var broker = new SqliteSimulatedBroker(db.ConnectionFactory);
        var llmCostRepo = new SqliteLlmCostRepository(db.ConnectionFactory);
        var execEngine = new ExecutionEngine(killSwitchRepo, riskLogRepo, orderRepo, portfolioRepo, broker);
        var budgetGuard = new LlmBudgetGuard(llmCostRepo);
        var llmService = new LlmAssessmentService(llmProvider, llmCostRepo, budgetGuard);

        var runner = new DailyForwardRunner(
            db.DataRepository,
            db.DecisionLogService,
            db.DecisionLogRepository,
            riskLogRepo,
            db.OutcomeRepository,
            portfolioRepo,
            killSwitchRepo,
            llmCostRepo,
            execEngine,
            llmService);

        return (runner, new RunnerDeps(execEngine, portfolioRepo));
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string cliDll, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(cliDll);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        psi.Environment["LLM_BASE_URL"] = "";
        psi.Environment["LLM_API_KEY"] = "";
        psi.Environment["OPENAI_API_KEY"] = "";
        psi.Environment["ANTHROPIC_API_KEY"] = "";
        psi.Environment["GOOGLE_API_KEY"] = "";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private sealed record RunnerDeps(ExecutionEngine ExecutionEngine, SqlitePortfolioRepository PortfolioRepo);

    private sealed class FixedStubLlmProvider(string stance) : ILlmAssessmentProvider
    {
        public Task<LlmAssessmentResult> AssessAsync(Guid runId, string symbol, DateTimeOffset asOfUtc, IReadOnlyList<NewsItem> newsItemsAsOf, CancellationToken ct = default)
        {
            var assessment = new LlmAssessment(runId, symbol, asOfUtc.ToString("O"), stance, ["[STUB] deterministic test"], newsItemsAsOf.Select(n => n.Id).ToArray(), "stub-test", "stub-v1", 0m, "OK");
            return Task.FromResult(new LlmAssessmentResult(assessment, true, "stub", "[STUB] deterministic test"));
        }
    }
}
