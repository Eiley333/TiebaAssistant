using System.Security.Cryptography;
using System.Text;

namespace TiebaAssistant.Core;

/// <summary>同一账号、目标和任务只保留最新状态。写入未知状态成功后才允许网页提交。</summary>
public sealed class TaskJournal(IStore store)
{
    private readonly SemaphoreSlim gate = new(1);
    private Entry[] entries = [];
    public IReadOnlyList<Entry> Entries => Volatile.Read(ref entries);
    public event Action<Entry>? Changed;
    public static string SignKey(string forum, DateOnly day) => $"sign/{day:yyyyMMdd}/{forum.Trim().ToUpperInvariant()}";
    public static string ReplyKey(string url, string draft) =>
        "reply/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "\n" + draft.Trim().ReplaceLineEndings("\n"))));
    public Entry? Find(string owner, string key) => Entries.FirstOrDefault(e => e.Owner == owner && e.Key == key);

    public async Task InitializeAsync(CancellationToken token)
    {
        var loaded = await store.ReadAsync<Entry[]>("history", [], token);
        entries = loaded.Select(e => e.Status == JobStatus.Running
            ? e with { Status = JobStatus.Cancelled, Note = "上次读取中断" } : e).ToArray();
        await store.WriteAsync("history", entries, token);
    }

    public async Task SaveAsync(Entry item, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            Entry[] next = [item, ..entries.Where(e => e.Owner != item.Owner || e.Key != item.Key)];
            await store.WriteAsync("history", next, token);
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
