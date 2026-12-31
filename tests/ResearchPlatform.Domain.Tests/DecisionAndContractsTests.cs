using System.Text.Json;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Exceptions;

namespace ResearchPlatform.Domain.Tests;

public sealed class DecisionAndContractsTests
{
    private static readonly DateTimeOffset AsOfUtc = new(2026, 1, 6, 22, 0, 0, TimeSpan.Zero);
    private static readonly string ValidHash = ContentHash.ComputeSha256Hex("snapshot");

    [Fact]
    public void DecisionRun_ValidatesAndNormalizesFields()
    {
        var runId = Guid.NewGuid();
        var manifest = new SnapshotManifest(AsOfUtc, AsOfUtc.AddMinutes(-1), 1, ValidHash, [], ["aapl"]);
        var run = new DecisionRun(
            runId,
            new DateTimeOffset(2026, 1, 6, 17, 0, 0, TimeSpan.FromHours(-5)),
            " v1.0 ",
            " cfg-1 ",
            "{\"cash\":10000}",
            $" {ValidHash} ",
            manifest,
            new DateTimeOffset(2026, 1, 7, 3, 30, 0, TimeSpan.FromMinutes(330)));

        Assert.Equal(runId, run.RunId);
        Assert.Equal(TimeSpan.Zero, run.AsOfUtc.Offset);
        Assert.Equal(AsOfUtc.UtcTicks, run.AsOfUtc.UtcTicks);
        Assert.Equal("v1.0", run.CodeVersion);
        Assert.Equal("cfg-1", run.ConfigVersion);
        Assert.Equal(ValidHash, run.InputSnapshotHash);
        Assert.Same(manifest, run.InputSnapshotManifest);
        Assert.Equal(manifest.ToCanonicalJson(), run.InputSnapshotManifestJson);
        Assert.Equal(TimeSpan.Zero, run.CreatedAtUtc.Offset);
    }

    [Fact]
    public void DecisionRun_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.Empty, AsOfUtc, "v1", "c1", "{}", ValidHash, SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, " ", "c1", "{}", ValidHash, SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "", "{}", ValidHash, SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "   ", ValidHash, SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", "", SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", "not-a-hash", SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", ValidHash.ToUpperInvariant(), SnapshotManifest.Empty, AsOfUtc));
        Assert.Throws<ArgumentNullException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", ValidHash, null!, AsOfUtc));

        var futureBarManifest = new SnapshotManifest(
            AsOfUtc.AddTicks(1),
            null,
            1,
            ValidHash,
            []);
        Assert.Throws<PointInTimeViolationException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", ValidHash, futureBarManifest, AsOfUtc));

        var futureNewsManifest = new SnapshotManifest(
            AsOfUtc,
            null,
            0,
            ValidHash,
            [new NewsItemManifestEntry("news-1", AsOfUtc.AddTicks(1), ValidHash)]);
        Assert.Throws<PointInTimeViolationException>(() =>
            new DecisionRun(Guid.NewGuid(), AsOfUtc, "v1", "c1", "{}", ValidHash, futureNewsManifest, AsOfUtc));
    }

    [Fact]
    public void SignalRecord_PreservesRawOutputVerbatimAndNormalizesTimestamp()
    {
        var raw = "  {\n  \"stance\": \"bullish\"  }\n";
        var record = new SignalRecord(
            Guid.NewGuid(),
            Guid.NewGuid(),
            SignalType.Llm,
            "{\"stance\":\"bullish\"}",
            raw,
            " prompt-v1 ",
            0m,
            new DateTimeOffset(2026, 1, 6, 17, 0, 0, TimeSpan.FromHours(-5)));

        Assert.Equal(raw, record.RawOutput);
        Assert.Equal("prompt-v1", record.Version);
        Assert.Equal(0m, record.CostUsd);
        Assert.Equal(TimeSpan.Zero, record.CreatedAtUtc.Offset);
        Assert.Equal(AsOfUtc.UtcTicks, record.CreatedAtUtc.UtcTicks);
    }

    [Fact]
    public void SignalRecord_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentException>(() =>
            new SignalRecord(Guid.Empty, Guid.NewGuid(), SignalType.Quant, "{}", null, "v1", 0m, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new SignalRecord(Guid.NewGuid(), Guid.Empty, SignalType.Quant, "{}", null, "v1", 0m, AsOfUtc));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SignalRecord(Guid.NewGuid(), Guid.NewGuid(), (SignalType)99, "{}", null, "v1", 0m, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new SignalRecord(Guid.NewGuid(), Guid.NewGuid(), SignalType.Quant, " ", null, "v1", 0m, AsOfUtc));
        Assert.Throws<ArgumentException>(() =>
            new SignalRecord(Guid.NewGuid(), Guid.NewGuid(), SignalType.Quant, "{}", null, "", 0m, AsOfUtc));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SignalRecord(Guid.NewGuid(), Guid.NewGuid(), SignalType.Llm, "{}", null, "v1", -0.0001m, AsOfUtc));
    }

    [Fact]
    public void QuantSignal_SerializesWithTddSnakeCasePropertyNames()
    {
        var runId = Guid.NewGuid();
        var signal = new QuantSignal(
            RunId: runId,
            Symbol: "AAPL",
            AsOf: "2026-01-06T22:00:00.0000000Z",
            Action: "BUY",
            Score: 0.72,
            HorizonDays: 20,
            StrategyVersion: "momentum-v1");

        var json = JsonSerializer.Serialize(signal);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var propertyNames = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            ["action", "as_of", "horizon_days", "run_id", "score", "strategy_version", "symbol"],
            propertyNames);

        var roundTripped = JsonSerializer.Deserialize<QuantSignal>(json);
        Assert.Equal(signal, roundTripped);
    }

    [Fact]
    public void LlmAssessment_SerializesWithTddSnakeCasePropertyNames()
    {
        var runId = Guid.NewGuid();
        var assessment = new LlmAssessment(
            RunId: runId,
            Symbol: "MSFT",
            AsOf: "2026-01-06T22:00:00.0000000Z",
            Stance: "BULLISH",
            Reasons: ["Strong cloud growth", "Margin expansion"],
            SourceIds: ["news-1", "news-2"],
            Model: "gpt-test",
            PromptVersion: "news-risk-v1",
            CostUsd: 0.0123m,
            Status: "OK",
            EndpointHost: "127.0.0.1:8000",
            InputUsdPer1M: 0.5m,
            OutputUsdPer1M: 1.5m);

        var json = JsonSerializer.Serialize(assessment);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var propertyNames = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            [
                "as_of",
                "cost_usd",
                "endpoint_host",
                "input_usd_per_1m",
                "model",
                "output_usd_per_1m",
                "prompt_version",
                "reasons",
                "run_id",
                "source_ids",
                "stance",
                "status",
                "symbol"
            ],
            propertyNames);

        var roundTripped = JsonSerializer.Deserialize<LlmAssessment>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(assessment.RunId, roundTripped.RunId);
        Assert.Equal(assessment.Symbol, roundTripped.Symbol);
        Assert.Equal(assessment.AsOf, roundTripped.AsOf);
        Assert.Equal(assessment.Stance, roundTripped.Stance);
        Assert.Equal(assessment.Reasons, roundTripped.Reasons);
        Assert.Equal(assessment.SourceIds, roundTripped.SourceIds);
        Assert.Equal(assessment.Model, roundTripped.Model);
        Assert.Equal(assessment.PromptVersion, roundTripped.PromptVersion);
        Assert.Equal(assessment.CostUsd, roundTripped.CostUsd);
        Assert.Equal(assessment.Status, roundTripped.Status);
        Assert.Equal(assessment.EndpointHost, roundTripped.EndpointHost);
        Assert.Equal(assessment.InputUsdPer1M, roundTripped.InputUsdPer1M);
        Assert.Equal(assessment.OutputUsdPer1M, roundTripped.OutputUsdPer1M);
    }

    [Fact]
    public void DomainExceptions_PreserveMessagesAndInnerExceptions()
    {
        var inner = new FormatException("bad");

        Assert.Equal("ts", new InvalidTimestampException("ts").Message);
        Assert.Same(inner, new InvalidTimestampException("ts", inner).InnerException);

        Assert.Equal("conflict", new IngestionConflictException("conflict").Message);
        Assert.Same(inner, new IngestionConflictException("conflict", inner).InnerException);

        Assert.Equal("pit", new PointInTimeViolationException("pit").Message);
        Assert.Same(inner, new PointInTimeViolationException("pit", inner).InnerException);
    }
}
