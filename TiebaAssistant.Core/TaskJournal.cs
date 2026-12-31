using System.Security.Cryptography;
using System.Text;

namespace TiebaAssistant.Core;

/// <summary>同一账号、目标和任务只保留最新状态。写入未知状态成功后才允许网页提交。</summary>
public sealed class TaskJournal(IStore store)
{
    private readonly SemaphoreSlim gate = new(1);
    private Entry[] entries = [];
    private IStore destination = store;
    private string? boundOwner;
    public async Task BindAsync(string owner, IStore scope, Entry[] history, CancellationToken token)
    {
        if (history.Any(e => e.Owner != owner)) throw new InvalidDataException("历史记录账号不匹配。");
        await gate.WaitAsync(token);
        try
        {
            destination = scope;
            boundOwner = owner;
            Volatile.Write(ref entries, history.Select(e => e.Status == JobStatus.Running
                ? e with { Status = JobStatus.Cancelled, Note = "上次读取中断" } : e).ToArray());
        }
        finally { gate.Release(); }
    }
    public IReadOnlyList<Entry> Entries => Volatile.Read(ref entries);
    public event Action<Entry>? Changed;
    public static string SignKey(string forum, DateOnly day) => $"sign/{day:yyyyMMdd}/{forum.Trim().ToUpperInvariant()}";
    public static string ReplyKey(string url, string draft) =>
        "reply/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "\n" + draft.Trim().ReplaceLineEndings("\n"))));
    public Entry? Find(string owner, string key) => Entries.FirstOrDefault(e => e.Owner == owner && e.Key == key);

    public Entry? PendingReply(string owner, string key) => Entries.FirstOrDefault(e =>
        e.Owner == owner && (e.Uncertain || e.Status == JobStatus.UnknownResult) &&
        (e.Key == key || e.Key.StartsWith(key + "/", StringComparison.Ordinal)));

    public long ObservedGain(string owner, string forum, DateOnly day, IEnumerable<string> boundUrls)
    {
        if (string.IsNullOrWhiteSpace(forum)) return 0;
        var urls = boundUrls.ToHashSet(StringComparer.Ordinal);
        return Entries.Where(e => e.Owner == owner && e.Date == day && e.Activity == "回复" &&
            e.Status == JobStatus.Success && e.ExperienceDelta > 0 &&
            (string.IsNullOrEmpty(e.Forum) ? urls.Contains(e.Target) :
                forum.Equals(e.Forum, StringComparison.OrdinalIgnoreCase)))
            .Sum(e => (long)e.ExperienceDelta!.Value);
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        var loaded = await destination.ReadAsync<Entry[]>("history", [], token);
        entries = loaded.Select(e => e.Status == JobStatus.Running
            ? e with { Status = JobStatus.Cancelled, Note = "上次读取中断" } : e).ToArray();
        await destination.WriteAsync("history", entries, token);
    }

    public async Task SaveAsync(Entry item, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (boundOwner != null && item.Owner != boundOwner) throw new InvalidOperationException("任务账号已变更。");
            Entry[] next = [item, ..entries.Where(e => e.Owner != item.Owner || e.Key != item.Key)];
            await destination.WriteAsync("history", next, token);
            Volatile.Write(ref entries, next);
        }
        finally { gate.Release(); }
        Changed?.Invoke(item);
    }
}

public sealed class PauseGate
{
    private TaskCompletionSource? paused;
    public bool IsPaused => Volatile.Read(ref paused) != null;
    public void Pause() => Interlocked.CompareExchange(ref paused, new(TaskCreationOptions.RunContinuationsAsynchronously), null);
    public void Resume() => Interlocked.Exchange(ref paused, null)?.TrySetResult();
    public Task WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Volatile.Read(ref paused)?.Task.WaitAsync(token) ?? Task.CompletedTask;
    }
}
