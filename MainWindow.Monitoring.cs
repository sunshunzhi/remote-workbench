using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private sealed record RefreshChoice(int Seconds)
    {
        public override string ToString() => $"{Seconds} 秒";
    }

    private sealed class Watch(ConnectionAccess access, LinuxMonitor daemon, CancellationTokenSource cancellation)
    {
        public ConnectionAccess Access { get; } = access;
        public LinuxMonitor Daemon { get; } = daemon;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string State = "等待采样";
        public MetricFrame? Frame;
        public readonly List<TrendPoint> History = [];
        public string? Network;
    }

    private static readonly IReadOnlyList<RefreshChoice> Intervals = new[] { 2, 5, 10, 30 }.Select(i => new RefreshChoice(i)).ToArray();
    private readonly Dictionary<Guid, Watch> _watches = [];
    private bool _monitorUpdating;

    private void EditHostMonitoring(HostProfile host)
    {
        if (Dialogs.HostMonitor(this, host, Intervals.Select(value => value.Seconds), Settings.MonitorEnabled) is not { } updated)
            return;
        UpdateProfile(host.Id, current => current with { Monitor = updated.Monitor, MonitorSeconds = updated.MonitorSeconds });
        if (updated.MonitorSeconds != host.MonitorSeconds) StopWatch(host.Id);
        SyncMonitoring();
        Status($"已保存 {host.Name} 的监控设置。");
    }

    private void ToggleGlobalMonitor(object sender, RoutedEventArgs args)
    {
        Settings.MonitorEnabled = GlobalMonitoring.IsChecked == true;
        SaveSettings();
        SyncMonitoring();
    }

    private void ToggleHostMonitor(object sender, RoutedEventArgs args)
    {
        if (Session is not { } tab || Settings.Hosts.FirstOrDefault(h => h.Id == tab.Access.Profile.Id) is not { } host) return;
        var enabled = HostMonitoring.IsChecked == true;
        if (enabled && !Settings.MonitorEnabled)
        {
            if (!Dialogs.Confirm(this, "开启全局监控", $"将开启全局监控和 {host.Name} 的采集。此前已启用监控的在线主机也会恢复采样。", "开启监控"))
            { HostMonitoring.IsChecked = false; return; }
            Settings.MonitorEnabled = true;
            GlobalMonitoring.IsChecked = true;
        }
        UpdateProfile(host.Id, current => current with { Monitor = enabled });
        SyncMonitoring();
    }

    private void MonitorIntervalChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_monitorUpdating || !_loaded || Session is not { } tab || MonitorInterval.SelectedItem is not RefreshChoice interval ||
            Settings.Hosts.FirstOrDefault(x => x.Id == tab.Access.Profile.Id) is not { } host) return;
        UpdateProfile(host.Id, current => current with { MonitorSeconds = interval.Seconds });
        if (_watches.TryGetValue(host.Id, out _))
        {
            StopWatch(host.Id);
            SyncMonitoring();
        }
    }

    private void RefreshMetrics(object sender, RoutedEventArgs args)
    {
        var id = Session?.Access.Profile.Id;
        if (id is Guid key && _watches.TryGetValue(key, out var watch)) watch.Daemon.Refresh();
        else Status("请先连接服务器并启用监控。");
    }

    private void SyncMonitoring()
    {
        var online = _sessions.Where(x => x.IsOnline).DistinctBy(x => x.Access.Profile.Id).ToDictionary(x => x.Access.Profile.Id);
        foreach (var pair in _watches.ToList())
        {
            if (!Settings.MonitorEnabled || !online.ContainsKey(pair.Key) || Settings.Hosts.FirstOrDefault(x => x.Id == pair.Key)?.Monitor != true)
                StopWatch(pair.Key);
        }

        if (Settings.MonitorEnabled)
        {
            foreach (var host in Settings.Hosts.Where(x => x.Monitor))
            {
                if (!online.TryGetValue(host.Id, out var tab) || _watches.ContainsKey(host.Id)) continue;
                var lifetime = new CancellationTokenSource();
                var access = tab.Access;
                var interval = host.MonitorSeconds;
                var daemon = new LinuxMonitor(_ssh, access, () => interval);
                var watch = new Watch(access, daemon, lifetime);
                _watches.Add(host.Id, watch);
                _ = RunWatchAsync(host.Id, watch);
            }
        }
        ShowMonitor();
    }

    private async Task RunWatchAsync(Guid id, Watch watch)
    {
        var ct = watch.Cancellation.Token;
        try
        {
            await Task.Run(() => watch.Daemon.RunAsync(update =>
            {
                if (ct.IsCancellationRequested) return;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || !_watches.TryGetValue(id, out var active) || active != watch) return;
                    watch.Frame = update.Frame;
                    watch.State = update.State;
                    var now = DateTimeOffset.Now;
                    watch.History.Add(new(now, update.Failed ? null : update.Frame?.Cpu, update.Failed ? null : update.Frame?.MemoryPercent));
                    watch.History.RemoveAll(point => now - point.Time > TimeSpan.FromMinutes(15));
                    if (Session?.Access.Profile.Id == id) ShowMonitor();
                });
            }, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { watch.Cancellation.Dispose(); }
    }

    private void StopWatch(Guid id)
    {
        if (_watches.Remove(id, out var watch)) watch.Cancellation.Cancel();
    }

    private void ShowMonitor()
    {
        _monitorUpdating = true;
        try
        {
            var tab = Session;
            var host = tab is null ? null : Settings.Hosts.FirstOrDefault(h => h.Id == tab.Access.Profile.Id);
            Watch? watch = null;
            if (host is not null) _watches.TryGetValue(host.Id, out watch);
            var frame = watch?.Frame;
            MonitorControls.Visibility = host is null ? Visibility.Collapsed : Visibility.Visible;
            var hasReadings = frame is null ? Visibility.Collapsed : Visibility.Visible;
            MonitorTimestamp.Visibility = LoadText.Visibility = MemoryDetail.Visibility = hasReadings;
            CpuChart.Visibility = MemoryChart.Visibility = NetworkTotal.Visibility = hasReadings;
            NetworkPicker.Visibility = frame?.Networks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            HostMonitoring.IsEnabled = host is not null;
            HostMonitoring.IsChecked = host?.Monitor == true;
            MonitorInterval.IsEnabled = host is not null;
            MonitorInterval.SelectedItem = Intervals.FirstOrDefault(i => i.Seconds == (host?.MonitorSeconds ?? 5));
            MonitorHost.Text = frame?.Hostname ?? tab?.TabName ?? "未连接";
            MonitorHost.ToolTip = frame is null ? null : $"{frame.Hostname} · {frame.Kernel}";
            MonitorState.Text = watch?.State ?? (tab is null ? "连接服务器后可查看实时指标。" : !tab.IsOnline ? "服务器未连接" :
                !Settings.MonitorEnabled && host?.Monitor == true ? "全局监控已关闭" : "采集已关闭");
            MonitorTimestamp.Text = "最近采样  " + (frame?.Timestamp.ToString("HH:mm:ss") ?? "—");
            CpuText.Text = Percent(frame?.Cpu);
            LoadText.Text = $"负载  {frame?.Load ?? "—"}" + (frame?.Cores is { } cores ? $"  ·  {cores} 核" : "");
            MemoryText.Text = Percent(frame?.MemoryPercent);
            var memory = frame?.Memory is { } total && frame.Available is { } free
                ? $"{FileSystem.FormatBytes(total - free)} / {FileSystem.FormatBytes(total)}\n可用 {FileSystem.FormatBytes(free)}" : "—";
            if (frame?.Swap is { } swap && frame.SwapFree is { } remaining && swap > 0)
                memory += $"\n交换 {FileSystem.FormatBytes(swap - remaining)} / {FileSystem.FormatBytes(swap)}";
            MemoryDetail.Text = memory;
            DiskRows.ItemsSource = frame?.Disks;
            DiskState.Text = frame?.DiskTimestamp is { } diskTime ? $"更新于 {diskTime:HH:mm:ss}" : "无容量数据";
            NetworkPicker.ItemsSource = frame?.Networks;
            NetworkPicker.SelectedItem = frame?.Networks.FirstOrDefault(x => x.Name == watch?.Network) ?? frame?.Networks.FirstOrDefault();
            UpdateNetwork();
            Uptime.Text = frame?.Uptime is { } uptime ? $"{(int)uptime.TotalDays} 天 {uptime:hh\\:mm\\:ss}" : "—";
            Plot(CpuChart, watch?.History, point => point.Cpu);
            Plot(MemoryChart, watch?.History, point => point.Memory);
        }
        finally { _monitorUpdating = false; }
    }

    private static string Percent(double? value) => value is { } percent ? $"{percent:0.0}%" : "—";

    private void NetworkSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_monitorUpdating) return;
        if (Session?.Access.Profile.Id is Guid id && _watches.TryGetValue(id, out var watch))
            watch.Network = (NetworkPicker.SelectedItem as NetworkReading)?.Name;
        UpdateNetwork();
    }

    private void UpdateNetwork()
    {
        var value = NetworkPicker.SelectedItem as NetworkReading;
        NetworkRx.Text = value?.Rx ?? "—";
        NetworkTx.Text = value?.Tx ?? "—";
        NetworkTotal.Text = "累计  " + (value?.Total ?? "—");
    }

    private void Plot(Canvas chart, List<TrendPoint>? sample, Func<TrendPoint, double?> value)
    {
        chart.Children.Clear();
        var baseline = new Line { X2 = chart.Width, Y1 = chart.Height - 1, Y2 = chart.Height - 1, Stroke = (Brush)FindResource("Stroke") };
        chart.Children.Add(baseline);
        if (sample is null || sample.Count == 0) return;
        var now = sample[^1].Time;
        var from = new DateTimeOffset(Math.Max(now.AddMinutes(-15).Ticks, Math.Min(sample[0].Time.Ticks, now.AddSeconds(-30).Ticks)), now.Offset);
        Polyline? series = null;
        foreach (var reading in sample.Where(point => point.Time >= from))
        {
            if (value(reading) is not { } y) { series = null; continue; }
            if (series is null)
            {
                series = new Polyline { StrokeThickness = 1.5, Stroke = (Brush)FindResource("Accent") };
                chart.Children.Add(series);
            }
            series.Points.Add(new Point(chart.Width * (reading.Time - from).TotalSeconds / Math.Max(1.0, (now - from).TotalSeconds),
                (chart.Height - 2) * (1.0 - Math.Clamp(y, 0, 100) / 100.0) + 1));
        }
    }
}

