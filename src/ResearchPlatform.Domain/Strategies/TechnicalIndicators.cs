using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Domain.Strategies;

/// <summary>
/// Strictly causal daily technical indicators over chronologically sorted <see cref="MarketBar"/> history.
/// </summary>
public static class TechnicalIndicators
{
    public const int DefaultMomentumLookbackDays = 126;
    public const int DefaultAtrPeriod = 20;

    /// <summary>
    /// Computes (AdjustedClose[t] / AdjustedClose[t - lookbackDays]) - 1 using strictly backward history.
    /// Returns <see langword="null"/> when fewer than <c>lookbackDays + 1</c> bars exist.
    /// </summary>
    public static decimal? ComputeAdjustedReturn(
        IReadOnlyList<MarketBar> sortedBars,
        int lookbackDays = DefaultMomentumLookbackDays)
    {
        ArgumentNullException.ThrowIfNull(sortedBars);
        if (lookbackDays <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lookbackDays), lookbackDays, "Lookback days must be positive.");
        }

        if (sortedBars.Count <= lookbackDays)
        {
            return null;
        }

        var latest = sortedBars[^1].AdjustedClose;
        var prior = sortedBars[^(lookbackDays + 1)].AdjustedClose;
        if (prior <= 0m)
        {
            return null;
        }

        return (latest / prior) - 1m;
    }

    /// <summary>
    /// Computes simple moving Average True Range over the last <paramref name="period"/> bars.
    /// Returns <see langword="null"/> when fewer than <c>period + 1</c> bars exist (need previous close).
    /// </summary>
    public static decimal? ComputeAtr(
        IReadOnlyList<MarketBar> sortedBars,
        int period = DefaultAtrPeriod)
    {
        ArgumentNullException.ThrowIfNull(sortedBars);
        if (period <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(period), period, "ATR period must be positive.");
        }

        if (sortedBars.Count <= period)
        {
            return null;
        }

        var startIndex = sortedBars.Count - period;
        var sumTr = 0m;
        for (var i = startIndex; i < sortedBars.Count; i++)
        {
            var bar = sortedBars[i];
            var prevClose = sortedBars[i - 1].Close;
            var tr1 = bar.High - bar.Low;
            var tr2 = Math.Abs(bar.High - prevClose);
            var tr3 = Math.Abs(bar.Low - prevClose);
            var tr = Math.Max(tr1, Math.Max(tr2, tr3));
            sumTr += tr;
        }

        return sumTr / period;
    }

    /// <summary>
    /// Ratio-scaled total-return adjusted open price (<c>Open * AdjustedClose / Close</c>).
    /// Falls back to raw <c>Open</c> only if <c>Close &lt;= 0</c>.
    /// </summary>
    public static decimal GetAdjustedOpen(MarketBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        return bar.Close > 0m ? bar.Open * (bar.AdjustedClose / bar.Close) : bar.Open;
    }

    /// <summary>
    /// Ratio-scaled total-return adjusted high price (<c>High * AdjustedClose / Close</c>).
    /// </summary>
    public static decimal GetAdjustedHigh(MarketBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        return bar.Close > 0m ? bar.High * (bar.AdjustedClose / bar.Close) : bar.High;
    }

    /// <summary>
    /// Ratio-scaled total-return adjusted low price (<c>Low * AdjustedClose / Close</c>).
    /// </summary>
    public static decimal GetAdjustedLow(MarketBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        return bar.Close > 0m ? bar.Low * (bar.AdjustedClose / bar.Close) : bar.Low;
    }

    /// <summary>
    /// Computes simple moving Average True Range over the last <paramref name="period"/> bars
    /// using ratio-scaled total-return adjusted OHLC (<c>AdjustedClose / Close</c> factor).
    /// Prevents ex-dividend price drops from inflating ATR or triggering false stop exits.
    /// </summary>
    public static decimal? ComputeAdjustedAtr(
        IReadOnlyList<MarketBar> sortedBars,
        int period = DefaultAtrPeriod)
    {
        ArgumentNullException.ThrowIfNull(sortedBars);
        if (period <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(period), period, "ATR period must be positive.");
        }

        if (sortedBars.Count <= period)
        {
            return null;
        }

        var startIndex = sortedBars.Count - period;
        var sumTr = 0m;
        for (var i = startIndex; i < sortedBars.Count; i++)
        {
            var bar = sortedBars[i];
            var adjHigh = GetAdjustedHigh(bar);
            var adjLow = GetAdjustedLow(bar);
            var prevAdjClose = sortedBars[i - 1].AdjustedClose;
            var tr1 = adjHigh - adjLow;
            var tr2 = Math.Abs(adjHigh - prevAdjClose);
            var tr3 = Math.Abs(adjLow - prevAdjClose);
            sumTr += Math.Max(tr1, Math.Max(tr2, tr3));
        }

        return sumTr / period;
    }
}

/// <summary>
/// Locked position sizing rule for arms A1–A4:
/// <c>weight = min(25%, 1% / stop_distance_pct)</c>, where <c>stop = 2 * ATR(20)</c>.
/// </summary>
public static class PositionSizingPolicy
{
    public const decimal MaxSizedWeight = 0.25m;
    public const decimal RiskPerTradeFraction = 0.01m;
    public const decimal StopAtrMultiplier = 2.0m;

    public static PositionSizingResult Compute(decimal closePrice, decimal atr20)
    {
        if (closePrice <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(closePrice), closePrice, "Close price must be positive.");
        }

        if (atr20 <= 0m)
        {
            return new PositionSizingResult(0m, 0m, 0m);
        }

        var stopDistance = StopAtrMultiplier * atr20;
        var stopDistancePct = stopDistance / closePrice;
        if (stopDistancePct <= 0m)
        {
            return new PositionSizingResult(0m, 0m, 0m);
        }

        var rawWeight = RiskPerTradeFraction / stopDistancePct;
        var targetWeight = Math.Min(MaxSizedWeight, rawWeight);
        var stopPrice = Math.Max(0m, closePrice - stopDistance);

        return new PositionSizingResult(targetWeight, stopDistancePct, stopPrice);
    }
}

public sealed record PositionSizingResult(decimal TargetWeight, decimal StopDistancePct, decimal StopPrice);
