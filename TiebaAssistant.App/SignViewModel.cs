using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class ForumRow(Forum model) : ObservableObject
{
    public Forum Model { get; } = model;
    public string Name => Model.Name;
    public int? Level => Model.Level;
    public int? Experience => Model.Experience;
    [ObservableProperty] private bool selected;
    [ObservableProperty] private string state = "未知";
    [ObservableProperty] private string detail = "";
    public bool Done => State is "已签到" or "成功";
}

public partial class ShellViewModel
{
    private ForumCache cache = new("", default, []);
    private CancellationTokenSource? active;
    public ObservableCollection<ForumRow> Forums { get; } = [];
    public ICollectionView VisibleForums => CollectionViewSource.GetDefaultView(Forums);
    public string[] Filters { get; } = ["全部状态", "待签到", "已签到", "未知", "异常或待处理"];
    [ObservableProperty] private string search = "";
    [ObservableProperty] private int filter;
    private (string Owner, DateOnly Date, string[] Names)? remainingPlan;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool signing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool canResume;
    public bool CanToggle => Signing || CanResume && CanBrowse;
    [ObservableProperty] private string pauseTitle = "暂停";
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
    partial void OnFilterChanged(int value) => VisibleForums.Refresh();
    partial void OnSearchChanged(string value) => VisibleForums.Refresh();
    partial void OwnerChanged() { ShowCache(); SetPostResults(); }

    private async Task LoadForumsAsync(CancellationToken token)
    {
        await journal.InitializeAsync(token);
        cache = await store.ReadAsync("forums", cache, token);
        if (cache.Owner.Length == 0) await store.WriteAsync("forums", cache, token);
        VisibleForums.Filter = x => x is ForumRow row && row.Name.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)
            && Filter switch
            {
                1 => !row.Done, 2 => row.Done, 3 => row.State == "未知",
                4 => !row.Done && row.Detail.Length > 0, _ => true
            };
        journal.Changed += item => Application.Current.Dispatcher.InvokeAsync(() => Updated(item));
    }

    private void Updated(Entry entry)
    {
        if (entry.Owner == owner)
        {
            var row = Forums.FirstOrDefault(f => f.Name == entry.Target);
            if (entry.Activity == "签到" && row != null) RefreshRow(row);
            VisibleForums.Refresh();
            UpdateCounts();
        }
        if (entry.Status == JobStatus.LoginExpired) SetAccount(new(LoginState.LoggedOut));
        if (entry.Problem == Problem.Restricted) SetAccount(new(LoginState.Challenge));
        if (entry.Status == JobStatus.ManualInterventionRequired) needsReview = true;
        Inform($"{entry.Activity} · {entry.State}　{entry.Note}");
        TaskChanged(entry);
    }
    partial void TaskChanged(Entry entry);

    private void ShowCache()
    {
        Forums.Clear();
        if (owner == cache.Owner && LoggedIn)
        {
            foreach (var f in cache.Forums)
            {
                var row = new ForumRow(cache.Date == Today ? f : f with { Signed = null });
                RefreshRow(row);
                Forums.Add(row);
            }
        }
        UpdateCounts();
    }

    private void RefreshRow(ForumRow row)
    {
        var item = journal.Find(owner, TaskJournal.SignKey(row.Name, Today));
        row.State = item?.Done == true || row.Model.Signed == true ? "已签到" :
            item?.State ?? (row.Model.Signed == false ? "未签到" : "未知");
        row.Detail = item?.Note ?? "";
    }

    private void UpdateCounts()
    {
        var done = Forums.Count(r => r.Done);
        Count = Forums.Count == 0 ? "—" : Forums.Count.ToString();
        Completed = Forums.Count == 0 ? "—" : done.ToString();
        Remaining = Forums.Count == 0 ? "—" : (Forums.Count - done).ToString();
        if (!Signing)
        {
            ProgressLabel = Forums.Count == 0 ? "等待同步" : $"已确认 {done} / {Forums.Count}";
            Progress = Forums.Count == 0 ? 0 : done * 100.0 / Forums.Count;
        }
    }

    private async Task SyncAsync(CancellationToken token)
    {
        if (!LoggedIn) throw new SiteException(Problem.Login, "请先在账号管理中登录并检测网页。");
        Inform("正在读取关注列表…");
        ShowWeb = true;
        var rows = await Operations.ReadAsync(t => site.FollowedAsync(owner, t), token);
        var updated = new ForumCache(owner, Today, rows);
        await store.WriteAsync("forums", updated, token);
        cache = updated;
        ShowCache();
        Inform($"已读取 {rows.Count} 个贴吧。未知状态会在签到前核实。");
    }

    [RelayCommand] private Task Sync() => Exclusive(SyncAsync);
    [RelayCommand] private Task SignAll() => Exclusive(t => RunSignsAsync(false, t));
    [RelayCommand] private Task SignSelected() => Exclusive(t => RunSignsAsync(true, t));
    [RelayCommand] private void SelectVisible()
    {
        var rows = VisibleForums.Cast<ForumRow>().ToList();
        var select = rows.Any(r => !r.Selected);
        foreach (var row in rows) row.Selected = select;
    }

    private async Task RunSignsAsync(bool selected, CancellationToken token, string[]? resume = null)
    {
        if (!LoggedIn) throw new SiteException(Problem.Login, "请先在账号管理中检测登录。");
        if (Forums.Count > 0 && cache.Date != Today)
            throw new SiteException(Problem.Layout, "关注列表来自之前的日期，请先重新同步。");
        var list = Forums.Where(f => resume == null ? !selected || f.Selected : resume.Contains(f.Name))
            .Select(f => f.Model).ToArray();
        if (resume != null && resume.Length != list.Length)
        {
            DiscardPlan();
            Inform("关注列表已变化，请重新选择贴吧。");
            return;
        }
        if (list.Length == 0) { Inform(selected ? "请先勾选贴吧。" : "请先同步关注列表。"); return; }
        DiscardPlan();
        var batchOwner = owner;
        var batchDay = Today;
        Signing = true;
        var report = new Progress<(int Done, int Total)>(x =>
        {
            if (!Signing) return;
            Progress = 100.0 * x.Done / x.Total;
            ProgressLabel = $"本次已处理 {x.Done} / {x.Total}";
        });
        try
        {
            await operations.SignAsync(batchOwner, list, batchDay, report, token);
            var left = list.Where(f => journal.Find(batchOwner, TaskJournal.SignKey(f.Name, batchDay))?.Done != true)
                .Select(f => f.Name).ToArray();
            if (left.Length == 0) Inform("本次签到已全部确认。");
            else
            {
                remainingPlan = (batchOwner, batchDay, left);
                CanResume = true;
                Inform("签到已暂停。请核对任务记录和网页，再点击“继续”。未知结果只核验，不重发。");
            }
        }
        finally { Signing = false; PauseTitle = CanResume ? "继续" : "暂停"; UpdateCounts(); }
    }

    private void DiscardPlan()
    {
        remainingPlan = null;
        CanResume = false;
        PauseTitle = "暂停";
    }

    [RelayCommand(AllowConcurrentExecutions = true)] private async Task TogglePause()
    {
        if (!Signing)
        {
            if (remainingPlan is not { } plan || !CanBrowse) return;
            if (plan.Date != Today) { DiscardPlan(); Inform("任务已跨日，请重新同步并选择。"); return; }
            if (plan.Owner != owner || needsReview)
            {
                Inform("请先在账号管理中处理异常并重新检测原账号。");
                return;
            }
            await Exclusive(t => RunSignsAsync(false, t, plan.Names));
            return;
        }
        if (operations.Pause.IsPaused) { operations.Pause.Resume(); PauseTitle = "暂停"; Inform("继续执行签到。"); }
        else { operations.Pause.Pause(); PauseTitle = "继续"; Inform("已请求暂停，当前提交的结果仍会核实。"); }
    }
    [RelayCommand] private void Cancel()
    {
        if (active != null) active.Cancel();
        else if (CanResume) { DiscardPlan(); Inform("已取消剩余签到。"); }
    }
}
