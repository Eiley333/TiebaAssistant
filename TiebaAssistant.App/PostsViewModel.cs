using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public partial class PostRow(Post post) : ObservableObject
{
    public string Title => post.Title;
    public string Url => post.Url;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Star))] private bool favorite = post.Favorite;
    [ObservableProperty] private string draft = post.Draft;
    [ObservableProperty] private string state = "未发送";
    [ObservableProperty] private string result = "尚无回复记录";
    public string Star => Favorite ? "★" : "☆";
    public Post Snapshot() => new(Title, Url, Favorite, Draft);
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
    private readonly List<string> savedForums = [];
    private bool triedFollowed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ForumSuggestions), nameof(CanRemoveForum))]
    private IReadOnlyList<ForumChoice> forumChoices = [];
    public ObservableCollection<PostRow> Posts { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ForumSuggestions), nameof(CanRemoveForum))]
    private string forumName = "";
    [ObservableProperty] private string keywords = "日常水楼 闲聊楼", postUrl = "";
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
        var saved = savedForums.ToHashSet(comparer);
        ForumChoices = savedForums.Union(Forums.Select(f => f.Name), comparer)
            .Select(name => new ForumChoice(name, saved.Contains(name), followed.Contains(name))).ToArray();
    }

    partial void OnPageChanged(int value)
    {
        if (value == 3) TryLoadFollowed();
    }

    private void TryLoadFollowed()
    {
        if (Page != 3 || !LoggedIn || !CanBrowse || triedFollowed || needsReview || CanResume ||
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
    public bool HasPost => CurrentPost != null;
    public bool CanUsePost => CanBrowse && HasPost;

    private async Task LoadTargetsAsync(CancellationToken token)
    {
        var targets = await store.ReadAsync("targets", new Targets([], Keywords, []), token);
        savedForums.AddRange(targets.Forums.Distinct(StringComparer.OrdinalIgnoreCase));
        RefreshChoices();
        ForumName = savedForums.FirstOrDefault() ?? "";
        Keywords = targets.Keywords;
        foreach (var p in targets.Posts.Where(x => Operations.CanonicalPost(x.Url) == x.Url)) Posts.Add(new PostRow(p));
        CurrentPost = Posts.FirstOrDefault();
        await SaveTargetsAsync(token);
    }

    private Task SaveTargetsAsync(CancellationToken token) =>
        store.WriteAsync("targets", new Targets([..savedForums], Keywords, Posts.Select(r => r.Snapshot()).ToList()), token);

    private void SetPostResults()
    {
        foreach (var p in Posts)
        {
            var e = journal.Entries.FirstOrDefault(x => x.Activity == "回复" && x.Owner == owner && x.Target == p.Url);
            p.State = e?.State ?? "未发送";
            p.Result = e == null ? "尚无回复记录" : $"{e.Time}　{e.Note}　经验变化 {e.Gain}";
        }
    }
    [RelayCommand] private Task AddForum() => Guard(async t =>
    {
        var name = CurrentForum?.Name ?? ForumName.Trim();
        if (name.Length is 0 or > 64) { Inform("请输入有效的贴吧名称。"); return; }
        if (!CanRemoveForum) savedForums.Add(name);
        ForumName = name;
        RefreshChoices();
        await SaveTargetsAsync(t);
        Inform("目标贴吧已保存。");
    });

    [RelayCommand] private Task RemoveForum() => Guard(async t =>
    {
        if (CurrentForum is not { Saved: true } current) return;
        savedForums.Remove(current.Name);
        ForumName = savedForums.FirstOrDefault() ?? "";
        RefreshChoices();
        await SaveTargetsAsync(t);
        Inform("已移除目标贴吧，保留已添加的帖子。");
    });

    [RelayCommand] private Task FindPosts() => Exclusive(async t =>
    {
        var name = CurrentForum?.Name ?? ForumName.Trim();
        var terms = Keywords;
        if (name.Length is 0 or > 64 || string.IsNullOrWhiteSpace(terms))
        { Inform("请选择或输入目标贴吧，并输入标题关键词。"); return; }
        ShowWeb = true;
        var found = await Operations.ReadAsync(ct => site.SearchAsync(name, terms, ct), t);
        foreach (var post in found)
            if (Posts.All(x => x.Url != post.Url)) Posts.Add(new(post));
        CurrentPost = Posts.FirstOrDefault(x => found.Any(f => f.Url == x.Url)) ?? CurrentPost;
        SetPostResults();
        await SaveTargetsAsync(t);
        Inform($"该吧当前页匹配 {found.Count} 个主题，已按链接去重。");
    });

    [RelayCommand] private Task AddPost() => Guard(async t =>
    {
        var url = Operations.CanonicalPost(PostUrl);
        if (url == null) { Inform("请输入 https://tieba.baidu.com/p/数字 格式的官方帖子链接。"); return; }
        var row = Posts.FirstOrDefault(p => p.Url == url);
        if (row == null) { row = new(new("指定帖子", url)); Posts.Insert(0, row); }
        CurrentPost = row;
        PostUrl = "";
        SetPostResults();
        await SaveTargetsAsync(t);
        Inform("目标帖子已保存，建议先打开网页检查社区规则。");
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
        Inform("关键词与草稿已保存至本机。");
    });

    [RelayCommand] private Task Preview() => Exclusive(async t =>
    {
        if (CurrentPost == null || string.IsNullOrWhiteSpace(CurrentPost.Draft))
        { Inform("请选择帖子并编写回复草稿。"); return; }
        var post = CurrentPost.Snapshot() with { Draft = CurrentPost.Draft.Trim() };
        await SaveTargetsAsync(t);
        var prior = journal.Find(owner, TaskJournal.ReplyKey(post.Url, post.Draft));
        var checkOnly = prior?.Uncertain == true || prior?.Done == true;
        if (!preview.Confirm(Account, post, checkOnly)) { Inform("已关闭预览，未提交。"); return; }
        ShowWeb = true;
        var result = await operations.ReplyAsync(owner, post, true, t);
        SetPostResults();
        Inform($"{result.State} · {result.Note}");
    });
}
