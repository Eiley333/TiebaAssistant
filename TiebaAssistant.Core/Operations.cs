namespace TiebaAssistant.Core;

public sealed partial class Operations(ITiebaService site, TaskJournal journal)
{
    private readonly SemaphoreSlim single = new(1, 1);
    public PauseGate Pause { get; } = new();

    public static async Task<T> ReadAsync<T>(Func<CancellationToken,Task<T>> read, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            try { return await read(token); }
            catch (Exception e) when (i < 1 && Labels.Describe(e).Code is Problem.Network or Problem.Timeout)
            {
                await Task.Delay(800, token);
            }
        }
    }

    public async Task SignAsync(string owner, IEnumerable<Forum> forums, DateOnly date,
        IProgress<(int Done, int Total)>? progress, CancellationToken token,
        Func<string, Observation, CancellationToken, Task>? observed = null)
    {
        if (string.IsNullOrEmpty(owner)) throw new SiteException(Problem.Login, "请先登录。");
        if (!await single.WaitAsync(0, token)) throw new InvalidOperationException("已有写任务。");
        try
        {
            var list = forums.Where(f => f.IsFollowed).Select(f => f.ForDay(date))
                .DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            int done = 0;
            progress?.Report((0, list.Count));
            foreach (var f in list)
            {
                await Pause.WaitAsync(token);
                if (date != DateOnly.FromDateTime(DateTime.Now))
                    throw new SiteException(Problem.Timeout, "日期已变化，已停止本次任务，请重新选择签到范围。");
                var key = TaskJournal.SignKey(f.Name, date);
                var prior = journal.Find(owner, key);
                if (prior?.Done != true)
                {
                    var entry = new Entry(owner, date, key, "签到", f.Name, JobStatus.Pending, "等待签到", DateTime.Now);
                    if (f.Signed == true)
                    {
                        await journal.SaveAsync(entry with { Status = JobStatus.AlreadyCompleted, Note = "关注列表显示已签到" }, token);
                    }
                    else
                    {
                        async Task<Observation> ObserveAsync(bool verify, CancellationToken ct)
                        {
                            var data = verify ? await site.VerifySignAsync(owner, f.Name, ct)
                                : await site.InspectSignAsync(owner, f.Name, ct);
                            if (observed != null) await observed(f.Name, data, ct);
                            return data;
                        }
                        var result = await ExecuteAsync(entry, prior,
                            t => ObserveAsync(false, t),
                            t => site.SubmitSignAsync(owner, f.Name, t),
                            t => ObserveAsync(true, t), token);
                        if (!result.Done) return;
                    }
                }
                progress?.Report((++done, list.Count));
                if (done < list.Count && prior?.Done != true && f.Signed != true)
                    await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
        finally { Pause.Resume(); single.Release(); }
    }

    private async Task<Entry> ExecuteAsync(Entry entry, Entry? prior,
        Func<CancellationToken,Task<Observation>> inspect, Func<CancellationToken,Task<bool>> submit,
        Func<CancellationToken,Task<Observation>> verify, CancellationToken token, Func<string>? successNote = null)
    {
        bool uncertain = prior?.Uncertain == true || prior?.Status == JobStatus.UnknownResult;
        async Task<Entry> Save(JobStatus status, string note, Problem problem = Problem.None, int? delta = null)
        {
            var item = entry with { Status = status, Note = note, Problem = problem, At = DateTime.Now,
                Uncertain = uncertain, ExperienceDelta = delta };
            // 提交前后的状态落盘不能随用户取消而丢失。
            await journal.SaveAsync(item, CancellationToken.None);
            return item;
        }

        try
        {
            if (!uncertain) await Save(JobStatus.Running, "正在核对页面");
            var before = await ReadAsync(inspect, token);
            if (before.Route != null) entry = entry with { Route = before.Route };
            if (before.Completed == true)
            {
                uncertain = false;
                return await Save(JobStatus.AlreadyCompleted, "页面已确认完成");
            }
            if (uncertain) return await Save(JobStatus.UnknownResult, "先前结果未能确认，禁止重复提交");
            if (before.Completed == null)
                return await Save(JobStatus.ManualInterventionRequired, "页面状态未知，待适配", Problem.Layout);
            await Pause.WaitAsync(token);
            if (DateOnly.FromDateTime(DateTime.Now) != entry.Date)
                return await Save(JobStatus.Cancelled, "跨日停止，请重新加载");
            uncertain = true;
            await Save(JobStatus.UnknownResult, "已登记提交意图，等待网页确认");
            token.ThrowIfCancellationRequested();
            if (!await submit(token))
            {
                uncertain = false;
                return await Save(JobStatus.ManualInterventionRequired, "未提交，页面或控件已变化", Problem.MissingElement);
            }
            var after = await verify(token);
            if (after.Completed != true)
                return await Save(JobStatus.UnknownResult, entry.Activity == "回复"
                    ? "未确认新增的本人回复，请查看原帖。再次选择相同内容时只核对，不重发。"
                    : "未发现完成证据，请人工核实");
            uncertain = false;
            return await Save(JobStatus.Success, successNote?.Invoke() ?? "网页已确认完成",
                delta: after.Experience - before.Experience);
        }
        catch (Exception error)
        {
            var (code, message) = Labels.Describe(error);
            var status = code switch
            {
                Problem.Login => JobStatus.LoginExpired,
                Problem.Layout or Problem.MissingElement or Problem.Restricted => JobStatus.ManualInterventionRequired,
                _ when uncertain => JobStatus.UnknownResult,
                _ when error is OperationCanceledException => JobStatus.Cancelled,
                _ => JobStatus.Failed
            };
            var result = await Save(status, uncertain ? message + "，结果待核实" : message, code);
            if (error is OperationCanceledException or IOException or UnauthorizedAccessException) throw;
            return result;
        }
    }
}
