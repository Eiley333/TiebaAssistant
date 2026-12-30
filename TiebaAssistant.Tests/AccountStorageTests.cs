using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.Tests;

public sealed class AccountStorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TiebaAssistant.Tests", Guid.NewGuid().ToString("N"));
    private JsonStore Store => new(root);
    private static DateOnly Day => DateOnly.FromDateTime(DateTime.Today);
    private static Entry Signed(string owner) => new(owner, Day, TaskJournal.SignKey("旅行", Day), "签到",
        "旅行", JobStatus.Success, "模拟成功", DateTime.Now);

    [Fact]
    public async Task MigrationSplitsAccountsAndDoesNotOverwriteNewerData()
    {
        var db = Store;
        var legacy = new ForumCache("A", Day.AddDays(-1), [new("旅行", 6, 42, true)]);
        await db.WriteAsync("forums", legacy, default);
        await db.WriteAsync("history", new[] { Signed("A"), Signed("B") }, default);
        await db.WriteAsync("targets", new Targets(new()
        {
            ["A"] = new() { ["旅行"] = [new("主题", "https://tieba.baidu.com/p/100", true, "甲")] },
            ["B"] = new() { ["音乐"] = [new("主题", "https://tieba.baidu.com/p/200", false, "乙")] }
        }), default);
        await db.WriteAsync("targets.legacy", new { Unknown = true }, default);
        await db.MigrateAsync(default);
        var a = await db.ForAccount("A").ReadAccountAsync("A", default);
        var b = await db.ForAccount("B").ReadAccountAsync("B", default);
        Assert.Equal("甲", a.Targets.Accounts["A"]["旅行"].Single().Draft);
        Assert.Equal("乙", b.Targets.Accounts["B"]["音乐"].Single().Draft);
        Assert.False(a.Targets.Accounts.ContainsKey("B"));
        Assert.Empty(b.Cache.Forums);
        Assert.Equal("B", Assert.Single(b.History).Owner);
        var row = Assert.Single(a.Cache.Forums);
        Assert.Equal(42, row.Experience);
        Assert.Equal(legacy.Date, row.LastSignedDate);
        Assert.Null(row.ForDay(Day).Signed);
        Assert.True(row.ForDay(legacy.Date).Signed);
        Assert.True(File.Exists(Path.Combine(Directory.GetDirectories(db.Backups).Single(), "targets.legacy.json")));
        await db.ForAccount("A").WriteAsync("forums", new ForumCache("A", Day, []), default);
        await Store.MigrateAsync(default);
        Assert.Empty((await Store.ForAccount("A").ReadAccountAsync("A", default)).Cache.Forums);
        Assert.Single((await db.ReadAsync("forums", legacy, default)).Forums);
    }

    [Fact]
    public async Task FailedMigrationLeavesSourceAndNoPartialAccountDirectory()
    {
        var db = Store;
        await db.WriteAsync("history", new[] { Signed("A"), Signed("B") }, default);
        await db.WriteAsync("forums", new ForumCache("B", Day, [new("重复"), new("重复")]), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => db.MigrateAsync(default));
        Assert.False(Directory.Exists(Path.Combine(root, "accounts")));
        Assert.Equal(2, (await db.ReadAsync<Entry[]>("history", [], default)).Length);
    }

    [Fact]
    public async Task BackupIsOwnerBoundAndRestoreProtectsNewerHistory()
    {
        var db = Store;
        await db.MigrateAsync(default);
        var a = db.ForAccount("A");
        await a.WriteAsync("forums", new ForumCache("A", Day, [new("旅行")]), default);
        var path = await db.BackupAsync("A", default);
        await a.WriteAsync("history", new[] { Signed("A") }, default);
        await a.WriteAsync("forums", new ForumCache("A", Day, []), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => db.RestoreAsync("B", path, default));
        await db.RestoreAsync("A", path, default);
        var data = await a.ReadAccountAsync("A", default);
        Assert.True(Assert.Single(data.History).Done);
        Assert.Equal("旅行", Assert.Single(data.Cache.Forums).Name);
    }

    [Fact]
    public async Task InterruptedRestoreRollsBackOnNextLoad()
    {
        var a = Store.ForAccount("A");
        var snapshot = new AccountData(2, new("A", Day, [new("原有")]), new(new()), [Signed("A")]);
        await a.WriteAsync("rollback", snapshot, default);
        await a.WriteAsync("forums", new ForumCache("A", Day, [new("部分写入")]), default);
        Assert.Equal("原有", (await a.ReadAccountAsync("A", default)).Cache.Forums.Single().Name);
        Assert.NotNull(a.RecoveryMessage);
    }

    [Fact]
    public async Task CorruptCacheIsPreservedAndPreviousCopyRestored()
    {
        var scope = Store.ForAccount("A");
        await scope.WriteAsync("forums", new ForumCache("A", Day, [new("原有")]), default);
        await scope.WriteAsync("forums", new ForumCache("A", Day, [new("新")]), default);
        await File.WriteAllTextAsync(Path.Combine(scope.Root, "forums.json"), "{");
        var data = await scope.ReadAccountAsync("A", default);
        Assert.Equal("原有", data.Cache.Forums.Single().Name);
        Assert.Single(Directory.GetFiles(scope.Root, "*.damaged-*"));
        Assert.NotNull(scope.RecoveryMessage);
    }

    [Fact]
    public void IncrementalMergeKeepsDetailsAndSeparatesSignDay()
    {
        var now = DateTime.Today;
        var old = new ForumCache("A", default, []).Merge([new("旅行", 6, 42, true), new("音乐")], now);
        var next = old.Merge([new("旅行"), new("新增"), new("新增")], now.AddDays(1));
        Assert.Equal(3, next.Forums.Count);
        Assert.False(next.Forums.Single(f => f.Name == "音乐").IsFollowed);
        var row = next.Forums.First();
        Assert.Null(row.Signed);
        Assert.Equal(42, row.Experience);
        Assert.Equal(6, row.Level);
        Assert.Equal(now, row.LastDetailUpdatedAt);
        Assert.Equal(now.AddDays(1), row.LastFollowVerifiedAt);
        Assert.True(old.Due(Day.AddDays(1), 1));
        Assert.False(old.Due(Day.AddDays(1), 2));
        Assert.False((old with { LastSync = null }).Due(Day, 1));
        Assert.True((old with { Date = DateOnly.MaxValue }).Due(Day, 1));
        Assert.Throws<SiteException>(() => old.Merge([], now));
    }

    [Fact]
    public async Task BoundJournalCannotWriteAnotherOwnersEntries()
    {
        var db = Store;
        var journal = new TaskJournal(db);
        await journal.BindAsync("A", db.ForAccount("A"), [], default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => journal.SaveAsync(Signed("B"), default));
        Assert.Empty(journal.Entries);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
