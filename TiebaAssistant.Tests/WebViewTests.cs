using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TiebaAssistant.App;
using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.Tests;

public sealed class WebViewTests
{
    [Fact]
    [Trait("Category","WebView2")]
    public async Task OfflineBrowserProjectsPagesAndVerifiesClicks()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await OfflineAsync(); done.TrySetResult(); }
                catch (Exception e) { done.TrySetException(e); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(95));
    }

    // 仅使用空白临时配置。模拟响应拦截全部资源，任何未知路径都在本地返回空页面。
    private static async Task OfflineAsync()
    {
        var store = new JsonStore(Path.Combine(Path.GetTempPath(), "TiebaAssistant.Tests", Guid.NewGuid().ToString()));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var token = limit.Token;
        var fixtures = new Dictionary<string, string>
        {
            ["/"] = PageTests.Html("auth"), ["/f"] = PageTests.Html("auth") + PageTests.Html("forum"),
            ["/p/123"] = PageTests.Html("auth") + PageTests.Html("thread"),
            ["/p/456"] = PageTests.Html("sidebar") + PageTests.Html("modern-thread"),
            ["/p/789"] = PageTests.Html("sidebar") + PageTests.Html("modern-thread") + PageTests.Html("nested"),
            ["/i/fixture"] = PageTests.Html("auth") + PageTests.Html("page1"),
            ["/sidebar"] = PageTests.Html("sidebar"),
            ["/compact"] = PageTests.Html("compact-home"),
            ["/verify"] = PageTests.Html("challenge")
        };
        fixtures["/p/790"] = fixtures["/p/789"];
        var win = new Window { ShowInTaskbar = false, ShowActivated = false, Width = 900, Height = 600, Opacity = 0 };
        win.Show();
        async Task<(WebView2 View, BrowserService Browser)> OpenAsync()
        {
            var host = new WebView2();
            win.Content = host;
            var browser = new BrowserService(store);
            await browser.AttachAsync(host, token);
            var core = host.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                var url = new Uri(e.Request.Uri);
                var html = url.Query == "?page=2" ? fixtures["/"] + PageTests.Html("page2")
                    : fixtures.GetValueOrDefault(url.AbsolutePath, "");
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            return (host, browser);
        }

        try
        {
            var (view, browser) = await OpenAsync();
            using (view)
            {
                var site = new TiebaService(browser);
                var account = await site.AccountAsync(true, token);
                Assert.Equal(LoginState.Authenticated, account.State);
                await browser.NavigateAsync(new(TiebaService.Home, "/i/fixture"), token);
                Assert.Equal(3, (await site.FollowedAsync(account.Owner, token)).Count);
                Assert.False((await site.InspectSignAsync(account.Owner, "旅行", token)).Completed);
                Assert.True(await site.SubmitSignAsync(account.Owner, "旅行", token));
                Assert.True((await site.VerifySignAsync(account.Owner, "旅行", token)).Completed);
                var post = new Post("大家的日常水楼", "https://tieba.baidu.com/p/123", false, "仅供离线测试");
                Assert.False((await site.InspectReplyAsync(account.Owner, post, token)).Completed);
                Assert.True(await site.SubmitReplyAsync(account.Owner, post, token));
                Assert.True((await site.VerifyReplyAsync(account.Owner, post, token)).Completed);
                await browser.NavigateAsync(new(TiebaService.Home, "/sidebar"), token);
                var modern = await site.AccountAsync(false, token);
                Assert.Equal(LoginState.Authenticated, modern.State);
                var followed = await site.FollowedAsync(modern.Owner, token);
                Assert.Equal(["甲", "乙", "丙"], followed.Select(f => f.Name));
                Assert.All(followed, f => Assert.Null(f.Signed));
                Assert.Equal(5, followed[0].Level);
                await browser.NavigateAsync(new(TiebaService.Home, "/compact"), token);
                view.ZoomFactor = 1.0;
                await Task.Delay(250, token);
                Assert.Equal("true", await view.CoreWebView2.ExecuteScriptAsync(
                    "innerWidth < 1200 && document.querySelector('img.left-bar').getClientRects().length===1"));
                var resized = await site.AccountAsync(false, token);
                Assert.Equal(modern.Owner, resized.Owner);
                Assert.Equal("甲", Assert.Single(await site.FollowedAsync(resized.Owner, token)).Name);
                // 只有头像或隐藏的本人链接不能恢复账号，菜单仍折叠也不能猜测身份。
                await view.CoreWebView2.ExecuteScriptAsync(
                    "document.querySelectorAll('.left-nav-wrapper').forEach(e=>e.hidden=true);document.querySelector('.left-bar').style.display='block'");
                Assert.Equal(LoginState.Unknown, (await site.AccountAsync(false, token)).State);
                await view.CoreWebView2.ExecuteScriptAsync("document.body.className='captcha';document.body.prepend('安全验证')");
                Assert.Equal(LoginState.Challenge, (await site.AccountAsync(false, token)).State);
                fixtures["/f"] = PageTests.Html("modern-forum").Replace("<div class=\"forum-operate\">",
                    "<div class=\"forum-operate\"><button>+ 关注</button>");
                await Assert.ThrowsAsync<SiteException>(() => site.InspectSignAsync(modern.Owner, "旅行", token));
                Assert.False(await browser.ClickSignAsync(modern.Display, "旅行", "fixture", token));
                fixtures["/f"] = PageTests.Html("modern-forum");
                var before = await site.InspectSignAsync(modern.Owner, "旅行", token);
                Assert.Equal(new Observation(false, 40, 6, 200), before);
                Assert.Equal(new ForumProgress(40, 200, 6), await site.ReadForumProgressAsync(modern.Owner, "旅行", token));
                Assert.False(await browser.ClickSignAsync(modern.Display, "旅行", "other", token));
                Assert.False(await browser.ClickSignAsync(modern.Display, "其他", "fixture", token));
                Assert.True(await site.SubmitSignAsync(modern.Owner, "旅行", token));
                var justClicked = await browser.ReadAsync(token);
                Assert.Equal(new Observation(true, 40, 6, 200),
                    TiebaService.SignState(justClicked.Location, TiebaService.Parse(justClicked), "旅行"));
                // 模拟官网连签文案先变化、重新进入吧页才显示新的经验。
                fixtures["/f"] = fixtures["/f"].Replace(">签到<", ">连签1天<").Replace("40/200", "42/200");
                Assert.Equal(new Observation(true, 42, 6, 200), await site.VerifySignAsync(modern.Owner, "旅行", token));
                Assert.False(await site.SubmitSignAsync(modern.Owner, "旅行", token));
                var bound = await site.ReadPostAsync(modern.Owner, "旅行", "https://tieba.baidu.com/p/456", token);
                Assert.Equal("周末去哪玩", bound.Title);
                await view.CoreWebView2.ExecuteScriptAsync("history.replaceState(null,'','/p/456?pn=3#floor');window.stillHere=true");
                Assert.Equal(bound, await site.ReadCurrentPostAsync(modern.Owner, token));
                Assert.Equal("true", await view.CoreWebView2.ExecuteScriptAsync("window.stillHere && location.hash==='#floor'"));
                bound = bound with { Draft = "仅供离线测试" };
                Assert.False((await site.InspectReplyAsync(modern.Owner, bound, token)).Completed);
                Assert.False(await browser.ClickReplyAsync(modern.Display, bound, token, "different"));
                Assert.True(await site.SubmitReplyAsync(modern.Owner, bound, token));
                Assert.True((await site.VerifyReplyAsync(modern.Owner, bound, token)).Completed);
                Assert.False(await site.SubmitReplyAsync(modern.Owner, bound, token));
                // 真实提交只能由用户确认。此处所有 URL 均被本地 fixtures 拦截。
                var reads = 0;
                view.CoreWebView2.WebResourceRequested += (_, e) =>
                {
                    if (new Uri(e.Request.Uri).AbsolutePath == "/f" && ++reads == 1)
                        fixtures["/f"] = fixtures["/f"].Replace("42/200", "45/200");
                };
                var result = await new Operations(site, new TaskJournal(store)).ReplyAsync(modern.Owner,
                    bound with { Draft = "本地经验验证" }, true, token);
                Assert.Equal(JobStatus.Success, result.Status);
                Assert.Equal(3, result.ExperienceDelta);
                Assert.Equal(2, reads);
                // 帖子助手任务运行时账号管理页不可见，WebView2 也禁用人工输入。
                view.Visibility = Visibility.Hidden;
                view.IsEnabled = false;
                var nested = bound with { Url = "https://tieba.baidu.com/p/789" };
                var once = nested with { Draft = "仅一轮离线验证" };
                var beforeOnce = await site.InspectReplyAsync(modern.Owner, once, token);
                Assert.False(beforeOnce.Completed);
                Assert.Equal(new ReplyRoute("812", 0), beforeOnce.Route);
                once = once with { Route = beforeOnce.Route };
                Assert.True(await site.SubmitReplyAsync(modern.Owner, once, token));
                Assert.True((await site.VerifyReplyAsync(modern.Owner, once, token)).Completed);
                Assert.False(await site.SubmitReplyAsync(modern.Owner, once, token));
                nested = nested with { Fresh = true };
                var initialState = await site.InspectReplyAsync(modern.Owner, nested, token);
                Assert.False(initialState.Completed);
                Assert.Equal(new ReplyRoute("812", 1), initialState.Route);
                nested = nested with { Route = initialState.Route };
                Assert.False(await site.SubmitReplyAsync(modern.Owner, nested with { Route = new("999", 0) }, token));
                Assert.False(await site.SubmitReplyAsync(modern.Owner, nested with { Route = new("812", 0) }, token));
                Assert.True(await site.SubmitReplyAsync(modern.Owner, nested, token));
                Assert.True((await site.VerifyReplyAsync(modern.Owner, nested, token)).Completed);
                Assert.Equal("true", await view.CoreWebView2.ExecuteScriptAsync(
                    "document.querySelectorAll('.pb-lzl-item').length===2 && !!document.querySelector('.image-text .reply-input .box')"));
                var stale = nested with { Url = "https://tieba.baidu.com/p/790", Route = null };
                var baseline = await site.InspectReplyAsync(modern.Owner, stale, token);
                Assert.Equal(new ReplyRoute("812", 1), baseline.Route);
                stale = stale with { Route = baseline.Route };
                Assert.True(await site.SubmitReplyAsync(modern.Owner, stale, token));
                Assert.Equal("1", await view.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('.pb-lzl-item').length"));
                var reloaded = await site.VerifyReplyAsync(modern.Owner, stale, token);
                Assert.True(reloaded.Completed);
                Assert.Equal(baseline.Route, reloaded.Route);
                Assert.Equal("true", await view.CoreWebView2.ExecuteScriptAsync(
                    "sessionStorage.sends==='1' && sessionStorage.loads==='2' && document.querySelectorAll('.pb-lzl-item').length===2"));
                // 后台网页存在未发出的输入时，不能让原生离开对话框锁住宿主。
                await view.CoreWebView2.ExecuteScriptAsync("window.onbeforeunload=e=>{e.preventDefault();e.returnValue='';}");
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    var refusal = await Assert.ThrowsAsync<SiteException>(() =>
                        browser.NavigateAsync(new(TiebaService.Home, "/verify"), timeout.Token));
                    Assert.Equal(Problem.MissingElement, refusal.Problem);
                }
                await view.CoreWebView2.ExecuteScriptAsync("window.onbeforeunload=null");
                view.IsEnabled = true;
                view.Visibility = Visibility.Visible;
                await browser.NavigateAsync(new(TiebaService.Home, "/verify"), token);
                Assert.Equal(LoginState.Challenge, (await site.AccountAsync(false, token)).State);
                await view.CoreWebView2.ExecuteScriptAsync("localStorage.setItem('fixture','ok')");
            }
            var (again, other) = await OpenAsync();
            using (again)
            {
                fixtures["/"] = "<div class='top-nav-bar'><div class='user-or-login'>登录</div></div>";
                await other.NavigateAsync(TiebaService.Home, token);
                Assert.Equal(LoginState.LoggedOut, (await new TiebaService(other).AccountAsync(false, token)).State);
                Assert.Equal("\"ok\"", await again.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('fixture')"));
                await other.ClearAsync(token);
                await other.NavigateAsync(TiebaService.Home, token);
                Assert.Equal("null", await again.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('fixture')"));
            }
        }
        finally
        {
            win.Close();
            for (int i = 0; Directory.Exists(store.Root); i++)
            {
                try { Directory.Delete(store.Root, true); }
                catch (IOException) when (i < 15) { await Task.Delay(300); }
                catch (UnauthorizedAccessException) when (i < 15) { await Task.Delay(300); }
            }
        }
    }
}
