using System.Text;
using System.Windows.Media.Imaging;

namespace RemoteWorkbench.Services;

public sealed record FilePreview(string Description, string? Text = null, BitmapSource? Image = null, bool Tail = false,
    TextFileEdit? Editor = null)
{
    private const int TextLimit = 128 * 1024;
    private const int LogLines = 300;
    private const int ImageLimit = 8 * 1024 * 1024;

    public static async Task<FilePreview> ReadAsync(FileSystem files, FileEntry selection, CancellationToken ct, bool allowEdit = false)
    {
        var file = await files.FindAsync(selection.Path, ct).ConfigureAwait(false);
        if (file is null) throw new IOException("文件已移动或删除，请刷新目录。");
        if (file is not { Directory: false, Link: false, Special: false })
            throw new IOException("请选择普通文件进行预览。");

        await using var stream = await files.OpenReadAsync(file.Path, ct, FileShare.ReadWrite | FileShare.Delete).ConfigureAwait(false);
        var header = new byte[8];
        var headerCount = await stream.ReadAtLeastAsync(header, header.Length, false, ct).ConfigureAwait(false);
        var size = file.Size;
        var unknownSize = size < headerCount;
        var image = IsImage(header.AsSpan(0, headerCount));
        if (image && size > ImageLimit) throw new IOException("图片超过 8 MiB，无法预览。");

        var log = !image && IsLog(file);
        if (allowEdit && !image && !unknownSize && size <= TextFileEdit.Limit)
        {
            var editor = await TextFileEdit.ReadCompleteAsync(files, file, stream, header.AsMemory(0, headerCount), ct);
            return new($"{editor.EncodingName} · {FileSystem.FormatBytes(size)} · Ctrl+S 保存", editor.Text, Tail: log, Editor: editor);
        }
        var start = log && stream.CanSeek ? Math.Max(0, size - TextLimit) : 0;
        var limit = image ? ImageLimit : TextLimit;
        var length = unknownSize ? limit + 1 : (int)Math.Min(size - start, limit);
        var buffer = new byte[length];
        var count = 0;
        if (start > 0) stream.Seek(start, SeekOrigin.Begin);
        else
        {
            header.AsSpan(0, headerCount).CopyTo(buffer);
            count = headerCount;
        }
        count += await stream.ReadAtLeastAsync(buffer.AsMemory(count), length - count, false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var clippedEnd = unknownSize ? count > limit : start + count < size;
        if (image && count > ImageLimit) throw new IOException("图片超过 8 MiB，无法预览。");
        if (image) return DecodeImage(buffer, count);
        count = Math.Min(count, limit);
        var tail = log && (start > 0 || !clippedEnd);

        var (encoding, bom, unit) = TextEncoding(header.AsSpan(0, headerCount));
        var skip = start == 0 ? bom : (int)((unit - (start - bom) % unit) % unit);
        skip = Math.Min(skip, count);
        if (start > 0 && unit == 1)
            while (skip < count && (buffer[skip] & 0xC0) == 0x80) skip++;
        if (start > 0 && unit == 2 && skip + 1 < count)
        {
            var highByte = buffer[skip + (encoding.CodePage == 1200 ? 1 : 0)];
            if (highByte is >= 0xDC and <= 0xDF) skip += 2;
        }
        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(count - skip)];
        int written;
        try
        {
            written = decoder.GetChars(buffer, skip, count - skip, chars, 0, flush: !clippedEnd);
        }
        catch (DecoderFallbackException)
        {
            throw new IOException("此文件为二进制或使用了不支持的文本编码。");
        }
        var text = new string(chars, 0, written);
        ValidateText(text);
        var description = encoding.WebName.ToUpperInvariant();
        if (!unknownSize || !clippedEnd)
            description += " · " + FileSystem.FormatBytes(unknownSize ? count : size);
        if (tail)
        {
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var end = lines.Length - (lines[^1].Length == 0 ? 1 : 0);
            var first = Math.Max(start > 0 && end > 1 ? 1 : 0, end - LogLines);
            text = string.Join(Environment.NewLine, lines, first, end - first);
            description += $" · 末尾 {end - first} 行";
            if (start > 0) description += "（最多 128 KiB）";
        }
        else if (clippedEnd) description += log ? " · 无法定位日志末尾，显示开头 128 KiB" : " · 仅显示开头 128 KiB";
        return new(description, text, Tail: tail);
    }

    private static bool IsLog(FileEntry file) =>
        file.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
        file.Name.Contains(".log.", StringComparison.OrdinalIgnoreCase) ||
        file.Path.StartsWith("/var/log/", StringComparison.Ordinal);

    internal static void ValidateText(string text)
    {
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f' or '\u001b')))
            throw new IOException("此二进制文件无法作为文本打开。");
    }

    internal static (Encoding Encoding, int Bom, int Unit) TextEncoding(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(Encoding.UTF32.Preamble)) return (new UTF32Encoding(false, true, true), 4, 4);
        if (header.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF])) return (new UTF32Encoding(true, true, true), 4, 4);
        if (header.StartsWith(Encoding.Unicode.Preamble)) return (new UnicodeEncoding(false, true, true), 2, 2);
        if (header.StartsWith(Encoding.BigEndianUnicode.Preamble)) return (new UnicodeEncoding(true, true, true), 2, 2);
        return (new UTF8Encoding(false, true), header.StartsWith(Encoding.UTF8.Preamble) ? 3 : 0, 1);
    }

    private static bool IsImage(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10]) ||
        data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ||
        data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) ||
        (data.Length == 8 && data.StartsWith("BM"u8) && data[6] == 0 && data[7] == 0);

    private static FilePreview DecodeImage(byte[] data, int count)
    {
        using var input = new MemoryStream(data, 0, count, writable: false);
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if ((long)width * height > 24_000_000) throw new IOException("图片超过 2400 万像素，无法预览。");
        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = input;
        if (width >= height) bitmap.DecodePixelWidth = Math.Min(1600, width);
        else bitmap.DecodePixelHeight = Math.Min(1600, height);
        bitmap.EndInit();
        bitmap.Freeze();
        return new($"{width} × {height} · {FileSystem.FormatBytes(count)}", Image: bitmap);
    }
}
