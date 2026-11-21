using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using RemoteWorkbench;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class WorkspaceChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static MainWindow OpenWindow()
    {
        var window = new MainWindow();
        typeof(MainWindow).GetMethod("InitializeWorkspace", Private)!.Invoke(window, null);
        typeof(MainWindow).GetField("_loaded", Private)!.SetValue(window, true);
        typeof(MainWindow).GetMethod("RefreshWorkspace", Private)!.Invoke(window, null);
        return window;
    }

    private static SessionLayout Session(HostProfile profile, string alias)
    {
        var session = new WorkspaceSession(new(profile, ""));
        return new(session.Id, profile.Id, session.FileSessionKey, alias, 19, true, false, true);
    }

    private static async Task WaitForPath(FilePanel panel, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (panel.CurrentPath != path) await Task.Delay(15, timeout.Token);
    }

    private static ListBox Tabs(FilePanel panel) => (ListBox)panel.FindName("FileTabs");

    public static async Task LocalAsync(DirectoryInfo root)
    {
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", root.CreateSubdirectory("layouts").FullName);
        try
        {
            var store = new StateStore();
            var profile = new HostProfile { Name = "fixture", Host = "a.example", Username = "tester" };
            store.Settings.Hosts.Add(profile);
            store.Settings.LocalPath = root.FullName;
            store.Save();
            var legacy = OpenWindow();
            var left = (FilePanel)legacy.FindName("SourcePanel");
            var right = (FilePanel)legacy.FindName("TargetPanel");
            await WaitForPath(left, root.FullName);
            LocalChecks.Check(Tabs(left).Items.Count == 1 && Tabs(right).Items.Count == 0, "Old settings retain the original file pane defaults");

            var a = Session(profile, "日志");
            var b = Session(profile, "服务");
            var stale = Session(profile with { Username = "previous" }, "旧账号");
            var deleted = Session(profile with { Id = Guid.NewGuid() }, "已删除");
            var directory = root.CreateSubdirectory("工作区").FullName;
            var local = new FileTabLayout(null, [root.FullName, directory, root.FullName], 1, "中文", true, true, FileSortField.Modified, true);
            var remote = new FileTabLayout(b.FileSessionKey, ["/", "/var/log"], 1, "", false, false);
            var layout = new WorkspaceLayout([a, stale, b, deleted], b.Id, new([local], 0),
                new([remote with { SessionKey = stale.FileSessionKey }, remote], 1), true);
            store.Write("workspace.json", layout);
            var restored = OpenWindow();
            left = (FilePanel)restored.FindName("SourcePanel");
            right = (FilePanel)restored.FindName("TargetPanel");
            await WaitForPath(left, directory);
            var sessions = (ListBox)restored.FindName("SessionTabs");
            var active = (WorkspaceSession)sessions.SelectedItem;
            LocalChecks.Check(sessions.Items.Count == 2 && ((WorkspaceSession)sessions.Items[0]).Id == a.Id && active.Id == b.Id &&
                active.Alias == "服务" && active.FontSize == 19 && active.TerminalLightOverride == true && !active.PasteWithCtrlV &&
                active.Lifetime is null && active.Place is null, "Duplicate SSH sessions restore separately and stale endpoints are skipped");
            LocalChecks.Check(Tabs(right).Items.Count == 1 && ((Button)right.FindName("ReconnectFilesButton")).Visibility == Visibility.Visible &&
                ((TextBox)left.FindName("NameFilter")).Text == "中文", "Restored panes show the saved filter and an offline reconnect action");
            active.Rename("已修改");
            var closed = new TaskCompletionSource();
            restored.Closed += (_, _) => closed.TrySetResult();
            restored.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var saved = new StateStore().LastWorkspace!;
            var tab = saved.Left.Tabs.Single();
            LocalChecks.Check(saved.SelectedSessionId == b.Id && saved.Sessions[1].Alias == "已修改" &&
                tab.History.SequenceEqual(local.History) && tab.HistoryIndex == 1 && tab.FilterOpen && tab.ShowHidden &&
                tab.SortBy == FileSortField.Modified && tab.SortDescending &&
                saved.Right.SelectedIndex == 0 && saved.Right.Tabs.Single().SessionKey == b.FileSessionKey,
                "Closing the window saves selections, directory history and per-tab options");
            store.Write("workspace.json", saved with { Left = new([], -1),
                Right = new([local with { History = [Path.Combine(root.FullName, "missing")], HistoryIndex = 0 }], 0) });
            var fallback = OpenWindow();
            await WaitForPath((FilePanel)fallback.FindName("TargetPanel"), directory);
            LocalChecks.Check(Tabs((FilePanel)fallback.FindName("SourcePanel")).Items.Count == 0,
                "An intentionally empty left pane stays empty and a missing directory falls back to the start path");
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
    }

    public static async Task RemoteAsync(ConnectionAccess access, string fingerprint, string root, string path)
    {
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", Path.Combine(root, "restore-reconnect"));
        try
        {
            var store = new StateStore();
            store.Settings.Hosts.Add(access.Profile.WithSecret(access.Secret));
            store.Settings.Workspace = WorkspaceMode.Files;
            store.Save();
            store.RememberFingerprint(access.Profile.TrustKey, fingerprint);
            var a = Session(access.Profile, "one");
            var b = Session(access.Profile, "two");
            store.Write("workspace.json", new WorkspaceLayout([a, b], a.Id,
                new([new(b.FileSessionKey, ["/", path], 1, "", false, false)], 0), new([], -1), true));
            var window = OpenWindow();
            var left = (FilePanel)window.FindName("SourcePanel");
            var sessions = (ListBox)window.FindName("SessionTabs");
            var target = (WorkspaceSession)sessions.Items[1];
            try
            {
                ((Button)left.FindName("ReconnectFilesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForPath(left, path);
                LocalChecks.Check(target.IsOnline && left.Place == target.Place && ((WorkspaceSession)sessions.SelectedItem).Id == a.Id &&
                    ((WorkspaceSession)sessions.Items[0]).Lifetime is null && Tabs((FilePanel)window.FindName("TargetPanel")).Items.Count == 0,
                    "Reconnecting the restored left SFTP tab opens its original remote directory on the matching session only");
            }
            finally { typeof(MainWindow).GetMethod("StopSession", Private)!.Invoke(window, [target, "已断开"]); }
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
    }
}
