namespace TiebaAssistant.Core;

public enum LoginState { Unknown, LoggedOut, Authenticated, Challenge }
public record AccountInfo(LoginState State, string Display = "", string Owner = "");
public record Document(Uri Location, string Html);

public interface IBrowser
{
    Task NavigateAsync(Uri location, CancellationToken token);
    Task<Document> ReadAsync(CancellationToken token);
    Task<bool> ExpandFollowedAsync(CancellationToken token);
    Task ClearAsync(CancellationToken token);
    Task<bool> ClickSignAsync(string display, string forum, string? profile, CancellationToken token);
    Task<bool> BrowseRepliesAsync(string url, string profile, bool newest, CancellationToken token) => Task.FromResult(false);
    Task<bool> ClickReplyAsync(string display, Post post, CancellationToken token, string? profile = null);
}

public interface ITiebaService
{
    Task<AccountInfo> AccountAsync(bool home, CancellationToken token);
    Task LogoutAsync(CancellationToken token);
    Task<FollowedList> FollowedAsync(string owner, CancellationToken token);
    Task<Observation> InspectSignAsync(string owner, string forum, CancellationToken token);
    Task<bool> SubmitSignAsync(string owner, string forum, CancellationToken token);
    Task<Observation> VerifySignAsync(string owner, string forum, CancellationToken token);
    Task<Post> ReadPostAsync(string owner, string forum, string url, CancellationToken token);
    Task<Post?> ReadCurrentPostAsync(string owner, CancellationToken token);
    Task<ForumProgress?> ReadForumProgressAsync(string owner, string forum, CancellationToken token);
    Task OpenAsync(string url, CancellationToken token);
    Task<Observation> InspectReplyAsync(string owner, Post post, CancellationToken token);
    Task<bool> SubmitReplyAsync(string owner, Post post, CancellationToken token);
    Task<Observation> VerifyReplyAsync(string owner, Post post, CancellationToken token);
}

public record Observation(bool? Completed, int? Experience = null, int? Level = null, int? Limit = null, ReplyRoute? Route = null);

public sealed class FollowedList(IEnumerable<Forum> rows, bool complete) : List<Forum>(rows)
{
    public bool Complete { get; } = complete;
}

public sealed record ForumProgress(int Current, int Limit, int? Level)
{
    public int? ChangeFrom(ForumProgress before) =>
        Limit == before.Limit && Level == before.Level && Current >= before.Current
            ? Current - before.Current : null;
}
