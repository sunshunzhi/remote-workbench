using System.Diagnostics;
using System.Globalization;
using Renci.SshNet;

namespace RemoteWorkbench.Services;

public sealed record DiskReading(string Mount, long Size, long Available, double UsedPercent)
{
    public string SizeText => FileSystem.FormatBytes(Size);
    public string FreeText => FileSystem.FormatBytes(Available);
    public string UsageText => $"{UsedPercent:0.#}%";
}

public sealed record NetworkReading(string Name, long Received, long Sent, double? ReceiveRate, double? SendRate)
{
    public string Rx => ReceiveRate is { } bytes ? FileSystem.FormatBytes(bytes) + "/s" : "—";
    public string Tx => SendRate is { } bytes ? FileSystem.FormatBytes(bytes) + "/s" : "—";
    public string Total => $"{FileSystem.FormatBytes(Received)} ↓   {FileSystem.FormatBytes(Sent)} ↑";
}

public sealed record MetricFrame(DateTimeOffset Timestamp, string Hostname, string Kernel, int? Cores, double? Cpu,
    long? Memory, long? Available, long? Swap, long? SwapFree, TimeSpan? Uptime, string? Load,
    IReadOnlyList<DiskReading> Disks, IReadOnlyList<NetworkReading> Networks, DateTimeOffset? DiskTimestamp)
{
    public double? MemoryPercent => Memory > 0 && Available is { } available
        ? Math.Clamp((Memory.Value - available) * 100.0 / Memory.Value, 0, 100)
        : null;
}

public sealed record MonitorUpdate(MetricFrame? Frame, string State, bool Failed = false);
public sealed record TrendPoint(DateTimeOffset Time, double? Cpu, double? Memory);

public sealed class LinuxMonitor(SshTransport transport, ConnectionAccess access, Func<int> interval)
{
    private const string Fast = """
        export LC_ALL=C
        printf '[[HOST]]\n'; hostname 2>/dev/null; uname -sr 2>/dev/null
        printf '[[CPU]]\n'; grep -E '^cpu[0-9]* ' /proc/stat 2>/dev/null
        printf '[[MEM]]\n'; cat /proc/meminfo 2>/dev/null
        printf '[[LOAD]]\n'; cat /proc/loadavg 2>/dev/null
        printf '[[UP]]\n'; cat /proc/uptime 2>/dev/null
        printf '[[NET]]\n'; cat /proc/net/dev 2>/dev/null
        printf '[[END]]\n'
        """;

    private const string Disk = """
        export LC_ALL=C
        df -Pk -l 2>/dev/null
        """;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private int _forceDisk;

    public void Refresh()
    {
        Interlocked.Exchange(ref _forceDisk, 1);
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public async Task RunAsync(Action<MonitorUpdate> update, CancellationToken ct)
    {
        SshClient? client = null;
        MetricFrame? last = null;
        long[]? previousCpu = null;
        Dictionary<string, (long Rx, long Tx)>? previousNetwork = null;
        long? previousClock = null;
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (client?.IsConnected != true)
                    {
                        client?.Dispose();
                        client = await transport.OpenShellConnectionAsync(access, ct).ConfigureAwait(false);
                    }
                    var result = await ExecuteAsync(client, Fast, ct).ConfigureAwait(false);
                    var now = DateTimeOffset.Now;
                    var clock = Stopwatch.GetTimestamp();
                    var data = ParseSections(result);
                    var rawCpu = data.GetValueOrDefault("CPU") ?? [];
                    var counters = rawCpu.FirstOrDefault() is { } first
                        ? Fields(first).Skip(1).Take(8).Select(s => Long(s) ?? -1).ToArray()
                        : [];
                    if (counters.Length < 4 || counters.Any(x => x < 0)) counters = [];
                    var mem = ParseMemory(data.GetValueOrDefault("MEM") ?? []);
                    if (counters.Length == 0 && !mem.ContainsKey("MemTotal"))
                        throw new IOException("当前账号或服务器未提供可读取的 Linux 系统指标。");

                    var uptime = data.GetValueOrDefault("UP")?.FirstOrDefault() is { } up &&
                        double.TryParse(Fields(up).FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
                    var reboot = last?.Uptime is { } previousUptime && uptime is { } currentUptime && currentUptime < previousUptime;
                    var networks = ParseNetwork(data.GetValueOrDefault("NET") ?? [], reboot ? null : previousNetwork,
                        previousClock is { } tick ? Stopwatch.GetElapsedTime(tick, clock).TotalSeconds : 0);
                    var devices = last?.Disks ?? [];
                    var diskTime = reboot ? null : last?.DiskTimestamp;
                    if (Interlocked.Exchange(ref _forceDisk, 0) == 1 || diskTime is null || now - diskTime.Value >= TimeSpan.FromSeconds(30))
                    {
                        try
                        {
                            devices = ParseDisk(await ExecuteAsync(client, Disk, ct).ConfigureAwait(false));
                            if (devices.Count > 0) diskTime = now;
                        }
                        catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException) { }
                    }
                    var host = data.GetValueOrDefault("HOST") ?? [];
                    last = new(now, host.FirstOrDefault() ?? access.Profile.Host, host.Skip(1).FirstOrDefault() ?? "",
                        rawCpu.Count > 1 ? rawCpu.Count - 1 : null, CpuPercent(reboot ? null : previousCpu, counters),
                        mem.GetValueOrDefault("MemTotal"), mem.GetValueOrDefault("MemAvailable"), mem.GetValueOrDefault("SwapTotal"),
                        mem.GetValueOrDefault("SwapFree"), uptime,
                        data.GetValueOrDefault("LOAD")?.FirstOrDefault() is { } load ? string.Join(" / ", Fields(load).Take(3)) : null,
                        devices, networks, diskTime);
                    previousCpu = counters;
                    previousNetwork = networks.ToDictionary(x => x.Name, x => (x.Received, x.Sent));
                    previousClock = clock;
                    failures = 0;
                    update(new(last, "采集中"));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failures++;
                    previousClock = null;
                    previousCpu = null;
                    previousNetwork = null;
                    client?.Dispose();
                    client = null;
                    update(new(last, (failures >= 3 ? "数据已过期 · " : "采集失败 · ") + SshTransport.Explain(ex), true));
                }
                var wait = Math.Max(interval(), Math.Min(30, failures * 4));
                await _wake.WaitAsync(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            client?.Dispose();
        }
    }

    private static async Task<string> ExecuteAsync(SshClient client, string text, CancellationToken ct)
    {
        using var command = client.CreateCommand(text.Replace("\r\n", "\n"));
        command.CommandTimeout = TimeSpan.FromSeconds(4);
        await command.ExecuteAsync(ct).ConfigureAwait(false);
        var result = command.Result;
        if (command.ExitStatus is > 0 && string.IsNullOrWhiteSpace(result))
            throw new IOException("服务器拒绝了监控采集或缺少所需系统命令。");
        return result;
    }

    private static Dictionary<string, List<string>> ParseSections(string result)
    {
        var sections = new Dictionary<string, List<string>>();
        List<string>? current = null;
        foreach (var raw in result.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[[") && line.EndsWith("]]"))
            {
                current = [];
                sections[line[2..^2]] = current;
            }
            else if (line.Length > 0) current?.Add(line);
        }
        return sections;
    }

    private static double? CpuPercent(long[]? before, long[] now)
    {
        if (before is null || now.Length < 4 || before.Length != now.Length) return null;
        var differences = now.Zip(before, (a, b) => a - b).ToArray();
        var total = differences.Sum();
        if (total <= 0 || differences.Where((x, index) => index != 4).Any(x => x < 0)) return null;
        var idle = differences[3] + Math.Max(0, differences.ElementAtOrDefault(4));
        return Math.Clamp(100.0 * (total - idle) / total, 0, 100);
    }

    private static Dictionary<string, long?> ParseMemory(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, long?>();
        foreach (var line in lines)
        {
            var fields = Fields(line);
            if (fields.Length >= 3 && fields[2] == "kB" && Long(fields[1]) is { } kilobytes &&
                kilobytes >= 0 && kilobytes <= long.MaxValue / 1024)
                map[fields[0].TrimEnd(':')] = kilobytes * 1024;
        }
        return map;
    }

    private static IReadOnlyList<DiskReading> ParseDisk(string value)
    {
        var disks = new List<DiskReading>();
        foreach (var line in value.Split('\n').Skip(1))
        {
            var fields = line.Trim().Split((char[]?)null, 6, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 6 || Long(fields[1]) is not { } size || Long(fields[3]) is not { } free ||
                !double.TryParse(fields[4].TrimEnd('%'), NumberStyles.Number, CultureInfo.InvariantCulture, out var percent)) continue;
            if (size <= 0 || size > long.MaxValue / 1024 || free < 0 || free > long.MaxValue / 1024) continue;
            disks.Add(new(fields[5], size * 1024, free * 1024, percent));
        }
        return disks.OrderBy(x => x.Mount != "/").ThenBy(x => x.Mount, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<NetworkReading> ParseNetwork(IEnumerable<string> lines,
        Dictionary<string, (long Rx, long Tx)>? before, double seconds)
    {
        var networks = new List<NetworkReading>();
        foreach (var line in lines)
        {
            var delimiter = line.IndexOf(':');
            if (delimiter <= 0) continue;
            var name = line[..delimiter].Trim();
            var fields = Fields(line[(delimiter + 1)..]);
            if (fields.Length < 9 || Long(fields[0]) is not { } rx || Long(fields[8]) is not { } tx) continue;
            if (before?.TryGetValue(name, out var last) == true && seconds > 0 && rx >= last.Rx && tx >= last.Tx)
                networks.Add(new(name, rx, tx, (rx - last.Rx) / seconds, (tx - last.Tx) / seconds));
            else networks.Add(new(name, rx, tx, null, null));
        }
        return networks.OrderBy(x => x.Name == "lo").ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
    }

    private static string[] Fields(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static long? Long(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;
}

