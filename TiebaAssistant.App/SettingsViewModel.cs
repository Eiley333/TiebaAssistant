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
    [ObservableProperty] private bool dark, scheduled, catchUp, tray, startup;
    [ObservableProperty] private string dailyTime = "", logDays = "";
    [ObservableProperty] private IReadOnlyList<Entry> history = [];
    public bool InTray => settings.Tray;
    public event Action? SettingsChanged;

    partial void TaskChanged(Entry entry)
    {
        History = journal.Entries;
        Log.Information("任务 {Activity} {Status} {Problem}", entry.Activity == "签到" ? "签到" : "回复", entry.Status, entry.Problem);
        SetPostResults();
    }

    private void Configure()
    {
        History = journal.Entries;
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
                    OnPropertyChanged(nameof(Caption));
                    displayed = Today;
                    ShowCache();
                    await store.PruneLogsAsync(settings.LogDays, token);
                }
                // 扫码登录可能只更新页面局部，无需刷新或发送新的网络请求。
                if (!Busy && Page == 1 && ShowWeb && lastState is LoginState.Authenticated or LoginState.LoggedOut)
                {
                    var info = await site.AccountAsync(false, token);
                    if (!Busy && (lastState != info.State || owner != info.Owner))
                    {
                        SetAccount(info);
                        Inform(AccountHelp);
                    }
                }
                if (!scheduler.TakeDue(DateTime.Now)) return;
                ShowNext();
                await scheduler.EnqueueAsync("daily", async t =>
                {
                    if (!settings.Scheduled || !ready) return;
                    await ExecuteJob(async ct =>
                    {
                        if (settings.ScheduleOwner.Length == 0 || settings.ScheduleOwner != cache.Owner)
                            throw new SiteException(Problem.Login, "定时签到暂停，请重新登录、同步关注并保存设置。");
                        if (cache.Forums.Count > 0 && cache.Date == Today && cache.Forums.All(f => f.Signed == true ||
                            journal.Find(cache.Owner, TaskJournal.SignKey(f.Name, Today))?.Done == true))
                        {
                            Inform("今日关注列表已全部完成，无需补签。");
                            return;
                        }
                        if (needsReview || CanResume)
                        {
                            Inform("定时签到已暂停，请在账号管理中重新检测登录状态。");
                            return;
                        }
                        if (!LoggedIn) await CheckAsync(true, ct);
                        if (needsReview) return;
                        if (owner != settings.ScheduleOwner)
                            throw new SiteException(Problem.Login, "定时签到暂停，当前会话与授权账号不匹配。");
                        if (cache.Date != Today || Forums.Count == 0) await SyncAsync(ct);
                        await RunSignsAsync(false, ct);
                    });
                }, token);
            });
        }
        finally { ticking = false; }
    }

    [RelayCommand] private Task SaveSettings() => Guard(async t =>
    {
        if (!int.TryParse(LogDays, out var days)) { Inform("日志保留天数须为 1 至 365 的整数。"); return; }
        var bound = LoggedIn && cache.Owner == owner && Forums.Count > 0 ? owner : settings.ScheduleOwner;
        if (Scheduled && bound.Length == 0) { Inform("开启定时签到前，请先登录并同步关注列表。"); return; }
        var updated = new Settings
        {
            Dark = Dark, DailyTime = DailyTime.Trim(), LogDays = days, Tray = Tray, Startup = Startup,
            Scheduled = Scheduled, ScheduleOwner = Scheduled ? bound : "", CatchUp = CatchUp
        };
        if (!updated.IsValid) { Inform("请使用 24 小时制时间（如 08:30），日志天数须为 1 至 365。"); return; }
        if (updated.Startup != settings.Startup || updated.Startup) await startupService.ApplyAsync(updated.Startup, t);
        await store.WriteAsync("config", updated, t);
        settings = updated;
        ApplyTheme(settings.Dark);
        scheduler.Configure(settings, DateTime.Now, false);
        ShowNext();
        SettingsChanged?.Invoke();
        await store.PruneLogsAsync(settings.LogDays, t);
        Inform("设置已保存。彻底退出软件后，定时任务停止。");
    });

    public async Task StopAsync()
    {
        timer.Stop();
        await lifetime.CancelAsync();
        await scheduler.WhenIdle;
    }
}
