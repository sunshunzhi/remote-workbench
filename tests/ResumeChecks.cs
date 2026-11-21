using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using RemoteWorkbench.Services;

internal static class ResumeChecks
{
    public static async Task RemoteAsync(string lab, FileSystem remote, TransferEngine engine, ConnectionAccess access,
        TransferEndpoint server, ConnectionAccess secondAccess, TransferEndpoint secondServer, TransferEndpoint local, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(lab, server.HostLabel, "resume"));
        var output = Directory.CreateDirectory(Path.Combine(local.Directory, "resume"));
        var payload = RandomNumberGenerator.GetBytes(4 * 1024 * 1024 + 157);
        var progress = new Callback<TransferProgress>(_ => { });
        foreach (var name in new[] { "upload.bin", "download.bin", "across.bin", "stream.bin" })
        {
            var download = name != "upload.bin";
            var across = name == "across.bin";
            var srcFile = Path.Combine(download ? dir.FullName : output.FullName, name);
            var destinationFolder = across ? Directory.CreateDirectory(Path.Combine(lab, secondServer.HostLabel, "resume")) :
                download ? output : dir;
            var destFile = Path.Combine(destinationFolder.FullName, name);
            File.WriteAllBytes(srcFile, payload);
            File.WriteAllText(destFile, "original");
            var endpoint = server with { Directory = "/resume" };
            var onDisk = local with { Directory = output.FullName };
            var entry = download ? await remote.FindAsync("/resume/" + name, ct) : await new FileSystem().FindAsync(srcFile, ct);
            var dest = across ? secondServer with { Directory = "/resume" } : download ? onDisk : endpoint;
            var plan = new TransferPlan(Guid.NewGuid(), download ? endpoint : onDisk, dest, entry!, CollisionRule.Replace);
            var job = new TransferJob(plan);
            Task<TransferResult> Run(TransferJob j) => engine.RunAsync(j.Plan, download ? access : null, across ? secondAccess : download ? null : access,
                progress, ct, receipts: j.Receipts, partials: j.Partials);
            File.WriteAllText(Path.Combine(lab, download ? "cut-read" : "cut-write"), "");
            try
            {
                var interrupted = await Run(job);
                if (interrupted.Failed != 1) throw new InvalidOperationException("Expected a failed file after disconnect");
            }
            catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or IOException or System.Net.Sockets.SocketException) { }
            var part = job.Partials.Values.Single();
            LocalChecks.Check(part.Bytes > 0 && part.Bytes < payload.Length && File.ReadAllText(destFile) == "original",
                $"Disconnected {name} keeps confirmed bytes and the original destination");
            var record = new TransferRecord(plan, "待重试", "", DateTimeOffset.Now, null, new(job.Partials));
            var restored = JsonSerializer.Deserialize<TransferRecord>(JsonSerializer.Serialize(record))!;
            var next = new TransferJob(restored.Plan) { Partials = new(restored.Partials!) };
            var result = await Run(next);
            var shouldResume = name != "stream.bin";
            LocalChecks.Check(result.Copied == 1 && result.Details.Contains("续传") == shouldResume && File.ReadAllBytes(destFile).SequenceEqual(payload) &&
                next.Partials.IsEmpty && !Directory.EnumerateFiles(Path.GetDirectoryName(destFile)!, "*.part").Any(),
                shouldResume ? $"Restored {name} resumes at the checkpoint and produces the complete file" :
                "A non-seekable SFTP source restarts cleanly and produces the complete file");
        }
    }

    public static async Task LocalAsync(DirectoryInfo root)
    {
        var source = root.CreateSubdirectory("resume-source");
        var target = root.CreateSubdirectory("resume-target");
        var file = Path.Combine(source.FullName, "large.bin");
        var data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 47);
        File.WriteAllBytes(file, data);
        var fs = new FileSystem();
        var plan = new TransferPlan(Guid.NewGuid(), new(null, "source", source.FullName), new(null, "target", target.FullName),
            (await fs.FindAsync(file, default))!, CollisionRule.Replace);
        var engine = new TransferEngine(new SshTransport(new StateStore(), _ => false));
        var job = new TransferJob(plan);
        var ignore = new Callback<TransferProgress>(_ => { });
        async Task Interrupt()
        {
            using var cancel = new CancellationTokenSource();
            try
            {
                await engine.RunAsync(plan, null, null, new Callback<TransferProgress>(_ => cancel.Cancel()), cancel.Token,
                    partials: job.Partials, keepPartialOnCancel: () => true);
                throw new InvalidOperationException("Expected interruption");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        await Interrupt();
        var savedTime = File.GetLastWriteTimeUtc(file);
        data[0] ^= 255;
        File.WriteAllBytes(file, data);
        File.SetLastWriteTimeUtc(file, savedTime);
        var sameStamp = await engine.RunAsync(plan, null, null, ignore, default, partials: job.Partials);
        LocalChecks.Check(sameStamp.Copied == 1 && !sameStamp.Details.Contains("续传") &&
            File.ReadAllBytes(Path.Combine(target.FullName, "large.bin")).SequenceEqual(data),
            "Local source prefix changes with identical metadata trigger a fresh copy");
        await Interrupt();
        var temp = target.GetFiles("*.part").Single();
        using (var change = temp.Open(FileMode.Open, FileAccess.ReadWrite)) { var first = change.ReadByte(); change.Position = 0; change.WriteByte((byte)(first ^ 255)); }
        var retry = await engine.RunAsync(job.Plan, null, null, ignore, default, partials: job.Partials);
        LocalChecks.Check(retry.Copied == 1 && !retry.Details.Contains("续传") && job.Partials.IsEmpty &&
            File.ReadAllBytes(Path.Combine(target.FullName, "large.bin")).SequenceEqual(data),
            "A modified partial fails prefix verification and is recopied from the beginning");
        await Interrupt();
        File.WriteAllText(Path.Combine(target.FullName, "large.bin"), "changed target");
        var changed = await engine.RunAsync(job.Plan, null, null, ignore, default, partials: job.Partials);
        await engine.CleanPartialsAsync(job, null, default);
        LocalChecks.Check(changed.Failed == 1 && File.ReadAllText(Path.Combine(target.FullName, "large.bin")) == "changed target" &&
            job.Partials.IsEmpty && target.GetFiles("*.part").Length == 0, "Changed overwrite targets survive retries and discarded partials are cleaned");
    }
}
