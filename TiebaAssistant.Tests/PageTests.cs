using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.Tests;

public class PageTests
{
    internal static string Html(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file + ".html"));
    private static readonly Uri List = new("https://tieba.baidu.com/i/fixture");
    private static readonly Uri Travel = TiebaService.ForumUri("旅行");
    private static AccountInfo Login(string name) =>
        TiebaService.Identify(List, TiebaService.Parse(new(List, Html(name))));

    [Theory]
    [InlineData("guest", LoginState.LoggedOut)]
    [InlineData("auth", LoginState.Authenticated)]
    [InlineData("challenge", LoginState.Challenge)]
    [InlineData("forum", LoginState.Unknown)]
    public void DetectsLoginFromHeaderOnly(string file, LoginState expected) => Assert.Equal(expected, Login(file).State);

    [Fact]
    public async Task PaginatesAndDeduplicates()
    {
        var fake = new FakeBrowser(List, Html("auth") + Html("page1"), Html("auth") + Html("page2"));
        var rows = await new TiebaService(fake).FollowedAsync(Login("auth").Owner, default);
        Assert.Equal(["旅行", "动画", "书"], rows.Select(x => x.Name));
        Assert.Equal(new Forum("旅行", 5, 102, true), rows[0]);
        Assert.False(rows[1].Signed);
        Assert.Null(rows[2].Signed);
        Assert.Null(rows[2].Experience);
        Assert.Equal("?page=2", fake.Location.Query);
    }

    [Fact]
    public async Task CannotReplaceListWithLastPage()
    {
        var page1 = Html("auth") + Html("page1");
        var page2 = Html("auth") + Html("page2");
        var browser = new FakeBrowser(List, page1, page2);
        var site = new TiebaService(browser);
        var owner = Login("auth").Owner;
        Assert.Equal(3, (await site.FollowedAsync(owner, default)).Count);
        Assert.Equal(3, (await site.FollowedAsync(owner, default)).Count);
        await Assert.ThrowsAsync<SiteException>(() => new TiebaService(browser).FollowedAsync(owner, default));
    }

    [Fact]
    public void ReplyEvidenceNeedsMatchingAuthorAndExactText()
    {
        var post = new Post("测试", "https://tieba.baidu.com/p/123", false, "测试回复");
        var url = new Uri(post.Url);
        var doc = TiebaService.Parse(new(url, """
            <h1 class=core_title_txt>测试</h1><div class=p_postlist><div class=l_post>
            <div class=d_author><span class=p_author_name>他人</span></div>
            <div class=d_post_content>测试回复</div></div></div>
            """));
        var account = Login("auth");
        Assert.Null(TiebaService.ReplyState(url, doc, account, post).Completed);
        doc.QuerySelector(".p_author_name")!.TextContent = account.Display;
        Assert.True(TiebaService.ReplyState(url, doc, account, post).Completed);
        Assert.Null(TiebaService.ReplyState(url, doc, account, post with { Draft = "测试" }).Completed);
    }

    [Fact]
    public async Task ReloadWithoutNewMatchingChildDoesNotConfirmOrResubmit()
    {
        var url = new Uri("https://tieba.baidu.com/p/790");
        var html = """
            <body data-ta-profile="fixture" data-ta-title="闲聊" data-ta-forum="旅行">
            <p class="ta-own-reply" data-floor="812" data-can-reply="yes">原楼层</p>
            <p class="ta-child" data-parent="812">相同正文</p>
            <p class="ta-child" data-parent="812">不同正文</p>
            <p class="ta-child" data-parent="999">相同正文</p>
            """;
        var browser = new FakeBrowser(url, html, html);
        var site = new TiebaService(browser);
        var account = await site.AccountAsync(false, default);
        var post = new Post("闲聊", url.AbsoluteUri, Draft: "相同正文", Forum: "旅行")
            { Route = new("812", 1), Fresh = true };
        var result = await site.VerifyReplyAsync(account.Owner, post, default);
        Assert.Null(result.Completed);
        Assert.Equal(post.Route, result.Route);
        Assert.Equal(1, browser.Navigations);
    }

    [Fact]
    public async Task RejectsRepeatedPage()
    {
        var page = Html("auth") + Html("page1");
        var site = new TiebaService(new FakeBrowser(List, page, page));
        await Assert.ThrowsAsync<SiteException>(() => site.FollowedAsync(Login("auth").Owner, default));
    }

    [Theory]
    [InlineData("签到", false)]
    [InlineData("已签到", true)]
    [InlineData("连签1天", true)]
    [InlineData("连签 120 天", true)]
    [InlineData("连签0天", null)]
    [InlineData("连签1天领礼包", null)]
    [InlineData("签到活动", null)]
    [InlineData("签到中", null)]
    public void ReadsOnlyCurrentForum(string label, bool? expected)
    {
        var html = $"<div class='forum-name'>别的吧</div><section class='ta-forum' data-name='旅行吧' data-level='6' data-progress='经验 176/200' data-sign='{label}'></section>";
        var dom = TiebaService.Parse(new(Travel, html));
        Assert.Equal(new Observation(expected, 176, 6, 200), TiebaService.SignState(Travel, dom, "旅行"));
        Assert.Throws<SiteException>(() => TiebaService.SignState(TiebaService.ForumUri("别的"), dom, "别的"));
    }

    [Fact]
    public void DoesNotTreatPageTextAsSignEvidence()
    {
        var dom = TiebaService.Parse(new(Travel, Html("forum") + "<span>已签到</span>"));
        Assert.False(TiebaService.SignState(Travel, dom, "旅行").Completed);
        Assert.Throws<SiteException>(() => TiebaService.SignState(Travel, dom, "别的吧"));
        dom.QuerySelector("#sign_mod button")!.TextContent = "已签到";
        Assert.True(TiebaService.SignState(Travel, dom, "旅行").Completed);
    }

    [Fact]
    public void ModernThreadRequiresCorrectForumTitleAndUrl()
    {
        var post = new Post("闲聊", "https://tieba.baidu.com/p/123", Draft:"离线", Forum:"旅行");
        var url = new Uri(post.Url);
        var doc = TiebaService.Parse(new(url, "<body data-ta-title='闲聊' data-ta-forum='旅行' data-ta-profile='fixture' data-ta-editor='collapsed'><h1>无关页面标题</h1>"));
        var account = TiebaService.Identify(url, doc);
        Assert.False(TiebaService.ReplyState(url, doc, account, post).Completed);
        Assert.Throws<SiteException>(() => TiebaService.ReplyState(url, doc, account, post with { Forum = "音乐" }));
        Assert.Throws<SiteException>(() => TiebaService.ReplyState(url, doc, account, post with { Title = "旧标题" }));
        Assert.Throws<SiteException>(() => TiebaService.ReplyState(url, doc, account, post with { Url = post.Url+"1" }));
    }

    [Theory]
    [InlineData("https://tieba.baidu.com.evil.test/p/123")]
    [InlineData("file:///p/1")]
    [InlineData("http://tieba.baidu.com/p/123")]
    [InlineData("https://tieba.baidu.com/p/1/unsafe")]
    [InlineData("https://tieba.baidu.com@localhost/p/123")]
    public void RejectsOtherLocations(string input) => Assert.Null(Operations.CanonicalPost(input));

    [Fact]
    public async Task CurrentThreadUsesOnlyVerifiedForumAndOwner()
    {
        var url = new Uri(TiebaService.Home, "/p/123?pn=2#floor");
        var html = Html("auth") + "<a class='card_title_fname' href='/f?kw=贴吧'>贴吧吧</a>" + Html("thread");
        var site = new TiebaService(new FakeBrowser(url, html, html));
        var owner = Login("auth").Owner;
        Assert.Equal(new Post("大家的日常水楼", "https://tieba.baidu.com/p/123", Forum: "贴吧"),
            await site.ReadCurrentPostAsync(owner, default));
        var mismatch = await Assert.ThrowsAsync<SiteException>(() => site.ReadCurrentPostAsync("other", default));
        Assert.Equal(Problem.Login, mismatch.Problem);
        var missing = new TiebaService(new FakeBrowser(url, "", Html("auth") + Html("thread")));
        await Assert.ThrowsAsync<SiteException>(() => missing.ReadCurrentPostAsync(owner, default));
        var home = new TiebaService(new FakeBrowser(TiebaService.Home, html, html));
        Assert.Null(await home.ReadCurrentPostAsync(owner, default));
    }

    [Fact]
    public async Task ModernSyncReloadsHomeBeforeUsingOldSidebar()
    {
        var html = "<body data-ta-profile='fixture'><ul class='follow-forums' data-ta-more='收起'>" +
            "<li><a href='/f?kw=旅行'>旅行</a></li></ul>";
        var browser = new FakeBrowser(new Uri(TiebaService.Home, "/f?kw=音乐"), html, html.Replace("旅行", "音乐"));
        var account = await new TiebaService(browser).AccountAsync(false, default);
        var rows = await new TiebaService(browser).FollowedAsync(account.Owner, default);
        Assert.Equal(TiebaService.Home, browser.Location);
        Assert.Equal("旅行", Assert.Single(rows).Name);
        Assert.True(rows.Complete);
    }

    private sealed class FakeBrowser(Uri url, string first, string second) : IBrowser
    {
        public Uri Location = url;
        public int Navigations { get; private set; }
        public Task NavigateAsync(Uri location, CancellationToken token)
        {
            Navigations++;
            Location = location;
            return Task.CompletedTask;
        }
        public Task<Document> ReadAsync(CancellationToken token) => Task.FromResult(new Document(Location, Location.Query.Length == 0 ? first : second));
        public Task<bool> ExpandFollowedAsync(CancellationToken token) => Task.FromResult(false);
        public Task ClearAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<bool> ClickSignAsync(string display, string forum, string? profile, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> ClickReplyAsync(string display, Post post, CancellationToken token, string? profile = null) => throw new NotSupportedException();
    }
}
