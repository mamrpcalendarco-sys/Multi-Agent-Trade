using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Application.Services;

/// <summary>
/// Freezes point-in-time snapshots, records append-only decision runs and signals,
/// and reconstructs historical decisions to verify snapshot hash reproducibility.
/// </summary>
public sealed class DecisionLogService
{
    private readonly IPointInTimeDataRepository _dataRepository;
    private readonly IDecisionLogRepository _decisionLogRepository;
    private readonly TimeProvider _timeProvider;

    public DecisionLogService(
        IPointInTimeDataRepository dataRepository,
        IDecisionLogRepository decisionLogRepository,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataRepository);
        ArgumentNullException.ThrowIfNull(decisionLogRepository);

        _dataRepository = dataRepository;
        _decisionLogRepository = decisionLogRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<PointInTimeSnapshot> FreezeSnapshotAsync(
        DateTimeOffset asOfUtc,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        DateTimeOffset? newsPublishedFromUtc = null,
        CancellationToken ct = default)
    {
        var normalizedAsOfUtc = UtcTimestamp.NormalizeUtc(asOfUtc);
        var normalizedPublishedFromUtc = newsPublishedFromUtc.HasValue
            ? UtcTimestamp.NormalizeUtc(newsPublishedFromUtc.Value)
            : (DateTimeOffset?)null;
        var normalizedSymbols = NormalizeSymbols(symbols);

        var bars = await _dataRepository
            .GetMarketBarsAsOfAsync(normalizedAsOfUtc, normalizedSymbols, fromDate, toDate, ct)
            .ConfigureAwait(false);

        var news = await _dataRepository
            .GetNewsItemsAsOfAsync(normalizedAsOfUtc, normalizedSymbols, normalizedPublishedFromUtc, ct)
            .ConfigureAwait(false);

        return new PointInTimeSnapshot(normalizedAsOfUtc, bars, news, normalizedSymbols, fromDate, toDate);
    }

    public async Task<(DecisionRun Run, PointInTimeSnapshot Snapshot)> StartDecisionRunAsync(
        DateTimeOffset asOfUtc,
        string codeVersion,
        string configVersion,
        string portfolioSnapshotJson,
        IReadOnlyCollection<string>? symbols = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        DateTimeOffset? newsPublishedFromUtc = null,
        CancellationToken ct = default)
    {
        var snapshot = await FreezeSnapshotAsync(
                asOfUtc,
                symbols,
                fromDate,
                toDate,
                newsPublishedFromUtc,
                ct)
            .ConfigureAwait(false);

        var createdAtUtc = UtcTimestamp.NormalizeUtc(_timeProvider.GetUtcNow());
        var run = new DecisionRun(
            runId: Guid.NewGuid(),
            asOfUtc: snapshot.AsOfUtc,
            codeVersion: codeVersion,
            configVersion: configVersion,
            portfolioSnapshotJson: portfolioSnapshotJson,
            inputSnapshotHash: snapshot.SnapshotHash,
            inputSnapshotManifest: snapshot.Manifest,
            createdAtUtc: createdAtUtc);

        await _decisionLogRepository.AppendDecisionRunAsync(run, ct).ConfigureAwait(false);
        return (run, snapshot);
    }

    public async Task RecordSignalAsync(SignalRecord signal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(signal);

        var run = await _decisionLogRepository.GetDecisionRunAsync(signal.RunId, ct).ConfigureAwait(false);
        if (run is null)
        {
            throw new InvalidOperationException($"Decision run '{signal.RunId}' does not exist.");
        }

        await _decisionLogRepository.AppendSignalAsync(signal, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reconstructs a historical decision strictly from its persisted <see cref="SnapshotManifest"/>
    /// (exact record keys and content hashes) without any caller-supplied query filters.
    /// </summary>
    public async Task<ReconstructedDecision> ReconstructDecisionAsync(
        Guid runId,
        CancellationToken ct = default)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("RunId cannot be empty.", nameof(runId));
        }

        var run = await _decisionLogRepository.GetDecisionRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
        {
            throw new InvalidOperationException($"Decision run '{runId}' does not exist.");
        }

        var signals = await _decisionLogRepository.GetSignalsForRunAsync(runId, ct).ConfigureAwait(false);
        var manifest = run.InputSnapshotManifest;

        IReadOnlyList<MarketBar> bars;
        if (manifest.BarCount == 0)
        {
            bars = Array.Empty<MarketBar>();
        }
        else
        {
            bars = await _dataRepository
                .GetMarketBarsByWatermarkAsync(
                    manifest.AsOfUtc,
                    manifest.MaxBarIngestedAtUtc,
                    manifest.Symbols,
                    manifest.FromDate,
                    manifest.ToDate,
                    ct)
                .ConfigureAwait(false);
        }

        var newsKeys = manifest.NewsItems.Select(e => e.ToKey()).ToArray();
        var news = await _dataRepository.GetNewsItemsByKeysAsync(newsKeys, ct).ConfigureAwait(false);

        var snapshot = new PointInTimeSnapshot(
            run.AsOfUtc,
            bars,
            news,
            manifest.Symbols,
            manifest.FromDate,
            manifest.ToDate);

        var barsCountMatch = snapshot.MarketBars.Count == manifest.BarCount;
        var barsHashMatch = string.Equals(
            ContentHash.ComputeBarManifestHash(snapshot.MarketBars),
            manifest.ManifestSha256,
            StringComparison.Ordinal);
        var barsMatch = barsCountMatch && barsHashMatch;

        var newsMatch = snapshot.NewsItems.Count == manifest.NewsItems.Count;
        if (newsMatch)
        {
            for (var i = 0; i < manifest.NewsItems.Count; i++)
            {
                var actual = snapshot.NewsItems[i];
                var expected = manifest.NewsItems[i];
                if (!string.Equals(actual.Id, expected.Id, StringComparison.Ordinal)
                    || actual.AvailableAtUtc.UtcTicks != expected.AvailableAtUtc.UtcTicks
                    || !string.Equals(actual.ContentHash, expected.ContentHash, StringComparison.Ordinal))
                {
                    newsMatch = false;
                    break;
                }
            }
        }

        var snapshotHashMatch = string.Equals(snapshot.SnapshotHash, run.InputSnapshotHash, StringComparison.Ordinal);
        var isHashMatch = barsMatch && newsMatch && snapshotHashMatch;

        return new ReconstructedDecision(run, snapshot, signals, isHashMatch);
    }

    private static IReadOnlyCollection<string>? NormalizeSymbols(IReadOnlyCollection<string>? symbols)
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
}
