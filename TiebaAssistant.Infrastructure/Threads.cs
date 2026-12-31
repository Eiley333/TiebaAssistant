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

    public async Task<Post?> ReadCurrentPostAsync(string owner, CancellationToken token)
    {
        // 账号、链接和标题来自同一次可见页面读取，保留当前楼层、分页和滚动位置。
        var (uri, dom, _) = await CurrentAsync(owner, token).ConfigureAwait(false);
        var url = Operations.CanonicalPost(uri.AbsoluteUri);
        if (url == null) return null;
        var forum = dom.Body?.GetAttribute("data-ta-forum");
        if (dom.Body?.HasAttribute("data-ta-profile") != true)
        {
            // 旧版必须有明确的吧链接，不能凭显示名删掉末尾的“吧”。
            var labels = dom.QuerySelectorAll(".card_title_fname,.forum-header .forum-name");
            forum = labels.Length == 1 && Link(labels[0]) is { AbsolutePath: "/f" } link
                ? System.Web.HttpUtility.ParseQueryString(link.Query)["kw"] : null;
        }
        forum = forum?.Trim();
        if (string.IsNullOrEmpty(forum) || forum.Length > 64 || forum.Contains('�') || forum.Any(char.IsControl))
            throw new SiteException(Problem.Layout, "无法确认当前帖子的所属贴吧，未添加。请等待帖子详情加载完成。");
        return new Post(CheckThread(uri, dom, url, forum).Trim(), url, Forum: forum);
    }

    public static Observation ReplyState(Uri uri, IDocument doc, AccountInfo account, Post post)
    {
        var title = CheckThread(uri, doc, post.Url, post.Forum);
        if (title != post.Title)
            throw new SiteException(Problem.Layout, "帖子标题已变化，请打开原帖核对后重新绑定。");
        var exp = Number(Text(doc.QuerySelector(".user-experience")), @"^(?:经验[:：]?\s*)?(\d+)");
        var draft = post.Draft.Trim().ReplaceLineEndings("\n");
        bool Same(IElement e) => Text(e).ReplaceLineEndings("\n") == draft;
        var modern = doc.Body?.HasAttribute("data-ta-profile") == true;
        var floors = doc.QuerySelectorAll(".ta-own-reply");
        var parent = post.Route?.ParentId;
        int matches;
        bool ready = doc.Body?.HasAttribute("data-ta-editor") == true;
        if (modern)
        {
            if (post.Route == null && !post.Fresh && floors.Any(Same)) return new(true, exp);
            if (post.Route == null && floors.Length > 0)
            {
                parent = floors[0].GetAttribute("data-floor");
                if (string.IsNullOrEmpty(parent)) return new(null, exp);
            }
            if (parent != null)
            {
                var found = floors.Where(e => e.GetAttribute("data-floor") == parent).ToList();
                if (found.Count != 1) return new(null, exp);
                ready = found[0].HasAttribute("data-can-reply");
                matches = doc.QuerySelectorAll(".ta-child").Count(e => e.GetAttribute("data-parent") == parent && Same(e));
            }
            else matches = floors.Count(Same);
        }
        else
        {
            if (parent != null) return new(null, exp);
            matches = doc.QuerySelectorAll(".p_postlist .l_post").Count(f =>
                Text(f.QuerySelector(".d_author .p_author_name")) == account.Display &&
                f.QuerySelector(".d_post_content") is { } body && Same(body));
        }
        if (post.Route is { } route)
        {
            if (matches > route.Matches) return new(true, exp, Route: route);
            if (matches < route.Matches) return new(null, exp, Route: route);
        }
        else if (!post.Fresh && matches > 0) return new(true, exp);
        return new(ready ? false : null, exp, Route: post.Route ?? new ReplyRoute(parent, matches));
    }

    public async Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token)
    {
        var (uri, dom, account) = await LoadThreadAsync(owner, post.Url, token);
        // 热门排序可能只显示少量楼层。只浏览可见的倒序列表，限制懒加载次数。
        bool Found() => post.Route is { ParentId: null }
            ? ReplyState(uri, dom, account, post).Completed == true
            : dom.QuerySelectorAll(".ta-own-reply").Any(e =>
                post.Route?.ParentId == null || e.GetAttribute("data-floor") == post.Route.ParentId);
        if (dom.Body?.GetAttribute("data-ta-profile") is { } profile && dom.Body.HasAttribute("data-ta-sort") &&
            !Found())
        {
            for (int i = 0; i < 7 && !Found(); i++)
            {
                _ = ReplyState(uri, dom, account, post);
                bool sort = dom.Body?.GetAttribute("data-ta-sort") != "newest";
                var count = dom.Body?.GetAttribute("data-ta-count");
                if (sort && i > 0 || !await browser.BrowseRepliesAsync(post.Url, profile, sort, token))
                    throw new SiteException(Problem.Layout, "无法核对回帖列表，已停止。");
                await Task.Delay(sort ? 2000 : 1500, token);
                (uri, dom, account) = await CurrentAsync(owner, token);
                if (dom.Body?.GetAttribute("data-ta-sort") != "newest" || dom.Body.GetAttribute("data-ta-count") == "0")
                    throw new SiteException(Problem.Layout, "倒序楼层尚未加载，已停止。");
                if (!sort && count == dom.Body.GetAttribute("data-ta-count")) break;
            }
        }
        return ReplyState(uri, dom, account, post);
    }

    public async Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token)
    {
        var (uri, dom, account) = await CurrentAsync(owner, token);
        var state = ReplyState(uri, dom, account, post);
        if (state.Completed != false) return false;
        post = post with { Route = state.Route };
        return await browser.ClickReplyAsync(account.Display, post, token, dom.Body?.GetAttribute("data-ta-profile"));
    }

    public async Task<Observation> VerifyReplyAsync(string owner, Post post, CancellationToken token)
    {
        // 有的帖子发布后只收起编辑器，当前页面的楼中楼列表仍保留旧内容。
        // 先看本页，再重新打开原帖一次。全程沿用提交前持久化的父楼和同文数量。
        for (int i = 1; i <= 3; i++)
        {
            await Task.Delay(600 * i, token);
            var (uri, dom, account) = await CurrentAsync(owner, token);
            var state = ReplyState(uri, dom, account, post);
            if (state.Completed == true) return state;
            if (i == 3 && state.Completed == null)
                throw new SiteException(Problem.Layout, "无法核对回复区域或原楼层，请检查页面。");
        }

        if (post.Route == null) return new(null);
        var refreshed = await InspectReplyAsync(owner, post, token);
        if (refreshed.Completed == true) return refreshed;

        // 楼层和楼中楼正文可能分批加载，给已定位的原楼层一次短暂的渲染时间。
        for (int i = 0; i < 2; i++)
        {
            await Task.Delay(1000, token);
            var (uri, dom, account) = await CurrentAsync(owner, token);
            refreshed = ReplyState(uri, dom, account, post);
            if (refreshed.Completed == true) return refreshed;
        }
        if (refreshed.Completed == null)
            throw new SiteException(Problem.Layout, "重新打开原帖后无法核对原楼层，请人工检查。");
        return new(null, Route: post.Route);
    }
}
