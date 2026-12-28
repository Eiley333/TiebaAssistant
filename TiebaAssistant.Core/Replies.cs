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

    public async Task<Entry> ReplyAsync(string owner, Post post, bool confirmed, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new SiteException(Problem.Login, "请先登录。");
        if (!confirmed || string.IsNullOrWhiteSpace(post.Draft) || CanonicalPost(post.Url) != post.Url)
            throw new SiteException(Problem.Restricted, "缺少明确确认、有效内容或官方帖子链接。");
        if (!await single.WaitAsync(0, token)) throw new InvalidOperationException("已有写任务。");
        try
        {
            var key = TaskJournal.ReplyKey(post.Url, post.Draft);
            var prior = journal.Find(owner, key);
            if (prior?.Done == true) return prior;
            var entry = new Entry(owner, DateOnly.FromDateTime(DateTime.Now), key, "回复", post.Url,
                JobStatus.Pending, "等待核验", DateTime.Now);
            return await ExecuteAsync(entry, prior,
                t => site.InspectReplyAsync(owner, post, t),
                t => site.SubmitReplyAsync(owner, post, t),
                t => site.VerifyReplyAsync(owner, post, t), token);
        }
        finally { single.Release(); }
    }
}
