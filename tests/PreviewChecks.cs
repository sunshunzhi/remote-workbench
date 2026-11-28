using System.IO;
using System.Text;
using RemoteWorkbench.Services;

internal static class PreviewChecks
{
    internal static async Task RunAsync(DirectoryInfo folder)
    {
        var files = new FileSystem();
        await NewTextFileAsync(files, folder.FullName, default);
        async Task<FilePreview> Preview(string name, bool allowEdit = false)
        {
            var path = Path.Combine(folder.FullName, name);
            return await FilePreview.ReadAsync(files, (await files.FindAsync(path, default))!, default, allowEdit);
        }

        var path = Path.Combine(folder.FullName, "service.conf");
        File.WriteAllText(path, "主机=localhost\n");
        LocalChecks.Check((await Preview("service.conf")).Text == "主机=localhost\n", "Preview displays UTF-8 config files");
        File.WriteAllText(path, new string('x', 128 * 1024 - 1) + "中文");
        LocalChecks.Check((await Preview("service.conf")).Text == new string('x', 128 * 1024 - 1),
            "Bounded text preview handles a split UTF-8 character");
        File.WriteAllBytes(path, []);
        LocalChecks.Check((await Preview("service.conf")).Text == "", "Preview handles an empty file");

        var log = Path.Combine(folder.FullName, "service.log.1");
        File.WriteAllLines(log, Enumerable.Range(1, 12000).Select(i => $"记录 {i:D5}"), Encoding.Unicode);
        using (File.Open(log, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var result = await Preview("service.log.1");
            var lines = result.Text!.Split(Environment.NewLine);
            LocalChecks.Check(result.Tail && lines.Length == 300 && lines[0] == "记录 11701" && lines[^1] == "记录 12000",
                "Preview reads the last 300 UTF-16 log lines while a writer is active");
        }

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(folder.FullName, "pixel.png"), png);
        LocalChecks.Check(await Preview("pixel.png", true) is { Editor: null, Image: { PixelWidth: 1, PixelHeight: 1, IsFrozen: true } },
            "PNG preview is decoded for display across threads");
        File.WriteAllBytes(path, [0, 0, 42]);
        try { await Preview("service.conf"); throw new Exception("Expected binary rejection"); }
        catch (IOException) { LocalChecks.Check(true, "Binary data is rejected even with a text extension"); }

        File.WriteAllText(path, "旧值\n", Encoding.BigEndianUnicode);
        var edit = await TextFileEdit.OpenAsync(files, path, default);
        await edit.SaveAsync("新值\r\n追加\r\n", default);
        var expected = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("新值\n追加\n"));
        LocalChecks.Check(File.ReadAllBytes(path).SequenceEqual(expected), "Text save preserves UTF-16 BOM, byte order and LF");
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "外部\n改动\n", Encoding.BigEndianUnicode);
        File.SetLastWriteTimeUtc(path, modified);
        try { await edit.SaveAsync("第二次保存", default); throw new Exception("Expected concurrent edit rejection"); }
        catch (EditConflictException)
        {
            LocalChecks.Check(File.ReadAllText(path) == "外部\n改动\n" && !folder.GetFiles("*.part").Any(),
                "Same-length external edits survive a conflicting save, and the staged file is removed");
        }
        var draft = Path.Combine(folder.FullName, "copy.conf");
        await edit.SaveDraftAsync(draft, "草稿\r\n", default);
        try { await edit.SaveDraftAsync(path, "occupied", default); throw new Exception("Expected exclusive draft creation"); }
        catch (IOException) { }
        LocalChecks.Check(File.ReadAllBytes(draft).SequenceEqual(Encoding.BigEndianUnicode.GetPreamble()
            .Concat(Encoding.BigEndianUnicode.GetBytes("草稿\n"))) && File.ReadAllText(path) == "外部\n改动\n",
            "A local draft preserves encoding and line endings and refuses to overwrite an occupied name");
        var changes = LineDifference.Compare("x\r\na\r\nb\r\nz", "x\nadded\na\nb");
        LocalChecks.Check(changes.SequenceEqual(new[] { new LineDifference(1, 0, 1, 1), new LineDifference(3, 1, 4, 0) }),
            "Conflict comparison separates insertions and deletions while ignoring newline style");
        File.WriteAllText(log, string.Join("\n", Enumerable.Range(1, 40000)));
        edit = await TextFileEdit.OpenAsync(files, log, default);
        await edit.SaveAsync(edit.Text + "\n尾", default);
        LocalChecks.Check(File.ReadAllText(log).StartsWith("1\n2\n") && File.ReadAllText(log).EndsWith("40000\n尾"),
            "Editing a truncated log preview saves the complete document");
        LocalChecks.Check((await Preview("service.log.1", true)).Editor?.Text == File.ReadAllText(log),
            "The unified open path loads the complete editable log");
        File.WriteAllText(log, new string('x', TextFileEdit.Limit) + "\n最后一行\n");
        var large = await Preview("service.log.1", true);
        LocalChecks.Check(large is { Editor: null, Tail: true, Text: "最后一行" },
            "The unified open path keeps a large log bounded and read-only");
    }

    internal static async Task NewTextFileAsync(FileSystem files, string directory, CancellationToken ct)
    {
        var path = files.Join(directory, "新建.txt");
        var draft = TextFileEdit.CreateDraft(files, path);
        LocalChecks.Check(await files.FindAsync(path, ct) is null, "Opening a new draft leaves the destination untouched");
        await draft.SaveAsync("", ct);
        LocalChecks.Check(await files.FindAsync(path, ct) is { Size: 0 }, "Saving an untouched draft creates an empty file");
        await draft.SaveAsync("第二行\r\n", ct);
        await using (var input = await files.OpenReadAsync(path, ct))
        {
            using var bytes = new MemoryStream();
            await input.CopyToAsync(bytes, ct);
            var newline = files.IsRemote ? "\n" : Environment.NewLine;
            LocalChecks.Check(bytes.ToArray().SequenceEqual(Encoding.UTF8.GetBytes("第二行" + newline)),
                "Subsequent saves use UTF-8 without BOM and the destination newline convention");
        }
        var otherDraft = TextFileEdit.CreateDraft(files, files.Join(directory, "race.txt"));
        var winner = TextFileEdit.CreateDraft(files, files.Join(directory, "race.txt"));
        await winner.SaveAsync("first writer", ct);
        try { await otherDraft.SaveAsync("second writer", ct); throw new Exception("Expected new-file conflict"); }
        catch (EditConflictException)
        {
            var actual = await TextFileEdit.OpenAsync(files, files.Join(directory, "race.txt"), ct);
            LocalChecks.Check(actual.Text == "first writer" && !(await files.ListAsync(directory, ct)).Any(f => f.Name.EndsWith(".part")),
                "A competing first save preserves the winning file and cleans up staging");
        }
    }
}
