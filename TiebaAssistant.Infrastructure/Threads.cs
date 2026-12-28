using AngleSharp.Dom;
using System.Web;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed partial class TiebaService
{
    public static List<Post> Candidates(IDocument dom, string keywords)
    {
        var terms = keywords.Split([' ', ',', '，', '、', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) throw new SiteException(Problem.MissingElement, "请输入标题关键词。");
        var links = dom.QuerySelectorAll("#thread_list .threadlist_title a,.threadlist_title a,a.thread-title,.thread-title a,.post-title a");
        var posts = links.Select(a => (Url: Operations.CanonicalPost(Link(a)?.AbsoluteUri ?? ""), Title: Text(a)))
            .Where(x => x.Url != null && x.Title.Length > 0).ToList();
        if (posts.Count == 0) throw new SiteException(Problem.Layout, "当前页面未识别到主题列表，待适配。");
        return posts.Where(x => terms.Any(t => x.Title.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(x => x.Url).Select(x => new Post(x.Title, x.Url!)).ToList();
    }

    public async Task<List<Post>> SearchAsync(string forum, string keywords, CancellationToken token)
    {
        await browser.NavigateAsync(ForumUri(forum), token);
        var page = await browser.ReadAsync(token);
        return await Task.Run(() =>
        {
            var dom = Parse(page);
            if (Identify(page.Location, dom).State == LoginState.Challenge)
                throw new SiteException(Problem.Restricted, "网页要求验证，已停止搜索。");
            if (!IsTieba(page.Location) || page.Location.AbsolutePath != "/f"
                || HttpUtility.ParseQueryString(page.Location.Query)["kw"] != forum)
                throw new SiteException(Problem.Layout, "无法核对目标贴吧。");
            return Candidates(dom, keywords);
        }, token);
    }

    public Task OpenAsync(string url, CancellationToken token)
    {
        var safe = Operations.CanonicalPost(url) ?? throw new SiteException(Problem.Layout, "不是有效的贴吧帖子链接。");
        return browser.NavigateAsync(new(safe), token);
    }

    // 登录后编辑器、本人楼层及经验节点均为待验证的候选结构。无明确证据则保持未知。
    public static Observation ReplyState(Uri uri, IDocument doc, AccountInfo account, Post post)
    {
        if (Operations.CanonicalPost(uri.AbsoluteUri) != post.Url)
            throw new SiteException(Problem.Layout, "帖子地址不匹配，已停止。");
        var title = Text(doc.QuerySelector(".core_title_txt,.core_title h1,.post-title,h1"));
        if (title.Length == 0 || post.Title != "指定帖子" && title != post.Title)
            throw new SiteException(Problem.Layout, "帖子标题无法核对，可能已关闭或发生变化。");
        var exp = Number(Text(doc.QuerySelector(".user-experience")), @"^(?:经验[:：]?\s*)?(\d+)");
        foreach (var floor in doc.QuerySelectorAll(".p_postlist .l_post"))
        {
            var author = Text(floor.QuerySelector(".d_author .p_author_name"));
            var body = Text(floor.QuerySelector(".d_post_content")).ReplaceLineEndings("\n");
            if (author == account.Display && body == post.Draft.Trim().ReplaceLineEndings("\n"))
                return new(true, exp);
        }
        return new(doc.Body?.HasAttribute("data-ta-editor") == true ? false : null, exp);
    }

    public async Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token)
    {
        await OpenAsync(post.Url, token);
        var (uri, dom, account) = await CurrentAsync(owner, token);
        return ReplyState(uri, dom, account, post);
    }

    public async Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token)
    {
        var (uri, dom, account) = await CurrentAsync(owner, token);
        if (ReplyState(uri, dom, account, post).Completed != false) return false;
        return await browser.ClickReplyAsync(account.Display, post, token);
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
