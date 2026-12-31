using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ResearchPlatform.Domain.Common;

namespace ResearchPlatform.Domain.Entities;

/// <summary>
/// Normalized composite point-in-time key identifying a single <see cref="MarketBar"/> revision.
/// </summary>
public sealed record MarketBarKey
{
    public string Symbol { get; }
    public DateOnly Date { get; }
    public string Source { get; }
    public DateTimeOffset AvailableAtUtc { get; }

    public MarketBarKey(string symbol, DateOnly date, string source, DateTimeOffset availableAtUtc)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            throw new ArgumentException("Symbol cannot be null, empty, or whitespace.", nameof(symbol));
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("Source cannot be null, empty, or whitespace.", nameof(source));
        }

        Symbol = symbol.Trim().ToUpperInvariant();
        Date = date;
        Source = source.Trim();
        AvailableAtUtc = UtcTimestamp.NormalizeUtc(availableAtUtc);
    }

    public static MarketBarKey From(MarketBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        return new MarketBarKey(bar.Symbol, bar.Date, bar.Source, bar.AvailableAtUtc);
    }
}

/// <summary>
/// Normalized composite point-in-time key identifying a single <see cref="NewsItem"/> revision.
/// </summary>
public sealed record NewsItemKey
{
    public string Id { get; }
    public DateTimeOffset AvailableAtUtc { get; }

    public NewsItemKey(string id, DateTimeOffset availableAtUtc)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("News item id cannot be null, empty, or whitespace.", nameof(id));
        }

        Id = id.Trim();
        AvailableAtUtc = UtcTimestamp.NormalizeUtc(availableAtUtc);
    }

    public static NewsItemKey From(NewsItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new NewsItemKey(item.Id, item.AvailableAtUtc);
    }
}

/// <summary>
/// Manifest entry pinning a specific <see cref="NewsItem"/> revision key and content hash.
/// </summary>
public sealed record NewsItemManifestEntry
{
    public string Id { get; }
    public DateTimeOffset AvailableAtUtc { get; }
    public string ContentHash { get; }

    public NewsItemManifestEntry(
        string id,
        DateTimeOffset availableAtUtc,
        string contentHash)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("News item id cannot be null, empty, or whitespace.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            throw new ArgumentException("ContentHash cannot be null, empty, or whitespace.", nameof(contentHash));
        }

        var normalizedHash = contentHash.Trim();
        if (!Common.ContentHash.IsValidSha256Hex(normalizedHash))
        {
            throw new ArgumentException(
                $"ContentHash must be a {Common.ContentHash.Sha256HexLength}-character lowercase hex SHA-256 digest.",
                nameof(contentHash));
        }

        Id = id.Trim();
        AvailableAtUtc = UtcTimestamp.NormalizeUtc(availableAtUtc);
        ContentHash = normalizedHash;
    }

    public NewsItemKey ToKey() => new(Id, AvailableAtUtc);

    public static NewsItemManifestEntry From(NewsItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new NewsItemManifestEntry(item.Id, item.AvailableAtUtc, item.ContentHash);
    }
}

/// <summary>
/// Compact, deterministically serialized manifest persisted per <see cref="DecisionRun"/>.
/// Because <c>market_bars</c> is append-only (UPDATE/DELETE blocked by SQLite triggers), bars are
/// pinned by a compact watermark (<see cref="AsOfUtc"/>, <see cref="MaxBarIngestedAtUtc"/>,
/// <see cref="BarCount"/>, <see cref="ManifestSha256"/>, and optional scope filters), while
/// <see cref="NewsItems"/> retain full exact record keys and content hashes.
/// </summary>
public sealed class SnapshotManifest
{
    private const string DateFormat = "yyyy-MM-dd";

    public static SnapshotManifest Empty { get; } = new(
        DateTimeOffset.UnixEpoch,
        null,
        0,
        ContentHash.ComputeBarManifestHash([]),
        []);

    public static SnapshotManifest CreateEmpty(DateTimeOffset asOfUtc) => new(
        asOfUtc,
        null,
        0,
        ContentHash.ComputeBarManifestHash([]),
        []);

    public DateTimeOffset AsOfUtc { get; }
    public DateTimeOffset? MaxBarIngestedAtUtc { get; }
    public int BarCount { get; }
    public string ManifestSha256 { get; }
    public IReadOnlyList<string>? Symbols { get; }
    public DateOnly? FromDate { get; }
    public DateOnly? ToDate { get; }
    public IReadOnlyList<NewsItemManifestEntry> NewsItems { get; }

    public SnapshotManifest(
        DateTimeOffset asOfUtc,
        DateTimeOffset? maxBarIngestedAtUtc,
        int barCount,
        string manifestSha256,
        IEnumerable<NewsItemManifestEntry> newsItems,
        IEnumerable<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(barCount);

        if (string.IsNullOrWhiteSpace(manifestSha256))
        {
            throw new ArgumentException("ManifestSha256 cannot be null, empty, or whitespace.", nameof(manifestSha256));
        }

        var normalizedManifestHash = manifestSha256.Trim();
        if (!ContentHash.IsValidSha256Hex(normalizedManifestHash))
        {
            throw new ArgumentException(
                $"ManifestSha256 must be a {ContentHash.Sha256HexLength}-character lowercase hex SHA-256 digest.",
                nameof(manifestSha256));
        }

        if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
        {
            throw new ArgumentException(
                $"FromDate ({fromDate.Value:yyyy-MM-dd}) cannot be after ToDate ({toDate.Value:yyyy-MM-dd}).",
                nameof(fromDate));
        }

        ArgumentNullException.ThrowIfNull(newsItems);

        var newsList = new List<NewsItemManifestEntry>();
        var newsKeys = new HashSet<NewsItemKey>();
        foreach (var entry in newsItems)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (!newsKeys.Add(entry.ToKey()))
            {
                throw new ArgumentException(
                    $"Duplicate NewsItem key in SnapshotManifest: ({entry.Id}, {UtcTimestamp.FormatCanonicalUtc(entry.AvailableAtUtc)}).",
                    nameof(newsItems));
            }

            newsList.Add(entry);
        }

        newsList.Sort(static (a, b) =>
        {
            var cmp = string.Compare(a.Id, b.Id, StringComparison.Ordinal);
            if (cmp != 0)
            {
                return cmp;
            }

            return a.AvailableAtUtc.UtcTicks.CompareTo(b.AvailableAtUtc.UtcTicks);
        });

        AsOfUtc = UtcTimestamp.NormalizeUtc(asOfUtc);
        MaxBarIngestedAtUtc = maxBarIngestedAtUtc.HasValue
            ? UtcTimestamp.NormalizeUtc(maxBarIngestedAtUtc.Value)
            : null;
        BarCount = barCount;
        ManifestSha256 = normalizedManifestHash;
        Symbols = NormalizeOptionalSymbols(symbols);
        FromDate = fromDate;
        ToDate = toDate;
        NewsItems = Array.AsReadOnly(newsList.ToArray());
    }

    public static SnapshotManifest FromSnapshot(PointInTimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var barCount = snapshot.MarketBars.Count;
        DateTimeOffset? maxIngestedAt = null;
        if (barCount > 0)
        {
            foreach (var bar in snapshot.MarketBars)
            {
                if (bar.IngestedAtUtc.HasValue)
                {
                    var norm = UtcTimestamp.NormalizeUtc(bar.IngestedAtUtc.Value);
                    if (!maxIngestedAt.HasValue || norm.UtcTicks > maxIngestedAt.Value.UtcTicks)
                    {
                        maxIngestedAt = norm;
                    }
                }
            }
        }

        var manifestSha256 = ContentHash.ComputeBarManifestHash(snapshot.MarketBars);

        return new SnapshotManifest(
            snapshot.AsOfUtc,
            maxIngestedAt,
            barCount,
            manifestSha256,
            snapshot.NewsItems.Select(NewsItemManifestEntry.From),
            snapshot.ScopeSymbols,
            snapshot.ScopeFromDate,
            snapshot.ScopeToDate);
    }

    public string ToCanonicalJson()
    {
        var dto = new SnapshotManifestDto
        {
            AsOf = UtcTimestamp.FormatCanonicalUtc(AsOfUtc),
            MaxBarIngestedAt = MaxBarIngestedAtUtc.HasValue
                ? UtcTimestamp.FormatCanonicalUtc(MaxBarIngestedAtUtc.Value)
                : null,
            BarCount = BarCount,
            ManifestSha256 = ManifestSha256,
            Symbols = Symbols?.ToArray(),
            FromDate = FromDate?.ToString(DateFormat, CultureInfo.InvariantCulture),
            ToDate = ToDate?.ToString(DateFormat, CultureInfo.InvariantCulture),
            NewsItems = NewsItems
                .Select(n => new NewsItemEntryDto
                {
                    Id = n.Id,
                    AvailableAt = UtcTimestamp.FormatCanonicalUtc(n.AvailableAtUtc),
                    ContentHash = n.ContentHash
                })
                .ToArray()
        };

        return JsonSerializer.Serialize(dto);
    }

    public static SnapshotManifest FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new FormatException("SnapshotManifest JSON cannot be null, empty, or whitespace.");
        }

        SnapshotManifestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<SnapshotManifestDto>(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"SnapshotManifest JSON is malformed: {ex.Message}", ex);
        }

        if (dto is null
            || string.IsNullOrWhiteSpace(dto.AsOf)
            || !dto.BarCount.HasValue
            || string.IsNullOrWhiteSpace(dto.ManifestSha256)
            || dto.NewsItems is null)
        {
            throw new FormatException(
                "SnapshotManifest JSON must contain 'as_of', 'bar_count', 'manifest_sha256', and non-null 'news_items'.");
        }

        var asOfUtc = UtcTimestamp.ParseExplicitOffsetUtc(dto.AsOf);
        DateTimeOffset? maxBarIngestedAtUtc = !string.IsNullOrWhiteSpace(dto.MaxBarIngestedAt)
            ? UtcTimestamp.ParseExplicitOffsetUtc(dto.MaxBarIngestedAt)
            : null;

        DateOnly? fromDate = null;
        if (!string.IsNullOrWhiteSpace(dto.FromDate))
        {
            if (!DateOnly.TryParseExact(dto.FromDate, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            {
                throw new FormatException($"SnapshotManifest 'from_date' value '{dto.FromDate}' must use format '{DateFormat}'.");
            }

            fromDate = parsedFrom;
        }

        DateOnly? toDate = null;
        if (!string.IsNullOrWhiteSpace(dto.ToDate))
        {
            if (!DateOnly.TryParseExact(dto.ToDate, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            {
                throw new FormatException($"SnapshotManifest 'to_date' value '{dto.ToDate}' must use format '{DateFormat}'.");
            }

            toDate = parsedTo;
        }

        var news = new NewsItemManifestEntry[dto.NewsItems.Length];
        for (var i = 0; i < dto.NewsItems.Length; i++)
        {
            var entry = dto.NewsItems[i]
                ?? throw new FormatException($"SnapshotManifest 'news_items[{i}]' cannot be null.");

            var availableAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(entry.AvailableAt ?? string.Empty);
            news[i] = new NewsItemManifestEntry(entry.Id ?? string.Empty, availableAtUtc, entry.ContentHash ?? string.Empty);
        }

        return new SnapshotManifest(
            asOfUtc,
            maxBarIngestedAtUtc,
            dto.BarCount.Value,
            dto.ManifestSha256,
            news,
            dto.Symbols,
            fromDate,
            toDate);
    }

    private static IReadOnlyList<string>? NormalizeOptionalSymbols(IEnumerable<string>? symbols)
    {
        if (symbols is null)
        {
            return null;
        }

        var normalized = symbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return normalized.Length == 0 ? null : Array.AsReadOnly(normalized);
    }

    private sealed class SnapshotManifestDto
    {
        [JsonPropertyName("as_of")]
        public string? AsOf { get; set; }

        [JsonPropertyName("max_bar_ingested_at")]
        public string? MaxBarIngestedAt { get; set; }

        [JsonPropertyName("bar_count")]
        public int? BarCount { get; set; }

        [JsonPropertyName("manifest_sha256")]
        public string? ManifestSha256 { get; set; }

        [JsonPropertyName("symbols")]
        public string[]? Symbols { get; set; }

        [JsonPropertyName("from_date")]
        public string? FromDate { get; set; }

        [JsonPropertyName("to_date")]
        public string? ToDate { get; set; }

        [JsonPropertyName("news_items")]
        public NewsItemEntryDto[]? NewsItems { get; set; }
    }

    private sealed class NewsItemEntryDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("available_at")]
        public string? AvailableAt { get; set; }

        [JsonPropertyName("content_hash")]
        public string? ContentHash { get; set; }
    }
}
