using System.Collections.Concurrent;
using System.Diagnostics;
using Renci.SshNet.Common;

namespace RemoteWorkbench.Services;

public sealed partial class TransferEngine(SshTransport transport)
{
    private sealed record PlannedItem(FileEntry Entry, string[] Parts, string? ListingError = null);
    private sealed record Destination(string Path, FileEntry? Existing);

    public async Task<TransferResult> RunAsync(TransferPlan plan, ConnectionAccess? sourceAccess,
        ConnectionAccess? targetAccess, IProgress<TransferProgress> progress, CancellationToken ct, TransferPause? pause = null,
        ConcurrentDictionary<string, TransferReceipt>? receipts = null,
        ConcurrentDictionary<string, TransferPartial>? partials = null, Func<bool>? keepPartialOnCancel = null,
        Func<TransferConflict, CancellationToken, Task<CollisionRule>>? ask = null, Action<TransferHistoryEntry>? record = null)
    {
        pause ??= new();
        await pause.WaitAsync(ct).ConfigureAwait(false);
        using var sourceClient = sourceAccess is null ? null : await transport.OpenFilesAsync(sourceAccess, ct).ConfigureAwait(false);
        await pause.WaitAsync(ct).ConfigureAwait(false);
        using var targetClient = targetAccess is null ? null : await transport.OpenFilesAsync(targetAccess, ct).ConfigureAwait(false);
        await pause.WaitAsync(ct).ConfigureAwait(false);
        var source = new FileSystem(sourceClient);
        var target = new FileSystem(targetClient);
        var current = await source.FindAsync(plan.Entry.Path, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("源文件已移动或删除。", plan.Entry.Path);
        if (current.Directory != plan.Entry.Directory || current.Link != plan.Entry.Link || current.Special != plan.Entry.Special)
            throw new IOException("源项目类型已变化，请刷新后重新选择。");
        if (current.IsRegularFile && (current.Size != plan.Entry.Size || current.Modified != plan.Entry.Modified))
            throw new IOException("提交任务后源文件已变化，请刷新后重新选择。");

        var work = new List<PlannedItem>();
        var scanning = current.Directory && current.TransferSkipReason is null;
        var discovered = 1;
        var scanClock = Stopwatch.StartNew();
        void EntryListed(string directory)
        {
            discovered++;
            if (scanClock.ElapsedMilliseconds < 200) return;
            progress.Report(new(0, "—", "—", directory, discovered));
            scanClock.Restart();
        }
        if (scanning) progress.Report(new(0, "—", "—", current.Path, discovered));
        await ScanAsync(source, current, [current.Name], work, pause, ct, scanning ? EntryListed : null).ConfigureAwait(false);
        if (scanning) progress.Report(new(0, "—", "—", $"扫描完成 · 共 {discovered:N0} 项"));
        var total = work.Where(x => x.Entry.IsRegularFile).Sum(x => x.Entry.Size);
        var copied = 0;
        var skipped = 0;
        var failed = 0;
        long resolved = 0;
        long written = 0;
        var clock = Stopwatch.StartNew();
        var pausedAtStart = pause.Elapsed;
        var lastReport = TimeSpan.FromMilliseconds(-500);
        var details = new List<string>();
        var warnings = new List<string>();
        var timeWarnings = new List<string>();
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal) { [""] = plan.Target.Directory };

        void Log(string state, string path, string? message = null)
        {
            // Recovery paths in failures must remain visible even in a large directory transfer.
            if (details.Count < 1000 || state == "失败")
                details.Add($"{state}  {path}" + (message is null ? "" : $"  {message}"));
        }

        foreach (var item in work)
        {
            await pause.WaitAsync(ct).ConfigureAwait(false);
            var key = string.Join('/', item.Parts);
            var parent = parents.GetValueOrDefault(string.Join('/', item.Parts[..^1]));
            string? attemptedPath = null;
            void Record(string action, string? detail = null) =>
                record?.Invoke(TransferHistoryEntry.For(plan, item.Entry, attemptedPath, action, detail));
            if (item.Entry.TransferSkipReason is not null || parent is null)
            {
                skipped++;
                Log("跳过", key, item.Entry.TransferSkipReason ?? "父目录未复制");
                Record("跳过", item.Entry.TransferSkipReason ?? "父目录未复制");
                if (item.Entry.IsRegularFile) resolved += item.Entry.Size;
                continue;
            }
            if (item.ListingError is { } listingError)
            {
                failed++;
                Log("失败", key, "无法读取目录。 " + listingError);
                Record("失败", listingError);
                continue;
            }

            try
            {
                Task<Destination?> Choose(string name, CollisionRule rule) => ChooseTargetAsync(target, parent, name, rule,
                    item.Entry, plan.Source.SharesFileSystem(plan.Target), ask, ct);
                TransferReceipt? previous = null;
                receipts?.TryGetValue(key, out previous);
                attemptedPath = target.Join(parent, previous?.Name ?? item.Entry.Name);
                if (previous is not null && previous.Directory != item.Entry.Directory)
                    throw new IOException("源项目类型与上次传输不同，请重新提交任务。");
                if (item.Entry.Directory)
                {
                    var directory = await Choose(previous?.Name ?? item.Entry.Name,
                        previous is null ? plan.Collision : CollisionRule.Replace).ConfigureAwait(false);
                    if (directory is not null)
                    {
                        if (directory.Existing is null) await target.CreateDirectoryAsync(directory.Path, ct).ConfigureAwait(false);
                        parents[key] = directory.Path;
                        if (receipts is not null) receipts[key] = new(target.LeafName(directory.Path), true);
                        attemptedPath = directory.Path;
                        if (directory.Existing is null || previous is null)
                            Record(directory.Existing is not null ? "合并目录" :
                                target.LeafName(directory.Path) == item.Entry.Name ? "新建目录" : "保留两份");
                        Log("目录", key);
                    }
                    else { skipped++; Log("跳过", key, "目标目录已存在"); Record("跳过", "目标目录已存在"); }
                    continue;
                }

                var name = previous?.Name ?? item.Entry.Name;
                TransferPartial? part = null;
                partials?.TryGetValue(key, out part);
                if (part is not null)
                {
                    if (part.Parent != parent || part.Size != item.Entry.Size || part.SourceModified != item.Entry.Modified)
                        throw new IOException("源文件或目标目录已变化。请删除旧任务后重新选择。");
                    name = part.DestinationName;
                    attemptedPath = target.Join(parent, name);
                }
                if (previous is not null && previous.Size == item.Entry.Size && previous.SourceModified == item.Entry.Modified)
                {
                    var saved = await target.FindAsync(target.Join(parent, name), ct).ConfigureAwait(false);
                    if (saved is { IsRegularFile: true } && saved.Size == previous.Size &&
                        saved.Modified == previous.TargetModified)
                    {
                        copied++;
                        if (previous.BackupWarning is { } warning) warnings.Add($"{key}  {warning}");
                        if (previous.TimeWarning is { } timeWarning) timeWarnings.Add($"{key}  {timeWarning}");
                        Log("已核对", key);
                        continue;
                    }
                }
                var destination = await Choose(name, plan.Collision).ConfigureAwait(false);
                if (destination is null)
                {
                    if (part is not null)
                    {
                        await RemoveStageAsync(target, parent, part.Id, ct);
                        partials!.TryRemove(key, out _);
                    }
                    skipped++;
                    Log("跳过", key, "目标已存在");
                    Record("跳过", "目标已存在");
                    continue;
                }

                attemptedPath = destination.Path;
                if (part is not null && plan.Collision == CollisionRule.Replace &&
                    (part.TargetSize != destination.Existing?.Size || part.TargetModified != destination.Existing?.Modified))
                    throw new IOException("断线期间目标已变化。请核对目标后重新提交任务。");
                if (part is not null)
                    progress.Report(new(total == 0 ? 0 : 100.0 * resolved / total, "—", "—", $"{key} · 正在核对续传数据"));
                var copy = await CopyAsync(source, target, item.Entry, parent, destination,
                    plan.Collision == CollisionRule.Ask ? name => Choose(name, CollisionRule.Ask) : null,
                    key, part, partials, keepPartialOnCancel, (currentBytes, count) =>
                {
                    written += count;
                    var elapsed = clock.Elapsed - (pause.Elapsed - pausedAtStart);
                    if (elapsed - lastReport < TimeSpan.FromMilliseconds(180)) return;
                    lastReport = elapsed;
                    var rate = written / Math.Max(0.2, elapsed.TotalSeconds);
                    var percent = total > 0 ? 100.0 * (resolved + currentBytes) / total : 0;
                    var seconds = rate > 0 ? Math.Clamp((total - resolved - currentBytes) / rate, 0, 365 * 86400) : 0;
                    progress.Report(new(Math.Clamp(percent, 0, 100), FileSystem.FormatBytes(rate) + "/s",
                        rate > 0 ? TimeSpan.FromSeconds(seconds).ToString(@"d\.hh\:mm\:ss").TrimStart('0', '.') : "—", key));
                }, pause, ct).ConfigureAwait(false);
                attemptedPath = copy.Path;
                if (copy.Action == "跳过") { skipped++; Log("跳过", key, "目标已存在"); Record("跳过", "目标已存在"); continue; }
                if (receipts is not null) receipts[key] = new(target.LeafName(copy.Path), false,
                    item.Entry.Size, item.Entry.Modified, copy.Modified, copy.BackupWarning, copy.TimeWarning);
                copied++;
                if (copy.BackupWarning is not null) warnings.Add($"{key}  {copy.BackupWarning}");
                if (copy.TimeWarning is not null) timeWarnings.Add($"{key}  {copy.TimeWarning}");
                var resumeDetail = copy.Resumed > 0 ? $"从 {FileSystem.FormatBytes(copy.Resumed)} 续传" : null;
                Log("完成", key, resumeDetail);
                Record(copy.Action, string.Join(Environment.NewLine, new[] { copy.TimeWarning, copy.BackupWarning, resumeDetail }.OfType<string>()));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or UnauthorizedAccessException or ArgumentException or Renci.SshNet.Common.SshException))
            {
                failed++;
                Log("失败", key, SshTransport.Explain(ex));
                Record("失败", SshTransport.Explain(ex));
            }
            finally
            {
                if (!item.Entry.Directory) resolved += item.Entry.Size;
            }
        }

        progress.Report(new(100, "—", "—", ""));
        return new(copied, skipped, failed, string.Join(Environment.NewLine, warnings.Concat(timeWarnings).Concat(details)),
            warnings.Count, timeWarnings.Count);
    }

    private static async Task ScanAsync(FileSystem source, FileEntry current, string[] parts,
        List<PlannedItem> work, TransferPause pause, CancellationToken ct, Action<string>? entryListed)
    {
        await pause.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<FileEntry> children = [];
        if (current.Directory && current.TransferSkipReason is null)
        {
            try { children = await source.ListAsync(current.Path, ct, entryListed).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or UnauthorizedAccessException or SshException)
                && ex is not (SshConnectionException or SshOperationTimeoutException))
            {
                work.Add(new(current, parts, SshTransport.Explain(ex)));
                return;
            }
        }
        work.Add(new(current, parts));
        foreach (var child in children)
            await ScanAsync(source, child, [.. parts, child.Name], work, pause, ct, entryListed).ConfigureAwait(false);
    }

    private static async Task VerifySourceFileAsync(FileSystem source, FileEntry expected, CancellationToken ct)
    {
        var current = await source.FindAsync(expected.Path, ct).ConfigureAwait(false);
        if (current is not { IsRegularFile: true } || current.Size != expected.Size || current.Modified != expected.Modified)
            throw new IOException("传输时源文件发生变化，请刷新后重新选择。");
    }

    private static async Task<Destination?> ChooseTargetAsync(FileSystem target, string parent, string name,
        CollisionRule rule, FileEntry source, bool sameFileSystem, Func<TransferConflict, CancellationToken, Task<CollisionRule>>? ask,
        CancellationToken ct)
    {
        var path = target.Join(parent, name);
        var existing = await target.FindAsync(path, ct).ConfigureAwait(false);
        if (existing is null) return new(path, null);
        var samePath = sameFileSystem && string.Equals(source.Path, path,
            target.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        var canReplace = !samePath && source.Directory == existing.Directory && !existing.Link && !existing.Special;
        if (rule == CollisionRule.Ask)
        {
            if (ask is null) throw new IOException("同名项目需要确认。");
            rule = await ask(new(source, existing, canReplace), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        if (rule == CollisionRule.Skip) return null;
        if (rule == CollisionRule.Replace)
        {
            if (canReplace) return new(path, existing);
            throw new IOException("源和目标是同一项目，或目标类型不支持覆盖。");
        }
        if (rule != CollisionRule.KeepBoth) throw new IOException("请选择同名项目的处理方式。");
        var extension = source.Directory ? "" : Path.GetExtension(name);
        var stem = name[..(name.Length - extension.Length)];
        for (var index = 2; ; index++)
        {
            ct.ThrowIfCancellationRequested();
            path = target.Join(parent, $"{stem} ({index}){extension}");
            if (await target.FindAsync(path, ct).ConfigureAwait(false) is null) return new(path, null);
        }
    }

}
