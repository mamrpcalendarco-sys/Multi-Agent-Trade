using System.Text.Json;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Risk;
using ResearchPlatform.Domain.Strategies;

namespace ResearchPlatform.Application.Services;

public sealed record DailyForwardRunOptions(
    DateTimeOffset AsOfUtc,
    ExperimentArm Arm = ExperimentArm.A4QuantPlusLlm,
    ExperimentArm A4QuantArm = ExperimentArm.A1Momentum,
    IReadOnlyList<string>? UniverseSymbols = null,
    DateOnly? ExpectedTradingDate = null,
    bool ExecuteOrders = true,
    bool WeeklyRebalanceOnly = false,
    decimal CostBpsPerSide = BacktestEngine.PrimaryCostBps,
    string AccountId = ExecutionEngine.DefaultAccountId,
    string CodeVersion = "m4-forward-v1",
    string ConfigVersion = "locked-group-b-v1");

public sealed record ForwardIntentSummary(
    Guid IntentId,
    string Symbol,
    decimal CurrentWeight,
    decimal ProposedWeight,
    decimal ApprovedWeight,
    bool Approved,
    IReadOnlyList<string> ViolatedRules,
    Guid? OrderId,
    OrderStatus? OrderStatus,
    string? OrderError);

public sealed record DailyForwardRunReport(
    Guid? RunId,
    DateTimeOffset AsOfUtc,
    DateOnly ExpectedTradingDate,
    ExperimentArm Arm,
    ExperimentArm QuantArm,
    ReconciliationResult Reconciliation,
    IReadOnlyList<string> StaleSymbols,
    KillSwitchState KillSwitchState,
    decimal CashUsd,
    decimal EquityUsd,
    decimal PeakEquityUsd,
    decimal Drawdown,
    decimal DailyLlmSpendUsd,
    decimal MonthlyLlmSpendUsd,
    int SignalsPersisted,
    IReadOnlyList<ForwardIntentSummary> Intents,
    int OutcomesBackfilled,
    bool HaltedBeforeDecision,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Orchestrates one daily forward paper-trading cycle:
/// 1. Reconcile simulated broker vs internal positions (mismatch trips Kill Switch).
/// 2. Freeze point-in-time snapshot and persist append-only DecisionRun with SnapshotManifest.
/// 3. Detect stale data (missing latest expected trading day bar blocks new entries).
/// 4. Evaluate quant model (A1/A2) + TradingAgents LLM (within hard 1 USD/day, 20 USD/month caps).
/// 5. Aggregate target weights (A4/A3), compute 2xATR(20) stop &amp; sizing, check existing stops.
/// 6. Pass EVERY TradeIntent through the non-bypassable RiskEngine (ExecutionEngine.EvaluateAndPersistRiskAsync).
/// 7. Execute approved intents through SimulatedBroker ONLY (idempotent, 3-error Kill Switch guard).
/// 8. Back-fill settled offline 1d/5d/20d Outcomes for past runs (executed and rejected alike).
/// </summary>
public sealed class DailyForwardRunner
{
    private const decimal WeightTolerance = 1e-6m;

    private readonly IPointInTimeDataRepository _dataRepository;
    private readonly DecisionLogService _decisionLogService;
    private readonly IDecisionLogRepository _decisionLogRepository;
    private readonly IRiskLogRepository _riskLogRepository;
    private readonly IOutcomeRepository _outcomeRepository;
    private readonly IPortfolioRepository _portfolioRepository;
    private readonly IKillSwitchStore _killSwitchStore;
    private readonly ILlmCostRepository _llmCostRepository;
    private readonly ExecutionEngine _executionEngine;
    private readonly LlmAssessmentService? _llmService;
    private readonly IQuantSignalGenerator? _xgBoostGenerator;
    private readonly TimeProvider _timeProvider;

    public DailyForwardRunner(
        IPointInTimeDataRepository dataRepository,
        DecisionLogService decisionLogService,
        IDecisionLogRepository decisionLogRepository,
        IRiskLogRepository riskLogRepository,
        IOutcomeRepository outcomeRepository,
        IPortfolioRepository portfolioRepository,
        IKillSwitchStore killSwitchStore,
        ILlmCostRepository llmCostRepository,
        ExecutionEngine executionEngine,
        LlmAssessmentService? llmService = null,
        IQuantSignalGenerator? xgBoostGenerator = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataRepository);
        ArgumentNullException.ThrowIfNull(decisionLogService);
        ArgumentNullException.ThrowIfNull(decisionLogRepository);
        ArgumentNullException.ThrowIfNull(riskLogRepository);
        ArgumentNullException.ThrowIfNull(outcomeRepository);
        ArgumentNullException.ThrowIfNull(portfolioRepository);
        ArgumentNullException.ThrowIfNull(killSwitchStore);
        ArgumentNullException.ThrowIfNull(llmCostRepository);
        ArgumentNullException.ThrowIfNull(executionEngine);

        _dataRepository = dataRepository;
        _decisionLogService = decisionLogService;
        _decisionLogRepository = decisionLogRepository;
        _riskLogRepository = riskLogRepository;
        _outcomeRepository = outcomeRepository;
        _portfolioRepository = portfolioRepository;
        _killSwitchStore = killSwitchStore;
        _llmCostRepository = llmCostRepository;
        _executionEngine = executionEngine;
        _llmService = llmService;
        _xgBoostGenerator = xgBoostGenerator;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<DailyForwardRunReport> RunDailyCycleAsync(
        DailyForwardRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var asOfUtc = UtcTimestamp.NormalizeUtc(options.AsOfUtc);
        var nowUtc = UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow());
        var universe = (options.UniverseSymbols ?? TradingUniverse.Symbols)
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        var expectedDate = options.ExpectedTradingDate ?? GetMostRecentWeekday(DateOnly.FromDateTime(asOfUtc.UtcDateTime));
        var warnings = new List<string>();
        var intentSummaries = new List<ForwardIntentSummary>();

        var account = await _portfolioRepository
            .GetOrCreateAccountAsync(options.AccountId, BacktestEngine.InitialCapitalUsd, ct)
            .ConfigureAwait(false);
        var positions = await _portfolioRepository.GetPositionsAsync(ct).ConfigureAwait(false);
        var posBySymbol = positions.ToDictionary(p => p.Symbol, StringComparer.Ordinal);

        // 1. Pre-decision reconciliation check.
        var reconciliation = await _executionEngine.ReconcilePositionsAsync(ct).ConfigureAwait(false);
        if (!reconciliation.IsMatched)
        {
            var reason = string.Join(" | ", reconciliation.Mismatches);
            await _killSwitchStore
                .ActivateKillSwitchAsync("RECONCILIATION_MISMATCH", reason, operatorName: null, ct)
                .ConfigureAwait(false);

            var ksAfter = await _killSwitchStore.GetKillSwitchStateAsync(ct).ConfigureAwait(false);
            var (dSpend, mSpend) = await ReadLlmSpendAsync(asOfUtc, ct).ConfigureAwait(false);
            var heldVal = positions.Sum(p => p.Quantity * p.AveragePrice);
            var approxEquity = account.CashUsd + heldVal;
            var approxPeak = Math.Max(account.PeakEquityUsd, approxEquity);
            var approxDd = approxPeak > 0m ? Math.Max(0m, (approxPeak - approxEquity) / approxPeak) : 0m;
            warnings.Add($"Pre-decision reconciliation mismatch activated Kill Switch: {reason}");

            return new DailyForwardRunReport(
                RunId: null,
                asOfUtc,
                expectedDate,
                options.Arm,
                options.A4QuantArm,
                reconciliation,
                Array.Empty<string>(),
                ksAfter,
                account.CashUsd,
                approxEquity,
                approxPeak,
                approxDd,
                dSpend,
                mSpend,
                SignalsPersisted: 0,
                intentSummaries,
                OutcomesBackfilled: 0,
                HaltedBeforeDecision: true,
                warnings);
        }

        // 2. Freeze point-in-time snapshot and persist append-only DecisionRun + SnapshotManifest.
        var portfolioSnapshotJson = JsonSerializer.Serialize(new
        {
            account_id = account.AccountId,
            cash_usd = account.CashUsd,
            peak_equity_usd = account.PeakEquityUsd,
            positions = positions.Select(p => new
            {
                symbol = p.Symbol,
                quantity = p.Quantity,
                average_price = p.AveragePrice,
                stop_price = p.StopPrice
            })
        });

        var (run, snapshot) = await _decisionLogService
            .StartDecisionRunAsync(
                asOfUtc,
                options.CodeVersion,
                $"{options.ConfigVersion}:{TradingUniverse.ToArmCode(options.Arm)}:{TradingUniverse.ToArmCode(options.A4QuantArm)}",
                portfolioSnapshotJson,
                universe,
                ct: ct)
            .ConfigureAwait(false);

        // 3. Deduplicate latest bar revision per (symbol, date) inside the frozen snapshot.
        var barsBySymbol = new Dictionary<string, MarketBar[]>(StringComparer.Ordinal);
        var staleSymbols = new List<string>();
        foreach (var sym in universe)
        {
            var latestPerDate = snapshot.MarketBars
                .Where(b => string.Equals(b.Symbol, sym, StringComparison.Ordinal))
                .GroupBy(b => b.Date)
                .Select(g => g
                    .OrderByDescending(b => b.AvailableAtUtc.UtcTicks)
                    .ThenByDescending(b => b.Source, StringComparer.Ordinal)
                    .First())
                .OrderBy(b => b.Date)
                .ToArray();

            barsBySymbol[sym] = latestPerDate;
            if (latestPerDate.Length == 0 || latestPerDate[^1].Date < expectedDate)
            {
                staleSymbols.Add(sym);
            }
        }

        if (staleSymbols.Count > 0)
        {
            warnings.Add($"Stale or missing bar for expected trading date {expectedDate:yyyy-MM-dd}: {string.Join(", ", staleSymbols)}. New entries blocked.");
        }

        // 4. Mark portfolio to latest available point-in-time close and update peak equity.
        var equity = account.CashUsd;
        foreach (var pos in positions)
        {
            if (pos.Quantity <= 0m) continue;
            var markPrice = barsBySymbol.TryGetValue(pos.Symbol, out var sBars) && sBars.Length > 0
                ? sBars[^1].Close
                : pos.AveragePrice;
            equity += pos.Quantity * markPrice;
        }

        var peakEquity = Math.Max(account.PeakEquityUsd, equity);
        var currentDrawdown = peakEquity > 0m ? Math.Max(0m, (peakEquity - equity) / peakEquity) : 0m;
        if (peakEquity > account.PeakEquityUsd)
        {
            account = account with { PeakEquityUsd = peakEquity, UpdatedAtUtc = nowUtc };
            await _portfolioRepository.UpdateAccountAsync(account, ct).ConfigureAwait(false);
        }

        var currentWeights = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var sym in universe)
        {
            var qty = posBySymbol.TryGetValue(sym, out var p) ? p.Quantity : 0m;
            var price = barsBySymbol[sym].Length > 0 ? barsBySymbol[sym][^1].Close : 0m;
            currentWeights[sym] = equity > 0m && qty > 0m && price > 0m
                ? (qty * price) / equity
                : 0m;
        }

        var ksBeforeEval = await _killSwitchStore.GetKillSwitchStateAsync(ct).ConfigureAwait(false);
        var signalsPersisted = 0;
        var candidates = new List<(string Symbol, decimal CurrentWeight, decimal TargetWeight, decimal? StopDistPct, decimal? StopPrice, decimal LatestClose, string Reason, bool IsStale)>();

        // 5. Evaluate quant signals, stops, LLM assessments, and A3/A4 aggregation.
        foreach (var sym in universe)
        {
            var symBars = barsBySymbol[sym];
            var curW = currentWeights[sym];
            var isStale = staleSymbols.Contains(sym, StringComparer.Ordinal);
            if (symBars.Length == 0)
            {
                continue;
            }

            var latestBar = symBars[^1];
            var atr20 = TechnicalIndicators.ComputeAtr(symBars, TechnicalIndicators.DefaultAtrPeriod);
            PositionSizingResult? sizing = atr20.HasValue && atr20.Value > 0m
                ? PositionSizingPolicy.Compute(latestBar.Close, atr20.Value)
                : null;

            var pos = posBySymbol.TryGetValue(sym, out var existingPos) ? existingPos : null;
            var stopTriggered = pos is not null && pos.Quantity > 0m && pos.StopPrice.HasValue && latestBar.Close <= pos.StopPrice.Value;

            decimal targetWeight;
            string reason;

            if (stopTriggered)
            {
                targetWeight = 0m;
                reason = $"stop_loss_2xatr_triggered:close={latestBar.Close}<=stop={pos!.StopPrice!.Value}";
            }
            else if (options.WeeklyRebalanceOnly && !UsMarketCalendar.IsLastTradingDayOfWeek(expectedDate))
            {
                targetWeight = curW;
                reason = "weekly_rebalance_only_hold";
            }
            else if (options.Arm == ExperimentArm.A0Spy)
            {
                targetWeight = string.Equals(sym, TradingUniverse.PrimaryBenchmarkSymbol, StringComparison.Ordinal) ? 0.25m : 0m;
                reason = "a0_spy_benchmark";
            }
            else if (options.Arm == ExperimentArm.A0EqualWeight)
            {
                targetWeight = 1m / universe.Length;
                reason = "a0_equal_weight_benchmark";
            }
            else
            {
                var quantArm = options.Arm == ExperimentArm.A4QuantPlusLlm ? options.A4QuantArm : options.Arm;
                var quantSignal = await EvaluateQuantSignalAsync(run.RunId, sym, asOfUtc, symBars, quantArm, ct).ConfigureAwait(false);
                if (quantSignal is not null)
                {
                    await _decisionLogService.RecordSignalAsync(
                        new SignalRecord(
                            Guid.NewGuid(),
                            run.RunId,
                            SignalType.Quant,
                            JsonSerializer.Serialize(quantSignal),
                            rawOutput: null,
                            quantSignal.StrategyVersion,
                            costUsd: 0m,
                            nowUtc),
                        ct).ConfigureAwait(false);
                    signalsPersisted++;
                }

                var fullSizedWeight = sizing?.TargetWeight ?? 0m;
                var quantTargetWeight = quantSignal is not null && string.Equals(quantSignal.Action, "LONG", StringComparison.OrdinalIgnoreCase)
                    ? fullSizedWeight
                    : 0m;

                if (options.Arm == ExperimentArm.A3TradingAgentsOnly)
                {
                    if (isStale || ksBeforeEval.IsActive)
                    {
                        targetWeight = curW;
                        reason = ksBeforeEval.IsActive ? "a3_skipped_kill_switch_active" : "a3_skipped_stale_data";
                    }
                    else
                    {
                        var llmDecision = await EvaluateLlmAsync(run.RunId, sym, asOfUtc, snapshot.NewsItems, options.Arm, curW, quantTargetWeight, fullSizedWeight, ct).ConfigureAwait(false);
                        if (llmDecision is not null)
                        {
                            await _decisionLogService.RecordSignalAsync(
                                new SignalRecord(
                                    Guid.NewGuid(),
                                    run.RunId,
                                    SignalType.Llm,
                                    JsonSerializer.Serialize(llmDecision.Assessment),
                                    llmDecision.RawOutput,
                                    $"{llmDecision.Assessment.Model}:{llmDecision.Assessment.PromptVersion}",
                                    llmDecision.Assessment.CostUsd,
                                    nowUtc),
                                ct).ConfigureAwait(false);
                            signalsPersisted++;
                            targetWeight = llmDecision.AdjustedTargetWeight;
                            reason = $"a3_llm:{llmDecision.Assessment.Stance}:{llmDecision.Assessment.Status}";
                        }
                        else
                        {
                            targetWeight = curW;
                            reason = "a3_llm_not_configured";
                            warnings.Add($"LLM service not configured for arm A3 on {sym}; keeping current weight.");
                        }
                    }
                }
                else if (options.Arm == ExperimentArm.A4QuantPlusLlm && quantTargetWeight > curW)
                {
                    if (isStale || ksBeforeEval.IsActive)
                    {
                        // Skip paid LLM call; let RiskEngine reject and record the counterfactual intent.
                        targetWeight = quantTargetWeight;
                        reason = ksBeforeEval.IsActive ? "a4_llm_skipped_kill_switch_active" : "a4_llm_skipped_stale_data";
                    }
                    else
                    {
                        var llmDecision = await EvaluateLlmAsync(run.RunId, sym, asOfUtc, snapshot.NewsItems, options.Arm, curW, quantTargetWeight, fullSizedWeight, ct).ConfigureAwait(false);
                        if (llmDecision is not null)
                        {
                            await _decisionLogService.RecordSignalAsync(
                                new SignalRecord(
                                    Guid.NewGuid(),
                                    run.RunId,
                                    SignalType.Llm,
                                    JsonSerializer.Serialize(llmDecision.Assessment),
                                    llmDecision.RawOutput,
                                    $"{llmDecision.Assessment.Model}:{llmDecision.Assessment.PromptVersion}",
                                    llmDecision.Assessment.CostUsd,
                                    nowUtc),
                                ct).ConfigureAwait(false);
                            signalsPersisted++;
                            targetWeight = llmDecision.AdjustedTargetWeight;
                            reason = $"a4:{TradingUniverse.ToArmCode(options.A4QuantArm)}+{llmDecision.Assessment.Stance}:{llmDecision.Assessment.Status}";
                        }
                        else
                        {
                            targetWeight = curW;
                            reason = "a4_llm_not_configured";
                            warnings.Add($"LLM service not configured for arm A4 on {sym}; blocking weight increase.");
                        }
                    }
                }
                else
                {
                    targetWeight = quantTargetWeight;
                    reason = $"quant:{TradingUniverse.ToArmCode(quantArm)}:{quantSignal?.Action ?? "FLAT"}";
                }
            }

            if (Math.Abs(targetWeight - curW) > WeightTolerance)
            {
                candidates.Add((sym, curW, targetWeight, sizing?.StopDistancePct, sizing?.StopPrice, latestBar.Close, reason, isStale));
            }
        }

        // 6. RiskEngine evaluation (sells/reductions before buys/increases so exposure headroom frees first).
        var workingWeights = new Dictionary<string, decimal>(currentWeights, StringComparer.Ordinal);
        foreach (var cand in candidates.OrderBy(c => c.TargetWeight - c.CurrentWeight))
        {
            var intent = new TradeIntent(
                Guid.NewGuid(),
                run.RunId,
                cand.Symbol,
                cand.CurrentWeight,
                cand.TargetWeight,
                cand.StopDistPct,
                cand.StopPrice,
                cand.Reason,
                nowUtc);

            var projectedExposure = workingWeights
                .Where(kv => !string.Equals(kv.Key, cand.Symbol, StringComparison.Ordinal))
                .Sum(kv => kv.Value) + cand.TargetWeight;

            var riskEval = await _executionEngine
                .EvaluateAndPersistRiskAsync(intent, currentDrawdown, projectedExposure, cand.IsStale, ct)
                .ConfigureAwait(false);

            if (riskEval.Decision.Approved)
            {
                workingWeights[cand.Symbol] = riskEval.Decision.ApprovedWeight;
            }

            Guid? orderId = null;
            OrderStatus? orderStatus = null;
            string? orderError = null;

            // 7. Execute approved orders via SimulatedBroker ONLY (re-checking Kill Switch before each submit).
            if (options.ExecuteOrders && riskEval.Decision.Approved && Math.Abs(riskEval.Decision.ApprovedWeight - cand.CurrentWeight) > WeightTolerance)
            {
                var ksCheck = await _killSwitchStore.GetKillSwitchStateAsync(ct).ConfigureAwait(false);
                if (ksCheck.IsActive)
                {
                    orderError = $"Skipped execution because Kill Switch became ACTIVE: {ksCheck.Reason}";
                    warnings.Add(orderError);
                }
                else
                {
                    var side = riskEval.Decision.ApprovedWeight > cand.CurrentWeight ? OrderSide.Buy : OrderSide.Sell;
                    decimal qty;
                    if (side == OrderSide.Sell && riskEval.Decision.ApprovedWeight == 0m && posBySymbol.TryGetValue(cand.Symbol, out var heldPos))
                    {
                        qty = heldPos.Quantity;
                    }
                    else
                    {
                        var deltaUsd = Math.Abs(riskEval.Decision.ApprovedWeight - cand.CurrentWeight) * equity;
                        if (side == OrderSide.Buy)
                        {
                            var feeRate = options.CostBpsPerSide / 10_000m;
                            var maxSpendableUsd = Math.Max(0m, account.CashUsd / (1m + feeRate));
                            deltaUsd = Math.Min(deltaUsd, maxSpendableUsd);
                            qty = Math.Round(deltaUsd / cand.LatestClose, 6, MidpointRounding.ToZero);
                            while (qty > 0m)
                            {
                                var estFee = Math.Round(qty * cand.LatestClose * feeRate, 6, MidpointRounding.AwayFromZero);
                                if ((qty * cand.LatestClose) + estFee <= account.CashUsd)
                                {
                                    break;
                                }

                                qty -= 0.000001m;
                            }
                        }
                        else
                        {
                            qty = Math.Round(deltaUsd / cand.LatestClose, 6, MidpointRounding.ToZero);
                            if (posBySymbol.TryGetValue(cand.Symbol, out var held) && qty > held.Quantity)
                            {
                                qty = held.Quantity;
                            }
                        }
                    }

                    if (qty > 0m)
                    {
                        var order = await _executionEngine
                            .ExecuteApprovedIntentAsync(intent, cand.LatestClose, qty, side, options.CostBpsPerSide, options.AccountId, ct)
                            .ConfigureAwait(false);
                        orderId = order.OrderId;
                        orderStatus = order.Status;
                        orderError = order.ErrorMessage;
                        if (order.Status == OrderStatus.Filled)
                        {
                            account = await _portfolioRepository.GetOrCreateAccountAsync(options.AccountId, BacktestEngine.InitialCapitalUsd, ct).ConfigureAwait(false);
                            positions = await _portfolioRepository.GetPositionsAsync(ct).ConfigureAwait(false);
                            posBySymbol = positions.ToDictionary(p => p.Symbol, StringComparer.Ordinal);
                        }
                    }
                }
            }

            intentSummaries.Add(new ForwardIntentSummary(
                intent.IntentId,
                intent.Symbol,
                intent.CurrentWeight,
                intent.TargetWeight,
                riskEval.Decision.ApprovedWeight,
                riskEval.Decision.Approved,
                riskEval.Decision.ViolatedRules,
                orderId,
                orderStatus,
                orderError));
        }

        // 8. Back-fill settled offline outcomes (1d/5d/20d) for past runs strictly from bars visible as of now.
        var outcomesBackfilled = await BackfillSettledOutcomesAsync(run.RunId, barsBySymbol, nowUtc, ct).ConfigureAwait(false);

        // 9. Final state summary.
        var finalKs = await _killSwitchStore.GetKillSwitchStateAsync(ct).ConfigureAwait(false);
        var finalAccount = await _portfolioRepository.GetOrCreateAccountAsync(options.AccountId, BacktestEngine.InitialCapitalUsd, ct).ConfigureAwait(false);
        var (daySpend, monthSpend) = await ReadLlmSpendAsync(asOfUtc, ct).ConfigureAwait(false);

        return new DailyForwardRunReport(
            run.RunId,
            asOfUtc,
            expectedDate,
            options.Arm,
            options.A4QuantArm,
            reconciliation,
            staleSymbols,
            finalKs,
            finalAccount.CashUsd,
            equity,
            finalAccount.PeakEquityUsd,
            currentDrawdown,
            daySpend,
            monthSpend,
            signalsPersisted,
            intentSummaries,
            outcomesBackfilled,
            HaltedBeforeDecision: false,
            warnings);
    }

    private async Task<QuantSignal?> EvaluateQuantSignalAsync(
        Guid runId,
        string symbol,
        DateTimeOffset asOfUtc,
        MarketBar[] sortedBars,
        ExperimentArm quantArm,
        CancellationToken ct)
    {
        if (quantArm == ExperimentArm.A2XgBoost)
        {
            if (_xgBoostGenerator is null)
            {
                return null;
            }

            return await _xgBoostGenerator.GenerateSignalAsync(runId, symbol, asOfUtc, sortedBars, ct).ConfigureAwait(false);
        }

        if (quantArm == ExperimentArm.A1Momentum)
        {
            return MomentumStrategy.Evaluate(runId, symbol, asOfUtc, sortedBars);
        }

        return null;
    }

    private async Task<BacktestLlmDecision?> EvaluateLlmAsync(
        Guid runId,
        string symbol,
        DateTimeOffset asOfUtc,
        IReadOnlyList<NewsItem> snapshotNews,
        ExperimentArm arm,
        decimal currentWeight,
        decimal quantTargetWeight,
        decimal fullSizedWeight,
        CancellationToken ct)
    {
        if (_llmService is null)
        {
            return null;
        }

        var symbolNews = snapshotNews
            .Where(n => n.Symbols.Count == 0 || n.Symbols.Contains(symbol, StringComparer.OrdinalIgnoreCase))
            .ToArray();

        return await _llmService
            .EvaluateAsync(runId, symbol, asOfUtc, symbolNews, arm, currentWeight, quantTargetWeight, fullSizedWeight, ct)
            .ConfigureAwait(false);
    }

    private async Task<int> BackfillSettledOutcomesAsync(
        Guid currentRunId,
        IReadOnlyDictionary<string, MarketBar[]> barsBySymbol,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var existingOutcomes = await _outcomeRepository.GetAllOutcomesAsync(ct).ConfigureAwait(false);
        var existingKeys = existingOutcomes
            .Select(o => (o.RunId, o.Symbol))
            .ToHashSet();

        var allRuns = await _decisionLogRepository.GetDecisionRunsAsOfRangeAsync(ct: ct).ConfigureAwait(false);
        var toInsert = new List<OutcomeRecord>();

        foreach (var pastRun in allRuns)
        {
            if (pastRun.RunId == currentRunId) continue;

            var intents = await _riskLogRepository.GetTradeIntentsForRunAsync(pastRun.RunId, ct).ConfigureAwait(false);
            if (intents.Count == 0) continue;

            var decisions = (await _riskLogRepository.GetRiskDecisionsForRunAsync(pastRun.RunId, ct).ConfigureAwait(false))
                .ToDictionary(d => d.IntentId);
            var refDate = DateOnly.FromDateTime(pastRun.AsOfUtc.UtcDateTime);

            foreach (var intent in intents)
            {
                if (existingKeys.Contains((pastRun.RunId, intent.Symbol))) continue;
                if (!barsBySymbol.TryGetValue(intent.Symbol, out var symBars) || symBars.Length == 0) continue;

                var refIdx = -1;
                for (var i = 0; i < symBars.Length; i++)
                {
                    if (symBars[i].Date >= refDate)
                    {
                        refIdx = i;
                        break;
                    }
                }

                if (refIdx < 0 || refIdx + 20 >= symBars.Length)
                {
                    // Wait until all 1d/5d/20d horizons settle before persisting the immutable append-only outcome row.
                    continue;
                }

                var basePrice = symBars[refIdx].AdjustedClose;
                if (basePrice <= 0m) continue;

                decimal? r1 = (symBars[refIdx + 1].AdjustedClose / basePrice) - 1m;
                decimal? r5 = (symBars[refIdx + 5].AdjustedClose / basePrice) - 1m;
                decimal? r20 = (symBars[refIdx + 20].AdjustedClose / basePrice) - 1m;
                var wasRejected = decisions.TryGetValue(intent.IntentId, out var dec) && !dec.Approved;

                toInsert.Add(new OutcomeRecord(
                    Guid.NewGuid(),
                    pastRun.RunId,
                    intent.Symbol,
                    pastRun.AsOfUtc,
                    symBars[refIdx].Date,
                    r1,
                    r5,
                    r20,
                    wasRejected,
                    nowUtc));
                existingKeys.Add((pastRun.RunId, intent.Symbol));
            }
        }

        if (toInsert.Count > 0)
        {
            await _outcomeRepository.AppendOutcomesAsync(toInsert, ct).ConfigureAwait(false);
        }

        return toInsert.Count;
    }

    private async Task<(decimal DailySpend, decimal MonthlySpend)> ReadLlmSpendAsync(DateTimeOffset asOfUtc, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow()).UtcDateTime);
        var d = await _llmCostRepository.GetUtcDaySpendAsync(today, ct).ConfigureAwait(false);
        var m = await _llmCostRepository.GetUtcMonthSpendAsync(today.Year, today.Month, ct).ConfigureAwait(false);
        return (d, m);
    }

    private static DateOnly GetMostRecentWeekday(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Saturday => date.AddDays(-1),
        DayOfWeek.Sunday => date.AddDays(-2),
        _ => date
    };
}
