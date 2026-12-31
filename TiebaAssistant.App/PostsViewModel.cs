using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class PostRow(Post post) : ObservableObject
{
    [ObservableProperty] private string title = post.Title;
    public string Url => post.Url;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Star))] private bool favorite = post.Favorite;
    private readonly List<string> drafts = [post.Draft, ..post.AdditionalDrafts ?? []];
    private int index;
    public int Revision { get; private set; }
    public string Draft
    {
        get => drafts[index];
        set
        {
            if (value == drafts[index]) return;
            drafts[index] = value;
            Revision++;
            OnPropertyChanged();
        }
    }
    public bool Multiple => drafts.Count > 1;
    public bool HasPrevious => index > 0;
    public bool HasNext => index + 1 < drafts.Count;
    public string Position => $"第 {index + 1} / {drafts.Count} 条";
    public Post SelectedDraft() => new(Title, Url, Favorite, Draft, post.Forum);

    public void SelectDraft(int position)
    {
        index = Math.Clamp(position, 0, drafts.Count - 1);
        OnPropertyChanged(nameof(Draft));
        OnPropertyChanged(nameof(Position));
        OnPropertyChanged(nameof(HasPrevious));
        OnPropertyChanged(nameof(HasNext));
        OnPropertyChanged(nameof(Multiple));
    }

    [RelayCommand] private void PreviousDraft() => SelectDraft(index - 1);
    [RelayCommand] private void NextDraft() => SelectDraft(index + 1);
    [RelayCommand] private void AddDraft()
    {
        drafts.Add("");
        Revision++;
        SelectDraft(drafts.Count - 1);
    }

    [RelayCommand] private void RemoveDraft()
    {
        if (!Multiple) return;
        if (!string.IsNullOrWhiteSpace(Draft) && System.Windows.MessageBox.Show(
            $"移除第 {index + 1} 条草稿？已发表的回复和本地防重记录不会删除。", "移除草稿",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question,
            System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
        drafts.RemoveAt(index);
        Revision++;
        SelectDraft(index);
    }
    [ObservableProperty] private string state = "未发送";
    [ObservableProperty] private string result = "尚无回复记录";
    public string Star => Favorite ? "★" : "☆";
    public Post Snapshot() => new(Title, Url, Favorite, drafts[0], post.Forum,
        Multiple ? drafts.Skip(1).ToArray() : null);
}

public interface IPreview
{
    bool Confirm(string account, Post post, bool checkOnly, int number, int total, string? previous, CancellationToken token);
}

public sealed record ForumChoice(string Name, bool Saved, bool Followed)
{
    public string Source => Saved ? Followed ? "已保存 · 已关注" : "已保存" : "已关注";
}

public partial class ShellViewModel
{
    private Targets targets = new(new());
    private readonly Dictionary<string, ObservableCollection<PostRow>> groups = new(StringComparer.OrdinalIgnoreCase);
    private IEnumerable<string> SavedForums => groups.Keys;
    private bool triedFollowed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ForumSuggestions), nameof(CanRemoveForum))]
    private IReadOnlyList<ForumChoice> forumChoices = [];
    [ObservableProperty] private ObservableCollection<PostRow> posts = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ForumSuggestions), nameof(CanRemoveForum))]
    private string forumName = "";
    [ObservableProperty] private string postUrl = "";
    private ForumChoice? CurrentForum
    {
        get
        {
            var name = ForumName.Trim();
            return ForumChoices.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }
    public bool CanRemoveForum => CurrentForum?.Saved == true;
    public IReadOnlyList<ForumChoice> ForumSuggestions
    {
        get
        {
            var query = ForumName.Trim();
            if (query.Length == 0) return ForumChoices;
            return ForumChoices.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    private void RefreshChoices()
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var followed = Forums.Select(f => f.Name).ToHashSet(comparer);
        var saved = SavedForums.ToHashSet(comparer);
        ForumChoices = SavedForums.Union(Forums.Select(f => f.Name), comparer)
            .Select(name => new ForumChoice(name, saved.Contains(name), followed.Contains(name))).ToArray();
    }

    partial void OnPageChanged(int value)
    {
        if (value == 1 && backgroundSync) active?.Cancel();
        if (value == 3) TryLoadFollowed();
    }

    private void TryLoadFollowed()
    {
        if (Page != 3 || !LoggedIn || !CanBrowse || triedFollowed || needsReview || CanResume ||
            !settings.AutoSync || Forums.Count != 0 ||
            Token.IsCancellationRequested) return;
        // 登录检测可能还在队列中收尾，使用独立任务名排在它之后。
        var accountKey = owner;
        _ = Guard(t => scheduler.EnqueueAsync("postForums", _ =>
            Page == 3 && LoggedIn && owner == accountKey && !needsReview && !CanResume
                ? ExecuteJob(SyncAsync) : Task.CompletedTask, t));
    }

    [RelayCommand] private Task RefreshFollowed()
    {
        if (LoggedIn) return Exclusive(SyncAsync);
        Inform("请在账号管理中登录并检测当前页面，或直接输入目标贴吧。");
        return Task.CompletedTask;
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPost), nameof(CanUsePost))]
    private PostRow? currentPost;
    public bool HasPost => CurrentPost != null && !Busy;
    public bool CanUsePost => CanBrowse && HasPost;

    private void SwitchTargets()
    {
        ModeIndex = TierIndex = 0;
        CurrentPost = null;
        PostUrl = "";
        ForumName = "";
        groups.Clear();
        if (LoggedIn && targets.Accounts.TryGetValue(owner, out var account))
        {
            foreach (var (name, entries) in account)
                groups[name] = new(entries.Where(p => Operations.CanonicalPost(p.Url) == p.Url)
                    .DistinctBy(p => p.Url).Select(p => new PostRow(p with { Forum = name })));
        }
        RefreshChoices();
        ForumName = SavedForums.FirstOrDefault() ?? "";
        ShowPosts();
    }

    partial void OnForumNameChanged(string value) => ShowPosts();

    private void ShowPosts()
    {
        CurrentPost = null;
        Posts = groups.TryGetValue(ForumName.Trim(), out var list) ? list : [];
        CurrentPost = Posts.FirstOrDefault();
        SetPostResults();
    }

    private async Task SaveTargetsAsync(CancellationToken token)
    {
        if (!LoggedIn || owner.Length == 0) throw new SiteException(Problem.Login, "请先登录并检测账号。");
        var account = groups.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(p => p.Snapshot()).ToList());
        var key = owner;
        var updated = new Targets(new(targets.Accounts) { [key] = account });
        await store.ForAccount(key).WriteAsync("targets", updated, token);
        if (owner == key) targets = updated;
    }

    private void SetPostResults()
    {
        OnPropertyChanged(nameof(ObservedToday));
        foreach (var p in Posts)
        {
            var e = journal.Entries.FirstOrDefault(x => x.Activity == "回复" && x.Owner == owner && x.Target == p.Url);
            p.State = e?.State ?? "未发送";
            p.Result = e == null ? "尚无回复记录" : $"本帖最近 · {e.Time}　{e.ResultText}";
        }
    }
    [RelayCommand] private Task AddForum() => Guard(async t =>
    {
        if (!LoggedIn) { Inform("请先登录并检测账号。"); return; }
        var name = CurrentForum?.Name ?? ForumName.Trim();
        if (name.Length is 0 or > 64) { Inform("请输入有效的贴吧名称。"); return; }
        groups.TryAdd(name, []);
        ForumName = name;
        RefreshChoices();
        ShowPosts();
        await SaveTargetsAsync(t);
        Inform("已为当前账号保存目标贴吧。");
    });

    [RelayCommand] private Task RemoveForum() => Guard(async t =>
    {
        if (CurrentForum is not { Saved: true } current) return;
        if (Posts.Count > 0) { Inform("请先移除该吧绑定的帖子，以免丢失草稿。"); return; }
        groups.Remove(current.Name);
        ForumName = SavedForums.FirstOrDefault() ?? "";
        RefreshChoices();
        await SaveTargetsAsync(t);
        Inform("已移除本机保存的目标贴吧。");
    });

    [RelayCommand] private Task AddPost() => Exclusive(async t =>
    {
        if (!LoggedIn) { Inform("请先登录并检测账号。"); return; }
        var name = CurrentForum?.Name ?? ForumName.Trim();
        if (name.Length is 0 or > 64) { Inform("请先选择或输入目标贴吧。"); return; }
        var url = Operations.CanonicalPost(PostUrl);
        if (url == null) { Inform("请输入 https://tieba.baidu.com/p/数字 格式的官方帖子链接。"); return; }
        var account = owner;
        ShowWeb = true;
        Inform("正在核对帖子链接、标题和所属贴吧…");
        var post = await Operations.ReadAsync(ct => site.ReadPostAsync(account, name, url, ct), t);
        if (account != owner || !LoggedIn || !name.Equals(ForumName.Trim(), StringComparison.OrdinalIgnoreCase)
            || Operations.CanonicalPost(PostUrl) != url)
        { Inform("账号或目标已变化，未绑定帖子。"); return; }
        await BindPostAsync(post, t);
        PostUrl = "";
        Inform("已核对并绑定到当前账号和贴吧。");
    });

    [RelayCommand] private Task AddCurrentPost() => Exclusive(async t =>
    {
        if (!LoggedIn || !ShowWeb) { Inform("请先登录并在账号管理中打开帖子详情。"); return; }
        var account = owner;
        var post = await site.ReadCurrentPostAsync(account, t);
        if (post == null) { Inform("当前页面不是帖子详情，请先打开要添加的帖子。"); return; }
        if (!LoggedIn || account != owner || Page != 1)
        { Inform("账号或页面已变化，未添加帖子。"); return; }
        var added = await BindPostAsync(post, t);
        AccountHelp = added ? $"已添加到帖子助手 · {ForumName}吧的固定帖子。" :
            $"帖子助手 · {ForumName}吧已收录此帖，已保留收藏和草稿。";
        Inform(AccountHelp);
    });

    private async Task<bool> BindPostAsync(Post post, CancellationToken token)
    {
        var name = SavedForums.FirstOrDefault(f => f.Equals(post.Forum, StringComparison.OrdinalIgnoreCase)) ?? post.Forum;
        if (groups.Any(g => !g.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && g.Value.Any(p => p.Url == post.Url)))
            throw new SiteException(Problem.Layout, "此帖已绑定在另一个贴吧，所属贴吧不一致，未修改。");
        bool newGroup = !groups.TryGetValue(name, out var rows);
        if (rows == null) groups.Add(name, rows = []);
        var row = rows.FirstOrDefault(p => p.Url == post.Url);
        var oldTitle = row?.Title;
        if (row == null) { row = new(post with { Forum = name }); rows.Insert(0, row); }
        else row.Title = post.Title;
        try { await SaveTargetsAsync(token); }
        catch
        {
            if (oldTitle == null) rows.Remove(row);
            else row.Title = oldTitle;
            if (newGroup) groups.Remove(name);
            throw;
        }
        RefreshChoices();
        ForumName = name;
        ShowPosts();
        CurrentPost = row;
        return oldTitle == null;
    }

    [RelayCommand] private Task OpenPost() => Exclusive(async t =>
    {
        if (CurrentPost == null) return;
        Page = 1;
        ShowWeb = true;
        await site.OpenAsync(CurrentPost.Url, t);
        await CheckAsync(false, t);
    });

    [RelayCommand] private Task Favorite() => Guard(async t =>
    {
        if (CurrentPost == null) return;
        CurrentPost.Favorite = !CurrentPost.Favorite;
        await SaveTargetsAsync(t);
        Inform("收藏状态已更新。");
    });

    [RelayCommand] private Task RemovePost() => Guard(async t =>
    {
        if (CurrentPost == null) return;
        Posts.Remove(CurrentPost);
        CurrentPost = Posts.FirstOrDefault();
        await SaveTargetsAsync(t);
        Inform("已移除目标帖子和关联草稿。");
    });

    [RelayCommand] private Task SaveDraft() => Guard(async t =>
    {
        await SaveTargetsAsync(t);
        Inform("当前账号的草稿已保存至本机。");
    });

    public string[] Modes { get; } = ["仅一轮", "指定次数", "指定时长", "持续循环"];
    public string[] Tiers { get; } = ["普通 · 4 点", "超级会员 · 24 点"];
    public string PreviewLabel => (ReplyMode)ModeIndex == ReplyMode.Once ? "预览并确认" : "循环预览并确认";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLimit), nameof(Unit), nameof(Amount), nameof(PreviewLabel))]
    private int modeIndex;
    [ObservableProperty] private int tierIndex;
    private string countText = "3", secondsText = "300";
    public bool HasLimit => (ReplyMode)ModeIndex is ReplyMode.Count or ReplyMode.Duration;
    public string Unit => (ReplyMode)ModeIndex == ReplyMode.Count ? "次" : "秒";
    public string Amount
    {
        get => (ReplyMode)ModeIndex == ReplyMode.Count ? countText : secondsText;
        set
        {
            if ((ReplyMode)ModeIndex == ReplyMode.Count) SetProperty(ref countText, value);
            else SetProperty(ref secondsText, value);
        }
    }
    private long GainToday => journal.ObservedGain(owner, ForumName.Trim(), Today, Posts.Select(p => p.Url));
    public string ObservedToday => $"本吧今日观测 +{GainToday}";

    [RelayCommand] private Task Preview() => Exclusive(async t =>
    {
        if (!LoggedIn || CurrentPost is not { } row || !Posts.Contains(row))
        { Inform("请登录并选择帖子。"); return; }
        var account = owner;
        var day = Today;
        var page = Page;
        var revision = row.Revision;
        var mode = (ReplyMode)ModeIndex;
        bool once = mode == ReplyMode.Once;
        var plan = ReplyPlan.Prepare(once ? row.SelectedDraft() : row.Snapshot());
        if (plan.Error != null)
        {
            if (!once) row.SelectDraft(plan.Steps.Count);
            Inform(once ? "请填写当前草稿，最多 5000 字。" : plan.Error);
            return;
        }
        int amount = 0;
        if (!Enum.IsDefined(mode) || HasLimit && (!int.TryParse(Amount, out amount) || amount <= 0 ||
            mode == ReplyMode.Duration && amount > 86400))
        {
            Inform("请输入正整数次数或 1 至 86400 秒的时长。");
            return;
        }
        var cap = TierIndex == 1 ? 24 : 4;
        int total = mode switch { ReplyMode.Once => 1, ReplyMode.Count => amount, _ => 0 };
        await SaveTargetsAsync(t);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(t);
        if (mode == ReplyMode.Duration) timer.CancelAfter(TimeSpan.FromSeconds(amount));
        try
        {
            await RunRepliesAsync(timer.Token);
        }
        catch (OperationCanceledException) when (!t.IsCancellationRequested && timer.IsCancellationRequested)
        {
            Inform("指定时长已到，循环结束。已发出的回复请查看任务记录。");
        }

        async Task RunRepliesAsync(CancellationToken token)
        {
            bool StillCurrent() => LoggedIn && owner == account && CurrentPost == row && Posts.Contains(row)
                && row.Revision == revision && Today == day && Page == page
                && (!once || row.Draft.Trim() == plan.Steps[0].Post.Draft);
            var blocked = new HashSet<string>();
            int index = 0, attempts = 0, skipped = 0;
            string? previous = null;
            while (total == 0 || attempts < total)
            {
                token.ThrowIfCancellationRequested();
                if (!StillCurrent()) { Inform("账号、页面、日期或草稿已变化，已停止。"); return; }
                if (index == plan.Steps.Count)
                {
                    if (plan.Steps.All(s => blocked.Contains(s.Key)))
                    { Inform("剩余内容均待核实，未重复提交。"); return; }
                    index = 0;
                }
                var step = plan.Steps[index++];
                if (blocked.Contains(step.Key)) { skipped++; continue; }
                bool checkOnly = journal.PendingReply(account, step.Key) != null;
                if (!checkOnly && GainToday >= cap)
                {
                    Inform($"本吧今日观测增量已达 {cap} 点，已停止。实际经验以贴吧为准。");
                    return;
                }
                if (!once) row.SelectDraft(index - 1);
                int number = attempts + 1;
                var progressText = total == 0 ? $"第 {number} 条" : $"第 {number} / {total} 条";
                Notice = $"{progressText} · 等待逐条确认";
                var accepted = preview.Confirm(Account, step.Post, checkOnly, number, total, previous, token);
                token.ThrowIfCancellationRequested();
                if (!accepted) { Inform($"已在第 {number} 条停止，本条未提交。"); return; }
                if (!StillCurrent()) { Inform("确认信息已变化，请重新预览。"); return; }
                ShowWeb = true;
                Notice = $"{progressText} · 正在核对网页";
                var result = await operations.ReplyAsync(account, step.Post, true, token, async (progress, ct) =>
                {
                    var forum = Forums.FirstOrDefault(f => f.Name.Equals(step.Post.Forum, StringComparison.OrdinalIgnoreCase));
                    if (forum != null && owner == account)
                        await SaveDetailsAsync(forum.Name, new(null, progress.Current, progress.Level, progress.Limit), ct);
                }, fresh: true, finishToken: t,
                    verifying: () => Notice = $"{progressText} · 正在核对新增回复，必要时会重新读取原帖，不会重发。");
                if (owner != account) return;
                SetPostResults();
                previous = $"{progressText} · {result.State} · {result.ResultText}";
                token.ThrowIfCancellationRequested();
                if (once) { Inform(previous); return; }
                if (!checkOnly) attempts++;
                if (result.Status == JobStatus.UnknownResult && result.Problem == Problem.None)
                    blocked.Add(step.Key);
                else if (!result.Done || result.Problem is not (Problem.None or Problem.Network or Problem.Timeout))
                { Inform(previous); return; }
            }
            Inform($"{previous}。本轮处理 {attempts} 条，跳过 {skipped} 条，详情见任务记录。");
        }
    });
}
