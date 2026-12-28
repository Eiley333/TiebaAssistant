using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using System.Security.Cryptography;
using System.Text;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed partial class TiebaService(IBrowser browser) : ITiebaService
{
    public static readonly Uri Home = new("https://tieba.baidu.com/");
    public static bool IsTieba(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort
        && uri.IdnHost == "tieba.baidu.com" && uri.UserInfo.Length == 0;

    public static IDocument Parse(Core.Document page) => new HtmlParser().ParseDocument(page.Html);
    private static string Text(IElement? el) => el?.TextContent.Trim() ?? "";

    // 登录后的结构待实测。昵称必须来自账号栏，并同时出现个人主页链接或退出入口。
    public static AccountInfo Identify(Uri uri, IDocument dom)
    {
        if (dom.QuerySelector("[data-ta-blocked]") != null ||
            dom.Title?.Contains("安全验证") == true || uri.Host == "wappass.baidu.com" && uri.AbsolutePath.Contains("verify"))
            return new(LoginState.Challenge);
        if (!IsTieba(uri)) return new(uri.Host == "passport.baidu.com" ? LoginState.LoggedOut : LoginState.Unknown);
        var names = dom.QuerySelectorAll("#userbar .user_name, #userbar .u_username, .u_menu .u_username, #userbar a[href^='/home/main'], .userbar .user-name, .user-info .user-name")
            .Select(Text).Where(n => n.Length is > 0 and <= 64 && n is not ("登录" or "注册" or "我的主页" or "个人中心"))
            .Distinct().ToList();
        var links = dom.QuerySelectorAll("#userbar a, .u_menu a, .userbar a, .user-info a, header a, a.u_login, .userbar button");
        if (links.Any(a => Text(a) is "登录" or "立即登录" or "请登录") || dom.QuerySelector("[data-ta-login]") != null)
            return new(LoginState.LoggedOut);
        if (dom.Body?.GetAttribute("data-ta-profile") is { Length: > 0 and <= 180 } profile)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("profile:" + profile)));
            return new(LoginState.Authenticated, "已登录 · " + hash[..6], hash);
        }
        if (names.Count == 1 && links.Any(a => Text(a) == "退出" ||
            a.GetAttribute("href")?.StartsWith("/home/main", StringComparison.Ordinal) == true))
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(names[0])));
            return new(LoginState.Authenticated, names[0], key);
        }
        return new(LoginState.Unknown);
    }

    public async Task<AccountInfo> AccountAsync(bool home, CancellationToken token)
    {
        if (home) await browser.NavigateAsync(Home, token);
        var page = await browser.ReadAsync(token);
        return await Task.Run(() => Identify(page.Location, Parse(page)), token);
    }

    public Task LogoutAsync(CancellationToken token) => browser.ClearAsync(token);
}
