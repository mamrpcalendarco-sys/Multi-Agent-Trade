using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Exceptions;

namespace ResearchPlatform.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed append-only repository for market bars and news items with strict
/// point-in-time (<c>available_at &lt;= as_of</c>) revision retrieval and conflict detection.
/// </summary>
public sealed class SqlitePointInTimeDataRepository : IPointInTimeDataRepository
{
    private const string DateFormat = "yyyy-MM-dd";

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly TimeProvider _timeProvider;

    public SqlitePointInTimeDataRepository(SqliteConnectionFactory connectionFactory, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IngestionResult> IngestMarketBarsAsync(
        IReadOnlyList<MarketBar> bars,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0)
        {
            return new IngestionResult(0, 0);
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var ingestedAtText = UtcTimestamp.FormatCanonicalUtc(_timeProvider.GetUtcNow());
        var batchSeen = new Dictionary<InternalMarketBarKey, MarketBar>();
        var inserted = 0;
        var skipped = 0;

        foreach (var bar in bars)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(bar);

            var key = InternalMarketBarKey.From(bar);
            if (batchSeen.TryGetValue(key, out var batchExisting))
            {
                if (batchExisting.HasSameContentAs(bar))
                {
                    skipped++;
                    continue;
                }

                throw new IngestionConflictException(
                    $"Conflicting in-batch MarketBar revision for key ({bar.Symbol}, {bar.Date.ToString(DateFormat, CultureInfo.InvariantCulture)}, " +
                    $"{bar.Source}, {UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc)}).");
            }

            var dbExisting = await FindMarketBarAsync(connection, transaction, bar, ct).ConfigureAwait(false);
            if (dbExisting is not null)
            {
                if (dbExisting.HasSameContentAs(bar))
                {
                    batchSeen[key] = dbExisting;
                    skipped++;
                    continue;
                }

                throw new IngestionConflictException(
                    $"Conflicting MarketBar revision already stored for key ({bar.Symbol}, {bar.Date.ToString(DateFormat, CultureInfo.InvariantCulture)}, " +
                    $"{bar.Source}, {UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc)}).");
            }

            await InsertMarketBarAsync(connection, transaction, bar, ingestedAtText, ct).ConfigureAwait(false);
            batchSeen[key] = bar;
            inserted++;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new IngestionResult(inserted, skipped);
    }

    public async Task<IngestionResult> IngestNewsItemsAsync(
        IReadOnlyList<NewsItem> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return new IngestionResult(0, 0);
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var ingestedAtText = UtcTimestamp.FormatCanonicalUtc(_timeProvider.GetUtcNow());
        var batchSeen = new Dictionary<InternalNewsItemKey, NewsItem>();
        var inserted = 0;
        var skipped = 0;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(item);

            var key = InternalNewsItemKey.From(item);
            if (batchSeen.TryGetValue(key, out var batchExisting))
            {
                if (batchExisting.HasSameContentAs(item))
                {
                    skipped++;
                    continue;
                }

                throw new IngestionConflictException(
                    $"Conflicting in-batch NewsItem revision for key ({item.Id}, {UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc)}).");
            }

            var dbExisting = await FindNewsItemAsync(connection, transaction, item, ct).ConfigureAwait(false);
            if (dbExisting is not null)
            {
                if (dbExisting.HasSameContentAs(item))
                {
                    batchSeen[key] = dbExisting;
                    skipped++;
                    continue;
                }

                throw new IngestionConflictException(
                    $"Conflicting NewsItem revision already stored for key ({item.Id}, {UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc)}).");
            }

            await InsertNewsItemAsync(connection, transaction, item, ingestedAtText, ct).ConfigureAwait(false);
            batchSeen[key] = item;
            inserted++;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new IngestionResult(inserted, skipped);
    }

    public Task<IReadOnlyList<MarketBar>> GetMarketBarsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default) =>
        QueryMarketBarsAsync(asOfUtc, maxIngestedAtUtc: null, symbols, fromDate, toDate, ct);

    public Task<IReadOnlyList<MarketBar>> GetMarketBarsByWatermarkAsync(
        DateTimeOffset asOfUtc,
        DateTimeOffset? maxIngestedAtUtc = null,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default) =>
        QueryMarketBarsAsync(asOfUtc, maxIngestedAtUtc, symbols, fromDate, toDate, ct);

    private async Task<IReadOnlyList<MarketBar>> QueryMarketBarsAsync(
        DateTimeOffset asOfUtc,
        DateTimeOffset? maxIngestedAtUtc,
        IReadOnlyCollection<string>? symbols,
        DateOnly? fromDate,
        DateOnly? toDate,
        CancellationToken ct)
    {
        var normalizedAsOf = UtcTimestamp.NormalizeUtc(asOfUtc);
        var asOfText = UtcTimestamp.FormatCanonicalUtc(normalizedAsOf);

        string[]? normalizedSymbols = null;
        if (symbols is not null)
        {
            normalizedSymbols = symbols
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            if (normalizedSymbols.Length == 0)
            {
                return Array.Empty<MarketBar>();
            }
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var sql = new StringBuilder("""
            WITH ranked AS (
                SELECT
                    symbol,
                    date,
                    open,
                    high,
                    low,
                    close,
                    volume,
                    adjusted_close,
                    available_at,
                    source,
                    ingested_at,
                    ROW_NUMBER() OVER (
                        PARTITION BY symbol, date, source
                        ORDER BY available_at DESC
                    ) AS rn
                FROM market_bars
                WHERE available_at <= @as_of
            """);

        command.Parameters.AddWithValue("@as_of", asOfText);

        if (maxIngestedAtUtc.HasValue)
        {
            var normalizedMaxIngested = UtcTimestamp.NormalizeUtc(maxIngestedAtUtc.Value);
            sql.AppendLine();
            sql.Append("      AND ingested_at <= @max_ingested_at");
            command.Parameters.AddWithValue("@max_ingested_at", UtcTimestamp.FormatCanonicalUtc(normalizedMaxIngested));
        }

        if (normalizedSymbols is not null)
        {
            sql.AppendLine();
            sql.Append("      AND symbol IN (");
            for (var i = 0; i < normalizedSymbols.Length; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                var paramName = $"@sym{i}";
                sql.Append(paramName);
                command.Parameters.AddWithValue(paramName, normalizedSymbols[i]);
            }

            sql.Append(')');
        }

        if (fromDate.HasValue)
        {
            sql.AppendLine();
            sql.Append("      AND date >= @from_date");
            command.Parameters.AddWithValue("@from_date", fromDate.Value.ToString(DateFormat, CultureInfo.InvariantCulture));
        }

        if (toDate.HasValue)
        {
            sql.AppendLine();
            sql.Append("      AND date <= @to_date");
            command.Parameters.AddWithValue("@to_date", toDate.Value.ToString(DateFormat, CultureInfo.InvariantCulture));
        }

        sql.AppendLine();
        sql.Append("""
            )
            SELECT symbol, date, open, high, low, close, volume, adjusted_close, available_at, source, ingested_at
            FROM ranked
            WHERE rn = 1
            ORDER BY symbol ASC, date ASC, source ASC, available_at ASC;
            """);

        command.CommandText = sql.ToString();

        var results = new List<MarketBar>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var bar = ReadMarketBar(reader);
            if (bar.AvailableAtUtc > normalizedAsOf)
            {
                throw new PointInTimeViolationException(
                    $"MarketBar ({bar.Symbol}, {bar.Date.ToString(DateFormat, CultureInfo.InvariantCulture)}, {bar.Source}) " +
                    $"has available_at {UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc)} strictly after as_of {asOfText}.");
            }

            results.Add(bar);
        }

        return results;
    }

    public async Task<IReadOnlyList<NewsItem>> GetNewsItemsAsOfAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateTimeOffset? publishedFromUtc = null,
        CancellationToken ct = default)
    {
        var normalizedAsOf = UtcTimestamp.NormalizeUtc(asOfUtc);
        var asOfText = UtcTimestamp.FormatCanonicalUtc(normalizedAsOf);

        HashSet<string>? symbolFilter = null;
        if (symbols is not null)
        {
            symbolFilter = symbols
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal);

            if (symbolFilter.Count == 0)
            {
                return Array.Empty<NewsItem>();
            }
        }

        var normalizedPublishedFrom = publishedFromUtc.HasValue
            ? UtcTimestamp.NormalizeUtc(publishedFromUtc.Value)
            : (DateTimeOffset?)null;

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var sql = new StringBuilder("""
            WITH ranked AS (
                SELECT
                    id,
                    published_at,
                    available_at,
                    source,
                    symbols_json,
                    title,
                    content,
                    url,
                    content_hash,
                    ingested_at,
                    ROW_NUMBER() OVER (
                        PARTITION BY id
                        ORDER BY available_at DESC
                    ) AS rn
                FROM news_items
                WHERE available_at <= @as_of
            )
            SELECT id, published_at, available_at, source, symbols_json, title, content, url, content_hash, ingested_at
            FROM ranked
            WHERE rn = 1
            """);

        command.Parameters.AddWithValue("@as_of", asOfText);

        // Apply published_at filter after selecting the latest revision per id so a revision
        // cannot resurrect an older row from before the cutoff.
        if (normalizedPublishedFrom.HasValue)
        {
            sql.AppendLine();
            sql.Append("  AND published_at >= @published_from");
            command.Parameters.AddWithValue("@published_from", UtcTimestamp.FormatCanonicalUtc(normalizedPublishedFrom.Value));
        }

        sql.AppendLine();
        sql.Append("ORDER BY id ASC, available_at ASC;");
        command.CommandText = sql.ToString();

        var results = new List<NewsItem>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var item = ReadNewsItem(reader);
            if (item.AvailableAtUtc > normalizedAsOf)
            {
                throw new PointInTimeViolationException(
                    $"NewsItem '{item.Id}' has available_at {UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc)} " +
                    $"strictly after as_of {asOfText}.");
            }

            // Apply symbol filtering after selecting the latest revision per id so a revision
            // that removed a symbol cannot resurrect an older revision.
            if (symbolFilter is not null && !item.Symbols.Any(symbolFilter.Contains))
            {
                continue;
            }

            results.Add(item);
        }

        return results;
    }

    public async Task<IReadOnlyList<MarketBar>> GetMarketBarsByKeysAsync(
        IReadOnlyList<MarketBarKey> keys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return Array.Empty<MarketBar>();
        }

        var distinctKeys = keys
            .Select(k =>
            {
                ArgumentNullException.ThrowIfNull(k);
                return new InternalMarketBarKey(k.Symbol, k.Date, k.Source, k.AvailableAtUtc.UtcTicks);
            })
            .Distinct()
            .ToArray();

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT symbol, date, open, high, low, close, volume, adjusted_close, available_at, source, ingested_at
            FROM market_bars
            WHERE symbol = @symbol
              AND date = @date
              AND source = @source
              AND available_at = @available_at;
            """;

        var symbolParam = command.Parameters.Add("@symbol", SqliteType.Text);
        var dateParam = command.Parameters.Add("@date", SqliteType.Text);
        var sourceParam = command.Parameters.Add("@source", SqliteType.Text);
        var availableAtParam = command.Parameters.Add("@available_at", SqliteType.Text);

        var results = new List<MarketBar>(distinctKeys.Length);
        foreach (var key in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            symbolParam.Value = key.Symbol;
            dateParam.Value = key.Date.ToString(DateFormat, CultureInfo.InvariantCulture);
            sourceParam.Value = key.Source;
            availableAtParam.Value = UtcTimestamp.FormatCanonicalUtc(new DateTimeOffset(key.AvailableAtUtcTicks, TimeSpan.Zero));

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(ReadMarketBar(reader));
            }
        }

        results.Sort(static (a, b) =>
        {
            var cmp = string.Compare(a.Symbol, b.Symbol, StringComparison.Ordinal);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Date.CompareTo(b.Date);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = string.Compare(a.Source, b.Source, StringComparison.Ordinal);
            if (cmp != 0)
            {
                return cmp;
            }

            return a.AvailableAtUtc.UtcTicks.CompareTo(b.AvailableAtUtc.UtcTicks);
        });

        return results;
    }

    public async Task<IReadOnlyList<NewsItem>> GetNewsItemsByKeysAsync(
        IReadOnlyList<NewsItemKey> keys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return Array.Empty<NewsItem>();
        }

        var distinctKeys = keys
            .Select(k =>
            {
                ArgumentNullException.ThrowIfNull(k);
                return new InternalNewsItemKey(k.Id, k.AvailableAtUtc.UtcTicks);
            })
            .Distinct()
            .ToArray();

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, published_at, available_at, source, symbols_json, title, content, url, content_hash, ingested_at
            FROM news_items
            WHERE id = @id
              AND available_at = @available_at;
            """;

        var idParam = command.Parameters.Add("@id", SqliteType.Text);
        var availableAtParam = command.Parameters.Add("@available_at", SqliteType.Text);

        var results = new List<NewsItem>(distinctKeys.Length);
        foreach (var key in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            idParam.Value = key.Id;
            availableAtParam.Value = UtcTimestamp.FormatCanonicalUtc(new DateTimeOffset(key.AvailableAtUtcTicks, TimeSpan.Zero));

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(ReadNewsItem(reader));
            }
        }

        results.Sort(static (a, b) =>
        {
            var cmp = string.Compare(a.Id, b.Id, StringComparison.Ordinal);
            if (cmp != 0)
            {
                return cmp;
            }

            return a.AvailableAtUtc.UtcTicks.CompareTo(b.AvailableAtUtc.UtcTicks);
        });

        return results;
    }

    private static async Task<MarketBar?> FindMarketBarAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MarketBar bar,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT symbol, date, open, high, low, close, volume, adjusted_close, available_at, source, ingested_at
            FROM market_bars
            WHERE symbol = @symbol
              AND date = @date
              AND source = @source
              AND available_at = @available_at;
            """;
        command.Parameters.AddWithValue("@symbol", bar.Symbol);
        command.Parameters.AddWithValue("@date", bar.Date.ToString(DateFormat, CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@source", bar.Source);
        command.Parameters.AddWithValue("@available_at", UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadMarketBar(reader);
    }

    private static async Task InsertMarketBarAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MarketBar bar,
        string ingestedAtText,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO market_bars (
                symbol, date, open, high, low, close, volume, adjusted_close, available_at, source, ingested_at
            )
            VALUES (
                @symbol, @date, @open, @high, @low, @close, @volume, @adjusted_close, @available_at, @source, @ingested_at
            );
            """;
        command.Parameters.AddWithValue("@symbol", bar.Symbol);
        command.Parameters.AddWithValue("@date", bar.Date.ToString(DateFormat, CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@open", bar.Open.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@high", bar.High.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@low", bar.Low.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@close", bar.Close.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@volume", bar.Volume);
        command.Parameters.AddWithValue("@adjusted_close", bar.AdjustedClose.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@available_at", UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc));
        command.Parameters.AddWithValue("@source", bar.Source);
        command.Parameters.AddWithValue("@ingested_at", ingestedAtText);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<NewsItem?> FindNewsItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NewsItem item,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, published_at, available_at, source, symbols_json, title, content, url, content_hash, ingested_at
            FROM news_items
            WHERE id = @id
              AND available_at = @available_at;
            """;
        command.Parameters.AddWithValue("@id", item.Id);
        command.Parameters.AddWithValue("@available_at", UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadNewsItem(reader);
    }

    private static async Task InsertNewsItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NewsItem item,
        string ingestedAtText,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO news_items (
                id, published_at, available_at, source, symbols_json, title, content, url, content_hash, ingested_at
            )
            VALUES (
                @id, @published_at, @available_at, @source, @symbols_json, @title, @content, @url, @content_hash, @ingested_at
            );
            """;
        command.Parameters.AddWithValue("@id", item.Id);
        command.Parameters.AddWithValue("@published_at", UtcTimestamp.FormatCanonicalUtc(item.PublishedAtUtc));
        command.Parameters.AddWithValue("@available_at", UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc));
        command.Parameters.AddWithValue("@source", item.Source);
        command.Parameters.AddWithValue("@symbols_json", JsonSerializer.Serialize(item.Symbols));
        command.Parameters.AddWithValue("@title", item.Title);
        command.Parameters.AddWithValue("@content", item.Content);
        command.Parameters.AddWithValue("@url", (object?)item.Url ?? DBNull.Value);
        command.Parameters.AddWithValue("@content_hash", item.ContentHash);
        command.Parameters.AddWithValue("@ingested_at", ingestedAtText);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static MarketBar ReadMarketBar(SqliteDataReader reader)
    {
        var symbol = reader.GetString(0);
        var date = DateOnly.ParseExact(reader.GetString(1), DateFormat, CultureInfo.InvariantCulture);
        var open = decimal.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        var high = decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
        var low = decimal.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
        var close = decimal.Parse(reader.GetString(5), CultureInfo.InvariantCulture);
        var volume = reader.GetInt64(6);
        var adjustedClose = decimal.Parse(reader.GetString(7), CultureInfo.InvariantCulture);
        var availableAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(reader.GetString(8));
        var source = reader.GetString(9);
        var ingestedAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(reader.GetString(10));

        return new MarketBar(symbol, date, open, high, low, close, volume, adjustedClose, availableAtUtc, source, ingestedAtUtc);
    }

    private static NewsItem ReadNewsItem(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var publishedAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(reader.GetString(1));
        var availableAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(reader.GetString(2));
        var source = reader.GetString(3);
        var symbolsJson = reader.GetString(4);
        var symbols = JsonSerializer.Deserialize<string[]>(symbolsJson)
            ?? throw new InvalidOperationException($"NewsItem '{id}' has null symbols_json in database.");
        var title = reader.GetString(5);
        var content = reader.GetString(6);
        var url = reader.IsDBNull(7) ? null : reader.GetString(7);
        var storedHash = reader.GetString(8);
        var ingestedAtUtc = UtcTimestamp.ParseExplicitOffsetUtc(reader.GetString(9));

        var item = new NewsItem(id, publishedAtUtc, availableAtUtc, source, symbols, title, content, url, ingestedAtUtc);

        if (!string.Equals(storedHash, item.ContentHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"NewsItem '{item.Id}' at available_at {UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc)} " +
                $"failed content_hash integrity verification (stored '{storedHash}', computed '{item.ContentHash}').");
        }

        return item;
    }

    private readonly record struct InternalMarketBarKey(string Symbol, DateOnly Date, string Source, long AvailableAtUtcTicks)
    {
        public static InternalMarketBarKey From(MarketBar bar) =>
            new(bar.Symbol, bar.Date, bar.Source, bar.AvailableAtUtc.UtcTicks);
    }

    private readonly record struct InternalNewsItemKey(string Id, long AvailableAtUtcTicks)
    {
        public static InternalNewsItemKey From(NewsItem item) =>
            new(item.Id, item.AvailableAtUtc.UtcTicks);
    }
}
