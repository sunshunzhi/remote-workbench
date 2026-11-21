using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteWorkbench.Services;

public sealed record TransferHistoryEntry(DateTimeOffset Time, string Name, string Source, string Target, string Action, string? Detail)
{
    [JsonIgnore] public string LocalTime => Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public static TransferHistoryEntry For(TransferPlan plan, FileEntry entry, string? path, string action, string? detail = null)
        => new(DateTimeOffset.UtcNow, entry.Name, $"{plan.Source.HostLabel} · {entry.Path}",
            $"{plan.Target.HostLabel} · {path ?? plan.Target.Directory + "（目标目录）"}", action, detail);
}

public sealed class TransferHistory(StateStore store)
{
    public const int Limit = 500;
    private const string FileName = "transfer-history.json";
    private readonly string _lockName = @"Local\RemoteWorkbench.History." + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(store.DirectoryPath).TrimEnd('\\').ToUpperInvariant())));

    public IReadOnlyList<TransferHistoryEntry> Load()
    {
        try
        {
            using var file = File.Open(Path.Combine(store.DirectoryPath, FileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var rows = JsonSerializer.Deserialize<List<TransferHistoryEntry>>(file);
            if (rows is null || rows.Any(row => row is null || row.Name is null || row.Source is null || row.Target is null || row.Action is null))
                throw new JsonException("记录内容无效。");
            return rows;
        }
        catch (FileNotFoundException) { return []; }
        catch (JsonException ex) { throw new IOException("传输历史格式无效。", ex); }
    }

    internal string? TryAppend(IReadOnlyList<TransferHistoryEntry> rows)
    {
        try { Append(rows); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        { return "无法保存最近传输。 " + ex.Message; }
    }

    public void Append(IReadOnlyList<TransferHistoryEntry> rows)
    {
        if (rows.Count == 0) return;
        using var gate = new Mutex(false, _lockName);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("写入传输历史超时。");
        }
        catch (AbandonedMutexException) { /* The previous writer exited. StateStore replaces files atomically. */ }
        try
        {
            var latest = rows.Reverse().Concat(Load()).OrderByDescending(row => row.Time).Take(Limit).ToList();
            store.Write(FileName, latest);
        }
        finally { gate.ReleaseMutex(); }
    }
}

internal sealed class TransferHistoryBatch(TransferHistory history)
{
    private const int BatchSize = 32;
    private readonly List<TransferHistoryEntry> _pending = new(BatchSize);
    public string? Error { get; private set; }

    public void Add(TransferHistoryEntry entry)
    {
        _pending.Add(entry);
        if (_pending.Count >= BatchSize) Flush();
    }

    public void Flush()
    {
        if (_pending.Count == 0) return;
        if (history.TryAppend(_pending) is { } error) Error = error;
        _pending.Clear();
    }
}
