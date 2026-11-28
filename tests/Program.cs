using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Renci.SshNet;
using RemoteWorkbench.Services;

if (args.Length == 0)
{
    await LocalChecks.RunAsync();
    return;
}
if (args is ["--command-ui", var uiFolder])
{
    await CommandUiChecks.RunAsync(uiFolder);
    return;
}
var root = Path.GetFullPath(args.Single());
var lab = Path.Combine(root, "lab");
var accessA = ReadHost("web-01");
var accessB = ReadHost("db-01", key: true);
var fixtures = JsonSerializer.Deserialize<Dictionary<string, LabHost>>(File.ReadAllText(Path.Combine(lab, "lab-info.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var testData = Path.Combine(root, "core-data");
Directory.CreateDirectory(testData);
Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", testData);
var store = new StateStore();
var confirmed = 0;
var transport = new SshTransport(store, identity =>
{
    Interlocked.Increment(ref confirmed);
    return fixtures[identity.Profile.Name].Fingerprint == identity.Fingerprint;
});
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = timeout.Token;

using var shellA = await transport.OpenShellConnectionAsync(accessA, ct);
using var shellB = await transport.OpenShellConnectionAsync(accessB, ct);
using var ptyA = shellA.CreateShellStream("xterm-256color", 90, 25, 0, 0, 16384);
using var ptyB = shellB.CreateShellStream("xterm-256color", 90, 25, 0, 0, 16384);
ptyA.ChangeWindowSize(105, 40, 0, 0);
ptyA.WriteLine("echo session-a-test");
ptyB.WriteLine("echo session-b-test");
var aEcho = ptyA.Expect(System.Text.RegularExpressions.Regex.Escape("session-a-test"), TimeSpan.FromSeconds(5));
var bEcho = ptyB.Expect(System.Text.RegularExpressions.Regex.Escape("session-b-test"), TimeSpan.FromSeconds(5));
Ensure(aEcho?.Contains("web-01") == true && bEcho?.Contains("db-01") == true, "Two independent PTY sessions with password and encrypted private key");
Ensure(confirmed == 2, "Confirmed both server fingerprints on first use");

var local = Path.Combine(lab, "local");
Directory.CreateDirectory(local);
var localPath = Path.Combine(local, "跨服务器测试.bin");
await File.WriteAllBytesAsync(localPath, RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 177), ct);
var wholeSecond = new DateTime(2024, 3, 12, 8, 45, 21, DateTimeKind.Utc);
File.SetLastWriteTimeUtc(localPath, wholeSecond.AddMilliseconds(789));
File.WriteAllBytes(Path.Combine(local, "空文件.txt"), []);
var source = new FileSystem();
var sample = (await source.FindAsync(localPath, ct))!;
var xfer = new TransferEngine(transport);
var ignore = new Callback<TransferProgress>(_ => { });
var localEndpoint = new TransferEndpoint(null, "本地", local);
var aEndpoint = new TransferEndpoint(accessA.Profile.Id, "web-01", "/");
var bEndpoint = new TransferEndpoint(accessB.Profile.Id, "db-01", "/");
var up = new TransferPlan(Guid.NewGuid(), localEndpoint, aEndpoint, sample, CollisionRule.KeepBoth);
var uploaded = await xfer.RunAsync(up, null, accessA, ignore, ct);
Ensure(uploaded.Copied == 1 && uploaded.Failed == 0, "Local to SFTP: " + uploaded.Details);
using var sfA = await transport.OpenFilesAsync(accessA, ct);
var fsA = new FileSystem(sfA);
await fsA.CreateDirectoryAsync("/drafts", ct);
await PreviewChecks.NewTextFileAsync(fsA, "/drafts", ct);
var racingDraft = TextFileEdit.CreateDraft(fsA, "/drafts/raced-at-rename.txt");
try { await racingDraft.SaveAsync("my draft", ct); throw new Exception("Expected exclusive SFTP rename to fail"); }
catch (EditConflictException)
{
    Ensure((await TextFileEdit.OpenAsync(fsA, "/drafts/raced-at-rename.txt", ct)).Text == "other writer" &&
        !(await fsA.ListAsync("/drafts", ct)).Any(f => f.Name.EndsWith(".part")),
        "A file created during the final SFTP rename survives and the draft can be compared");
}
var configPath = Path.Combine(lab, "web-01", "编辑.conf");
File.WriteAllText(configPath, "name=旧\n");
var editor = (await FilePreview.ReadAsync(fsA, (await fsA.FindAsync("/编辑.conf", ct))!, ct, allowEdit: true)).Editor!;
await editor.SaveAsync("name=新\r\n", ct);
Ensure(File.ReadAllText(configPath) == "name=新\n", "SFTP editor saves the full Unicode file with original line endings");
File.WriteAllText(configPath, "name=外\n");
try { await editor.SaveAsync("new", ct); throw new Exception("Expected SFTP edit conflict"); }
catch (IOException) { Ensure(File.ReadAllText(configPath) == "name=外\n", "SFTP editor preserves a concurrent update"); }
var refusePath = Path.Combine(lab, "web-01", "reject-save.conf");
File.WriteAllText(refusePath, "original");
var refused = await TextFileEdit.OpenAsync(fsA, "/reject-save.conf", ct);
try { await refused.SaveAsync("changed", ct); throw new Exception("Expected rename rejection"); }
catch (Renci.SshNet.Common.SftpPermissionDeniedException)
{
    Ensure(File.ReadAllText(refusePath) == "original" &&
        !Directory.EnumerateFiles(Path.GetDirectoryName(refusePath)!, ".remote-workbench-*").Any(),
        "Standard SFTP restores the original and cleans staging files after rename rejection");
}
var remoteLogPath = Path.Combine(lab, "web-01", "preview.log");
File.WriteAllLines(remoteLogPath, Enumerable.Range(1, 20000).Select(i => $"记录 {i:D5}"));
var logEntry = (await fsA.FindAsync("/preview.log", ct))!;
var preview = await FilePreview.ReadAsync(fsA, logEntry, ct);
var previewLines = preview.Text!.Split(Environment.NewLine);
Ensure(preview.Tail && previewLines.Length == 300 && previewLines[0] == "记录 19701" && previewLines[^1] == "记录 20000",
    "SFTP previews the tail of a large Unicode log");
File.Copy(remoteLogPath, Path.Combine(lab, "web-01", "no-seek.log"));
var sequentialPreview = await FilePreview.ReadAsync(fsA, (await fsA.FindAsync("/no-seek.log", ct))!, ct);
Ensure(!sequentialPreview.Tail && sequentialPreview.Text!.StartsWith("记录 00001") &&
    !sequentialPreview.Text.Contains("记录 20000") && sequentialPreview.Description.Contains("开头"),
    "SFTP without seek support shows a bounded head preview and explains the fallback");
var itemA = (await fsA.FindAsync("/" + sample.Name, ct))!;
Ensure(itemA.Modified == wholeSecond && uploaded.TimeWarnings == 0 &&
    !ComparedEntry.Compare([sample], [itemA], true).Single().Different, "Upload preserves UTC mtime at SFTP precision for directory comparison");
Directory.CreateDirectory(Path.Combine(lab, "web-01", "deny-time"));
var refusedTime = up with { Target = aEndpoint with { Directory = "/deny-time" } };
var warningRows = new List<TransferHistoryEntry>();
var warningJob = new TransferJob(refusedTime);
var denied = await xfer.RunAsync(refusedTime, null, accessA, ignore, ct, receipts: warningJob.Receipts, record: warningRows.Add);
var deniedPath = Path.Combine(lab, "web-01", "deny-time", sample.Name);
Ensure(denied.Copied == 1 && denied.Failed == 0 && denied.TimeWarnings == 1 && Hash(deniedPath) == Hash(localPath) &&
    warningRows.Single().Detail!.Contains("修改时间") && warningJob.Receipts[sample.Name].TargetModified == (await fsA.FindAsync("/deny-time/" + sample.Name, ct))!.Modified,
    "Refused SFTP timestamps preserve copied bytes and record a warning and the actual timestamp");
var across = new TransferPlan(Guid.NewGuid(), aEndpoint, bEndpoint, itemA, CollisionRule.Skip);
var copied = await xfer.RunAsync(across, accessA, accessB, ignore, ct);
Ensure(copied.Copied == 1 && copied.Failed == 0, "SFTP A to SFTP B: " + copied.Details);
var listingLog = Path.Combine(lab, "web-01.listings");
var listingsBefore = File.Exists(listingLog) ? File.ReadAllLines(listingLog).Length : 0;
Ensure(await fsA.FindAsync("/" + sample.Name, ct) is { Link: false } &&
    await fsA.FindAsync("/missing-test.txt", ct) is null, "Single-path lookup for existing and missing files");
Ensure((File.Exists(listingLog) ? File.ReadAllLines(listingLog).Length : 0) == listingsBefore,
    "Ordinary metadata checks issue no directory listings");
Ensure((await fsA.FindAsync("/test-alias", ct)) is { Link: true, Name: "test-alias" },
    "A canonicalized remote link retains its own type and name");
var pathB = Path.Combine(lab, "db-01", sample.Name);
Ensure(Hash(localPath) == Hash(pathB), "Cross-server SHA-256 and Unicode filename");
var skip = await xfer.RunAsync(across, accessA, accessB, ignore, ct);
Ensure(skip.Skipped == 1 && Hash(localPath) == Hash(pathB), "Conflict skip preserves destination");

var before = Hash(pathB);
using (var cancellation = new CancellationTokenSource())
{
    try
    {
        var cancelling = new Callback<TransferProgress>(_ => cancellation.Cancel());
        var replace = across with { Collision = CollisionRule.Replace };
        await xfer.RunAsync(replace, accessA, accessB, cancelling, cancellation.Token);
        throw new Exception("Expected cancelled copy");
    }
    catch (OperationCanceledException) { }
}
Ensure(before == Hash(pathB), "Cancelling an overwrite preserves the original target");
Ensure(!Directory.GetFiles(Path.GetDirectoryName(pathB)!, "*.part").Any(), "Cancelled temporary file cleaned up");

var nested = Path.Combine(local, "目录");
Directory.CreateDirectory(nested);
File.WriteAllText(Path.Combine(nested, "可读.txt"), "中文");
File.WriteAllBytes(Path.Combine(nested, "零字节.txt"), []);
var tree = (await source.FindAsync(nested, ct))!;
var directoryUpload = new TransferPlan(Guid.NewGuid(), localEndpoint, aEndpoint, tree, CollisionRule.KeepBoth);
var resultTree = await xfer.RunAsync(directoryUpload, null, accessA, ignore, ct);
Ensure(resultTree.Copied == 2 && File.Exists(Path.Combine(lab, "web-01", "目录", "零字节.txt")), "Recursive copy and zero-byte file: " + resultTree.Details);
using var sfB = await transport.OpenFilesAsync(accessB, ct);
var atomicPath = Path.Combine(lab, "db-01", "atomic.conf");
File.WriteAllText(atomicPath, "old");
var atomicEdit = await TextFileEdit.OpenAsync(new FileSystem(sfB), "/atomic.conf", ct);
await atomicEdit.SaveAsync("new", ct);
Ensure(File.ReadAllText(atomicPath) == "new", "SFTP editor saves on a server advertising POSIX atomic rename");
var itemB = (await new FileSystem(sfB).FindAsync("/" + sample.Name, ct))!;
Ensure(copied.TimeWarnings == 0 && itemB.Modified == itemA.Modified, "Cross-server copy retains the source timestamp");
var downDir = Path.Combine(local, "download");
Directory.CreateDirectory(downDir);
var downloaded = await xfer.RunAsync(new(Guid.NewGuid(), bEndpoint, localEndpoint with { Directory = downDir }, itemB, CollisionRule.Skip), accessB, null, ignore, ct);
Ensure(downloaded.Copied == 1 && Hash(Path.Combine(downDir, itemB.Name)) == before, "Download and SHA-256 verification");
Ensure(downloaded.TimeWarnings == 0 && File.GetLastWriteTimeUtc(Path.Combine(downDir, itemB.Name)) == wholeSecond,
    "Download retains the remote timestamp on the local file");

await CheckOverwriteAsync(aEndpoint, accessA, "/", "same.txt", "replace");
await CheckOverwriteAsync(bEndpoint, accessB, "/", "same.txt", "replace");
await CheckOverwriteAsync(aEndpoint, accessA, "/", "reject-save.conf", "reject");
await CheckOverwriteAsync(bEndpoint, accessB, "/", "deny-atomic.txt", "reject");
await CheckOverwriteAsync(aEndpoint, accessA, "/", "changed.txt", "changed");
await CheckOverwriteAsync(bEndpoint, accessB, "/", "changed.txt", "changed");
await CheckOverwriteAsync(aEndpoint, accessA, "/concurrent", "same.txt", "race");
await CheckOverwriteAsync(aEndpoint, accessA, "/retain-backup", "same.txt", "retain");
await DirectoryTransferChecks.RunAsync(lab, fsA, xfer, accessA, aEndpoint, localEndpoint, ct);
await ResumeChecks.RemoteAsync(lab, fsA, xfer, accessA, aEndpoint, accessB, bEndpoint, localEndpoint, ct);

using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
{
    var found = new TaskCompletionSource<MetricFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
    var monitor = new LinuxMonitor(transport, accessA, () => 2);
    var task = monitor.RunAsync(update =>
    {
        if (update.Frame is { Cpu: not null, MemoryPercent: not null, Uptime: not null } frame &&
            frame.Disks.Count > 0 && frame.Networks.Any(x => x.ReceiveRate > 0)) found.TrySetResult(frame);
    }, stop.Token);
    var metrics = await found.Task.WaitAsync(TimeSpan.FromSeconds(12), ct);
    Ensure(metrics.Hostname == "web-01" && metrics.Cores == 2 && metrics.Load == "0.24 / 0.16 / 0.12", "CPU, memory, disk, network and uptime via SSH");
    stop.Cancel();
    await task;
    var trace = Path.Combine(lab, "web-01.samples");
    var n = File.ReadAllLines(trace).Length;
    await Task.Delay(2300, ct);
    Ensure(File.ReadAllLines(trace).Length == n, "Monitoring sends no new requests after stop");
}

var restricted = accessA with { Profile = accessA.Profile with { Username = "restricted" } };
using (var filesOnly = await transport.OpenFilesAsync(restricted, ct))
    Ensure(await new FileSystem(filesOnly).FindAsync("/" + sample.Name, ct) is not null, "Restricted SFTP account can browse");
using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
{
    var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var watch = new LinuxMonitor(transport, restricted, () => 2);
    var run = watch.RunAsync(value => { if (value.Failed && value.Frame is null) found.TrySetResult(); }, stop.Token);
    await found.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    stop.Cancel();
    await run;
    Ensure(true, "Restricted SFTP account cannot collect metrics");
}

var protectedHost = accessA.Profile.WithSecret(accessA.Secret);
Ensure(protectedHost.SavedSecret() == accessA.Secret && !JsonSerializer.Serialize(protectedHost).Contains(accessA.Secret), "Windows DPAPI credential round-trip");

var mismatchDir = Path.Combine(root, "mismatch-data");
Directory.CreateDirectory(Path.Combine(lab, "web-01", "工作区目录"));
await WindowChecks.OnDispatcherAsync(() => WorkspaceChecks.RemoteAsync(accessA, fixtures["web-01"].Fingerprint, root, "/工作区目录"));
Directory.CreateDirectory(mismatchDir);
Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", mismatchDir);
var mismatch = new StateStore();
mismatch.RememberFingerprint(accessA.Profile.TrustKey, "SHA256:deliberately-wrong-fixture-key");
try
{
    using var unexpected = await new SshTransport(mismatch, _ => throw new Exception("Changed key must never prompt to bypass verification"))
        .OpenFilesAsync(accessA, ct);
    throw new Exception("Changed key was accepted");
}
catch (HostKeyRejectedException) { Ensure(true, "Changed fingerprint blocks the connection"); }

async Task CheckOverwriteAsync(TransferEndpoint target, ConnectionAccess access, string directory, string name, string scenario)
{
    var folder = Directory.CreateDirectory(Path.Combine(lab, target.HostLabel, directory.Trim('/')));
    var destination = Path.Combine(folder.FullName, name);
    var upload = Path.Combine(local, name);
    File.WriteAllText(destination, "original");
    File.WriteAllText(upload, "替换后的完整内容");
    var entry = (await source.FindAsync(upload, ct))!;
    var plan = new TransferPlan(Guid.NewGuid(), localEndpoint, target with { Directory = directory }, entry,
        scenario == "replace" ? CollisionRule.Ask : CollisionRule.Replace);
    var job = new TransferJob(plan);
    var progress = scenario == "changed" ? new Callback<TransferProgress>(p =>
    {
        if (p.Current == name) File.WriteAllText(destination, "updated during transfer");
    }) : ignore;
    var prompts = 0;
    var result = await xfer.RunAsync(plan, null, access, progress, ct, receipts: job.Receipts, ask: (conflict, _) =>
    {
        if (!conflict.CanReplace || conflict.Target.Name != name || File.ReadAllText(destination) != "original")
            throw new InvalidOperationException("Invalid conflict before SFTP overwrite");
        prompts++;
        return Task.FromResult(CollisionRule.Replace);
    });
    var backups = folder.GetFiles(".remote-workbench-*.original");
    var clean = backups.Length == 0 && folder.GetFiles(".remote-workbench-*.part").Length == 0;
    switch (scenario)
    {
        case "replace":
            Ensure(prompts == 1, $"SFTP overwrite on {target.HostLabel} asks once before changing the target");
            Ensure(result.Copied == 1 && result.Failed == 0 && result.Warnings == 0 && clean && Hash(destination) == Hash(upload),
                $"Overwrite on {target.HostLabel} installs the complete file and cleans staging");
            break;
        case "reject":
            Ensure(result.Failed == 1 && result.Copied == 0 && clean && File.ReadAllText(destination) == "original",
                $"Rejected overwrite on {target.HostLabel} preserves the original and cleans staging");
            break;
        case "race":
            Ensure(result.Failed == 1 && result.Copied == 0 && File.ReadAllText(destination) == "other writer" &&
                File.ReadAllText(backups.Single().FullName) == "original" && result.Details.Contains(directory + "/" + backups[0].Name),
                "Rollback preserves a competing file and reports the recoverable original");
            break;
        case "changed":
            Ensure(result.Failed == 1 && result.Copied == 0 && clean && File.ReadAllText(destination) == "updated during transfer",
                $"Overwrite on {target.HostLabel} detects a destination changed while the upload was staged");
            break;
        case "retain":
            Ensure(result.Copied == 1 && result.Failed == 0 && result.Warnings == 1 && Hash(destination) == Hash(upload) &&
                File.ReadAllText(backups.Single().FullName) == "original" && result.Details.Contains(directory + "/" + backups[0].Name),
                "Failed backup cleanup reports the path and keeps the transfer successful");
            var retry = await xfer.RunAsync(plan, null, access, ignore, ct, receipts: job.Receipts);
            Ensure(retry.Warnings == 1 && retry.Details.Contains(backups[0].Name) && folder.GetFiles("*.original").Length == 1,
                "Retry verifies a completed file and retains its backup warning");
            break;
        default:
            throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown overwrite test case");
    }
}

ConnectionAccess ReadHost(string name, bool key = false)
{
    var data = JsonSerializer.Deserialize<Dictionary<string, LabHost>>(File.ReadAllText(Path.Combine(lab, "lab-info.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    return new(new()
    {
        Name = name, Host = "127.0.0.1", Port = data[name].Port, Username = "tester", StartPath = "/",
        Authentication = key ? AuthenticationKind.PrivateKey : AuthenticationKind.Password,
        KeyPath = key ? Path.Combine(lab, "client.pem") : ""
    }, "fixture-password");
}

static void Ensure(bool state, string result)
{
    if (!state) throw new InvalidOperationException("FAILED: " + result);
    Console.WriteLine("PASS: " + result);
}
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

internal sealed record LabHost(int Port, string Fingerprint);
internal sealed class Callback<T>(Action<T> action) : IProgress<T>
{
    public void Report(T value) => action(value);
}

