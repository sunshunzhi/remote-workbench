using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Renci.SshNet.Common;

namespace RemoteWorkbench.Services;

public sealed partial class TransferEngine
{
    private sealed record CopyOutcome(string Path, string Action, DateTime Modified, long Resumed, string? BackupWarning, string? TimeWarning);

    private static async Task<CopyOutcome> CopyAsync(
        FileSystem source, FileSystem target, FileEntry entry, string parent, Destination destination,
        Func<string, Task<Destination?>>? resolveLateConflict,
        string key, TransferPartial? previous, ConcurrentDictionary<string, TransferPartial>? partials,
        Func<bool>? keepPartialOnCancel, Action<long, int> report, TransferPause pause, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            while (true)
            {
                await pause.WaitAsync(ct).ConfigureAwait(false);
                await VerifySourceFileAsync(source, entry, ct).ConfigureAwait(false);
                var saved = previous;
                previous = null; // An unusable checkpoint gets one fresh attempt.
                var part = new TransferPartial(saved?.Id ?? Guid.NewGuid(), parent, target.LeafName(destination.Path),
                    entry.Size, entry.Modified, destination.Existing?.Size, destination.Existing?.Modified,
                    saved?.Bytes ?? 0, saved?.Digest ?? "");
                var temp = target.Join(parent, part.StageName);
                var owns = false;
                var keep = saved is not null;
                var writing = false;
                try
                {
                    if (saved is not null)
                    {
                        var staged = await target.FindAsync(temp, ct).ConfigureAwait(false);
                        if (staged is null) { keep = false; continue; }
                        if (!staged.IsRegularFile) throw new IOException($"续传临时路径的类型已改变。请检查 {temp}。");
                        owns = true;
                        if (part.Bytes <= 0 || staged.Size < part.Bytes || staged.Size > entry.Size)
                        { keep = false; continue; }
                    }
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long transferred = part.Bytes;
                    await using (var input = await source.OpenReadAsync(entry.Path, ct).ConfigureAwait(false))
                    {
                        Stream opened;
                        try
                        {
                            opened = saved is null ? await target.CreateFileAsync(temp, ct).ConfigureAwait(false)
                                : await target.OpenPartialAsync(temp, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (saved is not null && ex is (SftpPermissionDeniedException or UnauthorizedAccessException or NotSupportedException))
                        { keep = false; continue; }
                        await using var output = opened;
                        owns = true;
                        if (saved is not null && !await VerifyPrefixAsync(input, output, saved, hash, buffer, !source.IsRemote, pause, ct).ConfigureAwait(false))
                        { keep = false; continue; }
                        writing = true;
                        if (transferred > 0) report(transferred, 0);
                        while (true)
                        {
                            await pause.WaitAsync(ct).ConfigureAwait(false);
                            var count = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                            if (count == 0) break;
                            await pause.WaitAsync(ct).ConfigureAwait(false);
                            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                            transferred += count;
                            if (partials is not null)
                            {
                                hash.AppendData(buffer, 0, count);
                                if (part.Bytes == 0 || transferred - part.Bytes >= 1024 * 1024 || transferred == entry.Size)
                                {
                                    await output.FlushAsync(ct).ConfigureAwait(false);
                                    part = part with { Bytes = transferred, Digest = Convert.ToHexString(hash.GetCurrentHash()) };
                                    partials[key] = part;
                                }
                            }
                            report(transferred, count);
                        }
                        await output.FlushAsync(ct).ConfigureAwait(false);
                    }
                    writing = false;
                    keep = false;
                    if (transferred != entry.Size || await target.FindAsync(temp, ct).ConfigureAwait(false) is not { IsRegularFile: true } ready ||
                        ready.Size != transferred) throw new IOException("文件大小校验失败，目标文件未替换。");
                    await VerifySourceFileAsync(source, entry, ct).ConfigureAwait(false);
                    await pause.WaitAsync(ct).ConfigureAwait(false);
                    var (modified, timeWarning) = await target.PreserveFileTimeAsync(ready, entry.Modified, ct).ConfigureAwait(false);
                    var committed = await CommitCopyAsync(target, temp, destination, resolveLateConflict, ct).ConfigureAwait(false);
                    owns = committed.Skipped;
                    var final = committed.Target;
                    var action = committed.Skipped ? "跳过" : final.Existing is not null ? "覆盖" :
                        target.LeafName(final.Path) != entry.Name ? "保留两份" : "新建";
                    return new(final.Path, action, modified, saved?.Bytes ?? 0, committed.Warning, timeWarning);
                }
                catch
                {
                    if (writing && partials is not null && part.Bytes > 0) keep = true;
                    throw;
                }
                finally
                {
                    if (!keep || (ct.IsCancellationRequested && keepPartialOnCancel?.Invoke() != true))
                    {
                        if (owns)
                        {
                            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            try { await RemoveStageAsync(target, parent, part.Id, cleanup.Token).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is IOException or SshException or OperationCanceledException or UnauthorizedAccessException)
                            {
                                // Preserve the owned path for explicit cleanup if the disconnected endpoint cannot acknowledge deletion.
                                if (partials is not null) partials[key] = part;
                                throw new IOException($"无法清理传输临时文件 {temp}。", ex);
                            }
                        }
                        partials?.TryRemove(key, out _);
                    }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<(Destination Target, bool Skipped, string? Warning)> CommitCopyAsync(FileSystem target, string temp,
        Destination destination, Func<string, Task<Destination?>>? resolveLateConflict, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var warning = await target.CommitStagedFileAsync(temp, destination.Path, destination.Existing, ct).ConfigureAwait(false);
                return (destination, false, warning);
            }
            catch (Exception ex) when (destination.Existing is null && resolveLateConflict is not null &&
                !ct.IsCancellationRequested && ex is (IOException or SshException or UnauthorizedAccessException))
            {
                // A second writer may have created this name while our bytes were being staged.
                if (await target.FindAsync(destination.Path, ct).ConfigureAwait(false) is null ||
                    await target.FindAsync(temp, ct).ConfigureAwait(false) is not { IsRegularFile: true }) throw;
            }
            var next = await resolveLateConflict!(target.LeafName(destination.Path)).ConfigureAwait(false);
            if (next is null) return (destination, true, null);
            destination = next;
        }
    }

    private static async Task<bool> VerifyPrefixAsync(Stream input, Stream staged, TransferPartial saved,
        IncrementalHash hash, byte[] buffer, bool localSource, TransferPause pause, CancellationToken ct)
    {
        if (!input.CanSeek || !staged.CanSeek) return false;
        var count = await HashPrefixAsync(staged, saved.Bytes, hash, buffer, pause, ct).ConfigureAwait(false);
        if (count == 0 || Convert.ToHexString(hash.GetCurrentHash()) != saved.Digest) return false;
        if (localSource)
        {
            using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            return await HashPrefixAsync(input, saved.Bytes, sourceHash, buffer, pause, ct).ConfigureAwait(false) > 0 &&
                Convert.ToHexString(sourceHash.GetCurrentHash()) == saved.Digest;
        }
        var sample = Math.Min(count, 4096);
        var boundary = buffer.AsMemory(count - sample, sample).ToArray();
        try
        {
            input.Seek(saved.Bytes - sample, SeekOrigin.Begin);
            staged.Seek(saved.Bytes, SeekOrigin.Begin);
        }
        catch (NotSupportedException) { return false; }
        catch (SshException ex) when (ex is not (SshConnectionException or SshOperationTimeoutException)) { return false; }
        await input.ReadExactlyAsync(buffer.AsMemory(0, sample), ct).ConfigureAwait(false);
        return boundary.AsSpan().SequenceEqual(buffer.AsSpan(0, sample));
    }

    private static async Task<int> HashPrefixAsync(Stream stream, long remaining, IncrementalHash hash, byte[] buffer,
        TransferPause pause, CancellationToken ct)
    {
        var count = 0;
        while (remaining > 0)
        {
            await pause.WaitAsync(ct).ConfigureAwait(false);
            count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
            if (count == 0) return 0;
            hash.AppendData(buffer, 0, count);
            remaining -= count;
        }
        return count;
    }

    private static async Task RemoveStageAsync(FileSystem target, string parent, Guid id, CancellationToken ct)
    {
        var path = target.Join(parent, $".remote-workbench-{id:N}.part");
        var staged = await target.FindAsync(path, ct).ConfigureAwait(false);
        if (staged is null) return;
        if (!staged.IsRegularFile) throw new IOException($"临时路径已改变，请手动核对 {path}。");
        await target.DeleteAsync(staged, ct).ConfigureAwait(false);
    }

    public async Task CleanPartialsAsync(TransferJob job, ConnectionAccess? targetAccess, CancellationToken ct)
    {
        if (job.Partials.IsEmpty) return;
        if (job.Plan.Target.HostId != targetAccess?.Profile.Id) throw new IOException("临时文件所在的传输端点不可用。");
        using var client = targetAccess is null ? null : await transport.OpenFilesAsync(targetAccess, ct).ConfigureAwait(false);
        var target = new FileSystem(client);
        foreach (var (key, part) in job.Partials)
        {
            var root = target.Normalize(target.Start, job.Plan.Target.Directory);
            var parent = target.Normalize(root, part.Parent);
            var separator = target.IsRemote ? '/' : Path.DirectorySeparatorChar;
            var comparison = target.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!parent.Equals(root, comparison) && !parent.StartsWith(root.TrimEnd(separator) + separator, comparison))
                throw new IOException("临时文件目录与目标目录不匹配。");
            var ancestor = parent;
            while (!ancestor.TrimEnd(separator).Equals(root.TrimEnd(separator), comparison))
            {
                if (await target.FindAsync(ancestor, ct) is not { Directory: true, Link: false })
                    throw new IOException($"临时目录已变化，请核对 {parent}。");
                ancestor = target.Parent(ancestor);
            }
            await RemoveStageAsync(target, parent, part.Id, ct).ConfigureAwait(false);
            job.Partials.TryRemove(key, out _);
        }
    }
}
