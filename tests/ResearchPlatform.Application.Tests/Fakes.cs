using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Application.Tests;

internal sealed class FakeMarketDataProvider : IMarketDataProvider
{
    public IReadOnlyList<MarketBar> BarsToReturn { get; set; } = [];
    public int CallCount { get; private set; }

    public Task<IReadOnlyList<MarketBar>> ReadBarsAsync(CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(BarsToReturn);
    }
}

internal sealed class FakeNewsDataProvider : INewsDataProvider
{
    public IReadOnlyList<NewsItem> NewsToReturn { get; set; } = [];
    public int CallCount { get; private set; }

    public Task<IReadOnlyList<NewsItem>> ReadNewsAsync(CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(NewsToReturn);
    }
}

internal sealed class FakePointInTimeDataRepository : IPointInTimeDataRepository
{
    public IReadOnlyList<MarketBar>? LastIngestedBars { get; private set; }
    public IReadOnlyList<NewsItem>? LastIngestedNews { get; private set; }
    public IngestionResult MarketBarIngestionResult { get; set; } = new(0, 0);
    public IngestionResult NewsIngestionResult { get; set; } = new(0, 0);

    public IReadOnlyList<MarketBar> BarsToReturn { get; set; } = [];
    public IReadOnlyList<NewsItem> NewsToReturn { get; set; } = [];

    public DateTimeOffset? LastBarsAsOfUtc { get; private set; }
    public IReadOnlyCollection<string>? LastBarsSymbols { get; private set; }
    public DateOnly? LastBarsFromDate { get; private set; }
    public DateOnly? LastBarsToDate { get; private set; }

    public DateTimeOffset? LastNewsAsOfUtc { get; private set; }
    public IReadOnlyCollection<string>? LastNewsSymbols { get; private set; }
    public DateTimeOffset? LastNewsPublishedFromUtc { get; private set; }

    public Task<IngestionResult> IngestMarketBarsAsync(IReadOnlyList<MarketBar> bars, CancellationToken ct = default)
    {
        LastIngestedBars = bars;
        return Task.FromResult(MarketBarIngestionResult);
    }

    public Task<IngestionResult> IngestNewsItemsAsync(IReadOnlyList<NewsItem> items, CancellationToken ct = default)
    {
        LastIngestedNews = items;
        return Task.FromResult(NewsIngestionResult);
    }

    public Task<IReadOnlyList<MarketBar>> GetMarketBarsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default)
    {
        LastBarsAsOfUtc = asOfUtc;
        LastBarsSymbols = symbols;
        LastBarsFromDate = fromDate;
        LastBarsToDate = toDate;
        return Task.FromResult(BarsToReturn);
    }

    public Task<IReadOnlyList<NewsItem>> GetNewsItemsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateTimeOffset? publishedFromUtc = null,
        CancellationToken ct = default)
    {
        LastNewsAsOfUtc = asOfUtc;
        LastNewsSymbols = symbols;
        LastNewsPublishedFromUtc = publishedFromUtc;
        return Task.FromResult(NewsToReturn);
    }

    public IReadOnlyList<MarketBarKey>? LastRequestedBarKeys { get; private set; }
    public IReadOnlyList<NewsItemKey>? LastRequestedNewsKeys { get; private set; }
    public DateTimeOffset? LastWatermarkAsOfUtc { get; private set; }
    public DateTimeOffset? LastWatermarkMaxIngestedAtUtc { get; private set; }
    public IReadOnlyCollection<string>? LastWatermarkSymbols { get; private set; }

    public Task<IReadOnlyList<MarketBar>> GetMarketBarsByWatermarkAsync(
        DateTimeOffset asOfUtc,
        DateTimeOffset? maxIngestedAtUtc = null,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default)
    {
        LastWatermarkAsOfUtc = asOfUtc;
        LastWatermarkMaxIngestedAtUtc = maxIngestedAtUtc;
        LastWatermarkSymbols = symbols;

        var query = BarsToReturn.Where(b => b.AvailableAtUtc <= asOfUtc);
        if (maxIngestedAtUtc.HasValue)
        {
            query = query.Where(b => !b.IngestedAtUtc.HasValue || b.IngestedAtUtc.Value <= maxIngestedAtUtc.Value);
        }

        if (symbols is not null)
        {
            var symSet = symbols.Select(s => s.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
            query = query.Where(b => symSet.Contains(b.Symbol));
        }

        if (fromDate.HasValue)
        {
            query = query.Where(b => b.Date >= fromDate.Value);
        }

        if (toDate.HasValue)
        {
            query = query.Where(b => b.Date <= toDate.Value);
        }

        IReadOnlyList<MarketBar> matches = query.ToArray();
        return Task.FromResult(matches);
    }

    public Task<IReadOnlyList<MarketBar>> GetMarketBarsByKeysAsync(
        IReadOnlyList<MarketBarKey> keys,
        CancellationToken ct = default)
    {
        LastRequestedBarKeys = keys;
        var keySet = keys.ToHashSet();
        IReadOnlyList<MarketBar> matches = BarsToReturn
            .Where(b => keySet.Contains(MarketBarKey.From(b)))
            .ToArray();
        return Task.FromResult(matches);
    }

    public Task<IReadOnlyList<NewsItem>> GetNewsItemsByKeysAsync(
        IReadOnlyList<NewsItemKey> keys,
        CancellationToken ct = default)
    {
        LastRequestedNewsKeys = keys;
        var keySet = keys.ToHashSet();
        IReadOnlyList<NewsItem> matches = NewsToReturn
            .Where(n => keySet.Contains(NewsItemKey.From(n)))
            .ToArray();
        return Task.FromResult(matches);
    }
}

internal sealed class FakeDecisionLogRepository : IDecisionLogRepository
{
    private readonly Dictionary<Guid, DecisionRun> _runs = new();
    private readonly List<SignalRecord> _signals = [];

    public IReadOnlyCollection<DecisionRun> Runs => _runs.Values;
    public IReadOnlyList<SignalRecord> Signals => _signals;

    public Task AppendDecisionRunAsync(DecisionRun run, CancellationToken ct = default)
    {
        _runs[run.RunId] = run;
        return Task.CompletedTask;
    }

    public Task AppendSignalAsync(SignalRecord signal, CancellationToken ct = default)
    {
        _signals.Add(signal);
        return Task.CompletedTask;
    }

    public Task<DecisionRun?> GetDecisionRunAsync(Guid runId, CancellationToken ct = default)
    {
        _runs.TryGetValue(runId, out var run);
        return Task.FromResult(run);
    }

    public Task<IReadOnlyList<DecisionRun>> GetDecisionRunsAsOfRangeAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<DecisionRun> results = _runs.Values
            .Where(r => (!fromUtc.HasValue || r.AsOfUtc >= fromUtc.Value) && (!toUtc.HasValue || r.AsOfUtc <= toUtc.Value))
            .OrderBy(r => r.AsOfUtc)
            .ThenBy(r => r.CreatedAtUtc)
            .ToArray();
        return Task.FromResult(results);
    }

    public Task<IReadOnlyList<SignalRecord>> GetSignalsForRunAsync(Guid runId, CancellationToken ct = default)
    {
        IReadOnlyList<SignalRecord> results = _signals
            .Where(s => s.RunId == runId)
            .OrderBy(s => s.CreatedAtUtc)
            .ToArray();
        return Task.FromResult(results);
    }
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset utcNow)
    {
        _utcNow = utcNow;
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
}
