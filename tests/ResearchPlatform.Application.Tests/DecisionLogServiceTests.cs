using ResearchPlatform.Application.Services;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Domain.Exceptions;

namespace ResearchPlatform.Application.Tests;

public sealed class DecisionLogServiceTests
{
    private static readonly DateTimeOffset AsOfUtc = new(2026, 1, 6, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ClockNowUtc = new(2026, 1, 6, 23, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FreezeSnapshotAsync_ThrowsWhenRepositoryLeaksFutureMarketBar()
    {
        var dataRepo = new FakePointInTimeDataRepository
        {
            BarsToReturn = [CreateBar("AAPL", AsOfUtc.AddTicks(1))]
        };
        var service = new DecisionLogService(dataRepo, new FakeDecisionLogRepository());

        await Assert.ThrowsAsync<PointInTimeViolationException>(() =>
            service.FreezeSnapshotAsync(AsOfUtc));
    }

    [Fact]
    public async Task FreezeSnapshotAsync_ThrowsWhenRepositoryLeaksFutureNewsItem()
    {
        var dataRepo = new FakePointInTimeDataRepository
        {
            NewsToReturn = [CreateNews("n-future", AsOfUtc.AddSeconds(1))]
        };
        var service = new DecisionLogService(dataRepo, new FakeDecisionLogRepository());

        await Assert.ThrowsAsync<PointInTimeViolationException>(() =>
            service.FreezeSnapshotAsync(AsOfUtc));
    }

    [Fact]
    public async Task FreezeSnapshotAsync_NormalizesNonUtcOffsetsAndSymbolsBeforeQueryingRepository()
    {
        var asOfMinus5 = new DateTimeOffset(2026, 1, 6, 17, 0, 0, TimeSpan.FromHours(-5));
        var publishedPlus530 = new DateTimeOffset(2026, 1, 6, 3, 30, 0, TimeSpan.FromMinutes(330));
        var fromDate = new DateOnly(2026, 1, 1);
        var toDate = new DateOnly(2026, 1, 6);

        var dataRepo = new FakePointInTimeDataRepository();
        var service = new DecisionLogService(dataRepo, new FakeDecisionLogRepository());

        var snapshot = await service.FreezeSnapshotAsync(
            asOfMinus5,
            symbols: [" msft ", "aapl", "AAPL", " "],
            fromDate: fromDate,
            toDate: toDate,
            newsPublishedFromUtc: publishedPlus530);

        Assert.Equal(TimeSpan.Zero, snapshot.AsOfUtc.Offset);
        Assert.Equal(AsOfUtc.UtcTicks, snapshot.AsOfUtc.UtcTicks);

        Assert.NotNull(dataRepo.LastBarsAsOfUtc);
        Assert.Equal(TimeSpan.Zero, dataRepo.LastBarsAsOfUtc.Value.Offset);
        Assert.Equal(AsOfUtc.UtcTicks, dataRepo.LastBarsAsOfUtc.Value.UtcTicks);
        Assert.Equal(["AAPL", "MSFT"], dataRepo.LastBarsSymbols);
        Assert.Equal(fromDate, dataRepo.LastBarsFromDate);
        Assert.Equal(toDate, dataRepo.LastBarsToDate);

        Assert.NotNull(dataRepo.LastNewsAsOfUtc);
        Assert.Equal(TimeSpan.Zero, dataRepo.LastNewsAsOfUtc.Value.Offset);
        Assert.Equal(AsOfUtc.UtcTicks, dataRepo.LastNewsAsOfUtc.Value.UtcTicks);
        Assert.Equal(["AAPL", "MSFT"], dataRepo.LastNewsSymbols);
        Assert.NotNull(dataRepo.LastNewsPublishedFromUtc);
        Assert.Equal(TimeSpan.Zero, dataRepo.LastNewsPublishedFromUtc.Value.Offset);
        Assert.Equal(publishedPlus530.UtcTicks, dataRepo.LastNewsPublishedFromUtc.Value.UtcTicks);
    }

    [Fact]
    public async Task StartDecisionRunAsync_PersistsRunWithSnapshotHashAndTimeProviderUtcNow()
    {
        var bar = CreateBar("AAPL", AsOfUtc.AddHours(-1));
        var news = CreateNews("n-1", AsOfUtc.AddMinutes(-30));
        var dataRepo = new FakePointInTimeDataRepository
        {
            BarsToReturn = [bar],
            NewsToReturn = [news]
        };
        var logRepo = new FakeDecisionLogRepository();
        var clockWithOffset = new FakeTimeProvider(new DateTimeOffset(2026, 1, 6, 18, 0, 0, TimeSpan.FromHours(-5)));
        var service = new DecisionLogService(dataRepo, logRepo, clockWithOffset);

        var (run, snapshot) = await service.StartDecisionRunAsync(
            new DateTimeOffset(2026, 1, 6, 17, 0, 0, TimeSpan.FromHours(-5)),
            codeVersion: "git:abc123",
            configVersion: "cfg-v1",
            portfolioSnapshotJson: "{\"cash\":50000}");

        Assert.Equal(snapshot.SnapshotHash, run.InputSnapshotHash);
        Assert.Equal(snapshot.Manifest.ToCanonicalJson(), run.InputSnapshotManifestJson);
        Assert.Equal(AsOfUtc.UtcTicks, run.AsOfUtc.UtcTicks);
        Assert.Equal(TimeSpan.Zero, run.AsOfUtc.Offset);
        Assert.Equal(ClockNowUtc.UtcTicks, run.CreatedAtUtc.UtcTicks);
        Assert.Equal(TimeSpan.Zero, run.CreatedAtUtc.Offset);

        var stored = await logRepo.GetDecisionRunAsync(run.RunId);
        Assert.Same(run, stored);
    }

    [Fact]
    public async Task RecordSignalAsync_ThrowsWhenRunDoesNotExist()
    {
        var logRepo = new FakeDecisionLogRepository();
        var service = new DecisionLogService(new FakePointInTimeDataRepository(), logRepo);
        var signal = CreateSignal(Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordSignalAsync(signal));
        Assert.Empty(logRepo.Signals);
    }

    [Fact]
    public async Task RecordSignalAsync_AppendsSignalWhenRunExists()
    {
        var logRepo = new FakeDecisionLogRepository();
        var service = new DecisionLogService(new FakePointInTimeDataRepository(), logRepo, new FakeTimeProvider(ClockNowUtc));
        var (run, _) = await service.StartDecisionRunAsync(AsOfUtc, "v1", "cfg", "{}");
        var signal = CreateSignal(run.RunId);

        await service.RecordSignalAsync(signal);

        Assert.Single(logRepo.Signals);
        Assert.Same(signal, logRepo.Signals[0]);
    }

    [Fact]
    public async Task ReconstructDecisionAsync_UsesPersistedManifestKeysWithoutCallerFilters()
    {
        var bar = CreateBar("AAPL", AsOfUtc.AddHours(-1));
        var extraBar = CreateBar("MSFT", AsOfUtc.AddMinutes(-15));
        var news = CreateNews("n-1", AsOfUtc.AddMinutes(-30));
        var dataRepo = new FakePointInTimeDataRepository { BarsToReturn = [bar], NewsToReturn = [news] };
        var logRepo = new FakeDecisionLogRepository();
        var service = new DecisionLogService(dataRepo, logRepo, new FakeTimeProvider(ClockNowUtc));

        var (run, originalSnapshot) = await service.StartDecisionRunAsync(AsOfUtc, "v1", "cfg", "{}", symbols: ["AAPL"]);
        var signal = CreateSignal(run.RunId);
        await service.RecordSignalAsync(signal);

        // Add another record to the repo after the run; reconstruction must query strictly by watermark & scope.
        dataRepo.BarsToReturn = [bar, extraBar];

        var reconstructed = await service.ReconstructDecisionAsync(run.RunId);

        Assert.True(reconstructed.IsHashMatch);
        Assert.Equal(originalSnapshot.SnapshotHash, reconstructed.Snapshot.SnapshotHash);
        Assert.Equal(AsOfUtc, dataRepo.LastWatermarkAsOfUtc);
        Assert.Equal(["AAPL"], dataRepo.LastWatermarkSymbols);
        Assert.Equal([NewsItemKey.From(news)], dataRepo.LastRequestedNewsKeys);
        Assert.Single(reconstructed.Snapshot.MarketBars);
        Assert.Equal("AAPL", reconstructed.Snapshot.MarketBars[0].Symbol);
        Assert.Same(run, reconstructed.Run);
        Assert.Single(reconstructed.Signals);
        Assert.Same(signal, reconstructed.Signals[0]);
    }

    [Fact]
    public async Task ReconstructDecisionAsync_ReturnsIsHashMatchFalseWhenManifestRecordAlteredOrMissing()
    {
        var bar = CreateBar("AAPL", AsOfUtc.AddHours(-1));
        var dataRepo = new FakePointInTimeDataRepository { BarsToReturn = [bar] };
        var logRepo = new FakeDecisionLogRepository();
        var service = new DecisionLogService(dataRepo, logRepo, new FakeTimeProvider(ClockNowUtc));

        var (run, originalSnapshot) = await service.StartDecisionRunAsync(AsOfUtc, "v1", "cfg", "{}");

        // Altered content for the same key.
        var revisedBar = CreateBar("AAPL", AsOfUtc.AddHours(-1), close: 109m);
        dataRepo.BarsToReturn = [revisedBar];

        var reconstructedAltered = await service.ReconstructDecisionAsync(run.RunId);
        Assert.False(reconstructedAltered.IsHashMatch);
        Assert.NotEqual(originalSnapshot.SnapshotHash, reconstructedAltered.Snapshot.SnapshotHash);

        // Missing record referenced by the manifest.
        dataRepo.BarsToReturn = [];
        var reconstructedMissing = await service.ReconstructDecisionAsync(run.RunId);
        Assert.False(reconstructedMissing.IsHashMatch);
        Assert.Empty(reconstructedMissing.Snapshot.MarketBars);
    }

    [Fact]
    public async Task ReconstructDecisionAsync_ThrowsWhenRunMissingOrEmpty()
    {
        var service = new DecisionLogService(new FakePointInTimeDataRepository(), new FakeDecisionLogRepository());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReconstructDecisionAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ReconstructDecisionAsync(Guid.Empty));
    }

    private static MarketBar CreateBar(string symbol, DateTimeOffset availableAtUtc, decimal close = 104m) =>
        new(symbol, new DateOnly(2026, 1, 6), 100m, 110m, 95m, close, 1000, close, availableAtUtc, "csv");

    private static NewsItem CreateNews(string id, DateTimeOffset availableAtUtc) =>
        new(id, availableAtUtc.AddMinutes(-5), availableAtUtc, "wire", ["AAPL"], "Title", "Body");

    private static SignalRecord CreateSignal(Guid runId) =>
        new(Guid.NewGuid(), runId, SignalType.Quant, "{\"action\":\"BUY\"}", null, "strategy-v1", 0m, ClockNowUtc);
}
