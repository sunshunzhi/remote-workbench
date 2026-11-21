namespace RemoteWorkbench.Services;

internal sealed class TransferQueueStore(StateStore store)
{
    private const string FileName = "transfers.json";

    public (List<TransferJob> Jobs, bool NeedsSave) Load()
    {
        var records = store.ReadConfiguration<List<TransferRecord>>(FileName, IsValid) ?? [];
        var jobs = new List<TransferJob>(records.Count);
        var needsSave = false;
        foreach (var record in records)
        {
            if (record.State is TransferStates.Succeeded or TransferStates.Canceled)
            {
                needsSave = true;
                continue;
            }

            var plan = record.Plan;
            var partials = record.Partials;
            if (plan.Collision == CollisionRule.KeepBoth)
            {
                // Old quick transfers chose KeepBoth automatically. Ask on the next conflict.
                plan = plan with { Collision = CollisionRule.Ask };
                partials = partials?.ToDictionary(pair => pair.Key, pair => pair.Value with
                {
                    DestinationName = pair.Key[(pair.Key.LastIndexOf('/') + 1)..]
                }, StringComparer.Ordinal);
                needsSave = true;
            }

            jobs.Add(new TransferJob(plan)
            {
                Receipts = new(record.Receipts ?? [], StringComparer.Ordinal),
                Partials = new(partials ?? [], StringComparer.Ordinal),
                State = TransferStates.IsActive(record.State) ? TransferStates.AwaitingRetry : record.State,
                Detail = record.State == TransferStates.Paused ? "继续后会核对已完成文件和可用的续传进度。" : record.Detail,
                Timestamp = record.Timestamp,
                Percent = record.State is TransferStates.Partial or TransferStates.Skipped or TransferStates.BackupPending
                    or TransferStates.TimestampWarning ? 100 : 0
            });
        }

        return (jobs, needsSave);
    }

    public void Save(IEnumerable<TransferJob> jobs) =>
        store.Write(FileName, jobs.Select(job => new TransferRecord(job.Plan, job.State, job.Detail, job.Timestamp,
            job.Receipts.IsEmpty ? null : new(job.Receipts.ToArray(), StringComparer.Ordinal),
            job.Partials.IsEmpty ? null : new(job.Partials.ToArray(), StringComparer.Ordinal))).ToList());

    private static bool IsValid(List<TransferRecord> records)
    {
        var ids = new HashSet<Guid>();
        foreach (var record in records)
        {
            if (record?.Plan is not { } plan || plan.Id == Guid.Empty || !ids.Add(plan.Id) ||
                !ValidEndpoint(plan.Source) || !ValidEndpoint(plan.Target) ||
                plan.Entry is not { Name.Length: > 0, Path.Length: > 0 } ||
                string.IsNullOrEmpty(record.State) || !Enum.IsDefined(plan.Collision))
                return false;

            if (record.Receipts?.Any(pair => pair.Value is not { Name.Length: > 0 }) == true ||
                record.Partials?.Any(pair => pair.Value is not { DestinationName.Length: > 0, Parent.Length: > 0, Digest: not null }) == true)
                return false;
        }

        return true;
    }

    private static bool ValidEndpoint(TransferEndpoint? endpoint) =>
        endpoint is { Directory.Length: > 0, HostLabel: not null };
}
