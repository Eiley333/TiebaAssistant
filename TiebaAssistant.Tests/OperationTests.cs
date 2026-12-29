using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.Tests;

public sealed class OperationTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TiebaAssistant.Tests", Guid.NewGuid().ToString());
    private JsonStore Store => new(directory);
    private readonly FakeSite fake = new();
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
    private static readonly Post Sample = new("指定帖子", "https://tieba.baidu.com/p/123", false, "这是离线测试内容。");

    [Fact]
    public async Task DetailsAreReportedBeforeAndAfterSign()
    {
        var operations = new Operations(fake, new TaskJournal(Store));
        fake.Before = _ => Task.FromResult(new Observation(false, 40, 6));
        fake.After = () => new(true, 42, 6);
        var observations = new List<Observation>();
        await operations.SignAsync("A", [new("旅行")], Today, null, default, (name, current, token) =>
        {
            Assert.Equal("旅行", name);
            observations.Add(current);
            return Task.CompletedTask;
        });
        Assert.Equal([new Observation(false, 40, 6), new Observation(true, 42, 6)], observations);
    }

    [Fact]
    public async Task SuccessAndAlreadySignedAreNotRepeatedAfterRestart()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        var states = new List<JobStatus>();
        history.Changed += e => states.Add(e.Status);
        await service.SignAsync("A", [new("甲"), new("甲")], Today, null, default);
        Assert.Equal([JobStatus.Running, JobStatus.UnknownResult, JobStatus.Success], states);
        Assert.Equal(2, history.Entries.Single().ExperienceDelta);
        var restored = new TaskJournal(Store);
        await restored.InitializeAsync(default);
        await new Operations(fake, restored).SignAsync("A", [new("甲"), new("乙", Signed:true)], Today, null, default);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal(2, restored.Entries.Count);
        Assert.Equal(JobStatus.AlreadyCompleted, restored.Entries[0].Status);
        Assert.Null(restored.Find("B", TaskJournal.SignKey("甲", Today)));
    }

    [Theory]
    [InlineData(Problem.Login, JobStatus.LoginExpired)]
    [InlineData(Problem.Restricted, JobStatus.ManualInterventionRequired)]
    [InlineData(Problem.Layout, JobStatus.ManualInterventionRequired)]
    [InlineData(Problem.Browser, JobStatus.Failed)]
    public async Task FailureStopsQueue(Problem problem, JobStatus expected)
    {
        var history = new TaskJournal(Store);
        fake.Before = _ => throw new SiteException(problem, "模拟阻断");
        await new Operations(fake, history).SignAsync("A", [new("甲"),new("乙")], Today, null, default);
        Assert.Equal(expected, Assert.Single(history.Entries).Status);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task CancellationDuringInspectionRecordsCancelled()
    {
        var history = new TaskJournal(Store);
        var started = new TaskCompletionSource();
        using var cancel = new CancellationTokenSource();
        fake.Before = async t => { started.SetResult(); await Task.Delay(Timeout.Infinite, t); return new(false); };
        var running = new Operations(fake, history).SignAsync("A", [new("甲")], Today, null, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(JobStatus.Cancelled, Assert.Single(history.Entries).Status);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task PauseAndContinuePreserveWork()
    {
        var job = new Operations(fake, new TaskJournal(Store));
        job.Pause.Pause();
        var pending = job.SignAsync("A", [new("甲")], Today, null, default);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, fake.Submitted);
        job.Pause.Resume();
        await pending;
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task LostResponseOnlyRechecksUntilPositiveEvidence()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        fake.After = () => throw new TimeoutException();
        await service.SignAsync("A", [new("甲"),new("乙")], Today, null, default);
        Assert.Equal(JobStatus.UnknownResult, Assert.Single(history.Entries).Status);
        await service.SignAsync("A", [new("甲")], Today, null, default);
        Assert.True(history.Entries[0].Uncertain);
        fake.Before = _ => Task.FromResult(new Observation(true));
        await service.SignAsync("A", [new("甲")], Today, null, default);
        Assert.True(history.Entries[0].Done);
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task UnknownPageIsNeverSubmitted()
    {
        var history = new TaskJournal(Store);
        fake.Before = _ => Task.FromResult(new Observation(null));
        await new Operations(fake, history).SignAsync("A", [new("甲"), new("乙")], Today, null, default);
        Assert.Equal(JobStatus.ManualInterventionRequired, Assert.Single(history.Entries).Status);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task CancellingAfterClickDoesNotMakeTheWriteRetryable()
    {
        var history = new TaskJournal(Store);
        fake.After = () => throw new OperationCanceledException();
        var service = new Operations(fake, history);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReplyAsync("A", Sample, true, default));
        Assert.True(Assert.Single(history.Entries).Uncertain);
        await service.ReplyAsync("A", Sample, true, default);
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task ReplyRequiresApprovalAndDeduplicates()
    {
        var service = new Operations(fake, new TaskJournal(Store));
        await Assert.ThrowsAsync<SiteException>(() => service.ReplyAsync("A", Sample, false, default));
        Assert.Equal(0, fake.Submitted);
        Assert.Equal(JobStatus.Success, (await service.ReplyAsync("A", Sample, true, default)).Status);
        await service.ReplyAsync("A", Sample, true, default);
        Assert.Equal(1, fake.Submitted);
        Assert.DoesNotContain(Sample.Draft, await File.ReadAllTextAsync(Path.Combine(directory, "history.json")));
    }

    [Fact]
    public async Task ExpiredAfterSendCannotResubmit()
    {
        fake.After = () => throw new SiteException(Problem.Login, "会话过期");
        var service = new Operations(fake, new TaskJournal(Store));
        var first = await service.ReplyAsync("A", Sample, true, default);
        Assert.True(first.Uncertain);
        Assert.Equal(JobStatus.LoginExpired, first.Status);
        var journal = new TaskJournal(Store);
        await journal.InitializeAsync(default);
        await new Operations(fake, journal).ReplyAsync("A", Sample, true, default);
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task ConfigurationIsAtomic()
    {
        var store = Store;
        var settings = new Settings { Dark = true, LogDays = 31, DailyTime = "21:30" };
        await store.WriteAsync("config", settings, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.WriteAsync("config", new Settings(), new(true)));
        Assert.Equal(settings, await store.ReadAsync("config", new Settings(), default));
        Assert.False(File.Exists(Path.Combine(directory, "config.json.pending")));
        Assert.False((settings with { DailyTime = "24:60" }).IsValid);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class FakeSite : ITiebaService
    {
        public int Submitted;
        public Func<CancellationToken, Task<Observation>> Before = _ => Task.FromResult(new Observation(false, 8));
        public Func<Observation> After = () => new(true, 10);
        public Task<Observation> InspectSignAsync(string owner, string forum, CancellationToken token) => Before(token);
        public Task<bool> SubmitSignAsync(string owner, string forum, CancellationToken token) { Submitted++; return Task.FromResult(true); }
        public Task<Observation> VerifySignAsync(string owner, string forum, CancellationToken token) => Task.FromResult(After());
        public Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token) => Before(token);
        public Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token) => SubmitSignAsync(owner,"",token);
        public Task<Observation> VerifyReplyAsync(string owner, Post post, CancellationToken token) => Task.FromResult(After());
        public Task<AccountInfo> AccountAsync(bool home, CancellationToken token) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<List<Forum>> FollowedAsync(string owner, CancellationToken token) => throw new NotSupportedException();
        public Task<List<Post>> SearchAsync(string forum, string keywords, CancellationToken token) => throw new NotSupportedException();
        public Task OpenAsync(string url, CancellationToken token) => throw new NotSupportedException();
    }
}
