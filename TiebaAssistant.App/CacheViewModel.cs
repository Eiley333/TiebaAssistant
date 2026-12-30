using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class ShellViewModel
{
    [ObservableProperty] private bool cacheEnabled = true, loadCache = true, autoSync = true,
        syncDetails, updateDetails = true, showTimes = true;
    [ObservableProperty] private string syncDays = "1";
    public bool DisplayTimes => settings.ShowTimes;

    private static bool ConfirmChange(string message) => MessageBox.Show(message, "确认操作",
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    [RelayCommand] private Task OpenData() => Guard(t => Task.Run(() =>
    {
        Process.Start(new ProcessStartInfo(store.Root) { UseShellExecute = true });
    }, t));

    private async Task ReloadForumsAsync(CancellationToken token)
    {
        if (!LoggedIn || !settings.CacheEnabled) { Inform("请登录并启用本地缓存。"); return; }
        var key = owner;
        var scope = store.ForAccount(key);
        var data = await scope.ReadAccountAsync(key, token);
        if (key != owner) return;
        cache = data.Cache;
        ShowCache(Forums.Where(f => f.Selected).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        Inform(scope.RecoveryMessage ?? CacheStatus);
    }

    [RelayCommand] private Task ReloadForums() => Exclusive(ReloadForumsAsync);

    [RelayCommand] private Task ClearCache() => Exclusive(async t =>
    {
        if (!LoggedIn || !ConfirmChange("清空当前账号的关注列表及详情缓存？登录、固定帖子、草稿和防重记录均会保留。")) return;
        var empty = new ForumCache(owner, default, []);
        await store.ForAccount(owner).WriteAsync("forums", empty, t);
        cache = empty;
        triedFollowed = true;
        DiscardPlan();
        ShowCache();
        Inform("已清空本账号关注缓存，可重新同步。");
    });

    [RelayCommand] private Task Backup() => Exclusive(async t =>
    {
        if (!LoggedIn) return;
        await SaveTargetsAsync(t);
        var file = await store.BackupAsync(owner, t);
        Inform($"已备份当前账号的名单、固定帖子、草稿和记录至 {file}");
    });

    [RelayCommand] private Task Restore() => Exclusive(async t =>
    {
        if (!LoggedIn) return;
        var picker = new OpenFileDialog { InitialDirectory = store.Backups, Title = "选择当前账号的数据备份",
            Filter = "账号备份文件 (*.json)|*.json" };
        if (picker.ShowDialog() != true || !ConfirmChange("将恢复当前账号的贴吧、固定帖子和草稿。恢复前会自动备份现有数据，并保留防重记录。继续吗？")) return;
        await SaveTargetsAsync(t);
        await store.RestoreAsync(owner, picker.FileName, t);
        await ActivateAsync(new(LoginState.Authenticated, Account, owner), t, true);
        Inform("已恢复当前账号数据，防重记录已合并。");
    });
}
