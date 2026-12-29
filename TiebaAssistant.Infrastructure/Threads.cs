using AngleSharp.Dom;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed partial class TiebaService
{
    public Task OpenAsync(string url, CancellationToken token)
    {
        var safe = Operations.CanonicalPost(url) ?? throw new SiteException(Problem.Layout, "不是有效的贴吧帖子链接。");
        return browser.NavigateAsync(new(safe), token);
    }

    private static string CheckThread(Uri uri, IDocument doc, string url, string forum)
    {
        if (Operations.CanonicalPost(uri.AbsoluteUri) != url)
            throw new SiteException(Problem.Layout, "帖子地址不匹配，已停止。");
        var title = doc.Body?.GetAttribute("data-ta-title");
        var actual = doc.Body?.GetAttribute("data-ta-forum");
        if (title == null && doc.Body?.HasAttribute("data-ta-profile") != true)
        {
            var headings = doc.QuerySelectorAll(".core_title_txt,.core_title h1,.post-title");
            if (headings.Length == 1) title = Text(headings[0]);
            var labels = doc.QuerySelectorAll(".card_title_fname,.forum-header .forum-name");
            if (labels.Length == 1) actual = Text(labels[0]);
        }
        if (string.IsNullOrWhiteSpace(title))
            throw new SiteException(Problem.Layout, "未识别帖子主标题，请打开链接检查帖子是否可见。");
        if (forum.Length > 0 && !string.Equals(actual, forum, StringComparison.OrdinalIgnoreCase) &&
            !(doc.Body?.HasAttribute("data-ta-profile") != true && actual == forum + "吧"))
            throw new SiteException(Problem.Layout, "所属贴吧与所选贴吧不符或无法识别，请核对链接和吧名。");
        return title;
    }

    private async Task<(Uri Url, IDocument Dom, AccountInfo Account)> LoadThreadAsync(
        string owner, string url, CancellationToken token)
    {
        await OpenAsync(url, token);
        for (int i = 0; ; i++)
        {
            var current = await CurrentAsync(owner, token);
            if (i >= 5 || current.Dom.Body?.HasAttribute("data-ta-title") == true ||
                current.Dom.Body?.HasAttribute("data-ta-profile") != true ||
                Operations.CanonicalPost(current.Url.AbsoluteUri) != url) return current;
            await Task.Delay(400, token);
        }
    }

    public async Task<Post> ReadPostAsync(string owner, string forum, string url, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(forum)) throw new SiteException(Problem.Layout, "请先选择贴吧。");
        var (uri, dom, _) = await LoadThreadAsync(owner, url, token);
        return new(CheckThread(uri, dom, url, forum), url, Forum: forum);
    }

    public static Observation ReplyState(Uri uri, IDocument doc, AccountInfo account, Post post)
    {
        var title = CheckThread(uri, doc, post.Url, post.Forum);
        if (title != post.Title)
            throw new SiteException(Problem.Layout, "帖子标题已变化，请打开原帖核对后重新绑定。");
        var exp = Number(Text(doc.QuerySelector(".user-experience")), @"^(?:经验[:：]?\s*)?(\d+)");
        var draft = post.Draft.Trim().ReplaceLineEndings("\n");
        if (doc.Body?.HasAttribute("data-ta-profile") == true)
        {
            if (doc.QuerySelectorAll(".ta-own-reply").Any(e => Text(e).ReplaceLineEndings("\n") == draft))
                return new(true, exp);
        }
        else foreach (var floor in doc.QuerySelectorAll(".p_postlist .l_post"))
        {
            var author = Text(floor.QuerySelector(".d_author .p_author_name"));
            var body = Text(floor.QuerySelector(".d_post_content")).ReplaceLineEndings("\n");
            if (author == account.Display && body == draft) return new(true, exp);
        }
        return new(doc.Body?.HasAttribute("data-ta-editor") == true ? false : null, exp);
    }

    public async Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token)
    {
        var (uri, dom, account) = await LoadThreadAsync(owner, post.Url, token);
        return ReplyState(uri, dom, account, post);
    }

    public async Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token)
    {
        var (uri, dom, account) = await CurrentAsync(owner, token);
        if (ReplyState(uri, dom, account, post).Completed != false) return false;
        return await browser.ClickReplyAsync(account.Display, post, token, dom.Body?.GetAttribute("data-ta-profile"));
    }

    public async Task<Observation> VerifyReplyAsync(string owner, Post post, CancellationToken token)
    {
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(1500, token);
            var (uri, dom, account) = await CurrentAsync(owner, token);
            var state = ReplyState(uri, dom, account, post);
            if (state.Completed == true) return state;
        }
        return new(null);
    }
}
