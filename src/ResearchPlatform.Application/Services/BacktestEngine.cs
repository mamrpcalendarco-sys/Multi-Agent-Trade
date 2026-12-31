using System.Globalization;
using System.Text.Json;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Evaluation;
using ResearchPlatform.Domain.Strategies;

namespace ResearchPlatform.Application.Services;

/// <summary>
/// Optional extension hook invoked by <see cref="BacktestEngine"/> to apply LLM gating (A3/A4)
/// and deduct LLM API costs in USD. Left null for pure quantitative arms A0–A2.
/// </summary>
public interface IBacktestLlmHook
{
    Task<BacktestLlmDecision> EvaluateAsync(
        Guid runId,
        string symbol,
        DateTimeOffset asOfUtc,
        IReadOnlyList<NewsItem> newsAsOf,
        ExperimentArm arm,
        decimal currentWeight,
        decimal quantTargetWeight,
        decimal fullSizedWeight,
        CancellationToken ct = default);
}

public sealed record BacktestLlmDecision(
    LlmAssessment Assessment,
    decimal AdjustedTargetWeight,
    bool WasScaledDownOrRejected,
    string? RawOutput);

/// <summary>
/// Optional extension hook invoked by <see cref="BacktestEngine"/> to pass target weights through
/// RiskEngine checks. Returns approved weights and whether Kill Switch tripped.
/// </summary>
public interface IBacktestRiskHook
{
    BacktestRiskCheckResult EvaluateWeight(
        Guid runId,
        string symbol,
        decimal currentWeight,
        decimal proposedWeight,
        decimal? stopDistancePct,
        decimal? stopPrice,
        decimal currentDrawdown,
        bool isSymbolDataStale,
        bool killSwitchActive,
        decimal projectedTotalExposure,
        DateTimeOffset decidedAtUtc);
}

public sealed record BacktestRiskCheckResult(
    bool Approved,
    decimal ApprovedWeight,
    bool ShouldActivateKillSwitch,
    string? KillSwitchReason,
    IReadOnlyList<string> ViolatedRules);

/// <summary>
/// Event-driven daily backtester supporting arms A0_SPY, A0_EW, A1, A2, A3, and A4.
/// - Rebalances weekly (last trading day of each ISO week).
/// - Checks 2xATR(20) stop daily at close; exits at next trading day's open.
/// - Fills all orders strictly at next trading day's open.
/// - Reports both 5 bps (primary) and 15 bps (sensitivity) per-side cost metrics.
/// - Uses ONLY point-in-time data (available_at &lt;= as_of) during simulation.
/// - Computes offline 1d/5d/20d Outcomes strictly AFTER simulation completes.
/// </summary>
public sealed class BacktestEngine
{
    public const decimal InitialCapitalUsd = 100_000m;
    public const decimal PrimaryCostBps = 5m;
    public const decimal SensitivityCostBps = 15m;
    private static readonly TimeSpan MarketCloseUtcOffset = TimeSpan.FromHours(22);

    private readonly IPointInTimeDataRepository _dataRepository;
    private readonly DecisionLogService _decisionLogService;
    private readonly IOutcomeRepository _outcomeRepository;
    private readonly IExperimentRepository _experimentRepository;
    private readonly IQuantSignalGenerator? _xgBoostGenerator;
    private readonly IBacktestLlmHook? _llmHook;
    private readonly IBacktestRiskHook? _riskHook;
    private readonly TimeProvider _timeProvider;

    public BacktestEngine(
        IPointInTimeDataRepository dataRepository,
        DecisionLogService decisionLogService,
        IOutcomeRepository outcomeRepository,
        IExperimentRepository experimentRepository,
        IQuantSignalGenerator? xgBoostGenerator = null,
        IBacktestLlmHook? llmHook = null,
        IBacktestRiskHook? riskHook = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataRepository);
        ArgumentNullException.ThrowIfNull(decisionLogService);
        ArgumentNullException.ThrowIfNull(outcomeRepository);
        ArgumentNullException.ThrowIfNull(experimentRepository);

        _dataRepository = dataRepository;
        _decisionLogService = decisionLogService;
        _outcomeRepository = outcomeRepository;
        _experimentRepository = experimentRepository;
        _xgBoostGenerator = xgBoostGenerator;
        _llmHook = llmHook;
        _riskHook = riskHook;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<BacktestResult> RunAsync(
        ExperimentArm arm,
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlyList<string>? universeSymbols = null,
        bool persistDecisionLog = true,
        ExperimentArm? a4QuantArm = null,
        CancellationToken ct = default)
    {
        if (fromDate > toDate)
        {
            throw new ArgumentException($"fromDate ({fromDate:yyyy-MM-dd}) cannot be after toDate ({toDate:yyyy-MM-dd}).");
        }

        if (arm == ExperimentArm.A2XgBoost && _xgBoostGenerator is null)
        {
            throw new InvalidOperationException("IQuantSignalGenerator for A2 XGBoost is required to run arm A2.");
        }

        if ((arm == ExperimentArm.A3TradingAgentsOnly || arm == ExperimentArm.A4QuantPlusLlm) && _llmHook is null)
        {
            throw new InvalidOperationException($"IBacktestLlmHook is required to run arm {TradingUniverse.ToArmCode(arm)}.");
        }

        var symbols = arm == ExperimentArm.A0Spy
            ? new[] { TradingUniverse.PrimaryBenchmarkSymbol }
            : (universeSymbols ?? TradingUniverse.Symbols)
                .Select(s => s.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

        // Load full universe history up to end-of-window strictly for establishing the trading calendar
        // and post-simulation offline outcome evaluation. During each simulation step, signals ONLY
        // query bars with date <= currentDate and available_at <= asOfUtc!
        var endAsOfUtc = ToMarketCloseUtc(toDate);
        var allBars = await _dataRepository.GetMarketBarsAsOfAsync(
                endAsOfUtc,
                symbols,
                fromDate: null,
                toDate: toDate,
                ct)
            .ConfigureAwait(false);

        var isSynthetic = allBars.Any(b => b.Source.Contains("synthetic", StringComparison.OrdinalIgnoreCase));
        var dataSourceLabel = isSynthetic
            ? "synthetic_test_only"
            : (allBars.Count > 0 ? string.Join(",", allBars.Select(b => b.Source).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)) : "empty");

        var barsBySymbolAndDate = new Dictionary<string, Dictionary<DateOnly, MarketBar>>(StringComparer.Ordinal);
        foreach (var sym in symbols)
        {
            barsBySymbolAndDate[sym] = new Dictionary<DateOnly, MarketBar>();
        }

        foreach (var bar in allBars)
        {
            if (barsBySymbolAndDate.TryGetValue(bar.Symbol, out var byDate))
            {
                if (!byDate.TryGetValue(bar.Date, out var existing)
                    || bar.AvailableAtUtc.UtcTicks > existing.AvailableAtUtc.UtcTicks
                    || (bar.AvailableAtUtc.UtcTicks == existing.AvailableAtUtc.UtcTicks
                        && string.Compare(bar.Source, existing.Source, StringComparison.Ordinal) < 0))
                {
                    byDate[bar.Date] = bar;
                }
            }
        }

        var tradingDates = allBars
            .Select(b => b.Date)
            .Where(d => d >= fromDate && d <= toDate)
            .Distinct()
            .OrderBy(d => d)
            .ToArray();

        var experimentId = Guid.NewGuid();
        var strategyVersion = GetStrategyVersion(arm, a4QuantArm ?? ExperimentArm.A1Momentum);

        if (tradingDates.Length < 2)
        {
            var emptyMetrics5 = PerformanceMetricsCalculator.Compute(PrimaryCostBps, [InitialCapitalUsd], 0m, 0m, 0m, [], 0, 0);
            var emptyMetrics15 = PerformanceMetricsCalculator.Compute(SensitivityCostBps, [InitialCapitalUsd], 0m, 0m, 0m, [], 0, 0);
            var emptyResult = new BacktestResult(
                experimentId, arm, strategyVersion, fromDate, toDate,
                emptyMetrics5, emptyMetrics15, Array.Empty<Guid>(), isSynthetic, dataSourceLabel,
                UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow()));
            await PersistExperimentAsync(emptyResult, ct).ConfigureAwait(false);
            return emptyResult;
        }

        var rebalanceDates = ComputeWeeklyRebalanceDates(tradingDates);

        // Simulation state for BOTH 5 bps (primary) and 15 bps (sensitivity) under identical decisions!
        var primaryBook = new SimBook(InitialCapitalUsd, PrimaryCostBps);
        var sensitivityBook = new SimBook(InitialCapitalUsd, SensitivityCostBps);

        var decisionRunIds = new List<Guid>();
        var pendingDecisions = new List<PendingSignalOutcome>();
        var llmScaledEntryCount = 0;
        var totalLlmCostUsd = 0m;
        var killSwitchActive = false;

        // Track active stops from entry/sizing.
        var activeStops = new Dictionary<string, decimal>(StringComparer.Ordinal);
        // Pending orders scheduled at close of day t to fill at open of day t+1.
        var pendingTargetWeights = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var pendingStopPrices = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        var hasPendingOrders = false;

        var initializedBuyAndHold = false;

        for (var i = 0; i < tradingDates.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var date = tradingDates[i];
            var asOfUtc = ToMarketCloseUtc(date);

            // 1. Execute any orders decided at previous close strictly at TODAY's OPEN.
            if (hasPendingOrders)
            {
                primaryBook.RebalanceAtOpen(date, pendingTargetWeights, barsBySymbolAndDate);
                sensitivityBook.RebalanceAtOpen(date, pendingTargetWeights, barsBySymbolAndDate);

                foreach (var (sym, targetW) in pendingTargetWeights)
                {
                    if (targetW <= 0m)
                    {
                        activeStops.Remove(sym);
                    }
                    else if (pendingStopPrices.TryGetValue(sym, out var stopPrice) && stopPrice.HasValue)
                    {
                        activeStops[sym] = stopPrice.Value;
                    }
                }

                pendingTargetWeights.Clear();
                pendingStopPrices.Clear();
                hasPendingOrders = false;
            }

            // 2. Mark books to market at close of `date`.
            primaryBook.MarkToMarketAtClose(date, barsBySymbolAndDate);
            sensitivityBook.MarkToMarketAtClose(date, barsBySymbolAndDate);

            // Don't generate new orders on the final bar (no next open available).
            if (i == tradingDates.Length - 1)
            {
                break;
            }

            // 3. Check if this date is a rebalance day or if any active stop triggered at daily close
            //    strictly using point-in-time data visible at asOfUtc (never end-of-window revisions).
            var isRebalanceDay = rebalanceDates.Contains(date);
            var stoppedSymbols = new HashSet<string>(StringComparer.Ordinal);

            if (arm != ExperimentArm.A0Spy && arm != ExperimentArm.A0EqualWeight && activeStops.Count > 0 && !killSwitchActive)
            {
                var stopBars = await _dataRepository
                    .GetMarketBarsAsOfAsync(asOfUtc, activeStops.Keys.ToArray(), fromDate: date, toDate: date, ct: ct)
                    .ConfigureAwait(false);
                var pitStopCloses = stopBars
                    .GroupBy(b => b.Symbol, StringComparer.Ordinal)
                    .ToDictionary(
                        g => g.Key,
                        g => g.OrderByDescending(b => b.AvailableAtUtc.UtcTicks)
                            .ThenBy(b => b.Source, StringComparer.Ordinal)
                            .First()
                            .AdjustedClose,
                        StringComparer.Ordinal);

                foreach (var (sym, stopPrice) in activeStops)
                {
                    if (pitStopCloses.TryGetValue(sym, out var pitClose) && pitClose <= stopPrice)
                    {
                        stoppedSymbols.Add(sym);
                    }
                }
            }

            var isBuyAndHold = arm == ExperimentArm.A0Spy || arm == ExperimentArm.A0EqualWeight;
            var shouldBuyAndHoldInit = isBuyAndHold && !initializedBuyAndHold;
            if (isBuyAndHold)
            {
                if (!shouldBuyAndHoldInit)
                {
                    continue;
                }
            }
            else if (!isRebalanceDay && stoppedSymbols.Count == 0)
            {
                continue;
            }

            // 4. Freeze strictly point-in-time snapshot at asOfUtc (available_at <= as_of).
            PointInTimeSnapshot snapshot;
            DecisionRun? run = null;
            if (persistDecisionLog)
            {
                var started = await _decisionLogService
                    .StartDecisionRunAsync(
                        asOfUtc,
                        codeVersion: "m1-backtester-v1",
                        configVersion: $"{TradingUniverse.ToArmCode(arm)}:{strategyVersion}",
                        portfolioSnapshotJson: JsonSerializer.Serialize(new
                        {
                            equity = Math.Round(primaryBook.CurrentEquity, 2),
                            cash = Math.Round(primaryBook.Cash, 2),
                            drawdown = Math.Round(primaryBook.CurrentDrawdown, 6)
                        }),
                        symbols: symbols,
                        toDate: date,
                        ct: ct)
                    .ConfigureAwait(false);
                run = started.Run;
                snapshot = started.Snapshot;
                decisionRunIds.Add(run.RunId);
            }
            else
            {
                snapshot = await _decisionLogService
                    .FreezeSnapshotAsync(asOfUtc, symbols: symbols, toDate: date, ct: ct)
                    .ConfigureAwait(false);
            }

            var runId = run?.RunId ?? Guid.NewGuid();
            var snapshotBarsBySymbol = snapshot.MarketBars
                .Where(b => b.Date <= date)
                .GroupBy(b => b.Symbol, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g
                        .GroupBy(b => b.Date)
                        .Select(dg => dg
                            .OrderByDescending(b => b.AvailableAtUtc.UtcTicks)
                            .ThenBy(b => b.Source, StringComparer.Ordinal)
                            .First())
                        .OrderBy(b => b.Date)
                        .ToArray(),
                    StringComparer.Ordinal);

            var snapshotLookup = snapshotBarsBySymbol.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.ToDictionary(b => b.Date),
                StringComparer.Ordinal);

            if (shouldBuyAndHoldInit)
            {
                var eqWeight = 1.0m / symbols.Length;
                foreach (var sym in symbols)
                {
                    pendingTargetWeights[sym] = eqWeight;
                    pendingStopPrices[sym] = null;
                    pendingDecisions.Add(new PendingSignalOutcome(runId, sym, asOfUtc, date, "LONG", WasRejected: false));
                }

                hasPendingOrders = true;
                initializedBuyAndHold = true;
                continue;
            }

            // Evaluate stops (daily close -> exit next open) — RiskEngine/LLM NEVER block exits!
            foreach (var sym in stoppedSymbols)
            {
                pendingTargetWeights[sym] = 0m;
                pendingStopPrices[sym] = null;
                hasPendingOrders = true;
                pendingDecisions.Add(new PendingSignalOutcome(runId, sym, asOfUtc, date, "FLAT", WasRejected: false));
            }

            if (!isRebalanceDay)
            {
                continue;
            }

            var effectiveQuantArm = arm == ExperimentArm.A4QuantPlusLlm ? (a4QuantArm ?? ExperimentArm.A1Momentum) : arm;
            var projectedWeights = primaryBook.GetCurrentWeights(date, snapshotLookup);
            foreach (var (sym, tw) in pendingTargetWeights)
            {
                projectedWeights[sym] = tw;
            }

            foreach (var sym in symbols)
            {
                if (stoppedSymbols.Contains(sym))
                {
                    continue;
                }

                var symBars = snapshotBarsBySymbol.TryGetValue(sym, out var arr) ? arr : Array.Empty<MarketBar>();
                var isStale = symBars.Length == 0 || symBars[^1].Date < date;
                var currentWeight = primaryBook.GetSymbolWeight(sym, date, snapshotLookup);

                // Quant signal evaluation (strictly point-in-time from frozen snapshot!).
                QuantSignal? quantSignal = null;
                var action = "FLAT";
                if (arm == ExperimentArm.A1Momentum || (arm == ExperimentArm.A4QuantPlusLlm && effectiveQuantArm == ExperimentArm.A1Momentum))
                {
                    quantSignal = MomentumStrategy.Evaluate(runId, sym, asOfUtc, symBars);
                    action = quantSignal.Action;
                }
                else if (arm == ExperimentArm.A2XgBoost || (arm == ExperimentArm.A4QuantPlusLlm && effectiveQuantArm == ExperimentArm.A2XgBoost))
                {
                    if (_xgBoostGenerator is null)
                    {
                        throw new InvalidOperationException("IQuantSignalGenerator for A2 XGBoost is required.");
                    }

                    quantSignal = await _xgBoostGenerator
                        .GenerateSignalAsync(runId, sym, asOfUtc, symBars, ct)
                        .ConfigureAwait(false);
                    action = quantSignal.Action;
                }

                if (persistDecisionLog && quantSignal is not null)
                {
                    await _decisionLogService
                        .RecordSignalAsync(
                            new SignalRecord(
                                Guid.NewGuid(),
                                runId,
                                SignalType.Quant,
                                JsonSerializer.Serialize(quantSignal),
                                rawOutput: null,
                                version: quantSignal.StrategyVersion,
                                costUsd: 0m,
                                createdAtUtc: UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow())),
                            ct)
                        .ConfigureAwait(false);
                }

                // Sizing: min(25%, 1% / stop_distance_pct), stop = 2 * ATR(20).
                decimal fullSizedWeight = 0m;
                decimal? stopDistancePct = null;
                decimal? stopPrice = null;
                if (symBars.Length > TechnicalIndicators.DefaultAtrPeriod)
                {
                    var atr20 = TechnicalIndicators.ComputeAdjustedAtr(symBars, TechnicalIndicators.DefaultAtrPeriod);
                    if (atr20.HasValue && atr20.Value > 0m)
                    {
                        var sizing = PositionSizingPolicy.Compute(symBars[^1].AdjustedClose, atr20.Value);
                        fullSizedWeight = sizing.TargetWeight;
                        stopDistancePct = sizing.StopDistancePct;
                        stopPrice = sizing.StopPrice;
                    }
                }

                var quantTargetWeight = action == "LONG" ? fullSizedWeight : 0m;
                var proposedWeight = quantTargetWeight;
                var wasLlmRejected = false;

                var shouldInvokeLlm = _llmHook is not null && (
                    arm == ExperimentArm.A3TradingAgentsOnly
                    || (arm == ExperimentArm.A4QuantPlusLlm && quantTargetWeight > currentWeight));

                if (shouldInvokeLlm && _llmHook is not null)
                {
                    var symNews = snapshot.NewsItems
                        .Where(n => n.Symbols.Count == 0 || n.Symbols.Contains(sym, StringComparer.OrdinalIgnoreCase))
                        .ToArray();

                    var llmDecision = await _llmHook
                        .EvaluateAsync(runId, sym, asOfUtc, symNews, arm, currentWeight, quantTargetWeight, fullSizedWeight, ct)
                        .ConfigureAwait(false);

                    totalLlmCostUsd += llmDecision.Assessment.CostUsd;
                    primaryBook.DeductFeeUsd(llmDecision.Assessment.CostUsd);
                    sensitivityBook.DeductFeeUsd(llmDecision.Assessment.CostUsd);

                    proposedWeight = llmDecision.AdjustedTargetWeight;
                    wasLlmRejected = llmDecision.WasScaledDownOrRejected;
                    if (llmDecision.WasScaledDownOrRejected)
                    {
                        llmScaledEntryCount++;
                    }

                    action = proposedWeight > 0m ? "LONG" : "FLAT";

                    if (persistDecisionLog)
                    {
                        await _decisionLogService
                            .RecordSignalAsync(
                                new SignalRecord(
                                    Guid.NewGuid(),
                                    runId,
                                    SignalType.Llm,
                                    JsonSerializer.Serialize(llmDecision.Assessment),
                                    rawOutput: llmDecision.RawOutput,
                                    version: llmDecision.Assessment.PromptVersion,
                                    costUsd: llmDecision.Assessment.CostUsd,
                                    createdAtUtc: UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow())),
                                ct)
                            .ConfigureAwait(false);
                    }
                }

                // Risk Engine gate (when wired in M2+).
                var wasRejected = wasLlmRejected;
                var finalWeight = proposedWeight;
                if (_riskHook is not null)
                {
                    var totalOtherExposure = projectedWeights
                        .Where(kv => !string.Equals(kv.Key, sym, StringComparison.Ordinal))
                        .Sum(kv => kv.Value);
                    var riskRes = _riskHook.EvaluateWeight(
                        runId, sym, currentWeight, proposedWeight, stopDistancePct, stopPrice,
                        primaryBook.CurrentDrawdown, isStale, killSwitchActive,
                        totalOtherExposure + proposedWeight, asOfUtc);

                    if (riskRes.ShouldActivateKillSwitch)
                    {
                        killSwitchActive = true;
                    }

                    finalWeight = riskRes.ApprovedWeight;
                    if (!riskRes.Approved)
                    {
                        wasRejected = true;
                    }
                }

                projectedWeights[sym] = finalWeight;
                if (Math.Abs(finalWeight - currentWeight) > 1e-6m)
                {
                    pendingTargetWeights[sym] = finalWeight;
                    pendingStopPrices[sym] = finalWeight > 0m ? stopPrice : null;
                    hasPendingOrders = true;
                }
                else if (finalWeight > 0m && stopPrice.HasValue)
                {
                    activeStops[sym] = stopPrice.Value;
                }

                pendingDecisions.Add(new PendingSignalOutcome(runId, sym, asOfUtc, date, action, wasRejected));
            }
        }

        // 5. Offline Outcome computation strictly AFTER simulation loop completes.
        var createdAtUtc = UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow());
        var outcomesToPersist = new List<OutcomeRecord>(pendingDecisions.Count);
        var signalOutcomes = new List<(string Action, OutcomeRecord Outcome)>(pendingDecisions.Count);

        foreach (var pending in pendingDecisions)
        {
            var symDates = barsBySymbolAndDate[pending.Symbol].Keys.OrderBy(d => d).ToArray();
            var refIdx = Array.IndexOf(symDates, pending.ReferenceDate);
            decimal? ComputeForwardReturn(int horizon)
            {
                if (refIdx < 0 || refIdx + horizon >= symDates.Length)
                {
                    return null;
                }

                var refClose = barsBySymbolAndDate[pending.Symbol][symDates[refIdx]].AdjustedClose;
                var fwdClose = barsBySymbolAndDate[pending.Symbol][symDates[refIdx + horizon]].AdjustedClose;
                return refClose > 0m ? Math.Round((fwdClose / refClose) - 1m, 6, MidpointRounding.AwayFromZero) : null;
            }

            var outcome = new OutcomeRecord(
                Guid.NewGuid(),
                pending.RunId,
                pending.Symbol,
                pending.AsOfUtc,
                pending.ReferenceDate,
                ComputeForwardReturn(1),
                ComputeForwardReturn(5),
                ComputeForwardReturn(20),
                pending.WasRejected,
                createdAtUtc);

            if (persistDecisionLog)
            {
                outcomesToPersist.Add(outcome);
            }

            signalOutcomes.Add((pending.Action, outcome));
        }

        if (persistDecisionLog && outcomesToPersist.Count > 0)
        {
            await _outcomeRepository.AppendOutcomesAsync(outcomesToPersist, ct).ConfigureAwait(false);
        }

        var calendarDays = tradingDates[^1].DayNumber - tradingDates[0].DayNumber;
        var primaryMetrics = PerformanceMetricsCalculator.Compute(
            PrimaryCostBps,
            primaryBook.EquityCurve,
            primaryBook.TotalTurnover,
            primaryBook.TotalTradingCostUsd,
            totalLlmCostUsd,
            signalOutcomes,
            calendarDays,
            llmScaledEntryCount);

        var sensitivityMetrics = PerformanceMetricsCalculator.Compute(
            SensitivityCostBps,
            sensitivityBook.EquityCurve,
            sensitivityBook.TotalTurnover,
            sensitivityBook.TotalTradingCostUsd,
            totalLlmCostUsd,
            signalOutcomes,
            calendarDays,
            llmScaledEntryCount);

        var result = new BacktestResult(
            experimentId,
            arm,
            strategyVersion,
            fromDate,
            toDate,
            primaryMetrics,
            sensitivityMetrics,
            Array.AsReadOnly(decisionRunIds.ToArray()),
            isSynthetic,
            dataSourceLabel,
            createdAtUtc);

        await PersistExperimentAsync(result, ct).ConfigureAwait(false);
        return result;
    }

    private async Task PersistExperimentAsync(BacktestResult result, CancellationToken ct)
    {
        var record5 = new ExperimentRunRecord(
            result.ExperimentId,
            result.Arm,
            result.StrategyVersion,
            result.FromDate,
            result.ToDate,
            result.Primary5Bps.CostBpsPerSide,
            result.Primary5Bps.NetReturn,
            result.Primary5Bps.AnnualizedSharpe,
            result.Primary5Bps.MaxDrawdown,
            result.Primary5Bps.Turnover,
            result.Primary5Bps.TotalTradingCostUsd,
            result.Primary5Bps.TotalLlmCostUsd,
            JsonSerializer.Serialize(new { primary_5bps = result.Primary5Bps, sensitivity_15bps = result.Sensitivity15Bps, data_source = result.DataSourceLabel }),
            result.IsSyntheticData,
            result.CreatedAtUtc);

        await _experimentRepository.AppendExperimentRunAsync(record5, ct).ConfigureAwait(false);
    }

    private static HashSet<DateOnly> ComputeWeeklyRebalanceDates(IReadOnlyList<DateOnly> sortedTradingDates)
    {
        var result = new HashSet<DateOnly>();
        for (var i = 0; i < sortedTradingDates.Count; i++)
        {
            var curr = sortedTradingDates[i];
            if (i == sortedTradingDates.Count - 1)
            {
                result.Add(curr);
                break;
            }

            var next = sortedTradingDates[i + 1];
            var currWeek = ISOWeek.GetWeekOfYear(curr.ToDateTime(TimeOnly.MinValue));
            var currYear = ISOWeek.GetYear(curr.ToDateTime(TimeOnly.MinValue));
            var nextWeek = ISOWeek.GetWeekOfYear(next.ToDateTime(TimeOnly.MinValue));
            var nextYear = ISOWeek.GetYear(next.ToDateTime(TimeOnly.MinValue));
            if (currWeek != nextWeek || currYear != nextYear)
            {
                result.Add(curr);
            }
        }

        return result;
    }

    private static DateTimeOffset ToMarketCloseUtc(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MinValue) + MarketCloseUtcOffset, TimeSpan.Zero);

    private static string GetStrategyVersion(ExperimentArm arm, ExperimentArm a4QuantArm) => arm switch
    {
        ExperimentArm.A0Spy => "a0-buy-and-hold-spy-v1",
        ExperimentArm.A0EqualWeight => "a0-buy-and-hold-ew-v1",
        ExperimentArm.A1Momentum => MomentumStrategy.StrategyVersion,
        ExperimentArm.A2XgBoost => "a2-xgboost-h5-v1",
        ExperimentArm.A3TradingAgentsOnly => "a3-tradingagents-only-v1",
        ExperimentArm.A4QuantPlusLlm => $"a4-{TradingUniverse.ToArmCode(a4QuantArm).ToLowerInvariant()}-plus-llm-v1",
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null)
    };

    private sealed record PendingSignalOutcome(
        Guid RunId,
        string Symbol,
        DateTimeOffset AsOfUtc,
        DateOnly ReferenceDate,
        string Action,
        bool WasRejected);

    private sealed class SimBook
    {
        private readonly decimal _costRate;
        private readonly Dictionary<string, decimal> _shares = new(StringComparer.Ordinal);
        private readonly Dictionary<string, decimal> _lastClose = new(StringComparer.Ordinal);

        public decimal Cash { get; private set; }
        public decimal CurrentEquity { get; private set; }
        public decimal PeakEquity { get; private set; }
        public decimal CurrentDrawdown => PeakEquity > 0m ? (PeakEquity - CurrentEquity) / PeakEquity : 0m;
        public decimal TotalTurnover { get; private set; }
        public decimal TotalTradingCostUsd { get; private set; }
        public List<decimal> EquityCurve { get; } = [];

        public SimBook(decimal initialCash, decimal costBpsPerSide)
        {
            Cash = initialCash;
            CurrentEquity = initialCash;
            PeakEquity = initialCash;
            _costRate = costBpsPerSide / 10_000m;
        }

        public void DeductFeeUsd(decimal feeUsd)
        {
            if (feeUsd > 0m)
            {
                Cash -= feeUsd;
                CurrentEquity -= feeUsd;
            }
        }

        public void RebalanceAtOpen(
            DateOnly date,
            IReadOnlyDictionary<string, decimal> targetWeights,
            IReadOnlyDictionary<string, Dictionary<DateOnly, MarketBar>> barsBySymbol)
        {
            // Compute equity at today's open across cash + all held positions.
            var equityAtOpen = Cash;
            foreach (var (sym, qty) in _shares)
            {
                if (qty == 0m)
                {
                    continue;
                }

                var price = GetOpenOrLastClose(sym, date, barsBySymbol);
                equityAtOpen += qty * price;
            }

            if (equityAtOpen <= 0m)
            {
                return;
            }

            // Compute all trade deltas first, then execute sells/reductions (deltaValue < 0)
            // strictly before buys/increases (deltaValue > 0) so cash is freed before buying.
            var plannedTrades = new List<(string Symbol, decimal DeltaValue, decimal OpenPrice)>(targetWeights.Count);
            foreach (var (sym, targetWeight) in targetWeights)
            {
                if (!barsBySymbol.TryGetValue(sym, out var byDate) || !byDate.TryGetValue(date, out var bar))
                {
                    continue;
                }

                var openPrice = TechnicalIndicators.GetAdjustedOpen(bar);
                if (openPrice <= 0m)
                {
                    continue;
                }

                var currentQty = _shares.TryGetValue(sym, out var q) ? q : 0m;
                var targetValue = equityAtOpen * Math.Max(0m, targetWeight);
                var currentValue = currentQty * openPrice;
                var deltaValue = targetValue - currentValue;

                if (Math.Abs(deltaValue) < 1e-4m)
                {
                    continue;
                }

                plannedTrades.Add((sym, deltaValue, openPrice));
            }

            foreach (var (sym, rawDeltaValue, openPrice) in plannedTrades
                .OrderBy(t => t.DeltaValue)
                .ThenBy(t => t.Symbol, StringComparer.Ordinal))
            {
                var currentQty = _shares.TryGetValue(sym, out var q) ? q : 0m;
                var deltaValue = rawDeltaValue;

                if (deltaValue > 0m)
                {
                    var maxAffordable = Cash / (1m + _costRate);
                    if (maxAffordable <= 0m)
                    {
                        continue;
                    }

                    deltaValue = Math.Min(deltaValue, maxAffordable);
                }

                var tradeNotional = Math.Abs(deltaValue);
                var fee = tradeNotional * _costRate;
                var deltaQty = deltaValue / openPrice;

                _shares[sym] = currentQty + deltaQty;
                if (_shares[sym] < 1e-10m)
                {
                    _shares[sym] = 0m;
                }

                Cash -= deltaValue + fee;
                TotalTradingCostUsd += fee;
                TotalTurnover += tradeNotional / equityAtOpen;
            }
        }

        public void MarkToMarketAtClose(
            DateOnly date,
            IReadOnlyDictionary<string, Dictionary<DateOnly, MarketBar>> barsBySymbol)
        {
            var equity = Cash;
            foreach (var (sym, qty) in _shares)
            {
                if (barsBySymbol.TryGetValue(sym, out var byDate) && byDate.TryGetValue(date, out var bar))
                {
                    _lastClose[sym] = bar.AdjustedClose;
                }

                if (qty != 0m && _lastClose.TryGetValue(sym, out var close))
                {
                    equity += qty * close;
                }
            }

            CurrentEquity = equity;
            if (equity > PeakEquity)
            {
                PeakEquity = equity;
            }

            EquityCurve.Add(equity);
        }

        public decimal GetSymbolWeight(
            string symbol,
            DateOnly date,
            IReadOnlyDictionary<string, Dictionary<DateOnly, MarketBar>> barsBySymbol)
        {
            if (CurrentEquity <= 0m || !_shares.TryGetValue(symbol, out var qty) || qty == 0m)
            {
                return 0m;
            }

            var price = barsBySymbol.TryGetValue(symbol, out var byDate) && byDate.TryGetValue(date, out var bar)
                ? bar.AdjustedClose
                : (_lastClose.TryGetValue(symbol, out var lc) ? lc : 0m);
            return (qty * price) / CurrentEquity;
        }

        public Dictionary<string, decimal> GetCurrentWeights(
            DateOnly date,
            IReadOnlyDictionary<string, Dictionary<DateOnly, MarketBar>> barsBySymbol)
        {
            var dict = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var sym in _shares.Keys)
            {
                var w = GetSymbolWeight(sym, date, barsBySymbol);
                if (w > 0m)
                {
                    dict[sym] = w;
                }
            }

            return dict;
        }

        private decimal GetOpenOrLastClose(
            string symbol,
            DateOnly date,
            IReadOnlyDictionary<string, Dictionary<DateOnly, MarketBar>> barsBySymbol)
        {
            if (barsBySymbol.TryGetValue(symbol, out var byDate) && byDate.TryGetValue(date, out var bar))
            {
                return TechnicalIndicators.GetAdjustedOpen(bar);
            }

            return _lastClose.TryGetValue(symbol, out var lc) ? lc : 0m;
        }
    }
}
