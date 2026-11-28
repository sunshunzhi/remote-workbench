using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace RemoteWorkbench.Services;

public sealed record FileEntry(string Name, string Path, bool Directory, bool Link, long Size, DateTime Modified, string Permissions = "", bool Hidden = false, bool Special = false)
{
    public string Icon => Link ? "\uE71B" : Directory ? "\uE8B7" : "\uE7C3";
    internal bool IsRegularFile => !Directory && !Link && !Special;
    internal string? TransferSkipReason => Link ? "符号链接" : Special ? "特殊文件" : null;
    public string SizeText => IsRegularFile ? FileSystem.FormatBytes(Size) : "—";
    public string ModifiedText => Modified == default ? "—" : Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class FileSystem(SftpClient? remote = null)
{
    public bool IsRemote => remote is not null;
    public string Start => remote?.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Join(string parent, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new IOException("文件名无效：" + name);
        if (IsRemote) return parent.TrimEnd('/') + "/" + name;
        var device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith(' ') || name.EndsWith('.') ||
            device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && char.IsNumber(device[3])))
            throw new IOException("Windows 无法保存此文件名：" + name);
        return Path.Combine(parent, name);
    }

    internal string LeafName(string path) => IsRemote ? path[(path.LastIndexOf('/') + 1)..] : Path.GetFileName(path);

    public string Parent(string path)
    {
        if (!IsRemote) return System.IO.Directory.GetParent(Path.GetFullPath(path))?.FullName ?? path;
        var end = path.TrimEnd('/').LastIndexOf('/');
        return end < 1 ? "/" : path[..end];
    }

    public string Normalize(string current, string input)
    {
        if (!IsRemote) return Path.GetFullPath(input, current);
        var path = input.StartsWith('/') ? input : current.TrimEnd('/') + "/" + input;
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    public async Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct, Action<string>? entryListed = null)
    {
        if (remote is null)
        {
            return await Task.Run<IReadOnlyList<FileEntry>>(() =>
                new DirectoryInfo(path).EnumerateFileSystemInfos().Select(item =>
                {
                    ct.ThrowIfCancellationRequested();
                    var link = item.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    entryListed?.Invoke(path);
                    return new FileEntry(item.Name, item.FullName, item.Attributes.HasFlag(FileAttributes.Directory),
                        link, item is FileInfo file && !link ? file.Length : 0, item.LastWriteTimeUtc, Hidden: item.Attributes.HasFlag(FileAttributes.Hidden));
                }).ToList(), ct).ConfigureAwait(false);
        }
        var entries = new List<FileEntry>();
        await foreach (var item in remote.ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            if (item.Name is "." or "..") continue;
            var a = item.Attributes;
            var permissions = string.Concat(
                a.OwnerCanRead ? "r" : "-", a.OwnerCanWrite ? "w" : "-", a.OwnerCanExecute ? "x" : "-",
                a.GroupCanRead ? "r" : "-", a.GroupCanWrite ? "w" : "-", a.GroupCanExecute ? "x" : "-",
                a.OthersCanRead ? "r" : "-", a.OthersCanWrite ? "w" : "-", a.OthersCanExecute ? "x" : "-");
            entries.Add(RemoteEntry(item, permissions));
            entryListed?.Invoke(path);
        }
        return entries;
    }

    private static FileEntry RemoteEntry(ISftpFile item, string permissions = "") =>
        new(item.Name, item.FullName, item.IsDirectory, item.IsSymbolicLink, item.Length, item.LastWriteTimeUtc,
            permissions, Special: !item.IsRegularFile && !item.IsDirectory && !item.IsSymbolicLink);

    public async Task<FileEntry?> FindAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (remote is null)
        {
            try
            {
                var a = File.GetAttributes(path);
                var directory = a.HasFlag(FileAttributes.Directory);
                var link = a.HasFlag(FileAttributes.ReparsePoint);
                return new(Path.GetFileName(path), path, directory, link,
                    directory || link ? 0 : new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        // SSH.NET canonicalizes the path before LSTAT. If the server resolves a link,
        // the parent listing is the authority for the originally requested name.
        var parent = Parent(path);
        var name = path.TrimEnd('/').Split('/')[^1];
        try
        {
            var file = await remote.GetAsync(path, ct).ConfigureAwait(false);
            if (file.FullName == path)
                return RemoteEntry(file);
            await foreach (var item in remote.ListDirectoryAsync(parent, ct).ConfigureAwait(false))
                if (item.Name == name)
                    return RemoteEntry(item);
            return null;
        }
        catch (SftpPathNotFoundException) { return null; }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (remote is not null) await remote.CreateDirectoryAsync(path, ct).ConfigureAwait(false);
        else System.IO.Directory.CreateDirectory(path);
    }

    public async Task<Stream> OpenReadAsync(string path, CancellationToken ct, FileShare share = FileShare.Read)
    {
        if (remote is not null) return await remote.OpenAsync(path, FileMode.Open, FileAccess.Read, ct).ConfigureAwait(false);
        return new FileStream(path, FileMode.Open, FileAccess.Read, share, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public async Task<Stream> CreateFileAsync(string path, CancellationToken ct)
    {
        if (remote is not null) return await remote.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, ct).ConfigureAwait(false);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
    }

    internal async Task<Stream> OpenPartialAsync(string path, CancellationToken ct)
    {
        if (remote is not null) return await remote.OpenAsync(path, FileMode.Open, FileAccess.ReadWrite, ct).ConfigureAwait(false);
        return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
    }

    internal async Task<(DateTime Actual, string? Warning)> PreserveFileTimeAsync(FileEntry staged, DateTime sourceUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var expected = remote is null ? sourceUtc : sourceUtc.AddTicks(-(sourceUtc.Ticks % TimeSpan.TicksPerSecond));
        if (staged.Modified == expected) return (staged.Modified, null);
        string? warning = null;
        try
        {
            if (remote is null) File.SetLastWriteTimeUtc(staged.Path, expected);
            else if (new DateTimeOffset(expected).ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
                warning = "源修改时间超出 SFTP 可表示的范围。";
            else await Task.Run(() => remote.SetLastWriteTimeUtc(staged.Path, expected), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (UnauthorizedAccessException or IOException or
            NotSupportedException or ArgumentOutOfRangeException or SshException) && ex is not (SshConnectionException or SshOperationTimeoutException))
        {
            warning = "未能保留源修改时间。 " + SshTransport.Explain(ex);
        }
        var actual = await FindAsync(staged.Path, ct).ConfigureAwait(false);
        if (actual is not { IsRegularFile: true } || actual.Size != staged.Size)
            throw new IOException("临时文件在设置修改时间时发生变化。");
        if (actual.Modified == expected) return (actual.Modified, null);
        return (actual.Modified, warning ?? "目标文件系统未保留源修改时间。");
    }

    public Task RenameAsync(string path, string target, bool overwrite, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (remote is not null)
        {
            return overwrite
                ? Task.Run(() => remote.RenameFile(path, target, isPosix: true), ct)
                : remote.RenameFileAsync(path, target, ct);
        }
        if (System.IO.Directory.Exists(path)) System.IO.Directory.Move(path, target);
        else File.Move(path, target, overwrite);
        return Task.CompletedTask;
    }

    internal async Task<string?> SaveEditedTextAsync(string path, byte[]? expected, byte[] replacement, CancellationToken ct)
    {
        async Task<FileEntry?> CheckEntryAsync()
        {
            var entry = await FindAsync(path, ct);
            if (expected is null)
            {
                if (entry is not null) throw new EditConflictException("此名称已被占用。请核对现有文件或将草稿另存到本地。");
                return null;
            }
            if (entry is not { Directory: false, Link: false, Special: false } || entry.Size != expected.Length)
                throw new EditConflictException("原文件已变化。可对比当前版本或将草稿另存到本地。");
            return entry;
        }

        await CheckEntryAsync();
        var temp = Join(Parent(path), $".remote-workbench-{Guid.NewGuid():N}.part");
        var staged = false;
        try
        {
            await using (var output = remote is null && expected is not null
                ? new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write, FileShare.None,
                    65536, FileOptions.Asynchronous, new FileInfo(path).GetAccessControl())
                : await CreateFileAsync(temp, ct))
            {
                staged = true;
                if (remote is not null && expected is not null) await ApplyEditPermissionsAsync(path, temp, ct);
                await output.WriteAsync(replacement, ct);
                await output.FlushAsync(ct);
            }
            if (await FindAsync(temp, ct) is not { Directory: false, Link: false, Special: false } ready ||
                ready.Size != replacement.Length) throw new IOException("临时文件校验失败。");
            var original = await CheckEntryAsync();
            // Reopen the current path without truncation to verify both write access and content.
            if (expected is not null)
            {
                await using Stream current = remote is null
                    ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)
                    : await remote.OpenAsync(path, FileMode.Open, FileAccess.ReadWrite, ct);
                await VerifyOriginalAsync(current, expected, ct);
            }
            try
            {
                var warning = await CommitStagedFileAsync(temp, path, original, ct, expected);
                staged = false;
                return warning;
            }
            catch (Exception ex) when (expected is null && !ct.IsCancellationRequested &&
                ex is (IOException or SshException or UnauthorizedAccessException))
            {
                // Only diagnose a collision if our draft is still staged.
                if (await FindAsync(temp, ct) is { IsRegularFile: true }) await CheckEntryAsync();
                throw;
            }
        }
        finally
        {
            if (staged)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                if (remote is null) File.Delete(temp);
                else
                {
                    try { await remote.DeleteFileAsync(temp, cleanup.Token); }
                    catch (SftpPathNotFoundException) { }
                    catch (Exception ex) when (ex is SshException or IOException or OperationCanceledException or ObjectDisposedException)
                    { System.Diagnostics.Trace.TraceWarning("无法清理编辑临时文件 {0}: {1}", temp, ex.Message); }
                }
            }
        }
    }

    private static async Task VerifyOriginalAsync(Stream input, byte[] expected, CancellationToken ct)
    {
        var data = new byte[expected.Length + 1];
        var length = await input.ReadAtLeastAsync(data, data.Length, false, ct);
        if (!data.AsSpan(0, length).SequenceEqual(expected))
            throw new EditConflictException("原文件已被修改。可对比当前版本或将草稿另存到本地。");
    }

    internal async Task<string?> CommitStagedFileAsync(string temp, string path, FileEntry? original,
        CancellationToken ct, byte[]? expectedContents = null)
    {
        ct.ThrowIfCancellationRequested();
        if (original is null)
        {
            await RenameAsync(temp, path, false, ct);
            return null;
        }
        void CheckTarget(FileEntry? entry)
        {
            if (entry is not { Directory: false, Link: false, Special: false } ||
                entry.Size != original.Size || (expectedContents is null && entry.Modified != original.Modified))
            {
                if (expectedContents is not null) throw new EditConflictException("原文件在保存前已变化。");
                throw new IOException("目标文件在覆盖前已变化，请刷新后核对。");
            }
        }

        // The editor has just compared the full original. For transfers, recheck the target seen before copying.
        if (expectedContents is null) CheckTarget(await FindAsync(path, ct));
        if (remote is null)
        {
            if (expectedContents is not null) File.Replace(temp, path, null);
            else await RenameAsync(temp, path, true, ct);
            return null;
        }
        try
        {
            await RenameAsync(temp, path, true, ct);
            return null;
        }
        catch (NotSupportedException) { /* Standard SFTP rename requires an unused destination. */ }

        var backup = temp + ".original";
        // Once a rename is sent, wait for its reply so cancellation can roll back a known state.
        ct.ThrowIfCancellationRequested();
        using var moveOriginal = new CancellationTokenSource(remote.OperationTimeout);
        try { await RenameAsync(path, backup, false, moveOriginal.Token); }
        catch (Exception ex) { throw new IOException($"无法移动原文件。{SshTransport.Explain(ex)} 如连接已中断，请检查 {backup}。", ex); }
        try
        {
            CheckTarget(await FindAsync(backup, ct));
            if (expectedContents is not null)
            {
                await using var previous = await OpenReadAsync(backup, ct);
                await VerifyOriginalAsync(previous, expectedContents, ct);
            }
            ct.ThrowIfCancellationRequested();
            using var install = new CancellationTokenSource(remote.OperationTimeout);
            await RenameAsync(temp, path, false, install.Token);
        }
        catch (Exception saveError)
        {
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (await FindAsync(path, recovery.Token) is not null) throw new IOException("原路径已被占用。");
                await RenameAsync(backup, path, false, recovery.Token);
            }
            catch (Exception ex) { throw new IOException($"替换状态需要核对。请检查原文件备份 {backup}。{ex.Message}", saveError); }
            if (saveError is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException("替换请求超时，已还原原文件。", saveError);
            throw;
        }
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await remote.DeleteFileAsync(backup, cleanup.Token); }
        catch (Exception) { return $"已保存。原文件备份位于 {backup}，请核对后清理。"; }
        return null;
    }

    private async Task ApplyEditPermissionsAsync(string original, string temp, CancellationToken ct)
    {
        var source = await remote!.GetAttributesAsync(original, ct);
        var dest = await remote.GetAttributesAsync(temp, ct);
        if (source.IsUIDBitSet || source.IsGroupIDBitSet || source.IsStickyBitSet)
            throw new IOException("此文件包含特殊权限，无法通过文本编辑器替换。");
        static int Digit(bool read, bool write, bool execute) => (read ? 4 : 0) + (write ? 2 : 0) + (execute ? 1 : 0);
        static short Mode(SftpFileAttributes a) => (short)(
            Digit(a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet) * 1000 +
            Digit(a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute) * 100 +
            Digit(a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute) * 10 +
            Digit(a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute));
        bool Matches(SftpFileAttributes a) => a.UserId == source.UserId && a.GroupId == source.GroupId && Mode(a) == Mode(source);
        if (Matches(dest)) return;
        dest.UserId = source.UserId;
        dest.GroupId = source.GroupId;
        dest.SetPermissions(Mode(source));
        remote.SetAttributes(temp, dest);
        if (!Matches(await remote.GetAttributesAsync(temp, ct))) throw new IOException("无法保留远程文件的权限或所有者。");
    }

    public async Task DeleteAsync(FileEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Hold ordinary local directories in place while walking their children. Opening
        // the reparse point itself lets us verify the selected entry before enumeration.
        using var guard = !IsRemote && entry.Directory && !entry.Link ? OpenDirectoryGuard(entry.Path) : null;
        var current = await FindAsync(entry.Path, ct).ConfigureAwait(false);
        if (current is null || current.Link != entry.Link || current.Directory != entry.Directory || (IsRemote && current.Link))
            throw new IOException("项目类型已变化或是远程符号链接，请刷新目录后重新选择。");
        if (entry.Directory && !entry.Link)
        {
            foreach (var child in await ListAsync(entry.Path, ct).ConfigureAwait(false))
                await DeleteAsync(child, ct).ConfigureAwait(false);
            guard?.Dispose();
            if (remote is not null) await remote.DeleteDirectoryAsync(entry.Path, ct).ConfigureAwait(false);
            else System.IO.Directory.Delete(entry.Path);
        }
        else if (remote is not null) await remote.DeleteFileAsync(entry.Path, ct).ConfigureAwait(false);
        else if (entry.Directory) System.IO.Directory.Delete(entry.Path);
        else File.Delete(entry.Path);
    }

    private static SafeFileHandle OpenDirectoryGuard(string path)
    {
        const uint readAttributes = 0x80;
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, readAttributes, FileShare.Read, IntPtr.Zero, FileMode.Open,
            backupSemantics | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var cause = new Win32Exception(Marshal.GetLastWin32Error());
        handle.Dispose();
        throw new IOException($"无法锁定目录 {path}：{cause.Message}", cause);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    public static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var index = 0;
        while (Math.Abs(bytes) >= 1024 && index < units.Length - 1)
        {
            bytes /= 1024;
            index++;
        }
        return $"{bytes:0.##} {units[index]}";
    }
}

