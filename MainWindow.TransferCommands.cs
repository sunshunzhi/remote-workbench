using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private List<TransferJob> SelectedTransferJobs() => QueueGrid.SelectedItems.OfType<TransferJob>().ToList();

    private void TransferQueueRightClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(QueueGrid, hit) is not DataGridRow { Item: TransferJob } row) return;
        if (!row.IsSelected) QueueGrid.SelectedItem = row.Item;
        args.Handled = true;
        ShowTransferMenu(row, PlacementMode.MousePoint);
    }

    private void TransferQueueKeyDown(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key != Key.Apps && (key != Key.F10 || !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        if (QueueGrid.SelectedItem is not TransferJob job) return;
        args.Handled = true;
        var row = QueueGrid.ItemContainerGenerator.ContainerFromItem(job) as FrameworkElement;
        ShowTransferMenu(row ?? QueueGrid, PlacementMode.Bottom);
    }

    private void ShowTransferMenu(FrameworkElement target, PlacementMode placement)
    {
        var jobs = SelectedTransferJobs();
        if (jobs.Count == 0) return;
        var menu = Dialogs.Menu(target, placement);
        if (jobs.Any(TransferStates.CanPause)) Dialogs.AddMenu(menu, "暂停传输", () => PauseJobs(jobs));
        if (jobs.Any(TransferStates.CanContinue)) Dialogs.AddMenu(menu, "继续传输", () => ContinueJobs(jobs));
        if (jobs.Any(TransferStates.CanCancel)) Dialogs.AddMenu(menu, "取消传输", () => CancelJobs(jobs));
        if (jobs.Any(TransferStates.CanRetry)) Dialogs.AddMenu(menu, "重试传输", () => RetryJobs(jobs));
        if (jobs.Any(TransferStates.CanDelete)) Dialogs.AddMenu(menu, "删除记录", () => DeleteJobRecords(jobs));
        if (jobs.Count == 1)
        {
            if (menu.Items.Count > 0) Dialogs.Divider(menu);
            Dialogs.AddMenu(menu, "查看详情", () => ShowTransferDetail(jobs[0]));
        }
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }

    private void PauseJobs(IReadOnlyList<TransferJob> jobs)
    {
        var selected = jobs.Where(job => _jobs.Contains(job) && TransferStates.CanPause(job)).ToList();
        foreach (var job in selected)
        {
            if (_running.TryGetValue(job.Plan.Id, out var run)) run.Pause.Pause();
            job.State = TransferStates.Paused;
            job.Detail = run is null ? "继续后会重新加入队列。" : "继续后会从当前进度接着传输。";
            job.Speed = "—";
            job.Remaining = "—";
            job.Timestamp = DateTimeOffset.Now;
        }
        if (selected.Count == 0) return;
        Status($"已暂停 {selected.Count} 项传输。");
        ScheduleQueue();
    }

    private void ContinueJobs(IReadOnlyList<TransferJob> jobs)
    {
        var selected = jobs.Where(job => _jobs.Contains(job) && TransferStates.CanContinue(job)).ToList();
        var resumed = 0;
        foreach (var job in selected)
        {
            if (!_running.ContainsKey(job.Plan.Id)) continue;
            job.State = TransferStates.Queued;
            job.Detail = "等待可用的传输名额。";
            resumed++;
        }
        resumed += QueueJobs(selected.Where(TransferStates.CanContinue));
        if (resumed == 0) return;
        Status($"已继续 {resumed} 项传输。");
        ScheduleQueue();
    }

    private void CancelTransfer(object sender, RoutedEventArgs args) => CancelJobs(SelectedTransferJobs());

    private void CancelJobs(IReadOnlyList<TransferJob> jobs)
    {
        var selected = jobs.Where(job => _jobs.Contains(job) && TransferStates.CanCancel(job)).ToList();
        if (selected.Count == 0) { Status("请选择要取消的传输。"); return; }
        var canceled = new List<TransferHistoryEntry>();
        foreach (var job in selected)
        {
            _jobAccess.TryGetValue(job.Plan.Id, out var access);
            _jobs.Remove(job);
            _jobAccess.Remove(job.Plan.Id);
            if (_running.TryGetValue(job.Plan.Id, out var run))
            {
                run.Cancellation.Cancel();
                _ = CleanDiscardedTransferAsync(job, access.Target, run.Task);
            }
            else
            {
                _store.Log("transfer", "已取消");
                canceled.Add(TransferHistoryEntry.For(job.Plan, job.Plan.Entry, null, "已取消"));
                _ = CleanDiscardedTransferAsync(job, access.Target);
            }
        }
        Status($"已取消 {selected.Count} 项传输。");
        ScheduleQueue();
        SaveInactiveHistory(canceled);
    }

    private void DeleteJobRecords(IReadOnlyList<TransferJob> jobs)
    {
        var removed = 0;
        foreach (var job in jobs.Where(TransferStates.CanDelete))
            if (_jobs.Remove(job))
            {
                removed++;
                _ = CleanDiscardedTransferAsync(job, null);
            }
        if (removed == 0) return;
        Status($"已删除 {removed} 条传输记录。");
        ScheduleQueue();
    }

    private void RetryTransfer(object sender, RoutedEventArgs args) => RetryJobs(SelectedTransferJobs());

    private void RetryJobs(IReadOnlyList<TransferJob> jobs)
    {
        var selected = jobs.Where(job => _jobs.Contains(job) && TransferStates.CanRetry(job)).ToList();
        if (selected.Count == 0) { Status("请选择需要重试的任务。"); return; }
        foreach (var batch in selected.GroupBy(job => job.CollisionChoices).ToList())
        {
            var choices = new BatchCollisionChoices();
            foreach (var job in batch) job.CollisionChoices = choices;
        }
        var queued = QueueJobs(selected);
        if (queued == 0) return;
        if (queued == selected.Count) Status($"已提交 {queued} 项任务重试。");
        else Status($"已提交 {queued} 项重试，{selected.Count - queued} 项的源端或目标端不可用。");
        ScheduleQueue();
    }

    private int QueueJobs(IEnumerable<TransferJob> jobs)
    {
        var accesses = new Dictionary<(Guid Host, string? Identity, string? SessionKey), ConnectionAccess?>();
        bool Resolve(TransferEndpoint endpoint, out ConnectionAccess? access)
        {
            access = null;
            if (endpoint.HostId is not Guid host) return true;
            var key = (host, endpoint.Identity, endpoint.SessionKey);
            if (!accesses.TryGetValue(key, out access))
                accesses[key] = access = TransferAccess(endpoint, true);
            return access is not null;
        }

        var ready = new List<(TransferJob Job, ConnectionAccess? Source, ConnectionAccess? Target)>();
        foreach (var job in jobs)
        {
            if (_jobAccess.TryGetValue(job.Plan.Id, out var existing)) ready.Add((job, existing.Source, existing.Target));
            else if (Resolve(job.Plan.Source, out var source) && Resolve(job.Plan.Target, out var target))
                ready.Add((job, source, target));
        }
        foreach (var (job, source, target) in ready)
        {
            _jobAccess[job.Plan.Id] = (source, target);
            job.State = TransferStates.Queued;
            job.Detail = "";
            job.Current = "";
            job.Percent = 0;
            job.Timestamp = DateTimeOffset.Now;
        }
        return ready.Count;
    }

    private void TransferDetail(object sender, RoutedEventArgs args)
    {
        if (QueueGrid.SelectedItem is TransferJob job) ShowTransferDetail(job);
        else Status("请选择传输任务。");
    }

    private void ShowTransferDetail(TransferJob job)
    {
        var partial = job.Partials.IsEmpty ? "" : "\n\n续传临时文件\n" + job.PartialDetails;
        Dialogs.Info(this, "传输任务详情",
            $"{job.Name}\n来源  {job.Source}\n目标  {job.Target}\n状态  {job.State}\n预计剩余  {job.Remaining}\n当前文件  {job.Current}\n\n{job.Detail}{partial}");
    }

    private async Task CleanDiscardedTransferAsync(TransferJob job, ConnectionAccess? access, Task? running = null)
    {
        try
        {
            if (running is not null) await running;
            if (job.Partials.IsEmpty) return;
            access ??= TransferAccess(job.Plan.Target, false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _engine.CleanPartialsAsync(job, access, timeout.Token);
        }
        catch (Exception ex)
        {
            if (!_closing) Dialogs.Info(this, "临时文件待清理", SshTransport.Explain(ex) + "\n" + job.PartialDetails);
        }
    }
}
