using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private bool _hostListUpdating;

    private bool VerifyHost(HostIdentity identity) => Dispatcher.Invoke(() => !_closing && Dialogs.Confirm(this,
        "核对服务器指纹",
        $"{identity.Profile.Name} · {identity.Profile.Endpoint}\n算法  {identity.Algorithm}\n{identity.Fingerprint}\n\n请与管理员提供的指纹核对后再信任。",
        "信任并连接"));

    private void HostSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loaded && !_hostListUpdating && SelectedProfile is { } profile)
        {
            Settings.SelectedHost = profile.Id;
            DeferSave();
        }
    }

    private void FilterHosts(object sender, TextChangedEventArgs args)
    {
        if (_loaded) FillHosts();
    }

    private void FillHosts(Guid? id = null)
    {
        var search = HostSearch.Text.Trim();
        var selected = id ?? SelectedProfile?.Id ?? Settings.SelectedHost;
        var rows = Settings.Hosts
            .Where(x => search.Length == 0 || new[] { x.Name, x.Host, x.Username, x.Group }
                .Any(y => y.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
            .OrderByDescending(x => x.Favorite).ThenBy(x => x.Group).ThenBy(x => x.Name)
            .Select(host => new HostRow(host, _sessions.Where(x => x.Access.Profile.Id == host.Id)
                .OrderByDescending(x => x.IsOnline).FirstOrDefault()?.Status ?? "已断开")).ToList();
        _hostListUpdating = true;
        HostList.ItemsSource = rows;
        HostList.SelectedItem = rows.FirstOrDefault(x => x.Profile.Id == selected);
        _hostListUpdating = false;
        HostListEmpty.Text = Settings.Hosts.Count == 0 ? "还没有保存的服务器" : "没有匹配的服务器";
        HostListEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NewHost(object sender, RoutedEventArgs args) => EditProfile(null);

    private void EditProfile(HostProfile? existing, bool copying = false)
    {
        if (existing is not null)
            existing = Settings.Hosts.Find(x => x.Id == existing.Id) ?? existing;
        if (Dialogs.Host(this, existing, copying) is not { } updated) return;
        var old = Settings.Hosts.FindIndex(x => x.Id == updated.Profile.Id);
        var previous = old < 0 ? null : Settings.Hosts[old];
        var previousSelection = Settings.SelectedHost;
        if (old < 0) Settings.Hosts.Add(updated.Profile);
        else Settings.Hosts[old] = updated.Profile;
        Settings.SelectedHost = updated.Profile.Id;
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (previous is null) Settings.Hosts.RemoveAt(Settings.Hosts.Count - 1);
            else Settings.Hosts[old] = previous;
            Settings.SelectedHost = previousSelection;
            Dialogs.Info(this, "无法保存连接配置", ex.Message);
            return;
        }
        _rememberRequests.Remove(updated.Profile.Id);
        if (updated.SessionSecret is not null) _secrets[updated.Profile.Id] = updated.SessionSecret;
        else if (previous is not null && (!previous.HasSameAuthenticationAs(updated.Profile) ||
                 previous.ProtectedSecret != updated.Profile.ProtectedSecret)) _secrets.Remove(updated.Profile.Id);
        FillHosts(updated.Profile.Id);
        SyncMonitoring();
        Status($"已保存 {updated.Profile.Name}。");
    }

    private void CopyProfile(Guid id)
    {
        if (Settings.Hosts.Find(profile => profile.Id == id) is not { } source) return;
        EditProfile(source with { Id = Guid.NewGuid(), Name = source.Name + " 副本" }, copying: true);
    }

    private WorkspaceSession? PreferredSession(HostProfile host) => _sessions
        .Where(tab => tab.Access.Profile.Id == host.Id).Reverse()
        .OrderByDescending(tab => tab.IsOnline).ThenByDescending(tab => tab.Lifetime is not null)
        .FirstOrDefault();

    private ListBoxItem? HostContainer(object source) => source is DependencyObject element
        ? ItemsControl.ContainerFromElement(HostList, element) as ListBoxItem
        : null;

    private void HostRightClick(object sender, MouseButtonEventArgs args)
    {
        if (HostContainer(args.OriginalSource) is not { Content: HostRow row } container) return;
        args.Handled = true;
        HostList.SelectedItem = row;
        container.Focus();
        OpenHostMenu(container, row.Profile, PlacementMode.MousePoint);
    }

    private void OpenHostMenu(FrameworkElement target, HostProfile profile, PlacementMode placement)
    {
        CreateHostMenu(target, profile, placement).IsOpen = true;
    }

    private ContextMenu CreateHostMenu(FrameworkElement target, HostProfile profile, PlacementMode placement)
    {
        var menu = Dialogs.Menu(target, placement);
        var session = PreferredSession(profile);
        Dialogs.AddMenu(menu, session?.Lifetime is not null ? "打开会话" : "连接", () => OpenProfileAsync(profile), "›_", "Enter");
        Dialogs.AddMenu(menu, "在新标签页连接", () => OpenProfileAsync(profile, true), "＋");
        if (session is not null)
        {
            if (session.Status is not ("连接中" or "重连中"))
                Dialogs.AddMenu(menu, "重新连接", () => ReconnectAsync(session), "↻");
            if (session.Lifetime is not null)
                Dialogs.AddMenu(menu, session.IsOnline ? "断开连接" : "取消连接", () => Disconnect(session), "⏻");
        }
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, "编辑连接…", () => EditProfile(profile), "✎", "F2");
        Dialogs.AddMenu(menu, "监控设置…", () => EditHostMonitoring(profile), "▥");
        Dialogs.AddMenu(menu, "复制配置…", () => CopyProfile(profile.Id), "▣");
        Dialogs.AddMenu(menu, profile.Favorite ? "取消收藏" : "收藏", () =>
        {
            UpdateProfile(profile.Id, current => current with { Favorite = !current.Favorite });
            FillHosts(profile.Id);
        }, profile.Favorite ? "★" : "☆");
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, "主机指纹…", () =>
        {
            if (_store.TrustError is { } error) { Dialogs.Info(this, "指纹记录无法读取", error); return; }
            var fingerprint = _store.Fingerprint(profile.TrustKey);
            if (fingerprint is null) { Status("尚未保存此主机的指纹。"); return; }
            if (Dialogs.Confirm(this, "重置信任记录", $"{profile.Endpoint}\n{fingerprint}\n下次连接时需要重新核对指纹。", "重置"))
            {
                try { _store.ForgetFingerprint(profile.TrustKey); Status("已重置信任记录。"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status(ex.Message); }
            }
        }, "⚿");
        Dialogs.AddMenu(menu, "删除连接配置…", () =>
        {
            if (_sessions.Any(x => x.Access.Profile.Id == profile.Id))
            {
                Status("请先关闭此服务器的会话标签。");
                return;
            }
            if (!Dialogs.Confirm(this, "删除连接配置", $"{profile.Name} · {profile.Endpoint}", "删除")) return;
            Settings.Hosts.RemoveAll(x => x.Id == profile.Id);
            _secrets.Remove(profile.Id);
            _rememberRequests.Remove(profile.Id);
            if (Settings.SelectedHost == profile.Id) Settings.SelectedHost = null;
            SaveSettings();
            FillHosts();
        }, "×", dangerous: true);
        return menu;
    }

    private void UpdateProfile(Guid id, Func<HostProfile, HostProfile> update)
    {
        var old = Settings.Hosts.FindIndex(x => x.Id == id);
        if (old >= 0) Settings.Hosts[old] = update(Settings.Hosts[old]);
        SaveSettings();
    }

    private async void HostKeyDown(object sender, KeyEventArgs args)
    {
        if (SelectedProfile is not { } profile) return;
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        switch (key)
        {
            case Key.Enter:
                args.Handled = true;
                await OpenProfileAsync(profile);
                break;
            case Key.F2:
                args.Handled = true;
                EditProfile(profile);
                break;
            case Key.Apps:
            case Key.F10 when Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                args.Handled = true;
                var anchor = HostList.ItemContainerGenerator.ContainerFromItem(HostList.SelectedItem) as FrameworkElement;
                OpenHostMenu(anchor ?? HostList, profile, PlacementMode.Bottom);
                break;
        }
    }

    private async void OpenClickedHost(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left || HostContainer(args.OriginalSource)?.Content is not HostRow row) return;
        args.Handled = true;
        await OpenProfileAsync(row.Profile);
    }

    private void SessionTabRightClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(SessionTabs, source) is not ListBoxItem { Content: WorkspaceSession tab } item) return;
        args.Handled = true;
        CreateSessionMenu(item, tab, PlacementMode.MousePoint).IsOpen = true;
    }

    private void SessionTabKeyDown(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key != Key.Apps && (key != Key.F10 || !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        if (Session is not { } tab) return;
        args.Handled = true;
        var anchor = SessionTabs.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;
        CreateSessionMenu(anchor ?? SessionTabs, tab, PlacementMode.Bottom).IsOpen = true;
    }

    private ContextMenu CreateSessionMenu(FrameworkElement target, WorkspaceSession tab, PlacementMode placement)
    {
        var menu = Dialogs.Menu(target, placement);
        Dialogs.AddMenu(menu, "复制标签页", () => OpenProfileAsync(tab.Access.Profile, newTab: true, sourceTab: tab), "＋");
        Dialogs.AddMenu(menu, "复制配置…", () => CopyProfile(tab.Access.Profile.Id), "▣");
        return menu;
    }

    private async Task OpenProfileAsync(HostProfile profile, bool newTab = false, WorkspaceSession? sourceTab = null)
    {
        if (_closing) return;
        if (!newTab && PreferredSession(profile) is { } existing)
        {
            if (!existing.IsOnline && existing.Lifetime is null && GetAccess(profile, true, offerRemember: true) is { } retry)
            {
                existing.Access = retry;
                SelectOpenedConnection(existing);
                await ConnectAsync(existing);
            }
            else SelectOpenedConnection(existing);
            return;
        }
        var access = GetAccess(profile, true, offerRemember: true);
        if (access is null) return;
        var tab = new WorkspaceSession(access);
        if (sourceTab is not null)
        {
            tab.FontSize = sourceTab.FontSize;
            tab.TerminalLightOverride = sourceTab.TerminalLightOverride;
            tab.PasteWithCtrlV = sourceTab.PasteWithCtrlV;
            if (sourceTab.Alias is { } alias) tab.Rename(alias);
        }
        _sessions.Add(tab);
        SelectOpenedConnection(tab);
        await ConnectAsync(tab);
    }

    private void SelectOpenedConnection(WorkspaceSession tab)
    {
        if (IsFileWorkspace) UpdateFilePlaces(tab);
        if (!IsFileWorkspace || Session is null) SessionTabs.SelectedItem = tab;
    }

    private async Task ConnectAsync(WorkspaceSession tab)
    {
        var access = tab.Access;
        var attempt = new CancellationTokenSource();
        tab.Lifetime = attempt;
        var ct = attempt.Token;
        tab.SetStatus("连接中");
        RefreshWorkspace();
        SendTerminal("text", tab, $"\r\n\x1b[36m连接到 {access.Profile.Endpoint}…\x1b[0m\r\n");
        Exception? shellError = null;
        Exception? sftpError = null;
        try
        {
            try
            {
                var client = await Task.Run(() => _ssh.OpenShellConnectionAsync(access, ct), ct);
                if (ct.IsCancellationRequested) { client.Dispose(); return; }
                tab.Client = client;
                var shell = await Task.Run(() => client.CreateShellStream("xterm-256color", tab.Columns, tab.Rows, 0, 0, 64 * 1024), ct);
                if (ct.IsCancellationRequested) { shell.Dispose(); return; }
                tab.Shell = shell;
                var queue = Channel.CreateBounded<byte[]>(128);
                tab.Input = queue;
                _ = PumpTerminalAsync(tab, shell, ct);
                _ = PumpInputAsync(tab, shell, queue, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                shellError = ex;
                tab.Client?.Dispose();
                tab.Client = null;
                if (ex is HostKeyRejectedException or SshAuthenticationException) throw;
                SendTerminal("text", tab, "\r\n无法打开远程终端，正在尝试打开 SFTP 文件服务。\r\n");
            }

            try
            {
                var files = await Task.Run(() => _ssh.OpenFilesAsync(access, ct), ct);
                if (ct.IsCancellationRequested) { files.Dispose(); return; }
                tab.Sftp = files;
                var system = new FileSystem(files);
                tab.Place = new FilePlace(access.Profile.Id, "远程 · " + tab.FileTitle, system,
                    string.IsNullOrWhiteSpace(access.Profile.StartPath) ? system.Start : access.Profile.StartPath, tab.FileTitle, tab.FileSessionKey);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                sftpError = ex;
            }

            if (ct.IsCancellationRequested) return;
            if (!tab.IsOnline) throw sftpError ?? shellError ?? new IOException("服务器没有提供可用的终端或文件服务。");
            var state = tab.Shell is null ? "SFTP 在线" : tab.Sftp is null ? "SSH 在线" : "在线";
            var explanation = shellError is not null ? "终端：" + SshTransport.Explain(shellError) :
                sftpError is not null ? "SFTP：" + SshTransport.Explain(sftpError) : "";
            tab.SetStatus(state, explanation);
            _store.Log("connection", state);
            var connectionMessage = explanation.Length > 0 ? $"{tab.TabName} · {explanation}" : $"{tab.TabName} 已连接。";
            Status(connectionMessage + RememberConnectedPassword(access));
            RefreshWorkspace();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            StopSession(tab, "连接失败");
            var message = ex is SshAuthenticationException
                ? RejectConnectionSecret(access) ?? SshTransport.Explain(ex)
                : SshTransport.Explain(ex);
            tab.SetStatus("连接失败", message);
            SendTerminal("text", tab, "\r\n连接失败。详情见状态栏。\r\n");
            _store.Log("connection", ex.GetType().Name);
            Status($"{tab.TabName} · {message}");
            RefreshWorkspace();
            Dialogs.Info(this, "连接失败", $"{access.Profile.Endpoint}\n{message}");
        }
        finally
        {
            if (IsRememberRequest(access)) _rememberRequests.Remove(access.Profile.Id);
        }
    }

    private async Task PumpTerminalAsync(WorkspaceSession tab, ShellStream shell, CancellationToken ct)
    {
        try
        {
            var buffer = new byte[32 * 1024];
            while (!ct.IsCancellationRequested)
            {
                var count = await shell.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (count == 0) break;
                var data = Convert.ToBase64String(buffer, 0, count);
                await Dispatcher.InvokeAsync(() => SendTerminal("write", tab, data), DispatcherPriority.Background, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or SshException or OperationCanceledException or ObjectDisposedException) { }
        if (!ct.IsCancellationRequested) await Dispatcher.InvokeAsync(() => OnTerminalEnded(tab, shell));
    }

    private async Task PumpInputAsync(WorkspaceSession tab, ShellStream shell, Channel<byte[]> input, CancellationToken ct)
    {
        try
        {
            await Task.Run(async () =>
            {
                await foreach (var bytes in input.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await shell.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
                    await shell.FlushAsync(ct).ConfigureAwait(false);
                }
            }, ct);
        }
        catch (Exception ex) when (ex is IOException or SshException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) Status($"{tab.TabName} 终端已停止接收输入。");
        }
    }

    private void OnTerminalEnded(WorkspaceSession tab, ShellStream shell)
    {
        if (tab.Shell != shell || _closing) return;
        var client = tab.Client;
        tab.Shell = null;
        tab.Client = null;
        tab.Input?.Writer.TryComplete();
        tab.Input = null;
        _ = Task.Run(() => { shell.Dispose(); client?.Dispose(); });
        SendTerminal("text", tab, "\r\n\x1b[33m[SSH 会话已断开]\x1b[0m\r\n");
        if (tab.Sftp?.IsConnected == true) tab.SetStatus("SFTP 在线", "SSH 终端已断开。");
        else if (tab.Status != "连接中") StopSession(tab);
        RefreshWorkspace();
    }

    private void StopSession(WorkspaceSession tab, string status = "已断开")
    {
        var source = tab.Lifetime;
        var client = tab.Client;
        var shell = tab.Shell;
        var sftp = tab.Sftp;
        tab.Lifetime = null;
        tab.Client = null;
        tab.Shell = null;
        tab.Sftp = null;
        tab.Place = null;
        tab.Input?.Writer.TryComplete();
        tab.Input = null;
        source?.Cancel();
        tab.SetStatus(status);
        _ = Task.Run(() =>
        {
            shell?.Dispose();
            client?.Dispose();
            sftp?.Dispose();
            source?.Dispose();
        });
    }

    private async void Reconnect(object sender, RoutedEventArgs args)
    {
        if (Session is { } tab) await ReconnectAsync(tab);
    }

    private async Task ReconnectAsync(WorkspaceSession tab, bool selectOpenedConnection = true)
    {
        if (!_sessions.Contains(tab)) return;
        var profile = Settings.Hosts.FirstOrDefault(x => x.Id == tab.Access.Profile.Id) ?? tab.Access.Profile;
        if (GetAccess(profile, true, offerRemember: true) is not { } access) return;
        StopSession(tab, "重连中");
        tab.Access = access;
        if (selectOpenedConnection) SelectOpenedConnection(tab);
        await ConnectAsync(tab);
    }

    private void Disconnect(object sender, RoutedEventArgs args)
    {
        if (Session is { } tab) Disconnect(tab);
    }

    private void Disconnect(WorkspaceSession tab)
    {
        if (tab.Lifetime is null) return;
        StopSession(tab);
        SendTerminal("text", tab, "\r\n\x1b[33m[已断开连接]\x1b[0m\r\n");
        RefreshWorkspace();
        _store.Log("connection", "disconnected");
    }

    private void CloseSession(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: WorkspaceSession tab }) return;
        var index = _sessions.IndexOf(tab);
        var active = Session == tab;
        StopSession(tab);
        SendTerminal("close", tab);
        _sessions.Remove(tab);
        if (active && _sessions.Count > 0) SessionTabs.SelectedIndex = Math.Min(index, _sessions.Count - 1);
        RefreshWorkspace();
    }

    private void CheckConnections()
    {
        var changed = false;
        foreach (var tab in _sessions)
        {
            if (tab.Status is "连接中" or "重连中" || tab.Lifetime is null) continue;
            if (tab.Sftp is { IsConnected: false } files)
            {
                tab.Sftp = null;
                tab.Place = null;
                _ = Task.Run(files.Dispose);
                tab.SetStatus(tab.Shell is not null ? "SSH 在线" : "已断开", "SFTP 已中断。");
                changed = true;
            }
            if (!tab.IsOnline)
            {
                StopSession(tab);
                SendTerminal("text", tab, "\r\n\x1b[33m[网络连接已中断]\x1b[0m\r\n");
                changed = true;
            }
        }
        if (changed) RefreshWorkspace();
    }
}

