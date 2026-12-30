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
    [ObservableProperty] private string draft = post.Draft;
    [ObservableProperty] private string state = "未发送";
    [ObservableProperty] private string result = "尚无回复记录";
    public string Star => Favorite ? "★" : "☆";
    public Post Snapshot() => new(Title, Url, Favorite, Draft, post.Forum);
}

public interface IPreview
{
    bool Confirm(string account, Post post, bool checkOnly);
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

    private Task SaveTargetsAsync(CancellationToken token)
    {
        if (!LoggedIn || owner.Length == 0) throw new SiteException(Problem.Login, "请先登录并检测账号。");
        var account = groups.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(p => p.Snapshot()).ToList());
        targets = new(new(targets.Accounts) { [owner] = account });
        return store.ForAccount(owner).WriteAsync("targets", targets, token);
    }

    private void SetPostResults()
    {
        foreach (var p in Posts)
        {
            var e = journal.Entries.FirstOrDefault(x => x.Activity == "回复" && x.Owner == owner && x.Target == p.Url);
            p.State = e?.State ?? "未发送";
            p.Result = e == null ? "尚无回复记录" : $"{e.Time}　{e.ResultText}";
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
        if (!groups.TryGetValue(name, out var rows)) groups.Add(name, rows = []);
        var row = rows.FirstOrDefault(p => p.Url == url);
        if (row == null) { row = new(post); rows.Insert(0, row); }
        else row.Title = post.Title;
        RefreshChoices();
        ForumName = name;
        ShowPosts();
        CurrentPost = row;
        await SaveTargetsAsync(t);
        PostUrl = "";
        Inform("已核对并绑定到当前账号和贴吧。");
    });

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

    [RelayCommand] private Task Preview() => Exclusive(async t =>
    {
        if (!LoggedIn || CurrentPost == null || !Posts.Contains(CurrentPost) || string.IsNullOrWhiteSpace(CurrentPost.Draft))
        { Inform("请选择帖子并编写回复草稿。"); return; }
        var account = owner;
        var post = CurrentPost.Snapshot() with { Draft = CurrentPost.Draft.Trim() };
        await SaveTargetsAsync(t);
        if (owner != account || CurrentPost?.Url != post.Url || CurrentPost.Draft.Trim() != post.Draft)
        { Inform("账号、帖子或草稿已变化，请重新预览。"); return; }
        var prior = journal.Find(account, TaskJournal.ReplyKey(post.Url, post.Draft));
        var checkOnly = prior?.Uncertain == true || prior?.Done == true;
        if (!preview.Confirm(Account, post, checkOnly)) { Inform("已关闭预览，未提交。"); return; }
        ShowWeb = true;
        var result = await operations.ReplyAsync(account, post, true, t, async (progress, ct) =>
        {
            var row = Forums.FirstOrDefault(f => f.Name.Equals(post.Forum, StringComparison.OrdinalIgnoreCase));
            if (row != null && owner == account)
                await SaveDetailsAsync(row.Name, new(null, progress.Current, progress.Level, progress.Limit), ct);
        });
        SetPostResults();
        Inform($"{result.State} · {result.ResultText}");
    });
}
