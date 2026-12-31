using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Application.Ports;

/// <summary>
/// Port for append-only ingestion and point-in-time retrieval of market bars and news items.
/// </summary>
public interface IPointInTimeDataRepository
{
    Task<IngestionResult> IngestMarketBarsAsync(IReadOnlyList<MarketBar> bars, CancellationToken ct = default);

    Task<IngestionResult> IngestNewsItemsAsync(IReadOnlyList<NewsItem> items, CancellationToken ct = default);

    Task<IReadOnlyList<MarketBar>> GetMarketBarsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<MarketBar>> GetMarketBarsByWatermarkAsync(
        DateTimeOffset asOfUtc,
        DateTimeOffset? maxIngestedAtUtc = null,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<NewsItem>> GetNewsItemsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateTimeOffset? publishedFromUtc = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<MarketBar>> GetMarketBarsByKeysAsync(
        IReadOnlyList<MarketBarKey> keys,
        CancellationToken ct = default);

    Task<IReadOnlyList<NewsItem>> GetNewsItemsByKeysAsync(
        IReadOnlyList<NewsItemKey> keys,
        CancellationToken ct = default);
}
