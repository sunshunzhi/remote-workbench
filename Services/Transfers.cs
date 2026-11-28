namespace RemoteWorkbench.Services;

public enum CollisionRule { Skip, Replace, KeepBoth, Ask }

public sealed record TransferConflict(FileEntry Source, FileEntry Target, bool CanReplace);

internal sealed class BatchCollisionChoices
{
    private CollisionRule? _file;
    private CollisionRule? _directory;

    public CollisionRule? Find(TransferConflict conflict) =>
        conflict.CanReplace ? (conflict.Source.Directory ? _directory : _file) : null;

    public void Remember(TransferConflict conflict, CollisionRule rule)
    {
        if (!conflict.CanReplace) return;
        if (conflict.Source.Directory) _directory = rule;
        else _file = rule;
    }
}

public sealed record TransferEndpoint(Guid? HostId, string HostLabel, string Directory, string? Identity = null, string? SessionKey = null)
{
    internal bool SharesFileSystem(TransferEndpoint other) => Identity is not null && other.Identity is not null
        ? Identity == other.Identity : HostId == other.HostId;
}

public sealed record TransferPlan(Guid Id, TransferEndpoint Source, TransferEndpoint Target, FileEntry Entry, CollisionRule Collision);
public sealed record TransferReceipt(string Name, bool Directory, long Size = 0,
    DateTime SourceModified = default, DateTime TargetModified = default, string? BackupWarning = null, string? TimeWarning = null);
public sealed record TransferPartial(Guid Id, string Parent, string DestinationName, long Size, DateTime SourceModified,
    long? TargetSize, DateTime? TargetModified, long Bytes, string Digest)
{
    internal string StageName => $".remote-workbench-{Id:N}.part";
}
public sealed record TransferRecord(TransferPlan Plan, string State, string Detail, DateTimeOffset Timestamp,
    Dictionary<string, TransferReceipt>? Receipts = null, Dictionary<string, TransferPartial>? Partials = null);
public sealed record TransferProgress(double Percent, string Speed, string Remaining, string Current, int? ScanCount = null);
public sealed record TransferResult(int Copied, int Skipped, int Failed, string Details, int Warnings = 0, int TimeWarnings = 0);

