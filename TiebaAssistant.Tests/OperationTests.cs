using TiebaAssistant.App;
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
        await new Operations(fake, restored).SignAsync("A", [new("甲"), new("乙", Signed:true, LastSignedDate:Today)], Today, null, default);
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
    public async Task ReplyUsesFreshForumProgressAndPersistsOnlyConfirmedGain()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        var post = Sample with { Forum = "旅行" };
        fake.Before = _ => Task.FromResult(new Observation(false));
        fake.After = () => new(true);
        var samples = new Queue<int>([40, 40, 43]);
        fake.Progress = () => new(samples.Dequeue(), 200, 6);
        var result = await service.ReplyAsync("A", post, true, default);
        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Equal(3, result.ExperienceDelta);
        Assert.Contains("经验变化 +3", result.ResultText);
        Assert.Empty(samples);
        var restored = new TaskJournal(Store);
        await restored.InitializeAsync(default);
        Assert.Equal(result, await new Operations(fake, restored).ReplyAsync("A", post, true, default));
        Assert.Equal(1, fake.Submitted);
    }

    [Theory]
    [InlineData(40, 200, 6, 0)]
    [InlineData(41, 200, 6, 1)]
    [InlineData(10, 200, 6, null)]
    [InlineData(60, 300, 6, null)]
    [InlineData(60, 200, 7, null)]
    public void OnlyComparableProgressYieldsGain(int current, int limit, int level, int? expected)
    {
        Assert.Equal(expected, new ForumProgress(current, limit, level).ChangeFrom(new(40, 200, 6)));
    }

    [Fact]
    public async Task ProgressTimeoutStillRequiresThreadConfirmationAndNeverFabricatesGain()
    {
        fake.Before = _ => Task.FromResult(new Observation(false));
        fake.After = () => new(true);
        fake.Progress = () => throw new TimeoutException();
        var service = new Operations(fake, new TaskJournal(Store));
        var result = await service.ReplyAsync("A", Sample with { Forum = "旅行" }, true, default);
        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Null(result.ExperienceDelta);
        Assert.Contains("超时", result.Note);
        Assert.Contains("经验变化 未知", result.ResultText);
        Assert.Equal(1, fake.Submitted);
    }

    [Theory]
    [InlineData(Problem.Login, JobStatus.LoginExpired)]
    [InlineData(Problem.Restricted, JobStatus.ManualInterventionRequired)]
    [InlineData(Problem.Layout, JobStatus.ManualInterventionRequired)]
    public async Task BlockedBeforeProgressReadPreventsReply(Problem problem, JobStatus status)
    {
        fake.Progress = () => throw new SiteException(problem, "无法核实");
        var service = new Operations(fake, new TaskJournal(Store));
        var result = await service.ReplyAsync("A", Sample with { Forum = "旅行" }, true, default);
        Assert.Equal(status, result.Status);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task CancellationDuringFinalMeasurementPreservesConfirmedReply()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        using var cts = new CancellationTokenSource();
        fake.Progress = () =>
        {
            if (fake.Submitted == 0) return new(40, 200, 6);
            Assert.True(Assert.Single(history.Entries).Done);
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        var result = await service.ReplyAsync("A", Sample with { Forum = "旅行" }, true, cts.Token);
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Null(result.ExperienceDelta);
        Assert.Contains("取消", result.Note);
        Assert.Equal(result, Assert.Single(history.Entries));
    }

    [Fact]
    public async Task UnknownReplyOnlyChecksExistingEvidenceWithoutReadingNewBaseline()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        var post = Sample with { Forum = "旅行" };
        var reads = 0;
        fake.Progress = () => { reads++; return new(40, 200, 6); };
        fake.After = () => new(null);
        Assert.True((await service.ReplyAsync("A", post, true, default)).Uncertain);
        fake.Before = _ => Task.FromResult(new Observation(true));
        var result = await service.ReplyAsync("A", post, true, default);
        Assert.Equal(JobStatus.AlreadyCompleted, result.Status);
        Assert.Null(result.ExperienceDelta);
        Assert.Equal(1, reads);
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task MissingPostReplyProgressDoesNotMakeConfirmedReplyRetryable()
    {
        var history = new TaskJournal(Store);
        var service = new Operations(fake, history);
        var post = Sample with { Forum = "旅行" };
        fake.Progress = () => fake.Submitted == 0 ? new(40, 200, 6)
            : throw new SiteException(Problem.Restricted, "需要验证");
        var result = await service.ReplyAsync("A", post, true, default);
        Assert.True(result.Done);
        Assert.Null(result.ExperienceDelta);
        Assert.Equal(Problem.Restricted, result.Problem);
        Assert.False(result.Uncertain);
        Assert.Equal(result, await service.ReplyAsync("A", post, true, default));
        Assert.Equal(1, fake.Submitted);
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

    private readonly TaskSchedulerService queue = new();

    private ShellViewModel CreateShell(IPreview? preview = null)
    {
        var store = Store;
        var journal = new TaskJournal(store);
        var vm = new ShellViewModel(store, fake, journal, new Operations(fake, journal), preview ?? new OfflinePreview(), queue, null!);
        vm.BrowserReady();
        return vm;
    }

    [Fact]
    public async Task DailyJobUsesYesterdayListAndRefusesAnotherAccount()
    {
        var cache = new ForumCache("A", default, []).Merge([new("旅行", 6, 40, true)], DateTime.Today.AddDays(-1));
        await Store.ForAccount("A").WriteAsync("forums", cache, default);
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        vm.DailyTime = "08:00";
        vm.LogDays = "14";
        vm.Scheduled = true;
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        fake.Owner = "B";
        await vm.HomeCommand.ExecuteAsync(null);
        await vm.RunDailyAsync(default);
        Assert.Equal(0, fake.Submitted);
        fake.Owner = "A";
        await vm.HomeCommand.ExecuteAsync(null);
        await vm.RunDailyAsync(default);
        await vm.RunDailyAsync(default);
        Assert.Equal(1, fake.Submitted);
        Assert.Empty(fake.ListReads);
    }

    [Fact]
    public async Task StaleListRechecksMembershipBeforeAnyClick()
    {
        var cache = new ForumCache("A", default, []).Merge([new("旅行"), new("取消关注")], DateTime.Today.AddDays(-8));
        await Store.ForAccount("A").WriteAsync("forums", cache, default);
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        fake.Response = new([new("旅行")], true);
        await vm.SignAllCommand.ExecuteAsync(null);
        Assert.Single(fake.ListReads);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal("旅行", Assert.Single(vm.Forums).Name);
    }

    [Fact]
    public async Task CachedExperienceNeverBecomesReplyBaseline()
    {
        var cache = new ForumCache("A", default, []).Merge([new("旅行", 6, 999)], DateTime.Today.AddDays(-1));
        await Store.ForAccount("A").WriteAsync("forums", cache, default);
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        vm.ForumName = "旅行";
        vm.PostUrl = Sample.Url;
        await vm.AddPostCommand.ExecuteAsync(null);
        vm.CurrentPost!.Draft = "测试";
        fake.Progress = () => new(fake.Submitted == 0 ? 50 : 53, 200, 6);
        await vm.PreviewCommand.ExecuteAsync(null);
        var data = await Store.ForAccount("A").ReadAccountAsync("A", default);
        Assert.Equal(53, Assert.Single(data.Cache.Forums).Experience);
        Assert.Equal(3, Assert.Single(data.History).ExperienceDelta);
        Assert.Null(data.Cache.Forums.Single().Signed);
    }

    private sealed class OfflinePreview : IPreview
    {
        public readonly List<(Post Post, bool CheckOnly, int Number, int Total, string? Previous)> Calls = [];
        public Func<int, bool> Approve = _ => true;
        public bool Confirm(string account, Post post, bool checkOnly, int number, int total, string? previous, CancellationToken token)
        {
            Calls.Add((post, checkOnly, number, total, previous));
            return Approve(number);
        }
    }

    private async Task<ShellViewModel> WithDrafts(OfflinePreview preview, params string[] texts)
    {
        var vm = CreateShell(preview);
        await vm.HomeCommand.ExecuteAsync(null);
        vm.ForumName = "旅行";
        vm.PostUrl = Sample.Url;
        await vm.AddPostCommand.ExecuteAsync(null);
        var row = vm.CurrentPost!;
        row.Draft = texts[0];
        foreach (var text in texts.Skip(1))
        {
            row.AddDraftCommand.Execute(null);
            row.Draft = text;
        }
        return vm;
    }

    [Fact]
    public async Task OnceConfirmsSelectedDraftEveryTimeAndAfterRestart()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "第一条", "第二条", "第三条");
        vm.CurrentPost!.PreviousDraftCommand.Execute(null);
        fake.Progress = () => new(50 + fake.Submitted, 200, 6);
        int verified = 0;
        fake.After = () => { verified++; return new(true); };
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal("第二条", vm.CurrentPost.Draft);
        var restarted = CreateShell(preview);
        await restarted.HomeCommand.ExecuteAsync(null);
        restarted.CurrentPost!.NextDraftCommand.Execute(null);
        await restarted.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(3, fake.Submitted);
        Assert.Equal(3, verified);
        Assert.Equal(3, preview.Calls.Count);
        Assert.All(preview.Calls, c =>
        {
            Assert.False(c.CheckOnly);
            Assert.Equal("第二条", c.Post.Draft);
            Assert.Null(c.Post.AdditionalDrafts);
            Assert.Equal(1, c.Total);
            Assert.Equal(1, c.Number);
        });
        var saved = await Store.ForAccount("A").ReadAccountAsync("A", default);
        Assert.Equal(3, saved.History.Select(e => e.Key).Distinct().Count());
        Assert.All(saved.History, e => Assert.Equal(1, e.ExperienceDelta));
        Assert.Equal(["第二条", "第三条"], saved.Targets.Accounts["A"]["旅行"].Single().AdditionalDrafts ?? []);
    }

    [Fact]
    public async Task OnceValidatesOnlySelectedDraftAndLeavesOthersIntact()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "", "选中的内容");
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.CurrentPost!.PreviousDraftCommand.Execute(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal("选中的内容", Assert.Single(preview.Calls).Post.Draft);
        Assert.Equal(1, fake.Submitted);
        Assert.Contains("当前草稿", vm.Notice);
    }

    [Fact]
    public async Task OnceRecheckCannotSendUntilNextExplicitRun()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "待核对");
        fake.After = () => new(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        fake.Before = _ => Task.FromResult(new Observation(true));
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal([false, true], preview.Calls.Select(c => c.CheckOnly));
        Assert.Equal(1, fake.Submitted);
        fake.Before = _ => Task.FromResult(new Observation(false));
        fake.After = () => new(true);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        Assert.False(preview.Calls.Last().CheckOnly);
    }

    [Fact]
    public async Task CountStopsAtDeclinedDraftAndShowsPreviousGain()
    {
        var preview = new OfflinePreview { Approve = number => number != 2 };
        var vm = await WithDrafts(preview, "第一条", "第二条", "第三条");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "3";
        fake.Progress = () => new(50 + fake.Submitted, 200, 6);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal([1, 2], preview.Calls.Select(c => c.Number));
        Assert.Contains("+1", preview.Calls[1].Previous);
        Assert.Equal("第二条", vm.CurrentPost!.Draft);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task LoopValidatesAllBeforeFirstConfirmation(string invalid)
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "首条", invalid, "其他内容");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Empty(preview.Calls);
        Assert.Equal(0, fake.Submitted);
        Assert.Equal(invalid, vm.CurrentPost!.Draft);
    }

    [Fact]
    public async Task UnknownFirstReplyOnlyBlocksItsOwnText()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "未核对", "待确认");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        fake.After = () => new(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        Assert.Equal([false, false, true, true], preview.Calls.Select(c => c.CheckOnly));
        Assert.Equal([1, 2, 1, 1], preview.Calls.Select(c => c.Number));
    }

    [Theory]
    [InlineData(Problem.Restricted)]
    [InlineData(Problem.Login)]
    [InlineData(Problem.Layout)]
    public async Task BlockedLoopCannotContinue(Problem problem)
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "待处理", "不会预览");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        fake.Before = _ => throw new SiteException(problem, "检查未通过");
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Single(preview.Calls);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task PendingReplyDoesNotBlockEditedOrNewDrafts()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "第一条", "待核实");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        fake.After = () => new(fake.Submitted == 1 ? true : null);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        vm.CurrentPost!.PreviousDraftCommand.Execute(null);
        vm.CurrentPost.Draft = "新内容";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(3, fake.Submitted);
        Assert.True(preview.Calls.Last().CheckOnly);
        Assert.Equal(2, preview.Calls.Last().Number);
        vm.CurrentPost.Draft = "修改后的第二条";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(6, preview.Calls.Count);
        Assert.False(preview.Calls.Last().CheckOnly);
        Assert.Equal(4, fake.Submitted);
    }

    [Fact]
    public async Task RepeatedSlotsHaveIndependentTasks()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "相同", "相同");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        fake.After = () => new(true, 8);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        Assert.Equal(2, preview.Calls.Count);
        Assert.Contains("经验变化 0", preview.Calls.Last().Previous);
    }

    [Fact]
    public async Task CountModeCyclesDraftsWithUnknownExperienceAndIndividualConsent()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲", "乙");
        fake.After = () => new(true);
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "5";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(5, fake.Submitted);
        Assert.Equal(["甲","乙","甲","乙","甲"], preview.Calls.Select(c => c.Post.Draft));
        var data = await Store.ForAccount("A").ReadAccountAsync("A", default);
        Assert.Equal(5, data.History.Select(e => e.Key).Distinct().Count());
        Assert.All(data.History, e => { Assert.Null(e.ExperienceDelta); Assert.Equal("旅行", e.Forum); });
    }

    [Fact]
    public async Task ContinuousModeHonorsUserStop()
    {
        var preview = new OfflinePreview { Approve = i => i < 3 };
        var vm = await WithDrafts(preview, "甲");
        vm.ModeIndex = (int)ReplyMode.Continuous;
        fake.After = () => new(true, 8);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        Assert.All(preview.Calls, c => Assert.Equal(0, c.Total));
    }

    [Fact]
    public async Task DurationStopsDuringInspectionBeforeSubmission()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲");
        vm.ModeIndex = (int)ReplyMode.Duration;
        vm.Amount = "1";
        fake.Before = async t => { await Task.Delay(5000, t); return new(false); };
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Single(preview.Calls);
        Assert.Equal(0, fake.Submitted);
        Assert.Contains("时长已到", vm.Notice);
    }

    [Fact]
    public async Task DeadlineAfterClickStillVerifiesReplyAndMeasuresExperience()
    {
        using var deadline = new CancellationTokenSource();
        fake.Progress = () => new(20 + fake.Submitted, 50, 2);
        fake.After = () => { deadline.Cancel(); return new(true); };
        var result = await new Operations(fake, new TaskJournal(Store)).ReplyAsync("A",
            Sample with { Forum = "旅行" }, true, deadline.Token, finishToken: CancellationToken.None);
        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Equal(1, result.ExperienceDelta);
        Assert.False(fake.ProgressCancelled);
    }

    [Fact]
    public async Task LostParentDoesNotSwitchToMainEditor()
    {
        var op = new Operations(fake, new TaskJournal(Store));
        fake.Before = _ => Task.FromResult(new Observation(false, Route: new("812", 0)));
        var success = await op.ReplyAsync("A", Sample, true, default, fresh: true);
        Assert.Contains("楼中楼", success.ResultText);
        fake.Before = _ => Task.FromResult(new Observation(false, Route: new(null, 0)));
        var stopped = await op.ReplyAsync("A", Sample, true, default, fresh: true);
        Assert.Equal(JobStatus.ManualInterventionRequired, stopped.Status);
        Assert.Equal(1, fake.Submitted);
    }

    [Fact]
    public async Task MeasurementTimeoutDoesNotBlockNextConfirmation()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲", "乙");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        int reads = 0;
        fake.Progress = () => ++reads % 2 == 0 ? throw new TimeoutException() : new(8, 50, 2);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, fake.Submitted);
        Assert.Contains("经验变化 未知", preview.Calls.Last().Previous);
    }

    [Theory]
    [InlineData(ReplyMode.Count, "0")]
    [InlineData(ReplyMode.Duration, "-1")]
    [InlineData(ReplyMode.Duration, "abc")]
    public async Task InvalidLoopInputNeverOpensPreview(ReplyMode mode, string amount)
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲");
        vm.ModeIndex = (int)mode;
        vm.Amount = amount;
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Empty(preview.Calls);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task LoopStopsAtObservedDailyGainIncludingAfterRestart()
    {
        var preview = new OfflinePreview { Approve = i => i <= 6 };
        var vm = await WithDrafts(preview, "甲");
        vm.ModeIndex = (int)ReplyMode.Continuous;
        fake.Progress = () => new(50 + fake.Submitted, 200, 6);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(4, fake.Submitted);
        Assert.Contains("+4", vm.ObservedToday);
        var restarted = CreateShell(preview);
        await restarted.HomeCommand.ExecuteAsync(null);
        await restarted.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(4, preview.Calls.Count);
        restarted.TierIndex = 1;
        await restarted.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(5, fake.Submitted);
    }

    [Fact]
    public async Task ObservedGainSeparatesDaysForumsAndAccountsAndIncludesBoundLegacyPosts()
    {
        var journal = new TaskJournal(Store);
        var e = new Entry("A", Today, "1", "回复", Sample.Url, JobStatus.Success, "", DateTime.Now, ExperienceDelta: 1);
        await journal.SaveAsync(e, default);
        await journal.SaveAsync(e with { Key = "2", Owner = "B" }, default);
        await journal.SaveAsync(e with { Key = "3", Date = Today.AddDays(-1) }, default);
        await journal.SaveAsync(e with { Key = "4", Forum = "音乐" }, default);
        await journal.SaveAsync(e with { Key = "5", Activity = "签到" }, default);
        await journal.SaveAsync(e with { Key = "6", Forum = "旅行", Target = "other", ExperienceDelta = 2 }, default);
        Assert.Equal(3, journal.ObservedGain("A", "旅行", Today, [Sample.Url]));
    }

    [Fact]
    public async Task UnknownRepeatKeepsParentAndBaselineOnRecheckAndNeverSpins()
    {
        var preview = new OfflinePreview { Approve = i => i < 4 };
        var vm = await WithDrafts(preview, "甲");
        vm.ModeIndex = (int)ReplyMode.Continuous;
        fake.Before = _ => Task.FromResult(new Observation(false, Route: new("123", 2)));
        fake.After = () => new(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal([false, true], preview.Calls.Select(c => c.CheckOnly));
        var entry = Assert.Single((await Store.ForAccount("A").ReadAccountAsync("A", default)).History);
        Assert.Equal(new ReplyRoute("123", 2), entry.Route);
        Assert.True(entry.Uncertain);
    }

    [Fact]
    public async Task ClosingDoesNotWaitForeverForUnresponsiveBrowser()
    {
        var vm = CreateShell();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = queue.EnqueueAsync("stalled", _ => never.Task, default);
        try
        {
            await vm.StopAsync().WaitAsync(TimeSpan.FromSeconds(7));
            Assert.True(vm.Token.IsCancellationRequested);
        }
        finally
        {
            never.SetResult();
            await stalled;
        }
    }

    [Fact]
    public async Task ClosingWhileRecheckingCancelsReadWithoutAnotherSubmission()
    {
        var vm = await WithDrafts(new OfflinePreview(), "待核验");
        fake.After = () => new(null);
        await vm.PreviewCommand.ExecuteAsync(null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Before = async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new(false);
        };
        var check = vm.PreviewCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await vm.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await check;
        Assert.False(vm.Busy);
        Assert.Equal(1, fake.Submitted);
        Assert.True(Assert.Single((await Store.ForAccount("A").ReadAccountAsync("A", default)).History).Uncertain);
    }

    [Fact]
    public async Task LoopCancellationWhileInspectingSkipsRemainingDrafts()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲", "乙");
        vm.ModeIndex = (int)ReplyMode.Count;
        vm.Amount = "2";
        fake.Before = token =>
        {
            vm.CancelCommand.Execute(null);
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new Observation(false));
        };
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Single(preview.Calls);
        Assert.Equal(0, fake.Submitted);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task EditedDraftInvalidatesConfirmationAndCannotBeSentAsBatch()
    {
        var preview = new OfflinePreview();
        var vm = await WithDrafts(preview, "甲", "乙");
        preview.Approve = _ => { vm.CurrentPost!.Draft = "修改"; return true; };
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Single(preview.Calls);
        await Assert.ThrowsAsync<SiteException>(() => new Operations(fake, new TaskJournal(Store))
            .ReplyAsync("A", vm.CurrentPost!.Snapshot(), true, default));
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task YesterdayCacheIsReadyWithoutSyncOrDetailPass()
    {
        var yesterday = DateTime.Today.AddDays(-1);
        var cache = new ForumCache("A", default, []).Merge([new("旅行", 6, 40, true)], yesterday);
        await Store.ForAccount("A").WriteAsync("forums", cache, default);
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        Assert.Equal("待核验", Assert.Single(vm.Forums).State);
        vm.Page = 3;
        Assert.Single(vm.ForumChoices);
        Assert.Empty(fake.ListReads);
        var inspections = 0;
        fake.Before = _ => { inspections++; return Task.FromResult(new Observation(false, 40, 6, 200)); };
        fake.After = () => new(true, 42, 6, 200);
        await vm.SignAllCommand.ExecuteAsync(null);
        Assert.Equal(1, inspections);
        Assert.Equal(1, fake.Submitted);
        Assert.Empty(fake.ListReads);
        var next = CreateShell();
        await next.HomeCommand.ExecuteAsync(null);
        Assert.True(next.Forums[0].Done);
        Assert.Equal(42, next.Forums[0].Experience);
        Assert.Equal(200, next.Forums[0].Model.ExperienceLimit);
        await next.SignAllCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Submitted);
        Assert.Equal(1, inspections);
        Assert.Empty(fake.ListReads);
    }

    [Fact]
    public async Task IncompleteSyncPreservesSelectionsAndPreviouslySavedRows()
    {
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        Assert.Empty(vm.Forums);
        fake.Before = _ => throw new InvalidOperationException("名单同步不得读取详情");
        await vm.SyncCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Forums.Count);
        vm.Forums[2].Selected = true;
        fake.Response = new([new("旅行")], false);
        await vm.SyncCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Forums.Count);
        Assert.True(vm.Forums[2].Selected);
        fake.Response = new([new("旅行"), new("新吧")], true);
        await vm.SyncCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Forums.Count);
        Assert.True(vm.Forums[0].Selected);
        Assert.Equal(3, (await Store.ForAccount("A").ReadAccountAsync("A", default)).Cache.Forums.Count(f => !f.IsFollowed));
        fake.MissingList = true;
        await vm.SyncCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Forums.Count);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task AccountsSwitchWithoutSharingForumsOrHistory()
    {
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        await vm.SyncCommand.ExecuteAsync(null);
        fake.Owner = "B";
        await vm.HomeCommand.ExecuteAsync(null);
        Assert.Empty(vm.Forums);
        await vm.SyncCommand.ExecuteAsync(null);
        Assert.Equal("音乐", Assert.Single(vm.Forums).Name);
        fake.Owner = "A";
        await vm.HomeCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Forums.Count);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.History);
        Assert.Empty(vm.Forums);
    }

    [Fact]
    public async Task PostPageLoadsOncePerAccountAndClearsPrivateChoices()
    {
        var vm = CreateShell();
        vm.Page = 3;
        Assert.Empty(fake.ListReads);
        vm.Page = 1;
        await vm.HomeCommand.ExecuteAsync(null);
        vm.Page = 3;
        await queue.WhenIdle;
        Assert.Equal(["A"], fake.ListReads);
        vm.ForumName = " 旅行 ";
        Assert.Equal(["旅行", "旅行日记", "我的旅行"], vm.ForumSuggestions.Select(f => f.Name));
        vm.ForumName = "BIL";
        Assert.Equal("bilibili", Assert.Single(vm.ForumSuggestions).Name);
        vm.Page = 2;
        vm.Forums[0].Selected = true;
        vm.Page = 3;
        Assert.Single(fake.ListReads);
        await vm.RefreshFollowedCommand.ExecuteAsync(null);
        Assert.True(vm.Forums[0].Selected);
        vm.ForumName = "旅行";
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.ForumChoices);
        Assert.Empty(vm.ForumName);
        fake.Owner = "B";
        await vm.HomeCommand.ExecuteAsync(null);
        await queue.WhenIdle;
        Assert.Equal(["A", "A", "B"], fake.ListReads);
        Assert.Equal("音乐", Assert.Single(vm.ForumChoices).Name);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task UnrecognizedFollowedPageDoesNotBlockManualTargetOrRetryOnNavigation()
    {
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        fake.MissingList = true;
        vm.Page = 3;
        await queue.WhenIdle;
        Assert.Equal("未识别关注列表", vm.Notice);
        vm.Page = 0;
        vm.Page = 3;
        Assert.Single(fake.ListReads);
        vm.ForumName = "手动目标";
        await vm.AddForumCommand.ExecuteAsync(null);
        Assert.True(vm.CanRemoveForum);
        fake.MissingList = false;
        await vm.RefreshFollowedCommand.ExecuteAsync(null);
        Assert.NotEmpty(vm.ForumChoices);
        Assert.Equal("手动目标", vm.ForumName);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task ManualAndFollowedTargetsCanBeSavedWithoutDuplicating()
    {
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        vm.Page = 3;
        await queue.WhenIdle;
        vm.ForumName = "  自定义  ";
        Assert.Empty(vm.ForumSuggestions);
        await vm.AddForumCommand.ExecuteAsync(null);
        vm.ForumName = "BILIBILI";
        await vm.AddForumCommand.ExecuteAsync(null);
        await vm.AddForumCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(vm.ForumSuggestions).Saved);
        await vm.RemoveForumCommand.ExecuteAsync(null);
        Assert.Contains(vm.ForumChoices, f => f.Name == "bilibili" && f.Followed && !f.Saved);
        var saved = await Store.ForAccount("A").LoadTargetsAsync(default);
        Assert.Equal(["自定义"], saved.Accounts["A"].Keys);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task AddCurrentPostSelectsItsForumPreservesDraftsAndStaysOnAccountPage()
    {
        var vm = CreateShell();
        vm.Page = 1;
        await vm.HomeCommand.ExecuteAsync(null);
        vm.ForumName = "之前的目标";
        vm.PostUrl = "https://tieba.baidu.com/p/456";
        fake.CurrentThread = new("原标题", Sample.Url, Forum: "旅行");
        await vm.AddCurrentPostCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.Page);
        Assert.Equal("旅行", vm.ForumName);
        Assert.Equal("https://tieba.baidu.com/p/456", vm.PostUrl);
        var row = Assert.Single(vm.Posts);
        Assert.Same(row, vm.CurrentPost);
        row.Draft = "第一条";
        row.AddDraftCommand.Execute(null);
        row.Draft = "第二条";
        row.Favorite = true;
        fake.CurrentThread = fake.CurrentThread with { Title = "新标题" };
        await vm.AddCurrentPostCommand.ExecuteAsync(null);
        Assert.Same(row, Assert.Single(vm.Posts));
        var data = await Store.ForAccount("A").ReadAccountAsync("A", default);
        var saved = Assert.Single(data.Targets.Accounts["A"]["旅行"]);
        Assert.Equal("新标题", saved.Title);
        Assert.True(saved.Favorite);
        Assert.Equal("第一条", saved.Draft);
        Assert.Equal("第二条", Assert.Single(saved.AdditionalDrafts!));
        Assert.Empty(data.History);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task CurrentPostIgnoresNonThreadAndRejectsSwitchedAccount()
    {
        var vm = CreateShell();
        vm.Page = 1;
        await vm.HomeCommand.ExecuteAsync(null);
        await vm.AddCurrentPostCommand.ExecuteAsync(null);
        Assert.Contains("不是帖子详情", vm.Notice);
        fake.CurrentThread = new("测试", Sample.Url, Forum: "旅行");
        fake.Owner = "B";
        await vm.AddCurrentPostCommand.ExecuteAsync(null);
        Assert.False(vm.LoggedIn);
        Assert.Empty((await Store.ForAccount("A").ReadAccountAsync("A", default)).Targets.Accounts);
        Assert.Empty((await Store.ForAccount("B").ReadAccountAsync("B", default)).Targets.Accounts);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task FixedPostsAndDraftsAreScopedByAccountAndForum()
    {
        var vm = CreateShell();
        await vm.HomeCommand.ExecuteAsync(null);
        async Task Bind(string forum, string id)
        {
            vm.ForumName = forum;
            vm.PostUrl = $"https://tieba.baidu.com/p/{id}?pn=2";
            await vm.AddPostCommand.ExecuteAsync(null);
        }
        await Bind("旅行", "123");
        vm.CurrentPost!.Draft = "模拟草稿";
        await vm.FavoriteCommand.ExecuteAsync(null);
        await Bind("旅行", "456");
        await Bind("旅行", "123");
        Assert.Equal(2, vm.Posts.Count);
        Assert.True(vm.CurrentPost!.Favorite);
        await vm.RemoveForumCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Posts.Count);
        await Bind("音乐", "789");
        Assert.Single(vm.Posts);
        Assert.Empty(vm.CurrentPost!.Draft);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.Posts);
        Assert.Null(vm.CurrentPost);
        fake.Owner = "B";
        await vm.HomeCommand.ExecuteAsync(null);
        vm.ForumName = "旅行";
        Assert.Empty(vm.Posts);
        await Bind("旅行", "123");
        Assert.Empty(vm.CurrentPost!.Draft);
        Assert.False(vm.CurrentPost.Favorite);
        fake.Owner = "A";
        await vm.HomeCommand.ExecuteAsync(null);
        vm.ForumName = "旅行";
        Assert.Equal("模拟草稿", vm.Posts.Single(p => p.Url.EndsWith("123")).Draft);
        var saved = await Store.ForAccount("A").LoadTargetsAsync(default);
        Assert.Equal(2, saved.Accounts["A"]["旅行"].Count);
        Assert.Empty(Assert.Single((await Store.ForAccount("B").LoadTargetsAsync(default)).Accounts["B"]["旅行"]).Draft);
        Assert.Equal(0, fake.Submitted);
    }

    [Fact]
    public async Task LegacyTargetsRemainBackedUpAndUnassigned()
    {
        var store = Store;
        await store.WriteAsync("targets", new { Forums = new[] { "旅行" }, Posts = new[] { Sample } }, default);
        Assert.Empty((await store.LoadTargetsAsync(default)).Accounts);
        Assert.Empty((await store.LoadTargetsAsync(default)).Accounts);
        var backup = await store.ReadAsync<System.Text.Json.JsonElement>("targets.legacy", default, default);
        Assert.Equal(Sample.Draft, backup.GetProperty("Posts")[0].GetProperty("Draft").GetString());
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class FakeSite : ITiebaService
    {
        public int Submitted;
        public bool ProgressCancelled;
        public Func<ForumProgress?> Progress = () => null;
        public Task<ForumProgress?> ReadForumProgressAsync(string owner, string forum, CancellationToken token)
        {
            Assert.Equal("A", owner);
            Assert.Equal("旅行", forum);
            ProgressCancelled = token.IsCancellationRequested;
            return Task.FromResult(Progress());
        }
        public Func<CancellationToken, Task<Observation>> Before = _ => Task.FromResult(new Observation(false, 8));
        public Func<Observation> After = () => new(true, 10);
        public Task<Observation> InspectSignAsync(string owner, string forum, CancellationToken token) => Before(token);
        public Task<bool> SubmitSignAsync(string owner, string forum, CancellationToken token) { Submitted++; return Task.FromResult(true); }
        public Task<Observation> VerifySignAsync(string owner, string forum, CancellationToken token) => Task.FromResult(After());
        public Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token) => Before(token);
        public Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token) => SubmitSignAsync(owner,"",token);
        public Task<Observation> VerifyReplyAsync(string owner, Post post, CancellationToken token) => Task.FromResult(After());
        public string Owner = "A";
        public bool MissingList;
        public readonly List<string> ListReads = [];
        public Task<AccountInfo> AccountAsync(bool home, CancellationToken token) =>
            Task.FromResult(new AccountInfo(LoginState.Authenticated, "模拟账号", Owner));
        public Task LogoutAsync(CancellationToken token) => Task.CompletedTask;
        public FollowedList? Response;
        public Task<FollowedList> FollowedAsync(string owner, CancellationToken token)
        {
            ListReads.Add(owner);
            if (MissingList) throw new SiteException(Problem.Layout, "未识别关注列表");
            return Task.FromResult(Response ?? new FollowedList(owner == "A"
                ? [new("我的旅行"), new("旅行日记"), new("旅行"), new("bilibili")] : [new("音乐")], true));
        }
        public Task<Post> ReadPostAsync(string owner, string forum, string url, CancellationToken token) =>
            Task.FromResult(new Post("模拟标题", url, Forum: forum));
        public Post? CurrentThread;
        public Task<Post?> ReadCurrentPostAsync(string owner, CancellationToken token) =>
            owner == Owner ? Task.FromResult(CurrentThread) : throw new SiteException(Problem.Login, "账号已切换");
        public Task OpenAsync(string url, CancellationToken token) => throw new NotSupportedException();
    }
}
