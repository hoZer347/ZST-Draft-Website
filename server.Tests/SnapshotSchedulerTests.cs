using DraftLeague.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraftLeague.Web.Tests;

public sealed class SnapshotSchedulerTests
{
    private static SnapshotScheduler Scheduler(string? daily)
    {
        var settings = new Dictionary<string, string?>();
        if (daily is not null) settings["Snapshots:Daily"] = daily;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new SnapshotScheduler(new ServiceCollection().BuildServiceProvider(), config,
            NullLogger<SnapshotScheduler>.Instance);
    }

    [Fact]
    public async Task DailyFalseNeverSchedulesASave()
    {
        using var scheduler = Scheduler("false");
        await scheduler.StartAsync(CancellationToken.None);
        Assert.True(scheduler.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    public async Task DailyByDefaultWaitsForTheNextSave(string? daily)
    {
        using var scheduler = Scheduler(daily);
        await scheduler.StartAsync(CancellationToken.None);
        Assert.False(scheduler.ExecuteTask!.IsCompleted);
        await scheduler.StopAsync(CancellationToken.None);
    }
}
