using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Domain.Common;

/// <summary>
/// Deterministic SHA-256 content hashing helpers using unambiguous length-prefixed UTF-8 encoding.
/// </summary>
public static class ContentHash
{
    public const int Sha256HexLength = 64;
    private const string MarketBarDomainTag = "MarketBar:v1";
    private const string NewsItemDomainTag = "NewsItem:v1";
    private const string SnapshotDomainTag = "PointInTimeSnapshot:v1";
    private const string MarketBarManifestDomainTag = "MarketBarManifest:v1";
    private const string DecimalCanonicalFormat = "0.#############################";

    /// <summary>
    /// Computes the lowercase 64-character SHA-256 hex digest of UTF-8 encoded <paramref name="canonicalInput"/>.
    /// </summary>
    public static string ComputeSha256Hex(string canonicalInput)
    {
        ArgumentNullException.ThrowIfNull(canonicalInput);
        var bytes = Encoding.UTF8.GetBytes(canonicalInput);
        return ComputeSha256Hex(bytes);
    }

    /// <summary>
    /// Computes the lowercase 64-character SHA-256 hex digest of <paramref name="utf8Bytes"/>.
    /// </summary>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> utf8Bytes)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8Bytes, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="value"/> is a 64-character lowercase hexadecimal string.
    /// </summary>
    public static bool IsValidSha256Hex(string? value)
    {
        if (value is null || value.Length != Sha256HexLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes the canonical SHA-256 content hash for a <see cref="MarketBar"/> over normalized fields.
    /// Storage metadata such as <c>ingested_at</c> is excluded.
    /// </summary>
    public static string ComputeMarketBarHash(
        string symbol,
        DateOnly date,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume,
        decimal adjustedClose,
        DateTimeOffset availableAtUtc,
        string source)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(source);

        var writer = new ArrayBufferWriter<byte>(256);
        WriteString(writer, MarketBarDomainTag);
        WriteString(writer, symbol.Trim().ToUpperInvariant());
        WriteString(writer, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        WriteString(writer, FormatDecimal(open));
        WriteString(writer, FormatDecimal(high));
        WriteString(writer, FormatDecimal(low));
        WriteString(writer, FormatDecimal(close));
        WriteInt64(writer, volume);
        WriteString(writer, FormatDecimal(adjustedClose));
        WriteString(writer, UtcTimestamp.FormatCanonicalUtc(availableAtUtc));
        WriteString(writer, source.Trim());

        return ComputeSha256Hex(writer.WrittenSpan);
    }

    /// <summary>
    /// Computes the canonical SHA-256 content hash for a <see cref="NewsItem"/> over normalized fields.
    /// </summary>
    public static string ComputeNewsItemHash(
        string id,
        DateTimeOffset publishedAtUtc,
        DateTimeOffset availableAtUtc,
        string source,
        IReadOnlyList<string> symbols,
        string title,
        string content,
        string? url)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(content);

        var normalizedSymbols = NormalizeSymbols(symbols);
        var normalizedUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();

        var writer = new ArrayBufferWriter<byte>(256);
        WriteString(writer, NewsItemDomainTag);
        WriteString(writer, id.Trim());
        WriteString(writer, UtcTimestamp.FormatCanonicalUtc(publishedAtUtc));
        WriteString(writer, UtcTimestamp.FormatCanonicalUtc(availableAtUtc));
        WriteString(writer, source.Trim());
        WriteInt32(writer, normalizedSymbols.Count);
        foreach (var symbol in normalizedSymbols)
        {
            WriteString(writer, symbol);
        }

        WriteString(writer, title.Trim());
        WriteString(writer, content.Trim());
        WriteNullableString(writer, normalizedUrl);

        return ComputeSha256Hex(writer.WrittenSpan);
    }

    /// <summary>
    /// Computes the canonical SHA-256 digest over a deterministically ordered sequence of
    /// <see cref="MarketBar"/> keys and content hashes for compact watermark manifest verification.
    /// </summary>
    public static string ComputeBarManifestHash(IReadOnlyList<MarketBar> sortedBars)
    {
        ArgumentNullException.ThrowIfNull(sortedBars);

        var writer = new ArrayBufferWriter<byte>(256);
        WriteString(writer, MarketBarManifestDomainTag);
        WriteInt32(writer, sortedBars.Count);
        foreach (var bar in sortedBars)
        {
            ArgumentNullException.ThrowIfNull(bar);
            WriteString(writer, bar.Symbol);
            WriteString(writer, bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            WriteString(writer, bar.Source);
            WriteString(writer, UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc));
            WriteString(writer, bar.ContentHash);
        }

        return ComputeSha256Hex(writer.WrittenSpan);
    }

    /// <summary>
    /// Computes the canonical SHA-256 snapshot hash over a point-in-time cutoff and
    /// deterministically ordered market bars and news items.
    /// </summary>
    public static string ComputeSnapshotHash(
        DateTimeOffset asOfUtc,
        IReadOnlyList<MarketBar> sortedBars,
        IReadOnlyList<NewsItem> sortedNewsItems)
    {
        ArgumentNullException.ThrowIfNull(sortedBars);
        ArgumentNullException.ThrowIfNull(sortedNewsItems);

        var writer = new ArrayBufferWriter<byte>(512);
        WriteString(writer, SnapshotDomainTag);
        WriteString(writer, UtcTimestamp.FormatCanonicalUtc(asOfUtc));

        WriteInt32(writer, sortedBars.Count);
        foreach (var bar in sortedBars)
        {
            ArgumentNullException.ThrowIfNull(bar);
            WriteString(writer, bar.Symbol);
            WriteString(writer, bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            WriteString(writer, FormatDecimal(bar.Open));
            WriteString(writer, FormatDecimal(bar.High));
            WriteString(writer, FormatDecimal(bar.Low));
            WriteString(writer, FormatDecimal(bar.Close));
            WriteInt64(writer, bar.Volume);
            WriteString(writer, FormatDecimal(bar.AdjustedClose));
            WriteString(writer, UtcTimestamp.FormatCanonicalUtc(bar.AvailableAtUtc));
            WriteString(writer, bar.Source);
        }

        WriteInt32(writer, sortedNewsItems.Count);
        foreach (var item in sortedNewsItems)
        {
            ArgumentNullException.ThrowIfNull(item);
            WriteString(writer, item.Id);
            WriteString(writer, UtcTimestamp.FormatCanonicalUtc(item.PublishedAtUtc));
            WriteString(writer, UtcTimestamp.FormatCanonicalUtc(item.AvailableAtUtc));
            WriteString(writer, item.Source);
            WriteInt32(writer, item.Symbols.Count);
            foreach (var symbol in item.Symbols)
            {
                WriteString(writer, symbol);
            }

            WriteString(writer, item.Title);
            WriteString(writer, item.Content);
            WriteNullableString(writer, item.Url);
            WriteString(writer, item.ContentHash);
        }

        return ComputeSha256Hex(writer.WrittenSpan);
    }

    internal static IReadOnlyList<string> NormalizeSymbols(IEnumerable<string>? symbols)
    {
        if (symbols is null)
        {
            return Array.Empty<string>();
        }

        var normalized = symbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return Array.AsReadOnly(normalized);
    }

    private static string FormatDecimal(decimal value)
    {
        if (value == 0m)
        {
            return "0";
        }

        return value.ToString(DecimalCanonicalFormat, CultureInfo.InvariantCulture);
    }

    private static void WriteInt32(IBufferWriter<byte> writer, int value)
    {
        var span = writer.GetSpan(sizeof(int));
        BinaryPrimitives.WriteInt32BigEndian(span, value);
        writer.Advance(sizeof(int));
    }

    private static void WriteInt64(IBufferWriter<byte> writer, long value)
    {
        var span = writer.GetSpan(sizeof(long));
        BinaryPrimitives.WriteInt64BigEndian(span, value);
        writer.Advance(sizeof(long));
    }

    private static void WriteString(IBufferWriter<byte> writer, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(writer, byteCount);
        var span = writer.GetSpan(byteCount);
        var written = Encoding.UTF8.GetBytes(value, span);
        writer.Advance(written);
    }

    private static void WriteNullableString(IBufferWriter<byte> writer, string? value)
    {
        if (value is null)
        {
            WriteInt32(writer, -1);
            return;
        }

        WriteString(writer, value);
    }
}
