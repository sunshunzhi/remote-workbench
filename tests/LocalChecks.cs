using System.IO;
using System.Text.Json;
using RemoteWorkbench.Services;

internal static class LocalChecks
{
    internal static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("workbench-check-");
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        try
        {
            Configuration(root.CreateSubdirectory("settings").FullName);
            Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", root.CreateSubdirectory("app").FullName);
            await CheckHistoryAsync();
            await RetryDirectoryAsync(root);
            await CheckCollisionDecisionsAsync(root);
            await ResumeChecks.LocalAsync(root);
            await DeleteAsync(root);
            await PreviewChecks.RunAsync(root.CreateSubdirectory("preview"));
            await WindowChecks.RunAsync(root);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous);
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckHistoryAsync()
    {
        var time = DateTimeOffset.UtcNow;
        TransferHistoryEntry Row(int i) => new(time.AddSeconds(i), i.ToString(), "from", "to", "新建", null);
        var store = new StateStore();
        var history = new TransferHistory(store);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(batch => Task.Run(() =>
            new TransferHistory(store).Append(Enumerable.Range(batch * 200, 200).Select(Row).ToList()))));
        var saved = history.Load();
        Check(saved.Count == TransferHistory.Limit && saved.SequenceEqual(Enumerable.Range(100, 500).Reverse().Select(Row)),
            "Concurrent history writers retain the newest 500 entries in time order");
        var path = Path.Combine(store.DirectoryPath, "transfer-history.json");
        File.WriteAllText(path, "{");
        try { history.Append([Row(600)]); throw new Exception("Expected corrupt history warning"); }
        catch (IOException) { Check(File.ReadAllText(path) == "{", "Unreadable history is preserved on append"); }
    }

    private static async Task CheckCollisionDecisionsAsync(DirectoryInfo root)
    {
        var from = root.CreateSubdirectory("ask-source");
        var to = root.CreateSubdirectory("ask-target");
        var data = from.CreateSubdirectory("bundle");
        var existing = to.CreateSubdirectory("bundle");
        File.WriteAllText(Path.Combine(data.FullName, "same.txt"), "new");
        File.WriteAllText(Path.Combine(data.FullName, "other.txt"), "other");
        var contested = Path.Combine(existing.FullName, "same.txt");
        File.WriteAllText(contested, "old");
        var fs = new FileSystem();
        var plan = new TransferPlan(Guid.NewGuid(), new(null, "source", from.FullName), new(null, "target", to.FullName),
            (await fs.FindAsync(data.FullName, default))!, CollisionRule.Ask);
        var engine = new TransferEngine(new SshTransport(new StateStore(), _ => false));
        var prompts = new List<string>();
        var ignore = new Callback<TransferProgress>(_ => { });
        var merged = await engine.RunAsync(plan, null, null, ignore, default, ask: (conflict, _) =>
        {
            prompts.Add(conflict.Target.Name);
            return Task.FromResult(conflict.Source.Directory ? CollisionRule.Replace : CollisionRule.Skip);
        });
        Check(prompts.SequenceEqual(["bundle", "same.txt"]) && merged.Copied == 1 && merged.Skipped == 1 &&
            File.ReadAllText(contested) == "old", "Merging directories asks separately before replacing a nested file");

        var entry = (await fs.FindAsync(Path.Combine(data.FullName, "other.txt"), default))!;
        var race = plan with { Entry = entry, Source = plan.Source with { Directory = data.FullName } };
        var arrived = Path.Combine(to.FullName, entry.Name);
        var report = new Callback<TransferProgress>(p => { if (p.Current == entry.Name) File.WriteAllText(arrived, "arrived during copy"); });
        var asked = 0;
        var history = new List<TransferHistoryEntry>();
        var late = await engine.RunAsync(race, null, null, report, default, ask: (_, _) =>
        { asked++; return Task.FromResult(CollisionRule.Skip); }, record: history.Add);
        Check(history.Single().Action == "跳过" && history[0].Target.EndsWith(arrived), "History records late collision decisions");
        Check(asked == 1 && late.Skipped == 1 && late.Failed == 0 && File.ReadAllText(arrived) == "arrived during copy" &&
            to.GetFiles().Length == 1, "A name created during transfer is presented for a decision and skipping cleans the staged file");

        var self = race with { Target = race.Source };
        var noReplace = false;
        var same = await engine.RunAsync(self, null, null, ignore, default, ask: (c, _) =>
        { noReplace = !c.CanReplace; return Task.FromResult(CollisionRule.Skip); });
        Check(noReplace && same.Skipped == 1, "A copy into its own folder cannot replace the source file");
    }

    private static void Configuration(string folder)
    {
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", folder);
        var settings = Path.Combine(folder, "settings.json");
        var trust = Path.Combine(folder, "known-hosts.json");
        File.WriteAllText(settings, """{"Hosts":[{"Name":"fixture","Host":"test.example"}]}""");
        File.WriteAllText(trust, "{");
        var first = new StateStore();
        first.Save();
        Check(first.Settings.Hosts.Single().Name == "fixture" && first.TrustError is not null &&
            File.ReadAllText(trust + ".corrupt") == "{", "Damaged trust file preserves connection profiles and evidence");
        try
        {
            first.RememberFingerprint("example:22", "fixture");
            throw new InvalidOperationException("Damaged trust file was writable");
        }
        catch (IOException) { }
        File.WriteAllText(trust, """{"example:22":"trusted"}""");
        File.WriteAllText(settings, "{");
        var second = new StateStore();
        try
        {
            second.Save();
            throw new InvalidOperationException("Damaged settings were overwritten");
        }
        catch (IOException) { }
        Check(second.Fingerprint("example:22") == "trusted" && File.ReadAllText(settings) == "{",
            "Damaged settings preserve the fingerprint store and the original settings file");
    }

    private static async Task RetryDirectoryAsync(DirectoryInfo root)
    {
        var source = root.CreateSubdirectory("source");
        var bundle = source.CreateSubdirectory("bundle");
        var target = root.CreateSubdirectory("target");
        target.CreateSubdirectory("bundle");
        var busy = Path.Combine(bundle.FullName, "busy.txt");
        File.WriteAllText(busy, "second");
        File.WriteAllText(Path.Combine(bundle.FullName, "ready.txt"), "first");
        var store = new StateStore();
        var engine = new TransferEngine(new SshTransport(store, _ => false));
        var entry = (await new FileSystem().FindAsync(bundle.FullName, default))!;
        var plan = new TransferPlan(Guid.NewGuid(), new(null, "source", source.FullName),
            new(null, "target", target.FullName), entry, CollisionRule.KeepBoth);
        var job = new TransferJob(plan);
        var report = new Callback<TransferProgress>(_ => { });
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var first = await engine.RunAsync(plan, null, null, report, default, receipts: job.Receipts);
            Check(first.Copied == 1 && first.Failed == 1, "A locked file yields a partial transfer");
        }
        var record = new TransferRecord(plan, "部分完成", "", DateTimeOffset.Now, new(job.Receipts));
        var restored = JsonSerializer.Deserialize<TransferRecord>(JsonSerializer.Serialize(record))!;
        job = new(restored.Plan) { Receipts = new(restored.Receipts!) };
        var saved = Path.Combine(target.FullName, "bundle (2)", "ready.txt");
        using (File.Open(saved, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var retry = await engine.RunAsync(plan, null, null, report, default, receipts: job.Receipts);
            Check(retry.Failed == 0 && retry.Details.Contains("已核对") &&
                File.ReadAllText(Path.Combine(target.FullName, "bundle (2)", "busy.txt")) == "second" &&
                target.GetDirectories().Length == 2, "Restored retry fills the allocated directory and reuses completed files");
        }
        File.WriteAllText(saved, "edited outside the app");
        var changed = await engine.RunAsync(plan, null, null, report, default, receipts: job.Receipts);
        Check(changed.Failed == 0 && File.ReadAllText(saved) == "edited outside the app" &&
            File.ReadAllText(Path.Combine(target.FullName, "bundle (2)", "ready (2).txt")) == "first",
            "An externally changed destination still follows the selected conflict rule");
    }

    private static async Task DeleteAsync(DirectoryInfo root)
    {
        var fs = new FileSystem();
        var folder = root.CreateSubdirectory("delete-check");
        var entry = (await fs.FindAsync(folder.FullName, default))!;
        folder.Delete();
        File.WriteAllText(folder.FullName, "replacement");
        try
        {
            await fs.DeleteAsync(entry, default);
            throw new InvalidOperationException("A stale selection was accepted");
        }
        catch (IOException) { }
        Check(File.ReadAllText(folder.FullName) == "replacement", "Changed entry type stops deletion");
        var tree = root.CreateSubdirectory("ordinary-tree");
        File.WriteAllText(Path.Combine(tree.CreateSubdirectory("child").FullName, "test"), "test");
        await fs.DeleteAsync((await fs.FindAsync(tree.FullName, default))!, default);
        Check(!Directory.Exists(tree.FullName), "Ordinary recursive deletion still works");
    }
}
