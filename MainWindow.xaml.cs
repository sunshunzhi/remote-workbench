using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow : Window
{
    private readonly StateStore _store = new();
    private readonly SshTransport _ssh;
    private readonly TransferEngine _engine;
    private readonly TransferHistory _history;
    private readonly TransferQueueStore _queueStore;
    private readonly ObservableCollection<WorkspaceSession> _sessions = [];
    private readonly ObservableCollection<TransferJob> _jobs = [];
    private readonly HashSet<string> _offeredFileTabs = [];
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _settingsSave = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private FilePlace? _local;
    private bool _fileWorkspaceVisited;
    private bool _loaded;
    private bool _closing;
    private bool _allowExit;

    private Settings Settings => _store.Settings;
    private bool IsFileWorkspace => Settings.Workspace == WorkspaceMode.Files;
    private WorkspaceSession? Session => SessionTabs.SelectedItem as WorkspaceSession;
    private HostProfile? SelectedProfile => (HostList.SelectedItem as HostRow)?.Profile;

    public MainWindow()
    {
        _lightPalette = Appearance.UsesLightPalette(Settings.Theme);
        Appearance.ApplyPalette(_lightPalette);
        InitializeComponent();
        Title += $" {typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
        _ssh = new(_store, VerifyHost);
        _engine = new(_ssh);
        _history = new(_store);
        _queueStore = new(_store);
        SourceInitialized += (_, _) => Appearance.ApplyTitleBar(this, _lightPalette);
        SessionTabs.ItemsSource = _sessions;
        QueueGrid.ItemsSource = _jobs;
        MonitorInterval.ItemsSource = Intervals;
        SourcePanel.UseBookmarks(Settings.DirectoryBookmarks);
        TargetPanel.UseBookmarks(Settings.DirectoryBookmarks);
        SourcePanel.BookmarksChanged += DeferSave;
        TargetPanel.BookmarksChanged += DeferSave;
        SourcePanel.SetDirection(true);
        TargetPanel.SetDirection(false);
        SourcePanel.OtherPane = TargetPanel;
        TargetPanel.OtherPane = SourcePanel;
        SourcePanel.TransferRequested += EnqueueFromPanel;
        TargetPanel.TransferRequested += EnqueueFromPanel;
        SourcePanel.UploadRequested += UploadLocal;
        TargetPanel.UploadRequested += UploadLocal;
        SourcePanel.CopyRequested += CopyFiles;
        TargetPanel.CopyRequested += CopyFiles;
        SourcePanel.PasteRequested += PasteFiles;
        TargetPanel.PasteRequested += PasteFiles;
        SourcePanel.StatusChanged += Status;
        TargetPanel.StatusChanged += Status;
        SourcePanel.LocalPathChanged += OnLocalPathChanged;
        TargetPanel.LocalPathChanged += OnLocalPathChanged;
        SourcePanel.ReconnectRequested += ReconnectFileSession;
        TargetPanel.ReconnectRequested += ReconnectFileSession;
        _heartbeat.Tick += (_, _) => CheckConnections();
        _settingsSave.Tick += (_, _) => { _settingsSave.Stop(); SaveSettings(); };
    }

    private async void WindowLoaded(object sender, RoutedEventArgs args)
    {
        if (_loaded) return;
        GlobalMonitoring.IsChecked = Settings.MonitorEnabled;
        InitializeWorkspace();
        _loaded = true;
        ApplyWorkspaceLayout();
        FillHosts();
        LoadQueue();
        SetQueueExpanded(_jobs.Count > 0);
        RefreshWorkspace();
        _heartbeat.Start();
        SystemEvents.UserPreferenceChanged += FollowWindowsAppearance;
        if (_store.StartupError is { } error) Status(error);
        await InitializeTerminalAsync();
    }

    private void SessionSelected(object sender, SelectionChangedEventArgs args)
    {
        if (!_loaded) return;
        if (Session is { } tab)
        {
            Settings.SelectedHost = tab.Access.Profile.Id;
            FillHosts(tab.Access.Profile.Id);
            DeferSave();
        }
        RefreshWorkspace();
    }

    private void RefreshWorkspace()
    {
        if (!_loaded || _closing) return;
        var tab = Session;
        SessionStripPlaceholder.Visibility = _sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SessionCommands.Visibility = tab is null ? Visibility.Collapsed : Visibility.Visible;
        SessionTitle.Text = tab?.TabName ?? "终端";
        SessionState.Text = tab?.Status ?? "未连接";
        UpdateSessionForeground();
        SessionState.ToolTip = tab?.Description;
        SessionEndpoint.Text = tab is null ? "" : $"{tab.Access.Profile.Username}@{tab.Access.Profile.Endpoint}";
        SessionFilesButton.IsEnabled = tab is not null;
        ReconnectButton.IsEnabled = tab is not null && tab.Status != "连接中";
        DisconnectButton.IsEnabled = tab?.Lifetime is not null;
        DisconnectButton.Content = tab?.Status == "连接中" ? "取消连接" : "断开";
        ConnectionCount.Text = $"{_sessions.Count(x => x.IsOnline)} 个在线会话";
        FillHosts();
        RenderTerminal();
        UpdateFilePlaces();
        SyncMonitoring();
    }

    private void UpdateSessionForeground() => SessionState.Foreground = Session?.Indicator ?? (Brush)FindResource("Muted");

    private void UpdateFilePlaces(WorkspaceSession? requested = null)
    {
        var places = new List<FilePlace>();
        if (_local is not null) places.Add(_local);
        places.AddRange(_sessions.Where(x => x.Place is not null).Select(x => x.Place!));
        var offline = _sessions.Where(tab => tab.Lifetime is null && tab.Place is null).Select(tab => tab.FileSessionKey).ToHashSet();
        SourcePanel.SetPlaces(places, offline);
        TargetPanel.SetPlaces(places, offline);
        foreach (var place in places)
            if (place.HostId is Guid id && place.SessionKey is { } key && _offeredFileTabs.Add(key) && !SourcePanel.HasSessionTab(key))
                TargetPanel.OpenHostTab(id, place.TabTitle, key, activate: false);

        if (requested is not null)
        {
            _offeredFileTabs.Add(requested.FileSessionKey);
            TargetPanel.OpenHostTab(requested.Access.Profile.Id, requested.FileTitle, requested.FileSessionKey);
        }
    }

    private void ApplyWorkspaceLayout()
    {
        var files = IsFileWorkspace;
        TerminalWorkspaceButton.IsChecked = !files;
        FileWorkspaceButton.IsChecked = files;
        TerminalWorkspace.Visibility = files ? Visibility.Collapsed : Visibility.Visible;
        FileWorkspace.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        QueueArea.Visibility = FileWorkspace.Visibility;
        GlobalMonitoring.Visibility = TerminalWorkspace.Visibility;
        var showMonitor = !files && Settings.ShowMonitor;
        MonitorArea.Visibility = showMonitor ? Visibility.Visible : Visibility.Collapsed;
        MonitorColumn.Width = new GridLength(showMonitor ? 285 : 0);
        MonitorGap.Width = new GridLength(16);
        MonitorButton.Visibility = showMonitor ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowTerminalWorkspace(object sender, RoutedEventArgs args) => SwitchWorkspace(WorkspaceMode.Terminal);

    private void ShowFileWorkspace(object sender, RoutedEventArgs args) => SwitchWorkspace(WorkspaceMode.Files);

    private void OpenSessionFiles(object sender, RoutedEventArgs args)
    {
        if (Session is { } tab) SwitchWorkspace(WorkspaceMode.Files, tab);
    }

    private void SwitchWorkspace(WorkspaceMode workspace, WorkspaceSession? targetHost = null)
    {
        if (workspace == WorkspaceMode.Files)
        {
            if (!_fileWorkspaceVisited) targetHost ??= Session;
            _fileWorkspaceVisited = true;
            if (targetHost is not null) UpdateFilePlaces(targetHost);
        }
        if (Settings.Workspace == workspace) return;
        Settings.Workspace = workspace;
        if (_terminalReady) SendTerminal("workspace", data: !IsFileWorkspace);
        ApplyWorkspaceLayout();
        RenderTerminal();
        DeferSave();
    }

    private void ToggleMonitorPanel(object sender, RoutedEventArgs args)
    {
        Settings.ShowMonitor = !Settings.ShowMonitor;
        ApplyWorkspaceLayout();
        DeferSave();
    }

    private void OnLocalPathChanged(string path)
    {
        if (Settings.LocalPath == path) return;
        Settings.LocalPath = path;
        DeferSave();
    }

    private void DeferSave()
    {
        if (_closing) return;
        _settingsSave.Stop();
        _settingsSave.Start();
    }

    private void SaveSettings()
    {
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status("无法保存设置。 " + ex.Message); }
    }

    private void Status(string message)
    {
        if (!_closing) StatusLine.Text = message;
    }

    private void OpenSettings(object sender, RoutedEventArgs args)
    {
        var menu = Dialogs.Menu((FrameworkElement)sender);
        Dialogs.AddMenu(menu, "外观主题…", EditAppearance, "◐");
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, $"同时传输任务数（{Settings.TransferConcurrency}）…", () =>
        {
            var value = Dialogs.Text(this, "设置传输并发数", "同时运行的总任务数为 1–8，每台服务器最多 2 个任务。", Settings.TransferConcurrency.ToString());
            if (value is null) return;
            if (!int.TryParse(value, out var count) || count is < 1 or > 8) { Status("请输入 1–8 的数字。"); return; }
            Settings.TransferConcurrency = count;
            SaveSettings();
            ScheduleQueue();
        });
        Dialogs.AddMenu(menu, "导入连接配置…", OpenConnectionBackup);
        Dialogs.AddMenu(menu, "导出连接配置…", () =>
        {
            var dialog = new SaveFileDialog { Filter = "JSON|*.json", FileName = "remote-workbench-connections.json" };
            if (dialog.ShowDialog(this) == true)
                Export(dialog.FileName, JsonSerializer.Serialize(Settings.Hosts.Select(h => h with { ProtectedSecret = null, KeyPath = "" }), StateStore.Json));
        });
        Dialogs.AddMenu(menu, "查看或导出诊断日志…", () =>
        {
            var path = Path.Combine(_store.DirectoryPath, "events.log");
            var log = File.Exists(path) ? File.ReadAllText(path) : "暂无诊断事件。";
            Dialogs.Info(this, "诊断日志预览", log);
            var dialog = new SaveFileDialog { Filter = "文本|*.txt", FileName = "remote-workbench-events.txt" };
            if (dialog.ShowDialog(this) == true) Export(dialog.FileName, log);
        });
        Dialogs.AddMenu(menu, "清空诊断日志…", () =>
        {
            if (!Dialogs.Confirm(this, "清空诊断日志", "这会清除本机当前和上一次的诊断日志。", "清空")) return;
            try
            {
                File.Delete(Path.Combine(_store.DirectoryPath, "events.log"));
                File.Delete(Path.Combine(_store.DirectoryPath, "events.log.previous"));
                Status("已清空诊断日志。");
            }
            catch (IOException error) { Status(error.Message); }
        });
        menu.IsOpen = true;
    }

    private void Export(string file, string content)
    {
        try { File.WriteAllText(file, content); Status("已导出 " + Path.GetFileName(file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status("导出失败。 " + ex.Message); }
    }

    private async void WindowClosing(object? sender, CancelEventArgs args)
    {
        if (_allowExit) return;
        args.Cancel = true;
        if (_closing) return;
        var unfinished = _jobs.Any(job => TransferStates.IsActive(job.State)) ||
            _running.Values.Any(run => run.Job.State == TransferStates.Paused);
        if (unfinished && !Dialogs.Confirm(this, "退出远程工作台", "未完成的任务将保留在队列中。下次继续时会核对已完成文件和已写入的临时数据。", "退出")) return;
        _closing = true;
        SystemEvents.UserPreferenceChanged -= FollowWindowsAppearance;
        _heartbeat.Stop();
        _settingsSave.Stop();
        SaveWorkspace();
        foreach (var tab in _sessions) StopSession(tab);
        foreach (var id in _watches.Keys.ToList()) StopWatch(id);
        foreach (var run in _running.Values) run.Cancellation.Cancel();
        try { await Task.WhenAll(_running.Values.Select(run => run.Task).Append(_pendingHistory)).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        PersistQueue();
        SaveSettings();
        TerminalView.Dispose();
        await Dispatcher.Yield(DispatcherPriority.Normal);
        _allowExit = true;
        Close();
    }
}

