using System.Text;

namespace RemoteWorkbench.Services;

public sealed class EditConflictException(string message) : IOException(message);

public sealed class TextFileEdit
{
    public const int Limit = 2 * 1024 * 1024;
    private static readonly SemaphoreSlim CommitGate = new(1);
    private readonly FileSystem _files;
    private readonly string _path;
    private readonly Encoding _encoding;
    private readonly int _bom;
    private byte[]? _original;
    internal bool IsNew => _original is null;
    public string Text { get; private set; }
    internal string EncodingName => _encoding.WebName.ToUpperInvariant();

    private TextFileEdit(FileSystem files, string path, byte[]? original)
    {
        _files = files;
        _path = path;
        _original = original;
        var contents = original ?? [];
        (_encoding, _bom, _) = FilePreview.TextEncoding(contents);
        try { Text = _encoding.GetString(contents, _bom, contents.Length - _bom); }
        catch (DecoderFallbackException) { throw new IOException("此文件使用了不支持的文本编码。"); }
        FilePreview.ValidateText(Text);
    }

    public static TextFileEdit CreateDraft(FileSystem files, string path) => new(files, path, null);

    public static async Task<TextFileEdit> OpenAsync(FileSystem files, string path, CancellationToken ct)
    {
        var entry = await files.FindAsync(path, ct);
        if (entry is not { Directory: false, Link: false, Special: false }) throw new IOException("只能编辑普通文本文件。");
        if (entry.Size is < 0 or > Limit) throw new IOException("文本编辑上限为 2 MiB。");
        await using var input = await files.OpenReadAsync(path, ct, FileShare.ReadWrite | FileShare.Delete);
        return await ReadCompleteAsync(files, entry, input, ReadOnlyMemory<byte>.Empty, ct);
    }

    internal static async Task<TextFileEdit> ReadCompleteAsync(FileSystem files, FileEntry file, Stream input,
        ReadOnlyMemory<byte> header, CancellationToken ct)
    {
        var data = new byte[(int)file.Size];
        header.CopyTo(data);
        var remaining = data.AsMemory(header.Length);
        var count = await input.ReadAtLeastAsync(remaining, remaining.Length, false, ct);
        if (count != remaining.Length || await input.ReadAsync(new byte[1], ct) != 0)
            throw new IOException("文件长度已变化或无法确定，请重新打开。");
        return new(files, file.Path, data);
    }

    public async Task<string?> SaveAsync(string text, CancellationToken ct)
    {
        await CommitGate.WaitAsync(ct);
        try
        {
            var updated = Encode(ref text, limitSize: true);
            var warning = await _files.SaveEditedTextAsync(_path, _original, updated, ct);
            _original = updated;
            Text = text;
            return warning;
        }
        finally { CommitGate.Release(); }
    }

    public async Task SaveDraftAsync(string localPath, string text, CancellationToken ct)
    {
        var bytes = Encode(ref text, limitSize: false);
        var folder = Path.GetDirectoryName(Path.GetFullPath(localPath))!;
        var temp = Path.Combine(folder, $".remote-workbench-{Guid.NewGuid():N}.part");
        var created = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = true;
                await output.WriteAsync(bytes, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, localPath);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    private byte[] Encode(ref string text, bool limitSize)
    {
        FilePreview.ValidateText(text);
        // WPF inserts CRLF on Enter. Keep the original convention in single-style files.
        var withoutPairs = Text.Replace("\r\n", "");
        var hasPairs = withoutPairs.Length != Text.Length;
        var lf = withoutPairs.Contains('\n');
        var cr = withoutPairs.Contains('\r');
        if ((hasPairs ? 1 : 0) + (lf ? 1 : 0) + (cr ? 1 : 0) <= 1)
        {
            var newline = hasPairs ? "\r\n" : cr ? "\r" : lf || _files.IsRemote ? "\n" : Environment.NewLine;
            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", newline);
        }
        var size = (long)_encoding.GetByteCount(text) + _bom;
        if (limitSize && size > Limit) throw new IOException("保存后的文件超过 2 MiB，可将草稿另存到本地。");
        var updated = new byte[(int)size];
        _original.AsSpan(0, _bom).CopyTo(updated);
        _encoding.GetBytes(text, updated.AsSpan(_bom));
        return updated;
    }
}
