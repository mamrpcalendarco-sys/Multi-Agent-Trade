using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResearchPlatform.Application.Services;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Infrastructure.Python;

namespace ResearchPlatform.Infrastructure.Tests;

/// <summary>
/// M1 integration tests using clearly labelled SYNTHETIC TEST DATA ONLY (source = "synthetic_test_only").
/// Zero real market claims are drawn from these tests.
/// </summary>
public sealed class BacktestM1IntegrationTests
{
    [Fact]
    public async Task BacktestEngine_RunsA0Spy_A0EqualWeight_A1Momentum_AndPersists5And15BpsMetrics()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        var bars = GenerateSyntheticUniverseBars(tradingDays: 220);
        await db.DataRepository.IngestMarketBarsAsync(bars);

        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var fromDate = dates[130];
        var toDate = dates[^1];

        var engine = new BacktestEngine(
            db.DataRepository,
            db.DecisionLogService,
            db.OutcomeRepository,
            db.ExperimentRepository);

        var a0Spy = await engine.RunAsync(ExperimentArm.A0Spy, fromDate, toDate);
        var a0Ew = await engine.RunAsync(ExperimentArm.A0EqualWeight, fromDate, toDate);
        var a1 = await engine.RunAsync(ExperimentArm.A1Momentum, fromDate, toDate);

        Assert.True(a0Spy.IsSyntheticData);
        Assert.Equal("synthetic_test_only", a0Spy.DataSourceLabel);
        Assert.Equal(5m, a0Spy.Primary5Bps.CostBpsPerSide);
        Assert.Equal(15m, a0Spy.Sensitivity15Bps.CostBpsPerSide);
        Assert.True(a0Spy.Sensitivity15Bps.TotalTradingCostUsd >= a0Spy.Primary5Bps.TotalTradingCostUsd);
        Assert.True(a0Ew.Sensitivity15Bps.TotalTradingCostUsd >= a0Ew.Primary5Bps.TotalTradingCostUsd);
        Assert.True(a1.Sensitivity15Bps.TotalTradingCostUsd >= a1.Primary5Bps.TotalTradingCostUsd);
        Assert.NotEmpty(a1.DecisionRunIds);

        var outcomes = await db.OutcomeRepository.GetAllOutcomesAsync();
        Assert.NotEmpty(outcomes);
        var experiments = await db.ExperimentRepository.GetExperimentRunsAsync();
        Assert.Equal(3, experiments.Count);
        Assert.All(experiments, e => Assert.True(e.IsSyntheticData));
    }

    [Fact]
    public async Task BacktestEngine_BuyAndHoldArms_StayInvestedAcrossMultipleRebalanceDates()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        // Build 30 weekdays (~6 ISO weeks) of monotonically rising bars for all 4 ETFs.
        var bars = new List<MarketBar>();
        var d = new DateOnly(2025, 1, 2);
        var dayIdx = 0;
        while (dayIdx < 30)
        {
            if (d.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                foreach (var sym in TradingUniverse.Symbols)
                {
                    var open = 100m + dayIdx;
                    var close = open + 0.5m;
                    var avail = new DateTimeOffset(d.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);
                    bars.Add(new MarketBar(sym, d, open, close + 0.5m, open - 0.5m, close, 1_000_000, close, avail, "synthetic_test_only"));
                }

                dayIdx++;
            }

            d = d.AddDays(1);
        }

        await db.DataRepository.IngestMarketBarsAsync(bars);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(x => x).ToArray();
        var engine = new BacktestEngine(db.DataRepository, db.DecisionLogService, db.OutcomeRepository, db.ExperimentRepository);

        var a0Spy = await engine.RunAsync(ExperimentArm.A0Spy, dates[0], dates[^1]);
        var a0Ew = await engine.RunAsync(ExperimentArm.A0EqualWeight, dates[0], dates[^1]);

        // Must enter once and never liquidate on subsequent Friday rebalances.
        Assert.Single(a0Spy.DecisionRunIds);
        Assert.Single(a0Ew.DecisionRunIds);
        Assert.InRange(a0Spy.Primary5Bps.Turnover, 0.99m, 1.01m);
        Assert.InRange(a0Ew.Primary5Bps.Turnover, 0.99m, 1.01m);

        // Filled at day 1 open (101.0), marked at final close (129.5) -> ~+28.2% gross, slightly less after 5 bps entry fee.
        Assert.InRange(a0Spy.Primary5Bps.NetReturn, 0.27m, 0.29m);
        Assert.InRange(a0Ew.Primary5Bps.NetReturn, 0.27m, 0.29m);
        Assert.True(a0Spy.Sensitivity15Bps.NetReturn < a0Spy.Primary5Bps.NetReturn);
    }

    [Fact]
    public async Task BacktestEngine_DividendPayingBars_CapturesTotalReturnAndAvoidsFalseExDivStop()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        // 150 weekdays with steady uptrend in adjusted_close (100 -> 114.9).
        // On day 135, a large cash dividend causes raw OHLC to drop -6% while adjusted_close continues rising smoothly.
        var bars = new List<MarketBar>();
        var d = new DateOnly(2025, 1, 2);
        var added = 0;
        const decimal exDivRawFactor = 0.94m; // -6% ex-div drop in raw price
        while (added < 150)
        {
            if (d.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                var adjClose = 100m + (added * 0.1m);
                var adjOpen = adjClose - 0.05m;
                var adjHigh = adjClose + 0.30m;
                var adjLow = adjOpen - 0.30m;

                // Prior to day 135, raw = adj / exDivRawFactor so that after ex-div drop raw == adj (standard Tiingo backward adjustment).
                var rawScale = added < 135 ? (1m / exDivRawFactor) : 1m;
                var open = Math.Round(adjOpen * rawScale, 4);
                var high = Math.Round(adjHigh * rawScale, 4);
                var low = Math.Round(adjLow * rawScale, 4);
                var close = Math.Round(adjClose * rawScale, 4);
                var avail = new DateTimeOffset(d.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);

                bars.Add(new MarketBar("SPY", d, open, high, low, close, 1_000_000, Math.Round(adjClose, 4), avail, "synthetic_test_only"));
                added++;
            }

            d = d.AddDays(1);
        }

        await db.DataRepository.IngestMarketBarsAsync(bars);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(x => x).ToArray();
        var fromDate = dates[130]; // before ex-div drop at 135
        var toDate = dates[^1];
        var engine = new BacktestEngine(db.DataRepository, db.DecisionLogService, db.OutcomeRepository, db.ExperimentRepository);

        var a0Spy = await engine.RunAsync(ExperimentArm.A0Spy, fromDate, toDate);
        var a1 = await engine.RunAsync(ExperimentArm.A1Momentum, fromDate, toDate, universeSymbols: ["SPY"]);

        // Entry fills at day 131 adjusted open (113.05), final adjusted close is 114.90 -> ~+1.64% total return.
        // If SimBook had used raw prices, the -6% ex-div drop would have produced ~-4.5%!
        Assert.InRange(a0Spy.Primary5Bps.NetReturn, 0.015m, 0.018m);
        Assert.True(a0Spy.Primary5Bps.MaxDrawdown < 0.01m);

        // A1 must NOT falsely trigger a 2*ATR(20) stop on the raw -6% ex-div drop (so turnover stays ~0.25 entry only, not entry+exit+re-entry).
        Assert.True(a1.Primary5Bps.NetReturn > 0m);
        Assert.True(a1.Primary5Bps.MaxDrawdown < 0.01m);
        Assert.InRange(a1.Primary5Bps.Turnover, 0.24m, 0.27m);
    }

    [Fact]
    public async Task BacktestEngine_A2XgBoost_RunsRealPythonServiceAndPassesLookAheadTest()
    {
        var xgb = new PythonXgBoostSignalGenerator();
        var bars = GenerateSyntheticUniverseBars(tradingDays: 250);
        var allDates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var cutoffDate = allDates[225];
        var fromDate = allDates[205];
        var toDate = allDates[^1];

        using var dbOrig = new TempSqliteDatabase();
        using var dbMutated = new TempSqliteDatabase();
        await dbOrig.InitializeAsync();
        await dbMutated.InitializeAsync();

        // Perturb ALL bars strictly after cutoffDate AND inject future-available RESTATEMENTS
        // of earlier bars (date <= cutoffDate, available_at > cutoffDate).
        var mutatedBars = bars.Select(b =>
            b.Date > cutoffDate
                ? new MarketBar(b.Symbol, b.Date, b.Open * 5m, b.High * 5m, b.Low * 5m, b.Close * 5m, b.Volume * 10, b.AdjustedClose * 5m, b.AvailableAtUtc, b.Source)
                : b).ToList();

        var restatedLateBars = bars
            .Where(b => b.Date <= cutoffDate)
            .TakeLast(10)
            .Select(b => new MarketBar(
                b.Symbol,
                b.Date,
                b.Open * 2m,
                b.High * 2m,
                b.Low * 2m,
                b.Close * 2m,
                b.Volume * 3,
                b.AdjustedClose * 2m,
                new DateTimeOffset(cutoffDate.AddDays(2).ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero),
                b.Source))
            .ToArray();
        mutatedBars.AddRange(restatedLateBars);

        await dbOrig.DataRepository.IngestMarketBarsAsync(bars);
        await dbMutated.DataRepository.IngestMarketBarsAsync(mutatedBars);

        var engineOrig = new BacktestEngine(dbOrig.DataRepository, dbOrig.DecisionLogService, dbOrig.OutcomeRepository, dbOrig.ExperimentRepository, xgb);
        var engineMutated = new BacktestEngine(dbMutated.DataRepository, dbMutated.DecisionLogService, dbMutated.OutcomeRepository, dbMutated.ExperimentRepository, xgb);

        // Run A2 strictly up to cutoffDate on both full DB and mutated-future DB.
        var resOrig = await engineOrig.RunAsync(ExperimentArm.A2XgBoost, fromDate, cutoffDate);
        var resMutated = await engineMutated.RunAsync(ExperimentArm.A2XgBoost, fromDate, cutoffDate);

        Assert.Equal(resOrig.Primary5Bps.NetReturn, resMutated.Primary5Bps.NetReturn);
        Assert.Equal(resOrig.DecisionRunIds.Count, resMutated.DecisionRunIds.Count);
        Assert.NotEmpty(resOrig.DecisionRunIds);

        // Verify every DecisionRun snapshot hash & QuantSignal matches bit-identically.
        for (var i = 0; i < resOrig.DecisionRunIds.Count; i++)
        {
            var r1 = await dbOrig.DecisionLogRepository.GetDecisionRunAsync(resOrig.DecisionRunIds[i]);
            var r2 = await dbMutated.DecisionLogRepository.GetDecisionRunAsync(resMutated.DecisionRunIds[i]);
            Assert.NotNull(r1);
            Assert.NotNull(r2);
            Assert.Equal(r1.InputSnapshotHash, r2.InputSnapshotHash);

            var s1 = await dbOrig.DecisionLogRepository.GetSignalsForRunAsync(r1.RunId);
            var s2 = await dbMutated.DecisionLogRepository.GetSignalsForRunAsync(r2.RunId);
            Assert.Equal(s1.Count, s2.Count);
            for (var j = 0; j < s1.Count; j++)
            {
                var q1 = JsonSerializer.Deserialize<QuantSignal>(s1[j].PayloadJson)!;
                var q2 = JsonSerializer.Deserialize<QuantSignal>(s2[j].PayloadJson)!;
                Assert.Equal(q1.Symbol, q2.Symbol);
                Assert.Equal(q1.Action, q2.Action);
                Assert.Equal(q1.Score, q2.Score);
            }
        }

        // Verify A2 also completes cleanly across full window including post-cutoff dates.
        var fullA2 = await engineOrig.RunAsync(ExperimentArm.A2XgBoost, fromDate, toDate);
        Assert.True(fullA2.IsSyntheticData);
        Assert.Equal("a2-xgboost-h5-v1", fullA2.StrategyVersion);
    }

    [Fact]
    public async Task BacktestEngine_A1Momentum_LookAheadTruncationIsBitIdentical()
    {
        var bars = GenerateSyntheticUniverseBars(tradingDays: 200);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();
        var cutoff = dates[175];

        using var dbFull = new TempSqliteDatabase();
        using var dbTrunc = new TempSqliteDatabase();
        await dbFull.InitializeAsync();
        await dbTrunc.InitializeAsync();

        await dbFull.DataRepository.IngestMarketBarsAsync(bars);
        await dbTrunc.DataRepository.IngestMarketBarsAsync(bars.Where(b => b.Date <= cutoff).ToArray());

        var eFull = new BacktestEngine(dbFull.DataRepository, dbFull.DecisionLogService, dbFull.OutcomeRepository, dbFull.ExperimentRepository);
        var eTrunc = new BacktestEngine(dbTrunc.DataRepository, dbTrunc.DecisionLogService, dbTrunc.OutcomeRepository, dbTrunc.ExperimentRepository);

        var rFull = await eFull.RunAsync(ExperimentArm.A1Momentum, dates[130], cutoff);
        var rTrunc = await eTrunc.RunAsync(ExperimentArm.A1Momentum, dates[130], cutoff);

        Assert.Equal(rFull.Primary5Bps.NetReturn, rTrunc.Primary5Bps.NetReturn);
        Assert.Equal(rFull.Primary5Bps.Turnover, rTrunc.Primary5Bps.Turnover);
        Assert.Equal(rFull.DecisionRunIds.Count, rTrunc.DecisionRunIds.Count);
    }

    [Fact]
    public async Task BacktestEngine_M1TablesAreAppendOnly()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        var bars = GenerateSyntheticUniverseBars(tradingDays: 145);
        await db.DataRepository.IngestMarketBarsAsync(bars);
        var dates = bars.Select(b => b.Date).Distinct().OrderBy(d => d).ToArray();

        var engine = new BacktestEngine(db.DataRepository, db.DecisionLogService, db.OutcomeRepository, db.ExperimentRepository);
        await engine.RunAsync(ExperimentArm.A0Spy, dates[100], dates[^1]);

        await using var conn = await db.ConnectionFactory.CreateOpenConnectionAsync();
        foreach (var sql in new[]
        {
            "UPDATE outcomes SET return_5d = '9.9';",
            "DELETE FROM outcomes;",
            "UPDATE experiment_runs SET net_return = '9.9';",
            "DELETE FROM experiment_runs;"
        })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var ex = await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Contains("append-only", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static List<MarketBar> GenerateSyntheticUniverseBars(int tradingDays)
    {
        var result = new List<MarketBar>(tradingDays * TradingUniverse.Symbols.Count);
        var configs = new (string Symbol, double Start, double Drift, double Phase)[]
        {
            ("SPY", 500.0, 0.0005, 0.0),
            ("TLT", 95.0, -0.0001, 1.3),
            ("GLD", 210.0, 0.0004, 2.4),
            ("EFA", 80.0, 0.0002, 3.7)
        };

        foreach (var (symbol, start, drift, phase) in configs)
        {
            var price = start;
            var date = new DateOnly(2024, 1, 2);
            var added = 0;
            while (added < tradingDays)
            {
                if (date.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
                {
                    var shock = 0.006 * Math.Sin((added * 0.23) + phase) + 0.003 * Math.Cos((added * 0.41) + phase);
                    var open = (decimal)Math.Round(price * (1.0 + 0.0006 * Math.Cos(added + phase)), 4);
                    var close = (decimal)Math.Round((double)open * (1.0 + drift + shock), 4);
                    var high = Math.Max(open, close) * 1.006m;
                    var low = Math.Min(open, close) * 0.994m;
                    var available = new DateTimeOffset(date.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero);

                    result.Add(new MarketBar(
                        symbol,
                        date,
                        Math.Round(open, 4),
                        Math.Round(high, 4),
                        Math.Round(low, 4),
                        Math.Round(close, 4),
                        1_000_000L + (added * 1_500L),
                        Math.Round(close, 4),
                        available,
                        "synthetic_test_only"));

                    price = (double)close;
                    added++;
                }

                date = date.AddDays(1);
            }
        }

        return result;
    }
}
