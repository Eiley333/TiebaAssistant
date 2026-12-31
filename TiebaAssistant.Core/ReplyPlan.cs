namespace TiebaAssistant.Core;

// 每条草稿是一个独立任务。旧版的 Draft 仍是第一条，不改变历史防重键。
public sealed record ReplyStep(Post Post, string Key, int Occurrence)
{
    public string OnceKey => Occurrence == 0 ? Key : $"{Key}/{Occurrence}";
}

public enum ReplyMode { Once, Count, Duration, Continuous }

public sealed record ReplyPlan(IReadOnlyList<ReplyStep> Steps, string? Error = null)
{
    public static ReplyPlan Prepare(Post source)
    {
        var steps = new List<ReplyStep>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var text in new[] { source.Draft }.Concat(source.AdditionalDrafts ?? []))
        {
            var draft = text.Trim();
            var number = steps.Count + 1;
            if (draft.Length is 0 or > 5000)
                return new(steps, $"请将第 {number} 条草稿填写完整，每条最多 5000 字。");
            var key = TaskJournal.ReplyKey(source.Url, draft);
            int occurrence = seen.GetValueOrDefault(key);
            seen[key] = occurrence + 1;
            var single = source with { Draft = draft, AdditionalDrafts = null };
            steps.Add(new(single, key, occurrence));
        }
        return new(steps);
    }
}
