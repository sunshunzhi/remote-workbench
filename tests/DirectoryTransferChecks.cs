using System.IO;
using RemoteWorkbench.Services;

internal static class DirectoryTransferChecks
{
    public static async Task RunAsync(string lab, FileSystem remote, TransferEngine engine, ConnectionAccess access,
        TransferEndpoint source, TransferEndpoint target, CancellationToken ct)
    {
        var host = new DirectoryInfo(Path.Combine(lab, source.HostLabel));
        var tree = host.CreateSubdirectory("mixed-tree");
        var denied = tree.CreateSubdirectory("denied");
        File.WriteAllText(Path.Combine(denied.FullName, "恢复.txt"), "after retry");
        var readable = tree.CreateSubdirectory("readable");
        File.WriteAllText(Path.Combine(readable.FullName, "正常.txt"), "complete");
        File.WriteAllBytes(Path.Combine(tree.FullName, "updates.pipe"), new byte[1024]);
        var output = Directory.CreateDirectory(Path.Combine(target.Directory, "mixed-download"));
        output.CreateSubdirectory(tree.Name);
        var destination = Path.Combine(output.FullName, "mixed-tree (2)");
        var marker = Path.Combine(lab, "attempted-special-open");

        async Task<TransferJob> JobAsync(string path) => new(new TransferPlan(Guid.NewGuid(), source,
            target with { Directory = output.FullName }, (await remote.FindAsync(path, ct))!, CollisionRule.KeepBoth));
        var noProgress = new Callback<TransferProgress>(_ => { });
        Task<TransferResult> Run(TransferJob job, IProgress<TransferProgress>? progress = null) =>
            engine.RunAsync(job.Plan, access, null, progress ?? noProgress, ct, receipts: job.Receipts);

        var job = await JobAsync("/mixed-tree");
        var reports = new List<TransferProgress>();
        var first = await Run(job, new Callback<TransferProgress>(reports.Add));
        LocalChecks.Check(reports[0] is { ScanCount: 1, Percent: 0 } && reports[0].Current == "/mixed-tree" &&
            reports.Any(p => p.Current == "扫描完成 · 共 5 项" && p.ScanCount is null) &&
            reports[^1] is { ScanCount: null, Percent: 100 }, "Directory scanning reports discovered entries before byte progress");
        LocalChecks.Check(first.Copied == 1 && first.Failed == 1 && first.Skipped == 1 &&
            File.ReadAllText(Path.Combine(destination, "readable", "正常.txt")) == "complete" &&
            !Directory.Exists(Path.Combine(destination, "denied")) && first.Details.Contains("失败  mixed-tree/denied"),
            "An unreadable SFTP subtree reports its path while its readable sibling is copied");
        LocalChecks.Check(first.Details.Contains("跳过  mixed-tree/updates.pipe  特殊文件") &&
            !File.Exists(Path.Combine(destination, "updates.pipe")) && !File.Exists(marker) &&
            reports.Any(p => p.Current.EndsWith("正常.txt") && p.Percent == 100),
            "A FIFO is skipped without opening it or counting its bytes toward progress");

        var deniedRoot = await Run(await JobAsync("/mixed-tree/denied"));
        LocalChecks.Check(deniedRoot.Failed == 1 && deniedRoot.Copied == 0 && !Directory.Exists(Path.Combine(output.FullName, "denied")),
            "Selecting an unreadable directory reports a failure without creating an empty destination");
        var pipe = await Run(await JobAsync("/mixed-tree/updates.pipe"));
        LocalChecks.Check(pipe.Skipped == 1 && pipe.Copied == 0 && pipe.Failed == 0 && !File.Exists(marker),
            "A directly submitted FIFO is skipped by the transfer engine");

        File.WriteAllText(Path.Combine(lab, "allow-mixed-list"), "");
        var retry = await Run(job);
        LocalChecks.Check(retry.Copied == 2 && retry.Skipped == 1 && retry.Failed == 0 &&
            retry.Details.Contains("已核对  mixed-tree/readable/正常.txt") &&
            File.ReadAllText(Path.Combine(destination, "denied", "恢复.txt")) == "after retry" &&
            !Directory.Exists(Path.Combine(output.FullName, "mixed-tree (3)")),
            "Restoring access and retrying fills the allocated directory and reuses verified siblings");

        var changed = host.CreateSubdirectory("changed-tree");
        File.WriteAllText(Path.Combine(changed.FullName, "was-regular.txt"), "");
        var raced = await Run(await JobAsync("/changed-tree"));
        LocalChecks.Check(raced.Failed == 1 && raced.Copied == 0 && raced.Details.Contains("changed-tree/was-regular.txt") &&
            !File.Exists(marker) && !Directory.EnumerateFileSystemEntries(Path.Combine(output.FullName, "changed-tree")).Any(),
            "A file reported as regular during scanning and as a FIFO before copying is never opened");
    }
}
