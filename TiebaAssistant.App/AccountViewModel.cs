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
    private int pendingLoginChecks;
    public CancellationToken Token => lifetime.Token;
    [ObservableProperty] private string accountHelp = "正在初始化独立的浏览器会话…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUsePost), nameof(CanToggle))] private bool canBrowse;
    [ObservableProperty] private bool showWeb;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancel), nameof(HasPost), nameof(CanUsePost))]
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
    public async Task RestoreSessionAsync()
    {
        if (settings.LoadCache && settings.CacheEnabled &&
            await Task.Run(() => Directory.EnumerateDirectories(Path.Combine(store.Root, "accounts")).Any(), Token))
        {
            Inform("正在通过贴吧首页核对登录账号，确认后将加载本地关注缓存…");
            await Home();
        }
    }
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
            if (CanBrowse && !Busy && Page == 1) await Exclusive(ct => CheckAsync(false, ct));
        });
    }

    private async Task CheckAsync(bool home, CancellationToken token)
    {
        if (home) ShowWeb = true;
        if (!ShowWeb) { Inform("请先打开贴吧首页。"); return; }
        var info = await site.AccountAsync(home, token);
        await ActivateAsync(info, token);
        Inform(AccountHelp);
    }

    private async Task ActivateAsync(AccountInfo info, CancellationToken token, bool reload = false)
    {
        if (info.State != LoginState.Authenticated || string.IsNullOrWhiteSpace(info.Owner))
        {
            SetAccount(info.State == LoginState.Authenticated ? new(LoginState.Unknown) : info);
            return;
        }
        if (!reload && owner == info.Owner) { SetAccount(info); return; }
        if (LoggedIn) SetAccount(new(LoginState.Unknown));
        var scope = store.ForAccount(info.Owner);
        var data = await scope.ReadAccountAsync(info.Owner, token);
        await journal.BindAsync(info.Owner, scope, data.History, token);
        cache = settings.CacheEnabled && (settings.LoadCache || reload) ? data.Cache : new(info.Owner, default, []);
        targets = data.Targets;
        SetAccount(info);
        AccountHelp = scope.RecoveryMessage ?? (Forums.Count == 0
            ? "已识别账号，请前往贴吧签到同步关注列表或加载已有缓存。"
            : $"已恢复 {Forums.Count} 个关注贴吧，可以直接签到。");
    }

    private void SetAccount(AccountInfo info)
    {
        lastState = info.State;
        pendingLoginChecks = info.State == LoginState.Unknown ? 3 : 0;
        var previous = owner;
        owner = info.State == LoginState.Authenticated ? info.Owner : "";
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
            _ => "尚未核实账号。请等待首页加载，若左侧导航已折叠，请展开左上角三横线菜单，看到“我的”后点击“检测当前页面”。"
        };
        if (previous != owner) OwnerChanged();
    }

    partial void OwnerChanged();
}
