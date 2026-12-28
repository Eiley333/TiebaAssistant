using TiebaAssistant.Core;

namespace TiebaAssistant.Tests;

public sealed class SchedulerTests
{
    [Fact]
    public async Task ReentryAndCancelledWaiterCannotBreakSerialization()
    {
        var job = new TaskSchedulerService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = job.EnqueueAsync("first", t => release.Task, default);
        Assert.False(await job.EnqueueAsync("first", t => Task.CompletedTask, default));
        using var cts = new CancellationTokenSource();
        var middle = job.EnqueueAsync("second", _ => Task.CompletedTask, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => middle);
        var next = job.EnqueueAsync("third", _ => Task.CompletedTask, default);
        Assert.False(next.IsCompleted);
        release.SetResult();
        Assert.True(await first);
        Assert.True(await next);
    }

    [Fact]
    public void DailyRunsOnceAndRespectsStartupChoice()
    {
        var job = new TaskSchedulerService();
        var settings = new Settings { Scheduled = true, CatchUp = false, DailyTime = "08:30" };
        var now = new DateTime(2026, 1, 12, 12, 30, 0);
        job.Configure(settings, now, true);
        Assert.False(job.TakeDue(now));
        job.Configure(settings with { CatchUp = true }, now, true);
        Assert.True(job.TakeDue(now));
        Assert.False(job.TakeDue(now.AddHours(1)));
        Assert.True(job.TakeDue(now.AddDays(1)));
        job.Configure(new Settings(), now, true);
        Assert.Null(job.Next);
    }

    [Fact]
    public async Task ReadRetriesOnlyTransientErrors()
    {
        int n = 0;
        var value = await Operations.ReadAsync(_ => ++n == 1 ? throw new TimeoutException() : Task.FromResult(5), default);
        Assert.Equal(2, n);
        Assert.Equal(5, value);
        await Assert.ThrowsAsync<SiteException>(() => Operations.ReadAsync<int>(_ =>
        {
            n++;
            throw new SiteException(Problem.Restricted, "验证");
        }, default));
        Assert.Equal(3, n);
    }
}
