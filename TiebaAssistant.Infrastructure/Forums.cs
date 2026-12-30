using AngleSharp.Dom;
using System.Text.RegularExpressions;
using System.Web;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed partial class TiebaService
{
    public static Uri ForumUri(string name) => new(Home, "f?kw=" + Uri.EscapeDataString(name));
    private static Uri? Link(IElement? a)
    {
        var href = a?.GetAttribute("href");
        return !string.IsNullOrWhiteSpace(href) && Uri.TryCreate(Home, href, out var u) && IsTieba(u) ? u : null;
    }
    private static int? Number(string value, string pattern)
    {
        var m = Regex.Match(value, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    private static AccountInfo RequireAccount(Uri uri, IDocument doc, string owner)
    {
        var info = Identify(uri, doc);
        if (info.State == LoginState.Challenge)
            throw new SiteException(Problem.Restricted, "遇到安全验证或访问限制，请人工处理。");
        if (info.State == LoginState.Unknown)
            throw new SiteException(Problem.Layout, "当前网页无法确认账号，页面待适配。");
        if (info.State != LoginState.Authenticated || info.Owner != owner)
            throw new SiteException(Problem.Login, "登录已失效或账号变化，已停止任务。");
        return info;
    }

    private async Task<(Uri Url, IDocument Dom, AccountInfo Account)> CurrentAsync(string owner, CancellationToken token)
    {
        var page = await browser.ReadAsync(token);
        return await Task.Run(() =>
        {
            var dom = Parse(page);
            return (page.Location, dom, RequireAccount(page.Location, dom, owner));
        }, token);
    }

    private (string Owner, Uri First)? lastList;

    // 关注列表及分页结构待登录验证。仅读取明确的关注区域和页面实际提供的下一页链接。
    public static List<Forum> ExtractForums(IDocument dom)
    {
        var result = new Dictionary<string, Forum>(StringComparer.OrdinalIgnoreCase);
        var rows = dom.QuerySelectorAll("table.forum_table tr,.follow-forums li,.like_forum li,.follow-forums .forum-item,.u-f-item").ToList();
        if (dom.QuerySelectorAll("h1,h2,h3,caption").Any(h => Text(h) is "我关注的吧" or "我喜欢的吧" or "关注的吧"))
            rows.AddRange(dom.QuerySelectorAll("table tr,.forum-list li"));
        foreach (var row in rows)
        {
            var link = row.QuerySelectorAll("a[href]").Select(Link).FirstOrDefault(u => u?.AbsolutePath == "/f");
            if (link == null) continue;
            var name = HttpUtility.ParseQueryString(link.Query)["kw"]?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Contains('�')) continue;
            var text = Text(row);
            var level = Number(row.GetAttribute("data-level") ?? "", @"^(\d{1,2})$") ?? Number(text, @"(?:等级\s*[:：]?\s*|Lv\.?\s*)(\d+)") ?? Number(Text(row.QuerySelector(".level,.forum_level")), @"(\d+)");
            var exp = Number(text, @"经验\s*[:：]?\s*(\d+)") ?? Number(Text(row.QuerySelector(".exp,.experience")), @"(\d+)");
            bool? signed = text.Contains("已签到") ? true : text.Contains("未签到") ? false : null;
            result.TryAdd(name, new(name, level, exp, signed));
        }
        return result.Values.ToList();
    }

    public async Task<FollowedList> FollowedAsync(string owner, CancellationToken token)
    {
        var result = new Dictionary<string, Forum>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<Uri>();
        string? listPath = null;
        Uri? first = null;
        for (int i = 0; i < 100; i++)
        {
            var (uri, dom, _) = await CurrentAsync(owner, token);
            // 常驻时侧栏可能仍是昨日页面。同步时重新加载首页，直接签到不走此路径。
            if (i == 0 && (dom.Body?.HasAttribute("data-ta-title") == true ||
                uri.AbsolutePath is "/" or "/f" && dom.Body?.HasAttribute("data-ta-profile") == true))
            {
                await browser.NavigateAsync(Home, token);
                continue;
            }
            var section = dom.QuerySelector(".follow-forums");
            if (section != null && dom.Body?.HasAttribute("data-ta-profile") == true)
            {
                for (var batch = 0; batch < 100; batch++)
                {
                    var previous = section.QuerySelectorAll("li").Length;
                    var more = section.GetAttribute("data-ta-more");
                    if (more is null or "收起" or "收起全部")
                    {
                        var all = await Task.Run(() => ExtractForums(dom), token);
                        if (all.Count == 0 || all.Count != previous)
                            throw new SiteException(Problem.Layout, "列表有重复或无法识别的贴吧，请核对。");
                        return new(all, batch > 0 || more is "收起" or "收起全部");
                    }
                    if (more != "展开全部" || !await browser.ExpandFollowedAsync(token))
                        throw new SiteException(Problem.Layout, "无法确认关注列表是否完整，请查看官网侧栏。");
                    for (var poll = 0; poll < 8; poll++)
                    {
                        await Task.Delay(750, token);
                        (uri, dom, _) = await CurrentAsync(owner, token);
                        section = dom.QuerySelector(".follow-forums")
                            ?? throw new SiteException(Problem.Layout, "关注区域已变化，请重新检测。");
                        if (section.QuerySelectorAll("li").Length > previous) break;
                        if (poll == 7) throw new SiteException(Problem.Layout, "展开后没有新增条目，已停止。");
                    }
                }
                throw new SiteException(Problem.Layout, "展开批次超出范围，请人工检查。");
            }
            var rows = await Task.Run(() => ExtractForums(dom), token);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var middle = int.TryParse(query["page"] ?? query["pn"], out var pn) && pn > 1 ||
                dom.QuerySelectorAll("a[href]").Any(a => Text(a) is "上一页" or "上页");
            if (i == 0 && (rows.Count == 0 || middle) && lastList is { } saved &&
                saved.Owner == owner && saved.First != uri)
            {
                await browser.NavigateAsync(saved.First, token);
                continue;
            }
            if (first == null && middle)
                throw new SiteException(Problem.Layout, "请从完整关注列表的第一页开始同步。");
            if (rows.Count == 0)
            {
                var list = dom.QuerySelectorAll("a[href]").Where(a => Text(a) is "我关注的吧" or "我喜欢的吧" or "关注的吧")
                    .Select(Link).FirstOrDefault(u => u != null && u.AbsolutePath.StartsWith("/i/"));
                if (i == 0 && list != null) { await browser.NavigateAsync(list, token); continue; }
                throw new SiteException(Problem.Layout, "未识别完整关注列表。请在账号管理中打开“我关注的吧”后重新同步，页面待适配。");
            }
            if (!visited.Add(uri)) throw new SiteException(Problem.Layout, "关注列表分页重复，已停止。");
            first ??= uri;
            foreach (var row in rows) result.TryAdd(row.Name, row);
            var next = dom.QuerySelectorAll("a").FirstOrDefault(a => Text(a) is "下一页" or "下页");
            if (next == null)
            {
                // 只复用本次会话中已验证的列表路径，绝不保存原始查询串。
                if (first.AbsolutePath.StartsWith("/i/") && first.Query.Length == 0)
                    lastList = (owner, new Uri(Home, first.AbsolutePath));
                return new(result.Values, visited.Count > 1);
            }
            listPath ??= uri.AbsolutePath;
            var url = Link(next);
            if (url == null || url.AbsolutePath != listPath || !listPath.StartsWith("/i/") || visited.Contains(url))
                throw new SiteException(Problem.Layout, "无法安全确认下一页，已停止同步。");
            await Task.Delay(700, token);
            await browser.NavigateAsync(url, token);
        }
        throw new SiteException(Problem.Layout, "关注列表页数超出范围，请人工检查。");
    }

    private static IElement? ForumPanel(Uri url, IDocument dom, string name)
    {
        var modern = dom.QuerySelector(".ta-forum");
        var label = modern != null ? modern.GetAttribute("data-name") :
            Text(dom.QuerySelector(".card_title_fname,.forum_name,.forum-header h1") ?? dom.QuerySelector(".forum-name"));
        if (!IsTieba(url) || url.AbsolutePath != "/f" || !string.Equals(HttpUtility.ParseQueryString(url.Query)["kw"], name, StringComparison.OrdinalIgnoreCase)
            || !(string.Equals(label, name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(label, name + "吧", StringComparison.OrdinalIgnoreCase)))
            throw new SiteException(Problem.Layout, "无法核对贴吧名称，请人工检查。");
        return modern;
    }

    private static ForumProgress? ProgressOf(IElement panel)
    {
        var match = Regex.Match(panel.GetAttribute("data-progress") ?? "",
            @"^经验\s*[:：]?\s*(\d+)\s*/\s*(\d+)\s*$", RegexOptions.None, TimeSpan.FromMilliseconds(100));
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var current) ||
            !int.TryParse(match.Groups[2].Value, out var limit) || limit <= 0 || current > limit) return null;
        return new(current, limit, Number(panel.GetAttribute("data-level") ?? "", @"^(\d{1,2})$"));
    }

    public async Task<ForumProgress?> ReadForumProgressAsync(string owner, string forum, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await browser.NavigateAsync(ForumUri(forum), limit.Token);
            for (var i = 0; ; i++)
            {
                var (uri, dom, _) = await CurrentAsync(owner, limit.Token);
                var panel = ForumPanel(uri, dom, forum);
                if (panel == null) return null;
                var progress = ProgressOf(panel);
                if (progress != null || i == 3) return progress;
                await Task.Delay(400, limit.Token);
            }
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("读取本人经验超时。", ex);
        }
    }

    public static Observation SignState(Uri url, IDocument dom, string name)
    {
        var modern = ForumPanel(url, dom, name);
        if (modern != null)
        {
            if (modern.HasAttribute("data-ta-unfollowed"))
                throw new SiteException(Problem.Layout, "页面显示尚未关注该吧，请核对关注列表。");
            var level = Number(modern.GetAttribute("data-level") ?? "", @"^(\d{1,2})$");
            var progress = ProgressOf(modern);
            bool? signed = modern.GetAttribute("data-sign") switch
            {
                "已签到" or "已签" or "今日已签到" or "今日已签" => true,
                string value when Regex.IsMatch(value, @"^连签\s*[1-9][0-9]{0,5}\s*天$") => true,
                "签到" => false,
                _ => null
            };
            return new(signed, progress?.Current, level, progress?.Limit);
        }
        var area = dom.QuerySelector("#sign_mod");
        if (area == null) throw new SiteException(Problem.MissingElement, "签到区域待适配。");
        var already = area.QuerySelectorAll("a,button,span,div").Any(e => Text(e) is "已签" or "已签到" or "今日已签到" or "今日已签");
        var action = area.QuerySelectorAll("button,a,[role=button]").Count(e => Text(e) is "签到" or "签到领经验");
        var experience = Number(Text(dom.QuerySelector(".exp-value,.user-experience")), @"^(?:经验[:：]?\s*)?(\d+)");
        return new(already ? true : action == 1 ? false : null, experience);
    }

    public async Task<Observation> InspectSignAsync(string owner, string forum, CancellationToken token)
    {
        await browser.NavigateAsync(ForumUri(forum), token);
        var (uri, dom, _) = await CurrentAsync(owner, token);
        return SignState(uri, dom, forum);
    }

    public async Task<bool> SubmitSignAsync(string owner, string forum, CancellationToken token)
    {
        var (uri, dom, account) = await CurrentAsync(owner, token);
        if (SignState(uri, dom, forum).Completed != false) return false;
        return await browser.ClickSignAsync(account.Display, forum, dom.Body?.GetAttribute("data-ta-profile"), token);
    }

    public async Task<Observation> VerifySignAsync(string owner, string forum, CancellationToken token)
    {
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(1200, token);
            var (uri, dom, _) = await CurrentAsync(owner, token);
            var result = SignState(uri, dom, forum);
            if (result.Completed != true) continue;
            // 新版连签文案先更新，经验条可能仍为提交前的值。重新读取目标页核实。
            if (dom.QuerySelector(".ta-forum")?.GetAttribute("data-sign")?.StartsWith("连签") == true)
                return await InspectSignAsync(owner, forum, token);
            return result;
        }
        return new(null);
    }
}
