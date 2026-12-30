using System.Text.Json;
using System.Text.Json.Serialization;
using TiebaAssistant.Core;

namespace TiebaAssistant.Infrastructure;

public sealed partial class JsonStore(string directory) : IStore
{
    private readonly SemaphoreSlim gate = new(1);
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Root => directory;
    public string Profile => Path.Combine(directory, "browser-profile");
    public string Logs => Path.Combine(directory, "logs");

    private string PathFor(string file) => file is "config" or "history" or "forums" or "targets" or "targets.legacy" or "schema" or "rollback" or "backup"
        ? Path.Combine(directory, file + ".json") : throw new ArgumentOutOfRangeException(nameof(file));

    public async Task<Targets> LoadTargetsAsync(CancellationToken token)
    {
        var data = await ReadAsync<JsonElement?>("targets", null, token);
        if (data is null)
        {
            var initial = new Targets(new());
            await WriteAsync("targets", initial, token);
            return initial;
        }
        if (data.Value.TryGetProperty("Accounts", out _))
            return await Task.Run(() => data.Value.Deserialize<Targets>(Options) is { Accounts: not null } library
                ? library : throw new JsonException(), token);
        // 旧数据没有账号或贴吧归属，不能把草稿分给第一个登录的账号。
        if (!data.Value.TryGetProperty("Posts", out _) || !data.Value.TryGetProperty("Forums", out _))
            throw new JsonException();
        var backup = await ReadAsync<JsonElement?>("targets.legacy", null, token);
        if (backup is null) await WriteAsync("targets.legacy", data.Value, token);
        else if (!JsonElement.DeepEquals(backup.Value, data.Value))
            throw new IOException("旧目标备份已存在且内容不同，保留两份原文件。");
        var empty = new Targets(new());
        await WriteAsync("targets", empty, token);
        return empty;
    }

    public Task<T> ReadAsync<T>(string file, T fallback, CancellationToken token) => Task.Run(async () =>
    {
        await gate.WaitAsync(token);
        try
        {
            var path = PathFor(file);
            if (!File.Exists(path)) return fallback;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            return await JsonSerializer.DeserializeAsync<T>(stream, Options, token) ?? throw new JsonException();
        }
        finally { gate.Release(); }
    }, token);

    public Task WriteAsync<T>(string file, T data, CancellationToken token) => Task.Run(async () =>
    {
        var path = PathFor(file);
        var temp = path + ".pending";
        await gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, data, Options, token);
                await stream.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (file == "forums" && File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path, true);
        }
        finally
        {
            try { File.Delete(temp); }
            finally { gate.Release(); }
        }
    }, token);

    public Task PruneLogsAsync(int days, CancellationToken token) => Task.Run(() =>
    {
        if (!Directory.Exists(Logs)) return;
        foreach (var path in Directory.EnumerateFiles(Logs, "app-*.log"))
        {
            token.ThrowIfCancellationRequested();
            if (File.GetLastWriteTime(path) < DateTime.Today.AddDays(1-days)) File.Delete(path);
        }
    }, token);
}
