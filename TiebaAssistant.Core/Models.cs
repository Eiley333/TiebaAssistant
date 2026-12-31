namespace TiebaAssistant.Core;

public enum JobStatus
{
    Pending, Running, Success, AlreadyCompleted, Failed, Cancelled, LoginExpired,
    ManualInterventionRequired, UnknownResult
}

public enum Problem
{
    None, Network, Timeout, Browser, Layout, MissingElement, Login, Restricted, Storage, Unexpected
}

public sealed class SiteException(Problem problem, string hint, Exception? inner = null)
    : Exception(hint, inner)
{
    public Problem Problem { get; } = problem;
}

public static class Labels
{
    public static string Chinese(this JobStatus s) => s switch
    {
        JobStatus.Pending => "待执行", JobStatus.Running => "执行中",
        JobStatus.Success => "成功", JobStatus.AlreadyCompleted => "已完成",
        JobStatus.Failed => "失败", JobStatus.Cancelled => "已取消",
        JobStatus.LoginExpired => "登录失效", JobStatus.ManualInterventionRequired => "需要人工处理",
        _ => "结果未知"
    };

    public static (Problem Code, string Message) Describe(Exception e) => e switch
    {
        SiteException s => (s.Problem, s.Message),
        OperationCanceledException => (Problem.None, "任务已取消"),
        TimeoutException => (Problem.Timeout, "等待网页超时"),
        System.Net.Http.HttpRequestException => (Problem.Network, "网络连接失败"),
        InvalidDataException => (Problem.Storage, "账号或备份格式不匹配，未加载数据。"),
        IOException or UnauthorizedAccessException or System.Text.Json.JsonException =>
            (Problem.Storage, "本地数据读写失败，请检查文件和目录权限"),
        _ => (Problem.Unexpected, "操作未完成，请查看本地日志")
    };
}

public sealed record Settings
{
    public bool Dark { get; init; }
    public bool Scheduled { get; init; }
    public string ScheduleOwner { get; init; } = "";
    public bool CatchUp { get; init; }
    public string DailyTime { get; init; } = "08:30";
    public int LogDays { get; init; } = 14;
    public bool Tray { get; init; }
    public bool Startup { get; init; }
    public bool CacheEnabled { get; init; } = true;
    public bool LoadCache { get; init; } = true;
    public bool AutoSync { get; init; } = true;
    public int SyncDays { get; init; } = 1;
    public bool SyncDetails { get; init; }
    public bool UpdateDetails { get; init; } = true;
    public bool ShowTimes { get; init; } = true;
    public bool IsValid => SyncDays is >= 1 and <= 365 && LogDays is >= 1 and <= 365 && TimeOnly.TryParseExact(DailyTime, "HH:mm", out _);
}

public sealed record Forum(string Name, int? Level = null, int? Experience = null, bool? Signed = null,
    int? ExperienceLimit = null, bool IsFollowed = true, DateOnly? LastSignedDate = null,
    DateTime? LastSignCheckedAt = null, DateTime? LastDetailUpdatedAt = null, DateTime? LastFollowVerifiedAt = null)
{
    public Forum ForDay(DateOnly day) => this with { Signed = LastSignedDate == day ? true :
        LastSignCheckedAt is DateTime time && DateOnly.FromDateTime(time) == day ? Signed : null };

    public Forum Observe(Observation data, DateTime now, bool details = true) => this with
    {
        Level = details ? data.Level ?? Level : Level,
        Experience = details ? data.Experience ?? Experience : Experience,
        ExperienceLimit = details ? data.Limit ?? ExperienceLimit : ExperienceLimit,
        LastDetailUpdatedAt = details && data.Experience.HasValue ? now : LastDetailUpdatedAt,
        Signed = data.Completed ?? ForDay(DateOnly.FromDateTime(now)).Signed,
        LastSignCheckedAt = data.Completed.HasValue ? now : LastSignCheckedAt,
        LastSignedDate = data.Completed == true ? DateOnly.FromDateTime(now) : LastSignedDate
    };
}
public sealed record ForumCache(string Owner, DateOnly Date, List<Forum> Forums, DateTime? LastSync = null)
{
    public bool Due(DateOnly day, int days) => Date == default || Date > day || day.DayNumber - Date.DayNumber >= days;

    public ForumCache Merge(IReadOnlyList<Forum> rows, DateTime now)
    {
        if (rows.Count == 0 || rows.Any(r => string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 64))
            throw new SiteException(Problem.Layout, "未识别完整名单，已保留原有缓存。");
        var old = Forums.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var merged = new List<Forum>();
        foreach (var row in rows.DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            var previous = old.Remove(row.Name, out var saved) ? saved : new Forum(row.Name);
            merged.Add(previous.Observe(new(row.Signed, row.Experience, row.Level, row.ExperienceLimit), now)
                with { IsFollowed = true, LastFollowVerifiedAt = now });
        }
        merged.AddRange(old.Values.Select(f => f with { IsFollowed = false, LastFollowVerifiedAt = now }));
        return new(Owner, DateOnly.FromDateTime(now), merged, now);
    }
}
public sealed record Post(string Title, string Url, bool Favorite = false, string Draft = "", string Forum = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? AdditionalDrafts = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public ReplyRoute? Route { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Fresh { get; init; }
}
public sealed record ReplyRoute(string? ParentId, int Matches);
public sealed record Targets(Dictionary<string, Dictionary<string, List<Post>>> Accounts);
public record Entry(string Owner, DateOnly Date, string Key, string Activity, string Target,
    JobStatus Status, string Note, DateTime At, Problem Problem = Problem.None,
    bool Uncertain = false, int? ExperienceDelta = null, string? Forum = null, ReplyRoute? Route = null)
{
    public bool Done => Status is JobStatus.Success or JobStatus.AlreadyCompleted;
    public string State => Status.Chinese();
    public string Time => At.ToString("MM-dd HH:mm:ss");
    public string Gain => ExperienceDelta?.ToString("+0;-0;0") ?? "未知";
    public string ResultText => Activity == "回复" && Status == JobStatus.Success
        ? $"{(Route?.ParentId == null ? "" : "楼中楼 · ")}{Note}　经验变化 {Gain}" : Note;
}

public interface IStore
{
    Task<T> ReadAsync<T>(string file, T fallback, CancellationToken token);
    Task WriteAsync<T>(string file, T data, CancellationToken token);
}
