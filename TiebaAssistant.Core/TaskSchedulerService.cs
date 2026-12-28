namespace TiebaAssistant.Core;

/// <summary>FIFO 调度。同名工作在排队或执行期间不可重入，所有工作共用一个浏览器。</summary>
public sealed class TaskSchedulerService
{
    private readonly object sync = new();
    private readonly HashSet<string> outstanding = [];
    private Task tail = Task.CompletedTask;
    public DateTime? Next { get; private set; }
    public Task WhenIdle { get { lock (sync) return tail; } }

    public async Task<bool> EnqueueAsync(string name, Func<CancellationToken, Task> work, CancellationToken token)
    {
        Task previous;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            if (!outstanding.Add(name)) return false;
            previous = tail;
            tail = completed.Task;
        }
        try
        {
            await previous.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await work(token);
            return true;
        }
        finally
        {
            lock (sync) outstanding.Remove(name);
            // 即使中间的等待项被取消，后续任务也必须等队首结束。
            if (previous.IsCompleted) completed.TrySetResult();
            else _ = previous.ContinueWith(_ => completed.TrySetResult(), TaskScheduler.Default);
        }
    }

    public void Configure(Settings settings, DateTime now, bool startup)
    {
        if (!settings.Scheduled) { Next = null; return; }
        var due = now.Date + TimeOnly.ParseExact(settings.DailyTime, "HH:mm").ToTimeSpan();
        Next = due >= now ? due : startup && settings.CatchUp ? due : due.AddDays(1);
    }

    public bool TakeDue(DateTime now)
    {
        if (Next is not DateTime due || now < due) return false;
        var today = now.Date + due.TimeOfDay;
        Next = today > now ? today : today.AddDays(1);
        return true;
    }
}
