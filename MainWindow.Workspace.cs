using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private void InitializeWorkspace()
    {
        var system = new FileSystem();
        _local = new(null, "本地文件", system, Directory.Exists(Settings.LocalPath) ? Settings.LocalPath! : system.Start, "本地文件");
        _fileWorkspaceVisited = IsFileWorkspace;
        if (_store.LastWorkspace is not { } layout) return;

        var byKey = new Dictionary<string, WorkspaceSession>();
        var ids = new HashSet<string>();
        foreach (var saved in layout.Sessions)
        {
            if (saved is null || !Guid.TryParseExact(saved.Id, "N", out var id) ||
                Settings.Hosts.Find(host => host.Id == saved.HostId) is not { } profile) continue;
            var tab = new WorkspaceSession(new(profile, "")) { Id = id.ToString("N") };
            if (tab.FileSessionKey != saved.FileSessionKey || !ids.Add(tab.Id)) continue;
            tab.FontSize = Math.Clamp(saved.FontSize, 9, 30);
            tab.TerminalLightOverride = saved.LightTheme;
            tab.PasteWithCtrlV = saved.PasteWithCtrlV;
            if (!string.IsNullOrWhiteSpace(saved.Alias)) tab.Rename(saved.Alias);
            _sessions.Add(tab);
            byKey.Add(tab.FileSessionKey, tab);
            if (saved.OfferedFileTab) _offeredFileTabs.Add(tab.FileSessionKey);
        }
        SourcePanel.RestoreLayout(layout.Left, byKey);
        TargetPanel.RestoreLayout(layout.Right, byKey);
        SessionTabs.SelectedItem = _sessions.FirstOrDefault(tab => tab.Id == layout.SelectedSessionId) ?? _sessions.FirstOrDefault();
        _fileWorkspaceVisited |= layout.VisitedFiles;
    }

    private void SaveWorkspace()
    {
        if (!_loaded) return;
        var sessions = _sessions.Select(tab => new SessionLayout(tab.Id, tab.Access.Profile.Id, tab.FileSessionKey,
            tab.Alias, tab.FontSize, tab.TerminalLightOverride, tab.PasteWithCtrlV, _offeredFileTabs.Contains(tab.FileSessionKey))).ToList();
        var layout = new WorkspaceLayout(sessions, Session?.Id, SourcePanel.CaptureLayout(), TargetPanel.CaptureLayout(), _fileWorkspaceVisited);
        try { _store.Write("workspace.json", layout); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Info(this, "无法保存工作区", ex.Message);
        }
    }

    private async void ReconnectFileSession(string key)
    {
        if (_sessions.FirstOrDefault(tab => tab.FileSessionKey == key) is { Lifetime: null } session)
            await ReconnectAsync(session, selectOpenedConnection: false);
    }
}
