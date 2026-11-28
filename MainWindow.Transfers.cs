using System.Windows;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private sealed record RunningTransfer(TransferJob Job, TransferPause Pause, CancellationTokenSource Cancellation, Task Task);

    private readonly Dictionary<Guid, (ConnectionAccess? Source, ConnectionAccess? Target)> _jobAccess = [];
    private readonly Dictionary<Guid, RunningTransfer> _running = [];
    private readonly SemaphoreSlim _collisionDialog = new(1, 1);
    private Task _pendingHistory = Task.CompletedTask;

    private async void ShowTransferHistory(object sender, RoutedEventArgs args)
    {
        await _pendingHistory;
        if (!_closing) new TransferHistoryWindow(this, _history).ShowDialog();
    }

    private void SaveInactiveHistory(List<TransferHistoryEntry> rows)
    {
        if (rows.Count == 0) return;
        _pendingHistory = AppendAsync(_pendingHistory);
        async Task AppendAsync(Task previous)
        {
            await previous;
            if (await Task.Run(() => _history.TryAppend(rows)) is { } error) Status(error);
        }
    }

    private static string Identity(HostProfile host) => $"{host.Username}@{host.TrustKey}";

    private TransferEndpoint Endpoint(FilePanel panel)
    {
        var place = panel.Place!;
        var access = _sessions.FirstOrDefault(x => x.Place == place)?.Access;
        return new(place.HostId, place.Label, panel.CurrentPath, access is null ? null : Identity(access.Profile), place.SessionKey);
    }

    private void EnqueueFromPanel(FilePanel origin, IReadOnlyList<FileEntry> items)
    {
        if (_closing || items.Count == 0) return;
        var destination = origin == SourcePanel ? TargetPanel : SourcePanel;
        if (origin.Place is null || origin.CurrentPath.Length == 0 || destination.Place is null || destination.CurrentPath.Length == 0)
        {
            Status("请在另一栏打开目标目录后再传输。");
            return;
        }
        Enqueue(Endpoint(origin), Endpoint(destination), items);
    }

    private void CompareDirectories(object sender, RoutedEventArgs args)
    {
        if (SourcePanel.Place is not { } left || TargetPanel.Place is not { } right ||
            SourcePanel.CurrentPath.Length == 0 || TargetPanel.CurrentPath.Length == 0)
        { Status("请先在左右两栏各打开一个目录。"); return; }
        var source = Endpoint(SourcePanel);
        var target = Endpoint(TargetPanel);
        var dialog = new DirectoryCompareWindow(this, left, source.Directory, right, target.Directory);
        if (dialog.ShowDialog() == true)
            Enqueue(dialog.FromLeft ? source : target, dialog.FromLeft ? target : source, dialog.Chosen);
    }

    private async void UploadLocal(FilePanel destination, string[] paths)
    {
        if (destination.Place?.HostId is null || destination.CurrentPath.Length == 0) return;
        await EnqueueLocalFilesAsync(Endpoint(destination), paths);
    }

    private async Task EnqueueLocalFilesAsync(TransferEndpoint target, string[] paths)
    {
        var items = new List<FileEntry>();
        var system = new FileSystem();
        try
        {
            foreach (var path in paths)
                if (await system.FindAsync(path, CancellationToken.None) is { } item) items.Add(item);
            if (items.Count == 0) { Status("找不到可复制的本地文件。"); return; }
            var root = system.Parent(items[0].Path);
            if (!_closing) Enqueue(new(null, "本地文件", root), target, items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Status(SshTransport.Explain(ex)); }
    }

    private void Enqueue(TransferEndpoint source, TransferEndpoint target, IReadOnlyList<FileEntry> entries)
    {
        if (source.SharesFileSystem(target))
        {
            var comparison = source.HostId is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var separator = source.HostId is null ? '\\' : '/';
            var destination = target.Directory.TrimEnd(separator);
            foreach (var entry in entries)
            {
                var path = entry.Path.TrimEnd(separator);
                if (entry.Directory && (destination.Equals(path, comparison) || destination.StartsWith(path + separator, comparison)))
                {
                    Status("请选择源文件夹以外的目标目录。");
                    return;
                }
            }
        }
        var sourceAccess = TransferAccess(source, false);
        var targetAccess = TransferAccess(target, false);
        if (source.HostId is not null && sourceAccess is null || target.HostId is not null && targetAccess is null)
        {
            Status("源端或目标端不可用，请重新连接。");
            return;
        }

        var skipped = new List<TransferHistoryEntry>();
        var choices = new BatchCollisionChoices();
        foreach (var item in entries)
        {
            var plan = new TransferPlan(Guid.NewGuid(), source, target, item, CollisionRule.Ask);
            var job = new TransferJob(plan) { CollisionChoices = choices };
            if (item.TransferSkipReason is { } reason)
            {
                job.State = TransferStates.Skipped;
                job.Percent = 100;
                job.Detail = $"{item.Path}  {reason}";
                skipped.Add(TransferHistoryEntry.For(plan, item, null, "跳过", reason));
            }
            else _jobAccess.Add(plan.Id, (sourceAccess, targetAccess));
            _jobs.Add(job);
        }
        SetQueueExpanded(true);
        QueueGrid.SelectedItem = _jobs.LastOrDefault();
        QueueGrid.ScrollIntoView(QueueGrid.SelectedItem);
        Status($"已将 {entries.Count} 项加入传输队列。");
        ScheduleQueue();
        SaveInactiveHistory(skipped);
    }

    private ConnectionAccess? TransferAccess(TransferEndpoint endpoint, bool prompt)
    {
        if (endpoint.HostId is not Guid id) return null;
        var active = _sessions.Where(x => x.Access.Profile.Id == id && x.Sftp?.IsConnected == true &&
            (endpoint.Identity is null || Identity(x.Access.Profile) == endpoint.Identity))
            .OrderByDescending(x => x.FileSessionKey == endpoint.SessionKey).FirstOrDefault();
        if (active is not null) return active.Access;
        var saved = Settings.Hosts.FirstOrDefault(x => x.Id == id);
        if (saved is null || endpoint.Identity is not null && Identity(saved) != endpoint.Identity)
        {
            Status("传输端点已变更，请重新选择源和目标。");
            return null;
        }
        return GetAccess(saved, prompt);
    }

    private void LoadQueue()
    {
        var (jobs, needsSave) = _queueStore.Load();
        foreach (var job in jobs) _jobs.Add(job);
        if (needsSave) PersistQueue();
    }

    private void PersistQueue()
    {
        try { _queueStore.Save(_jobs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status("无法保存传输队列。 " + ex.Message);
        }
    }

    private void ScheduleQueue()
    {
        if (_closing) return;
        foreach (var job in _jobs.Where(x => x.State == TransferStates.Queued))
        {
            _running.TryGetValue(job.Plan.Id, out var suspended);
            var occupied = _running.Values.Where(run => !run.Pause.IsParked && run != suspended).ToList();
            if (occupied.Count >= Math.Clamp(Settings.TransferConcurrency, 1, 8)) continue;
            var ids = new[] { job.Plan.Source.HostId, job.Plan.Target.HostId }.Where(x => x.HasValue).Distinct();
            if (ids.Any(id => occupied.Count(other =>
                    other.Job.Plan.Source.HostId == id || other.Job.Plan.Target.HostId == id) >= 2)) continue;
            if (suspended is not null)
            {
                job.State = TransferStates.Running;
                job.Detail = "";
                suspended.Pause.Resume();
                continue;
            }
            if (!_jobAccess.TryGetValue(job.Plan.Id, out var access))
            {
                job.State = TransferStates.AwaitingRetry;
                continue;
            }
            var pause = new TransferPause(() => Dispatcher.InvokeAsync(ScheduleQueue));
            var cancellation = new CancellationTokenSource();
            job.State = TransferStates.Running;
            var task = RunJobAsync(job, access, pause, cancellation);
            _running.Add(job.Plan.Id, new(job, pause, cancellation, task));
        }
        if (_jobs.Count == 0) SetQueueExpanded(false);
        PersistQueue();
        UpdateTransferActivity();
    }

    private void UpdateTransferActivity()
    {
        var count = _jobs.Count(job => TransferStates.IsActive(job.State));
        TransferActivity.Text = count.ToString();
        TransferActivity.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(FileWorkspaceButton,
            count == 0 ? "SFTP 文件" : $"SFTP 文件，{count} 项传输中或排队");
    }

    private async Task RunJobAsync(TransferJob job, (ConnectionAccess? Source, ConnectionAccess? Target) access,
        TransferPause pause, CancellationTokenSource cancel)
    {
        await Task.Yield();
        var progress = new Progress<TransferProgress>(value =>
        {
            if (job.State != TransferStates.Running || cancel.IsCancellationRequested ||
                !_running.TryGetValue(job.Plan.Id, out var run) || run.Cancellation != cancel) return;
            job.Percent = value.Percent;
            job.ScanCount = value.ScanCount;
            job.Speed = value.Speed;
            job.Remaining = value.Remaining;
            job.Current = value.Current;
        });
        var history = new TransferHistoryBatch(_history);
        try
        {
            var result = await Task.Run(() => RunAndRecordAsync(job, access, progress, pause, cancel.Token, history));
            job.State = TransferStates.AfterCompletion(result, !job.Partials.IsEmpty);
            job.Percent = 100;
            job.Detail = $"完成 {result.Copied} · 跳过 {result.Skipped} · 失败 {result.Failed}\n{result.Details}";
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested)
            {
                if (!_closing || job.State != TransferStates.Paused) job.State = _closing ? TransferStates.AwaitingRetry : TransferStates.Canceled;
                job.Detail = _closing ? "程序已退出。再次传输时将核对已完成文件。" : "传输已取消。";
            }
            else
            {
                job.State = TransferStates.Failed;
                job.Detail = SshTransport.Explain(ex);
            }
        }
        finally
        {
            job.ScanCount = null;
            job.Speed = "—";
            job.Remaining = "—";
            job.Timestamp = DateTimeOffset.Now;
            _running.Remove(job.Plan.Id);
            _jobAccess.Remove(job.Plan.Id);
            cancel.Dispose();
            var visible = _jobs.Contains(job);
            _store.Log("transfer", visible ? job.State : TransferStates.Canceled);
            if (visible && job.State == TransferStates.Succeeded)
            {
                _jobs.Remove(job);
                Status($"{job.Name} 传输完成。");
            }
            else if (visible && job.State == TransferStates.BackupPending)
                Status($"{job.Name} 已传输，请在任务详情中查看待清理的备份路径。");
            else if (visible && job.State == TransferStates.TimestampWarning)
                Status($"{job.Name} 已传输，目标未保留源修改时间。");
            ScheduleQueue();
            if (history.Error is { } error) Status(error);
            foreach (var panel in new[] { SourcePanel, TargetPanel })
                if (!_closing && panel.Place?.HostId == job.Plan.Target.HostId && panel.CurrentPath == job.Plan.Target.Directory)
                    _ = panel.RefreshIfIdleAsync();
        }
    }

    private async Task<TransferResult> RunAndRecordAsync(TransferJob job,
        (ConnectionAccess? Source, ConnectionAccess? Target) access, IProgress<TransferProgress> progress,
        TransferPause pause, CancellationToken ct, TransferHistoryBatch history)
    {
        try
        {
            return await _engine.RunAsync(job.Plan, access.Source, access.Target, progress, ct, pause,
                job.Receipts, job.Partials, () => _closing, (conflict, token) => AskCollisionAsync(job, conflict, token), history.Add);
        }
        catch (Exception ex)
        {
            var outcome = ct.IsCancellationRequested ? (_closing ? "任务中断" : "已取消") : "任务失败";
            var detail = ct.IsCancellationRequested ? null : SshTransport.Explain(ex);
            history.Add(TransferHistoryEntry.For(job.Plan, job.Plan.Entry, null, outcome, detail));
            throw;
        }
        finally
        {
            history.Flush();
        }
    }

    private async Task<CollisionRule> AskCollisionAsync(TransferJob job, TransferConflict conflict, CancellationToken ct)
    {
        await _collisionDialog.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (job.CollisionChoices.Find(conflict) is { } remembered) return remembered;
            var decision = await Dispatcher.InvokeAsync(() => Dialogs.ChooseCollision(this, job.Plan, conflict, ct),
                System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (decision.ApplyToBatch) job.CollisionChoices.Remember(conflict, decision.Rule);
            return decision.Rule;
        }
        finally { _collisionDialog.Release(); }
    }

    private void ToggleQueue(object sender, RoutedEventArgs args) => SetQueueExpanded(QueueGrid.Visibility != Visibility.Visible);

    private void SetQueueExpanded(bool expanded)
    {
        QueueGrid.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        QueueToggle.Content = (expanded ? "⌄" : "›") + "  传输队列";
    }
}

