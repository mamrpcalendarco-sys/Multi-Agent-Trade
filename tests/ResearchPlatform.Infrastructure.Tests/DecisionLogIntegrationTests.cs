using Microsoft.Data.Sqlite;
using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Infrastructure.Tests;

public sealed class DecisionLogIntegrationTests
{
    private static readonly DateTimeOffset T1 = new(2026, 1, 6, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = new(2026, 1, 7, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReconstructDecisionAsync_MatchesHashAndPreservesVerbatimRawOutputAfterFutureIngests()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        var initialBar = new MarketBar("SPY", new DateOnly(2026, 1, 5), 586m, 589m, 585m, 588.50m, 1000, 588.50m, T1.AddDays(-1), "src");
        var initialNews = new NewsItem("news-1", T1.AddHours(-2), T1.AddHours(-1), "wire", ["SPY"], "Initial", "Body");
        await db.DataRepository.IngestMarketBarsAsync([initialBar]);
        await db.DataRepository.IngestNewsItemsAsync([initialNews]);

        var (run, originalSnapshot) = await db.DecisionLogService.StartDecisionRunAsync(
            T1,
            codeVersion: "git:sha123",
            configVersion: "cfg-v1",
            portfolioSnapshotJson: "{\"cash\":100000}");

        var quantSignal = new SignalRecord(
            Guid.NewGuid(),
            run.RunId,
            SignalType.Quant,
            "{\"action\":\"BUY\",\"score\":0.8}",
            rawOutput: null,
            version: "momentum-v1",
            costUsd: 0m,
            createdAtUtc: T1.AddSeconds(5));

        const string rawLlmOutput = "  ```json\n  {\n    \"stance\": \"BULLISH\",\n    \"reasons\": [\"macro\"]\n  }\n  ```\n";
        var llmSignal = new SignalRecord(
            Guid.NewGuid(),
            run.RunId,
            SignalType.Llm,
            "{\"stance\":\"BULLISH\"}",
            rawOutput: rawLlmOutput,
            version: "news-risk-v1",
            costUsd: 0.0042m,
            createdAtUtc: T1.AddSeconds(10));

        await db.DecisionLogService.RecordSignalAsync(quantSignal);
        await db.DecisionLogService.RecordSignalAsync(llmSignal);

        // Ingest future bars, future news, and revisions to earlier rows with available_at > T1.
        var revisedBar = new MarketBar("SPY", new DateOnly(2026, 1, 5), 586m, 589m, 585m, 588.99m, 1100, 588.99m, T2, "src");
        var futureBar = new MarketBar("TLT", new DateOnly(2026, 1, 6), 88m, 89m, 87m, 88.5m, 500, 88.5m, T2, "src");
        var revisedNews = new NewsItem("news-1", T1.AddHours(-2), T2, "wire", ["SPY"], "Revised", "Updated body");
        var futureNews = new NewsItem("news-2", T1.AddMinutes(-30), T2, "wire", ["TLT"], "Future", "Late body");

        await db.DataRepository.IngestMarketBarsAsync([revisedBar, futureBar]);
        await db.DataRepository.IngestNewsItemsAsync([revisedNews, futureNews]);

        var reconstructed = await db.DecisionLogService.ReconstructDecisionAsync(run.RunId);

        Assert.True(reconstructed.IsHashMatch);
        Assert.Equal(originalSnapshot.SnapshotHash, reconstructed.Snapshot.SnapshotHash);
        Assert.Equal(run.InputSnapshotHash, reconstructed.Snapshot.SnapshotHash);

        Assert.Single(reconstructed.Snapshot.MarketBars);
        Assert.Equal(588.50m, reconstructed.Snapshot.MarketBars[0].Close);
        Assert.Single(reconstructed.Snapshot.NewsItems);
        Assert.Equal(initialNews.ContentHash, reconstructed.Snapshot.NewsItems[0].ContentHash);

        Assert.Equal(2, reconstructed.Signals.Count);
        var loadedQuant = Assert.Single(reconstructed.Signals, s => s.Type == SignalType.Quant);
        var loadedLlm = Assert.Single(reconstructed.Signals, s => s.Type == SignalType.Llm);
        Assert.Null(loadedQuant.RawOutput);
        Assert.Equal(rawLlmOutput, loadedLlm.RawOutput);
        Assert.Equal(0.0042m, loadedLlm.CostUsd);
    }

    [Fact]
    public async Task AppendSignalAsync_EnforcesForeignKeyOnRunId()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        var orphanSignal = new SignalRecord(
            Guid.NewGuid(),
            Guid.NewGuid(),
            SignalType.Quant,
            "{}",
            null,
            "v1",
            0m,
            T1);

        var ex = await Assert.ThrowsAsync<SqliteException>(() =>
            db.DecisionLogRepository.AppendSignalAsync(orphanSignal));
        Assert.Contains("FOREIGN KEY", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetDecisionRunsAsOfRangeAsync_FiltersAndOrdersDeterministically()
    {
        using var db = new TempSqliteDatabase();
        await db.InitializeAsync();

        var t0 = new DateTimeOffset(2026, 1, 4, 22, 0, 0, TimeSpan.Zero);
        var (run0, _) = await db.DecisionLogService.StartDecisionRunAsync(t0, "v1", "c0", "{}");
        var (run1, _) = await db.DecisionLogService.StartDecisionRunAsync(T1, "v1", "c1", "{}");
        var (run2, _) = await db.DecisionLogService.StartDecisionRunAsync(T2, "v1", "c2", "{}");

        var all = await db.DecisionLogRepository.GetDecisionRunsAsOfRangeAsync();
        Assert.Equal([run0.RunId, run1.RunId, run2.RunId], all.Select(r => r.RunId));

        var mid = await db.DecisionLogRepository.GetDecisionRunsAsOfRangeAsync(
            fromUtc: T1.ToOffset(TimeSpan.FromHours(-5)),
            toUtc: T1.ToOffset(TimeSpan.FromHours(5)));
        Assert.Equal([run1.RunId], mid.Select(r => r.RunId));

        var fromT1 = await db.DecisionLogRepository.GetDecisionRunsAsOfRangeAsync(fromUtc: T1);
        Assert.Equal([run1.RunId, run2.RunId], fromT1.Select(r => r.RunId));

        var upToT1 = await db.DecisionLogRepository.GetDecisionRunsAsOfRangeAsync(toUtc: T1);
        Assert.Equal([run0.RunId, run1.RunId], upToT1.Select(r => r.RunId));
    }

    [Fact]
    public async Task ReconstructDecisionAsync_RemainsIdenticalAfterBackdatedRecordsIngested()
    {
        var tIngest1 = new DateTimeOffset(2026, 1, 6, 22, 1, 0, TimeSpan.Zero);
        var tRun = new DateTimeOffset(2026, 1, 6, 22, 5, 0, TimeSpan.Zero);
        var tIngest2 = new DateTimeOffset(2026, 1, 7, 10, 0, 0, TimeSpan.Zero);
        var asOf = new DateTimeOffset(2026, 1, 6, 22, 0, 0, TimeSpan.Zero);

        var clock = new TestTimeProvider(tIngest1);
        using var db = new TempSqliteDatabase(clock);
        await db.InitializeAsync();

        var initialSpyBar = new MarketBar("SPY", new DateOnly(2026, 1, 5), 586m, 589m, 585m, 588.50m, 1000, 588.50m, asOf.AddDays(-1), "src");
        var initialTltBar = new MarketBar("TLT", new DateOnly(2026, 1, 5), 88m, 89m, 87m, 88.25m, 500, 88.25m, asOf.AddDays(-1), "src");
        var initialNews = new NewsItem("news-1", asOf.AddHours(-5), asOf.AddHours(-4), "wire", ["SPY"], "Initial headline", "Initial body");

        await db.DataRepository.IngestMarketBarsAsync([initialSpyBar, initialTltBar]);
        await db.DataRepository.IngestNewsItemsAsync([initialNews]);

        clock.SetUtcNow(tRun);
        var (run, originalSnapshot) = await db.DecisionLogService.StartDecisionRunAsync(
            asOf,
            codeVersion: "git:sha999",
            configVersion: "cfg-v2",
            portfolioSnapshotJson: "{\"cash\":100000}",
            symbols: ["SPY"]);

        const string rawLlmOutput = "raw-llm-verbatim-payload";
        var quantSignal = new SignalRecord(Guid.NewGuid(), run.RunId, SignalType.Quant, "{\"action\":\"LONG\"}", null, "mom-v1", 0m, tRun.AddSeconds(1));
        var llmSignal = new SignalRecord(Guid.NewGuid(), run.RunId, SignalType.Llm, "{\"stance\":\"SUPPORT\"}", rawLlmOutput, "llm-v1", 0.0025m, tRun.AddSeconds(2));
        await db.DecisionLogService.RecordSignalAsync(quantSignal);
        await db.DecisionLogService.RecordSignalAsync(llmSignal);

        // Ingest BACKDATED records whose available_at <= as_of AFTER the run completed.
        clock.SetUtcNow(tIngest2);
        var backdatedSpyRevision = new MarketBar("SPY", new DateOnly(2026, 1, 5), 586m, 591m, 585m, 590.00m, 1200, 590.00m, new DateTimeOffset(2026, 1, 6, 12, 0, 0, TimeSpan.Zero), "src");
        var backdatedNewBar = new MarketBar("SPY", new DateOnly(2026, 1, 6), 590m, 593m, 589m, 592.00m, 1500, 592.00m, new DateTimeOffset(2026, 1, 6, 21, 30, 0, TimeSpan.Zero), "src");
        var backdatedNewsRevision = new NewsItem("news-1", asOf.AddHours(-5), new DateTimeOffset(2026, 1, 6, 20, 0, 0, TimeSpan.Zero), "wire", ["SPY"], "Backdated revision", "Revised body");
        var backdatedNewNews = new NewsItem("news-backdated", asOf.AddHours(-2), new DateTimeOffset(2026, 1, 6, 21, 0, 0, TimeSpan.Zero), "wire", ["SPY"], "Backdated new", "Late ingested body");

        await db.DataRepository.IngestMarketBarsAsync([backdatedSpyRevision, backdatedNewBar]);
        await db.DataRepository.IngestNewsItemsAsync([backdatedNewsRevision, backdatedNewNews]);

        // Prove that fresh as_of queries DO now see the backdated records with ingested_at = tIngest2.
        var freshBars = await db.DataRepository.GetMarketBarsAsOfAsync(asOf, ["SPY"]);
        Assert.Equal(2, freshBars.Count);
        Assert.Contains(freshBars, b => b.Date == new DateOnly(2026, 1, 5) && b.Close == 590.00m && b.IngestedAtUtc == tIngest2);
        Assert.Contains(freshBars, b => b.Date == new DateOnly(2026, 1, 6) && b.Close == 592.00m && b.IngestedAtUtc == tIngest2);

        var freshNews = await db.DataRepository.GetNewsItemsAsOfAsync(asOf, ["SPY"]);
        Assert.Equal(2, freshNews.Count);
        Assert.Contains(freshNews, n => n.Id == "news-1" && n.Title == "Backdated revision" && n.IngestedAtUtc == tIngest2);
        Assert.Contains(freshNews, n => n.Id == "news-backdated" && n.IngestedAtUtc == tIngest2);

        // Reconstruct with NO caller-supplied filters — must be 100% identical to original run snapshot.
        var reconstructed = await db.DecisionLogService.ReconstructDecisionAsync(run.RunId);

        Assert.True(reconstructed.IsHashMatch);
        Assert.Equal(originalSnapshot.SnapshotHash, reconstructed.Snapshot.SnapshotHash);
        Assert.Equal(run.InputSnapshotHash, reconstructed.Snapshot.SnapshotHash);
        Assert.Equal(run.InputSnapshotManifestJson, reconstructed.Snapshot.Manifest.ToCanonicalJson());
        Assert.DoesNotContain("\"market_bars\"", run.InputSnapshotManifestJson, StringComparison.Ordinal);
        Assert.Contains("\"max_bar_ingested_at\"", run.InputSnapshotManifestJson, StringComparison.Ordinal);
        Assert.Contains("\"bar_count\":1", run.InputSnapshotManifestJson, StringComparison.Ordinal);
        Assert.Contains("\"manifest_sha256\"", run.InputSnapshotManifestJson, StringComparison.Ordinal);
        Assert.Equal(tIngest1, run.InputSnapshotManifest.MaxBarIngestedAtUtc);
        Assert.Equal(1, run.InputSnapshotManifest.BarCount);

        var reconstructedBar = Assert.Single(reconstructed.Snapshot.MarketBars);
        Assert.Equal("SPY", reconstructedBar.Symbol);
        Assert.Equal(new DateOnly(2026, 1, 5), reconstructedBar.Date);
        Assert.Equal(588.50m, reconstructedBar.Close);
        Assert.Equal(initialSpyBar.AvailableAtUtc, reconstructedBar.AvailableAtUtc);
        Assert.Equal(initialSpyBar.ContentHash, reconstructedBar.ContentHash);
        Assert.Equal(tIngest1, reconstructedBar.IngestedAtUtc);

        var reconstructedNews = Assert.Single(reconstructed.Snapshot.NewsItems);
        Assert.Equal("news-1", reconstructedNews.Id);
        Assert.Equal("Initial headline", reconstructedNews.Title);
        Assert.Equal(initialNews.AvailableAtUtc, reconstructedNews.AvailableAtUtc);
        Assert.Equal(initialNews.ContentHash, reconstructedNews.ContentHash);
        Assert.Equal(tIngest1, reconstructedNews.IngestedAtUtc);

        Assert.Equal(2, reconstructed.Signals.Count);
        Assert.Equal(rawLlmOutput, Assert.Single(reconstructed.Signals, s => s.Type == SignalType.Llm).RawOutput);
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
    }
}
