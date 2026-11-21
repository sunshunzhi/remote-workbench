using System.Collections.Concurrent;
using System.Text.Json;

namespace RemoteWorkbench.Services;

public sealed class StateStore
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _trusted;
    public string DirectoryPath { get; }
    public Settings Settings { get; }
    public WorkspaceLayout? LastWorkspace { get; }
    public string? StartupError => _readErrors.IsEmpty ? null : string.Join(Environment.NewLine, _readErrors.Values);

    private readonly ConcurrentDictionary<string, string> _readErrors = new();
    public string? TrustError => _readErrors.GetValueOrDefault("known-hosts.json");

    public StateStore()
    {
        var folder = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        DirectoryPath = string.IsNullOrWhiteSpace(folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteWorkbench")
            : Path.GetFullPath(folder);
        Directory.CreateDirectory(DirectoryPath);
        Settings = ReadConfiguration<Settings>("settings.json", settings =>
            settings.Hosts is not null && settings.DirectoryBookmarks is not null &&
            settings.Hosts.All(host => host is not null && !string.IsNullOrWhiteSpace(host.Host))) ?? new();
        _trusted = ReadConfiguration<Dictionary<string, string>>("known-hosts.json",
            hosts => hosts.All(pair => !string.IsNullOrWhiteSpace(pair.Value))) ?? new();
        LastWorkspace = ReadConfiguration<WorkspaceLayout>("workspace.json", layout =>
            layout.Sessions is not null && layout.Left?.Tabs is not null && layout.Right?.Tabs is not null);
    }

    internal T? ReadConfiguration<T>(string file, Func<T, bool> valid) where T : class
    {
        var path = Path.Combine(DirectoryPath, file);
        try
        {
            var value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
            return value is not null && valid(value) ? value : throw new JsonException("配置内容无效。");
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var message = $"无法读取 {path}。请恢复文件后重新启动。{ex.Message}";
            if (ex is JsonException)
            {
                try
                {
                    var backup = path + ".corrupt";
                    if (!File.Exists(backup)) File.Copy(path, backup);
                }
                catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
                {
                    message += " 保存损坏副本失败：" + backupError.Message;
                }
            }
            _readErrors[file] = message;
            return null;
        }
    }

    public T? Read<T>(string file)
    {
        var path = Path.Combine(DirectoryPath, file);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default;
    }

    public void Write<T>(string file, T value)
    {
        var path = Path.Combine(DirectoryPath, file);
        if (_readErrors.TryGetValue(file, out var error)) throw new IOException(error);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Save() => Write("settings.json", Settings);

    public string? Fingerprint(string key)
    {
        lock (_sync) return _trusted.GetValueOrDefault(key);
    }

    public bool RememberFingerprint(string key, string fingerprint)
    {
        lock (_sync)
        {
            if (_trusted.TryGetValue(key, out var previous)) return previous == fingerprint;
            var updated = new Dictionary<string, string>(_trusted) { [key] = fingerprint };
            Write("known-hosts.json", updated);
            _trusted.Add(key, fingerprint);
            return true;
        }
    }

    public void ForgetFingerprint(string key)
    {
        lock (_sync)
        {
            var updated = new Dictionary<string, string>(_trusted);
            updated.Remove(key);
            Write("known-hosts.json", updated);
            _trusted.Remove(key);
        }
    }

    public void Log(string category, string outcome)
    {
        lock (_sync)
        {
            try
            {
                var path = Path.Combine(DirectoryPath, "events.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.Move(path, path + ".previous", overwrite: true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O}\t{category}\t{outcome}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
