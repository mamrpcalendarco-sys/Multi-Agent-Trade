using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Exceptions;

namespace ResearchPlatform.Domain.Entities;

/// <summary>
/// Append-only record identifying a decision run, the frozen point-in-time snapshot hash,
/// and the full snapshot manifest (record keys and content hashes) it consumed.
/// </summary>
public sealed class DecisionRun
{
    public Guid RunId { get; }
    public DateTimeOffset AsOfUtc { get; }
    public string CodeVersion { get; }
    public string ConfigVersion { get; }
    public string PortfolioSnapshotJson { get; }
    public string InputSnapshotHash { get; }
    public SnapshotManifest InputSnapshotManifest { get; }
    public string InputSnapshotManifestJson { get; }
    public DateTimeOffset CreatedAtUtc { get; }

    public DecisionRun(
        Guid runId,
        DateTimeOffset asOfUtc,
        string codeVersion,
        string configVersion,
        string portfolioSnapshotJson,
        string inputSnapshotHash,
        SnapshotManifest inputSnapshotManifest,
        DateTimeOffset createdAtUtc)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("RunId cannot be empty.", nameof(runId));
        }

        if (string.IsNullOrWhiteSpace(codeVersion))
        {
            throw new ArgumentException("CodeVersion cannot be null, empty, or whitespace.", nameof(codeVersion));
        }

        if (string.IsNullOrWhiteSpace(configVersion))
        {
            throw new ArgumentException("ConfigVersion cannot be null, empty, or whitespace.", nameof(configVersion));
        }

        if (string.IsNullOrWhiteSpace(portfolioSnapshotJson))
        {
            throw new ArgumentException(
                "PortfolioSnapshotJson cannot be null, empty, or whitespace.",
                nameof(portfolioSnapshotJson));
        }

        if (string.IsNullOrWhiteSpace(inputSnapshotHash))
        {
            throw new ArgumentException(
                "InputSnapshotHash cannot be null, empty, or whitespace.",
                nameof(inputSnapshotHash));
        }

        ArgumentNullException.ThrowIfNull(inputSnapshotManifest);

        var normalizedHash = inputSnapshotHash.Trim();
        if (!ContentHash.IsValidSha256Hex(normalizedHash))
        {
            throw new ArgumentException(
                $"InputSnapshotHash must be a {ContentHash.Sha256HexLength}-character lowercase hex SHA-256 digest.",
                nameof(inputSnapshotHash));
        }

        var normalizedAsOfUtc = UtcTimestamp.NormalizeUtc(asOfUtc);

        if (inputSnapshotManifest.AsOfUtc > normalizedAsOfUtc)
        {
            throw new PointInTimeViolationException(
                $"DecisionRun manifest has as_of={UtcTimestamp.FormatCanonicalUtc(inputSnapshotManifest.AsOfUtc)} " +
                $"strictly after run as_of={UtcTimestamp.FormatCanonicalUtc(normalizedAsOfUtc)}.");
        }

        foreach (var newsEntry in inputSnapshotManifest.NewsItems)
        {
            if (newsEntry.AvailableAtUtc > normalizedAsOfUtc)
            {
                throw new PointInTimeViolationException(
                    $"DecisionRun manifest NewsItem '{newsEntry.Id}' has " +
                    $"available_at={UtcTimestamp.FormatCanonicalUtc(newsEntry.AvailableAtUtc)} " +
                    $"strictly after as_of={UtcTimestamp.FormatCanonicalUtc(normalizedAsOfUtc)}.");
            }
        }

        RunId = runId;
        AsOfUtc = normalizedAsOfUtc;
        CodeVersion = codeVersion.Trim();
        ConfigVersion = configVersion.Trim();
        PortfolioSnapshotJson = portfolioSnapshotJson;
        InputSnapshotHash = normalizedHash;
        InputSnapshotManifest = inputSnapshotManifest;
        InputSnapshotManifestJson = inputSnapshotManifest.ToCanonicalJson();
        CreatedAtUtc = UtcTimestamp.NormalizeUtc(createdAtUtc);
    }
}
