namespace RemoteWorkbench.Services;

// These labels are also stored in transfers.json by earlier releases.
internal static class TransferStates
{
    public const string Queued = "等待";
    public const string Running = "传输中";
    public const string Paused = "已暂停";
    public const string AwaitingRetry = "待重试";
    public const string Failed = "失败";
    public const string Partial = "部分完成";
    public const string Skipped = "已跳过";
    public const string BackupPending = "待清理备份";
    public const string TimestampWarning = "时间未保留";
    public const string Succeeded = "成功";
    public const string Canceled = "已取消";

    public static bool IsActive(string state) => state is Queued or Running;
    public static bool CanPause(TransferJob job) => IsActive(job.State);
    public static bool CanContinue(TransferJob job) => job.State == Paused;
    public static bool CanCancel(TransferJob job) => IsActive(job.State) || job.State is Paused or AwaitingRetry;
    public static bool CanRetry(TransferJob job) => job.State is Failed or AwaitingRetry or Partial;
    public static bool CanDelete(TransferJob job) => job.State is Failed or Partial or Skipped or BackupPending or TimestampWarning;

    public static string AfterCompletion(TransferResult result, bool hasPartials)
    {
        if (result.Failed > 0) return result.Copied > 0 ? Partial : Failed;
        if (hasPartials) return Partial;
        if (result.Skipped > 0) return result.Copied > 0 ? Partial : Skipped;
        if (result.Warnings > 0) return BackupPending;
        return result.TimeWarnings > 0 ? TimestampWarning : Succeeded;
    }
}
