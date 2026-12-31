using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Serilog;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public interface IStartup
{
    Task ApplyAsync(bool enable, CancellationToken token);
}

public sealed class WindowsStartup : IStartup
{
    public Task ApplyAsync(bool enable, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
        if (enable) key.SetValue("TiebaAssistant", "\"" + Environment.ProcessPath + "\"");
        else key.DeleteValue("TiebaAssistant", false);
    }, token);
}

public partial class ShellViewModel
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private DateOnly displayed = Today;
    private bool ticking;
    private DateTime idleAfter;
    private bool backgroundSync;
    public void DeferSync() => idleAfter = DateTime.Now.AddSeconds(20);
    [ObservableProperty] private bool dark, scheduled, catchUp, tray, startup;
    [ObservableProperty] private string dailyTime = "", logDays = "";
    [ObservableProperty] private IReadOnlyList<Entry> history = [];
    public bool InTray => settings.Tray;
    public event Action? SettingsChanged;

    partial void TaskChanged(Entry entry)
    {
        History = LoggedIn ? journal.Entries : [];
        Log.Information("任务 {Activity} {Status} {Problem}", entry.Activity == "签到" ? "签到" : "回复", entry.Status, entry.Problem);
        SetPostResults();
    }

    private void Configure()
    {
        History = [];
        CacheEnabled = settings.CacheEnabled;
        LoadCache = settings.LoadCache;
        AutoSync = settings.AutoSync;
        SyncDays = settings.SyncDays.ToString();
        SyncDetails = settings.SyncDetails;
        UpdateDetails = settings.UpdateDetails;
        ShowTimes = settings.ShowTimes;
        Dark = settings.Dark;
        Tray = settings.Tray;
        Scheduled = settings.Scheduled;
        CatchUp = settings.CatchUp;
        DailyTime = settings.DailyTime;
        LogDays = settings.LogDays.ToString();
        Startup = settings.Startup;
        scheduler.Configure(settings, DateTime.Now, true);
        ShowNext();
        timer.Tick += Tick;
    }

    private void ShowNext() => NextRun = scheduler.Next is DateTime due
        ? $"下次签到　{due:MM 月 dd 日  HH:mm}" : "定时签到未开启";

    public void StartClock()
    {
        if (Token.IsCancellationRequested) return;
        DeferSync();
        timer.Start();
        Tick(null, EventArgs.Empty);
    }

    private async void Tick(object? sender, EventArgs args)
    {
        if (ticking || Token.IsCancellationRequested) return;
        ticking = true;
        try
        {
            await Guard(async token =>
            {
                if (displayed != Today && !Busy)
                {
                    RollDay();
                    await store.PruneLogsAsync(settings.LogDays, token);
                }
                // 扫码登录可能只更新页面局部，无需刷新或发送新的网络请求。
                if (!Busy && Page == 1 && ShowWeb && (lastState is LoginState.Authenticated or LoginState.LoggedOut ||
                    lastState == LoginState.Unknown && pendingLoginChecks > 0))
                {
                    if (pendingLoginChecks > 0) pendingLoginChecks--;
                    var info = await site.AccountAsync(false, token);
                    if (!Busy && (lastState != info.State || owner != info.Owner))
                    {
                        await Exclusive(ct => ActivateAsync(info, ct));
                        Inform(AccountHelp);
                    }
                }
                if (!scheduler.TakeDue(DateTime.Now))
                {
                    if (LoggedIn && Page != 1 && DateTime.Now >= idleAfter && CanBrowse && !CanResume && !needsReview && !triedFollowed &&
                        settings.AutoSync && cache.Due(Today, settings.SyncDays) && scheduler.WhenIdle.IsCompleted)
                    {
                        var key = owner;
                        await scheduler.EnqueueAsync("incremental", async _ =>
                        {
                            if (owner != key || Page == 1 || !CanBrowse) return;
                            backgroundSync = true;
                            try { await ExecuteJob(SyncAsync); }
                            finally { backgroundSync = false; }
                        }, token);
                    }
                    return;
                }
                ShowNext();
                await RunDailyAsync(token);
            });
        }
        finally { ticking = false; }
    }

    public Task RunDailyAsync(CancellationToken token) => scheduler.EnqueueAsync("daily", async t =>
    {
        if (!settings.Scheduled || !ready) return;
        await ExecuteJob(async ct =>
        {
            if (needsReview || CanResume)
            {
                Inform("定时签到已暂停，请在账号管理中重新检测登录状态。");
                return;
            }
            if (!LoggedIn) await CheckAsync(true, ct);
            if (needsReview) return;
            if (!LoggedIn || owner != settings.ScheduleOwner || cache.Owner != owner)
            {
                Inform("定时签到暂停，当前会话与授权账号不匹配。");
                return;
            }
            if (Forums.Count == 0 && settings.CacheEnabled) await ReloadForumsAsync(ct);
            if (Forums.Count == 0) await SyncAsync(ct);
            if (Forums.All(f => f.Done))
            {
                Inform("今日关注列表已全部完成，无需补签。");
                return;
            }
            await RunSignsAsync(false, ct);
        });
    }, token);

    [RelayCommand] private Task SaveSettings() => Guard(async t =>
    {
        if (Busy) { Inform("请等待当前任务结束后保存设置。"); return; }
        if (!int.TryParse(LogDays, out var days)) { Inform("日志保留天数须为 1 至 365 的整数。"); return; }
        if (!int.TryParse(SyncDays, out var interval) || interval is < 1 or > 365)
        { Inform("自动同步间隔须为 1 至 365 天。"); return; }
        var bound = settings.Scheduled && Scheduled ? settings.ScheduleOwner :
            LoggedIn && Forums.Count > 0 ? owner : "";
        if (Scheduled && bound.Length == 0) { Inform("开启定时签到前，请先登录并同步关注列表。"); return; }
        var updated = new Settings
        {
            CacheEnabled = CacheEnabled, LoadCache = LoadCache, AutoSync = AutoSync, SyncDays = interval,
            SyncDetails = SyncDetails, UpdateDetails = UpdateDetails, ShowTimes = ShowTimes,
            Dark = Dark, DailyTime = DailyTime.Trim(), LogDays = days, Tray = Tray, Startup = Startup,
            Scheduled = Scheduled, ScheduleOwner = Scheduled ? bound : "", CatchUp = CatchUp
        };
        if (!updated.IsValid) { Inform("请使用 24 小时制时间（如 08:30），日志天数须为 1 至 365。"); return; }
        if (updated.Startup != settings.Startup || updated.Startup) await startupService.ApplyAsync(updated.Startup, t);
        await store.WriteAsync("config", updated, t);
        if (settings.Dark != updated.Dark) ApplyTheme(updated.Dark);
        if (settings.AutoSync != updated.AutoSync || settings.SyncDays != updated.SyncDays)
            triedFollowed = false;
        if (updated.CacheEnabled && !settings.CacheEnabled && LoggedIn && updated.LoadCache)
            cache = (await store.ForAccount(owner).ReadAccountAsync(owner, t)).Cache;
        settings = updated;
        ShowCache(Forums.Where(f => f.Selected).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(DisplayTimes));
        scheduler.Configure(settings, DateTime.Now, false);
        ShowNext();
        SettingsChanged?.Invoke();
        await store.PruneLogsAsync(settings.LogDays, t);
        Inform("设置已保存。彻底退出软件后，定时任务停止。");
    });

    public async Task StopAsync()
    {
        timer.Stop();
        var cancelled = lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(cancelled, scheduler.WhenIdle).WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (TimeoutException)
        {
            // 写操作之前已有原子落盘的防重记录，退出时不等待无响应的网页。
            Log.Warning("关闭时等待任务结束超时，保留未核实记录");
        }
    }
}
