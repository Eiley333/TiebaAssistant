using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class ShellViewModel
{
    private string owner = "";
    private bool ready;
    private bool needsReview;
    private LoginState lastState;
    public CancellationToken Token => lifetime.Token;
    [ObservableProperty] private string accountHelp = "正在初始化独立的浏览器会话…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUsePost), nameof(CanToggle))] private bool canBrowse;
    [ObservableProperty] private bool showWeb;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancel))]
    private bool busy;
    public bool CanCancel => Busy || CanResume;
    partial void OnCanResumeChanged(bool value) => OnPropertyChanged(nameof(CanCancel));
    [ObservableProperty] private bool loggedIn;
    public void BrowserReady()
    {
        ready = CanBrowse = true;
        AccountHelp = "打开首页并点击网页中的“登录”，扫码或正常登录后检测当前页面。需要时可手动进入关注列表。";
    }
    public void BrowserFailed() => Inform(AccountHelp = "网页组件初始化失败，请安装或修复 WebView2 常青版运行时并重启。");
    partial void OnBusyChanged(bool value)
    {
        CanBrowse = ready && !value;
        if (!value) TryLoadFollowed();
    }

    private async Task Exclusive(Func<CancellationToken, Task> work)
    {
        if (Busy) { Inform("已有任务正在运行。"); return; }
        await Guard(async t =>
        {
            if (!await scheduler.EnqueueAsync("manual", _ => ExecuteJob(work), t)) Inform("已有同类任务。");
        });
    }

    private async Task ExecuteJob(Func<CancellationToken, Task> work)
    {
        Busy = true;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(Token);
        active = job;
        try { await Guard(_ => work(job.Token)); }
        finally { active = null; Busy = false; }
    }

    [RelayCommand] private Task Home() => Exclusive(t => CheckAsync(true, t));
    [RelayCommand] private Task Detect() => Exclusive(t => CheckAsync(false, t));
    [RelayCommand] private Task Relogin() => ClearSession(true);
    [RelayCommand] private Task Logout() => ClearSession(false);

    private Task ClearSession(bool relogin) => Exclusive(async token =>
    {
        SetAccount(new(LoginState.Unknown));
        await site.LogoutAsync(token);
        if (!relogin) DiscardPlan();
        ShowWeb = false;
        SetAccount(new(LoginState.LoggedOut));
        Inform("独立浏览器的本地会话已清理。");
        if (relogin) await CheckAsync(true, token);
    });

    public async void PageChanged()
    {
        if (!ShowWeb || !CanBrowse || Busy || Token.IsCancellationRequested) return;
        await Guard(async t =>
        {
            await Task.Delay(650, t);
            if (CanBrowse && !Busy) await CheckAsync(false, t);
        });
    }

    private async Task CheckAsync(bool home, CancellationToken token)
    {
        if (home) ShowWeb = true;
        if (!ShowWeb) { Inform("请先打开贴吧首页。"); return; }
        var info = await site.AccountAsync(home, token);
        SetAccount(info);
        Inform(AccountHelp);
    }

    private void SetAccount(AccountInfo info)
    {
        lastState = info.State;
        var previous = owner;
        owner = info.Owner;
        LoggedIn = info.State == LoginState.Authenticated;
        needsReview = !LoggedIn;
        Indicator = LoggedIn ? "#16AD80" : "#98A3B6";
        Account = info.State switch
        {
            LoginState.Authenticated => info.Display,
            LoginState.LoggedOut => "未登录",
            LoginState.Challenge => "需要验证",
            _ => "登录状态未知"
        };
        ActionTitle = LoggedIn ? "前往签到" : "前往登录";
        AccountHelp = info.State switch
        {
            LoginState.Authenticated => "已识别账号，可前往贴吧签到并同步关注。账号标识为个人主页编号的摘要。",
            LoginState.LoggedOut => "请在官方网页中完成登录，然后点击“检测当前页面”。",
            LoginState.Challenge => "需要人工验证，任务已停止。请在网页中按官方提示操作。",
            _ => "页面待适配或尚未加载。请返回贴吧首页，检查登录后重新检测。"
        };
        if (previous != owner) OwnerChanged();
    }

    partial void OwnerChanged();
}
