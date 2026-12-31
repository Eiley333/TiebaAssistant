using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed record AccountData(int Version, ForumCache Cache, Targets Targets, Entry[] History)
{
    public void Validate(string owner)
    {
        if (Version != 2 || Cache?.Owner != owner || Cache.Forums == null ||
            Cache.Forums.Any(f => f == null || string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 64) ||
            Cache.Forums.DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Count() != Cache.Forums.Count ||
            Targets?.Accounts == null || Targets.Accounts.Any(a => a.Key != owner || a.Value == null ||
                a.Value.Any(group => string.IsNullOrWhiteSpace(group.Key) || group.Value == null ||
                    group.Value.Any(p => p == null || p.Draft == null || p.Title == null ||
                        p.AdditionalDrafts?.Any(d => d == null) == true ||
                        string.IsNullOrEmpty(p.Url) || Operations.CanonicalPost(p.Url) != p.Url))) ||
            History == null || History.Any(e => e == null || e.Owner != owner || string.IsNullOrEmpty(e.Key)))
            throw new InvalidDataException("版本、账号或数据格式不匹配。");
    }
}

public sealed partial class JsonStore
{
    public string Backups => Path.Combine(Root, "backups");
    public string? RecoveryMessage { get; private set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonStore> scopes = new();

    private static string AccountKey(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return owner.Length == 64 && owner.All(char.IsAsciiHexDigit) ? owner :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
    }

    public JsonStore ForAccount(string owner) =>
        scopes.GetOrAdd(AccountKey(owner), k => new JsonStore(Path.Combine(Root, "accounts", k)));

    public Task MigrateAsync(CancellationToken token) => Task.Run(async () =>
    {
        var live = Path.Combine(Root, "accounts");
        if (Directory.Exists(live))
        {
            if (await new JsonStore(live).ReadAsync("schema", 0, token) != 2)
                throw new InvalidDataException("账号目录版本未知，原文件未改动。");
            return;
        }
        var backup = Path.Combine(Backups, "migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        foreach (var name in new[] { "config", "forums", "history", "targets", "targets.legacy" })
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(PathFor(name))) File.Copy(PathFor(name), Path.Combine(backup, name + ".json"));
        }
        // 从备份读取，所有账号校验完毕后再一次性启用新目录。根目录旧文件保持原样。
        var source = new JsonStore(backup);
        var old = await source.ReadAsync("forums", new ForumCache("", default, []), token);
        var history = await source.ReadAsync<Entry[]>("history", [], token);
        var raw = await source.ReadAsync<JsonElement?>("targets", null, token);
        var targets = raw is JsonElement json && json.TryGetProperty("Accounts", out _)
            ? json.Deserialize<Targets>(Options) ?? throw new JsonException() : new Targets(new());
        var stage = Path.Combine(Root, ".migration-" + Guid.NewGuid().ToString("N"));
        var staging = new JsonStore(stage);
        try
        {
            foreach (var owner in history.Select(e => e.Owner).Concat(targets.Accounts.Keys)
                         .Append(old.Owner).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct())
            {
                var scope = new JsonStore(Path.Combine(stage, AccountKey(owner)));
                var cache = owner == old.Owner ? old with
                {
                    Forums = old.Forums.Select(f => f with
                    {
                        LastSignedDate = f.Signed == true ? old.Date : f.LastSignedDate,
                        LastSignCheckedAt = f.Signed.HasValue ? old.Date.ToDateTime(TimeOnly.MinValue) : null
                    }).ToList()
                } : new ForumCache(owner, default, []);
                var data = new AccountData(2, cache, new(new() { [owner] =
                    targets.Accounts.GetValueOrDefault(owner) ?? new() }), history.Where(e => e.Owner == owner).ToArray());
                data.Validate(owner);
                await scope.WriteAccountAsync(data, token);
                await scope.ReadAccountAsync(owner, token);
            }
            await staging.WriteAsync("schema", 2, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, live);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }, token);

    private async Task WriteAccountAsync(AccountData data, CancellationToken token)
    {
        await WriteAsync("history", data.History, token);
        await WriteAsync("targets", data.Targets, token);
        await WriteAsync("forums", data.Cache, token);
    }

    public Task<AccountData> ReadAccountAsync(string owner, CancellationToken token) => Task.Run(async () =>
    {
        RecoveryMessage = null;
        if (File.Exists(PathFor("rollback")))
        {
            var original = await ReadAsync<AccountData?>("rollback", null, token) ?? throw new JsonException();
            original.Validate(owner);
            await WriteAccountAsync(original, token);
            File.Delete(PathFor("rollback"));
            RecoveryMessage = "检测到未完成的恢复操作，已回滚。";
        }
        var entries = await ReadAsync<Entry[]>("history", [], token);
        var targets = await ReadAsync("targets", new Targets(new()), token);
        var empty = new ForumCache(owner, default, []);
        new AccountData(2, empty, targets, entries).Validate(owner);
        var path = PathFor("forums");
        try
        {
            var cache = await ReadAsync("forums", empty, token);
            var data = new AccountData(2, cache, targets, entries);
            data.Validate(owner);
            return data;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            File.Move(path, path + ".damaged-" + Guid.NewGuid().ToString("N"));
            RecoveryMessage = "关注缓存损坏，已保留原件，请重新同步关注。";
            if (File.Exists(path + ".bak"))
            {
                try
                {
                    await using var stream = File.OpenRead(path + ".bak");
                    var cache = await JsonSerializer.DeserializeAsync<ForumCache>(stream, Options, token) ?? throw new JsonException();
                    var restored = new AccountData(2, cache, targets, entries);
                    restored.Validate(owner);
                    await WriteAsync("forums", cache, token);
                    RecoveryMessage = "关注缓存损坏，已保留原件并恢复上一份有效缓存。";
                    return restored;
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    RecoveryMessage = "关注缓存和备份均不可用，原件已保留，请重新同步。";
                }
            }
            return new AccountData(2, empty, targets, entries);
        }
    }, token);

    public async Task<string> BackupAsync(string owner, CancellationToken token)
    {
        var data = await ForAccount(owner).ReadAccountAsync(owner, token);
        var path = Path.Combine(Backups, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..6]);
        await new JsonStore(path).WriteAsync("backup", data, token);
        return Path.Combine(path, "backup.json");
    }

    public Task RestoreAsync(string owner, string path, CancellationToken token) => Task.Run(async () =>
    {
        await using var stream = File.OpenRead(path);
        var data = await JsonSerializer.DeserializeAsync<AccountData>(stream, Options, token) ?? throw new JsonException();
        data.Validate(owner);
        var scope = ForAccount(owner);
        var current = await scope.ReadAccountAsync(owner, token);
        // 旧备份不能覆盖本机已经确认或尚待核实的提交。
        var merged = current.History.Concat(data.History).GroupBy(e => e.Key)
            .Select(g => g.OrderByDescending(e => e.Done || e.Uncertain || e.Status == JobStatus.UnknownResult)
                .ThenByDescending(e => e.At).First()).OrderByDescending(e => e.At).ToArray();
        await BackupAsync(owner, token);
        await scope.WriteAsync("rollback", current, token);
        try
        {
            await scope.WriteAccountAsync(data with { History = merged }, token);
            File.Delete(scope.PathFor("rollback"));
        }
        catch
        {
            await scope.ReadAccountAsync(owner, CancellationToken.None);
            throw;
        }
    }, token);
}
