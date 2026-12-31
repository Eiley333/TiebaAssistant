namespace TiebaAssistant.Core;

// 内容键只用于定位待核实记录，每次主动确认的发送有独立任务编号。
public sealed record ReplyStep(Post Post, string Key);

public enum ReplyMode { Once, Count, Duration, Continuous }

public sealed record ReplyPlan(IReadOnlyList<ReplyStep> Steps, string? Error = null)
{
    public static ReplyPlan Prepare(Post source)
    {
        var steps = new List<ReplyStep>();
        foreach (var text in new[] { source.Draft }.Concat(source.AdditionalDrafts ?? []))
        {
            var draft = text.Trim();
            var number = steps.Count + 1;
            if (draft.Length is 0 or > 5000)
                return new(steps, $"请将第 {number} 条草稿填写完整，每条最多 5000 字。");
            var key = TaskJournal.ReplyKey(source.Url, draft);
            var single = source with { Draft = draft, AdditionalDrafts = null };
            steps.Add(new(single, key));
        }
        return new(steps);
    }
}
