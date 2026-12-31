namespace TiebaAssistant.Core;

public sealed partial class Operations
{
    public static string? CanonicalPost(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https"
            || u.IdnHost != "tieba.baidu.com" || !u.IsDefaultPort || u.UserInfo.Length != 0
            || !System.Text.RegularExpressions.Regex.IsMatch(u.AbsolutePath, @"^/p/[1-9][0-9]{0,19}/?$")) return null;
        return "https://tieba.baidu.com" + u.AbsolutePath.TrimEnd('/');
    }

    public async Task<Entry> ReplyAsync(string owner, Post post, bool confirmed, CancellationToken token,
        Func<ForumProgress, CancellationToken, Task>? observed = null, bool fresh = false,
        CancellationToken? finishToken = null, Action? verifying = null)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new SiteException(Problem.Login, "请先登录。");
        if (!confirmed || post.AdditionalDrafts is { Length: > 0 } ||
            string.IsNullOrWhiteSpace(post.Draft) || CanonicalPost(post.Url) != post.Url)
            throw new SiteException(Problem.Restricted, "缺少明确确认、有效内容或官方帖子链接。");
        if (!await single.WaitAsync(0, token)) throw new InvalidOperationException("已有写任务。");
        try
        {
            var baseKey = TaskJournal.ReplyKey(post.Url, post.Draft);
            var pending = journal.PendingReply(owner, baseKey);
            var key = fresh ? $"{baseKey}/{Guid.NewGuid():N}" : baseKey;
            var prior = pending ?? journal.Find(owner, key);
            if (prior?.Done == true) return prior;
            post = post with { Route = pending?.Route, Fresh = pending == null && fresh };
            // 已经在本帖核实过本人楼层时，列表加载不完整不能使后续回复改发到主帖。
            bool knownFloor = pending == null && journal.Entries.Any(e => e.Owner == owner && e.Target == post.Url &&
                e.Activity == "回复" && e.Done && e.Route != null);
            var entry = pending ?? new Entry(owner, DateOnly.FromDateTime(DateTime.Now), key, "回复", post.Url,
                JobStatus.Pending, "等待核验", DateTime.Now, Forum: post.Forum);
            ForumProgress? baseline = null;
            string? missingReason = null;
            async Task<Observation> Inspect(CancellationToken ct)
            {
                // 只读复核旧任务时不能把现在的数值当成当时的基线。
                if (!string.IsNullOrWhiteSpace(post.Forum) && prior?.Uncertain != true &&
                    prior?.Status != JobStatus.UnknownResult)
                {
                    try
                    {
                        baseline = await site.ReadForumProgressAsync(owner, post.Forum, ct);
                        missingReason = baseline == null ? "未读到回复前的经验" : null;
                    }
                    catch (Exception ex) when (Labels.Describe(ex).Code is Problem.Network or Problem.Timeout)
                    {
                        // 仅辅助读取超时或断网可以降级，登录、验证和页面核对失败仍停止。
                        baseline = null;
                        missingReason = $"回复前读取经验失败（{Labels.Describe(ex).Message}）";
                    }
                }
                ct.ThrowIfCancellationRequested();
                var state = await site.InspectReplyAsync(owner, post, ct);
                if (knownFloor && state.Completed == false && state.Route is { ParentId: null })
                    throw new SiteException(Problem.Layout, "未能重新定位此前的本人楼层，请打开帖子检查。");
                if (state.Route != null) post = post with { Route = state.Route };
                if (state.Experience.HasValue) missingReason = null;
                return state;
            }
            var result = await ExecuteAsync(entry, prior, Inspect,
                t => site.SubmitReplyAsync(owner, post, t),
                t =>
                {
                    verifying?.Invoke();
                    return site.VerifyReplyAsync(owner, post, finishToken ?? t);
                }, token,
                () => missingReason == null ? "回复已确认" : $"回复已确认，{missingReason}");
            if (result.Status != JobStatus.Success || baseline == null) return result;

            // 本人楼层已经核实并落盘。此后的经验读取不能改变回复成功状态或触发重发。
            // 时间上限只限制新提交，已发送的内容仍可核对。手动取消始终有效。
            token = finishToken ?? token;
            Entry updated;
            try
            {
                var current = await site.ReadForumProgressAsync(owner, post.Forum, token);
                if (current == null || current == baseline)
                {
                    await Task.Delay(2000, token);
                    current = await site.ReadForumProgressAsync(owner, post.Forum, token);
                }
                var delta = current?.ChangeFrom(baseline);
                if (current != null && observed != null) await observed(current, token);
                updated = result with
                {
                    ExperienceDelta = delta,
                    Note = delta != null ? $"回复已确认，经验 {baseline.Current} → {current!.Current}"
                        : current == null ? "回复已确认，未读到回复后的经验" : "回复已确认，前后经验进度不可比较"
                };
            }
            catch (Exception error)
            {
                var (code, hint) = Labels.Describe(error);
                updated = result with { Problem = code, Note = $"回复已确认，经验核对未完成（{hint}）", ExperienceDelta = null };
            }
            await journal.SaveAsync(updated, CancellationToken.None);
            return updated;
        }
        finally { single.Release(); }
    }
}
