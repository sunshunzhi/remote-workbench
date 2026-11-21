using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private const string TerminalOrigin = "https://terminal.remote-workbench.invalid/index.html";
    private readonly List<object> _pendingTerminal = [];
    private bool _terminalReady;
    private bool _terminalFailed;
    private WorkspaceSession? ActiveTerminal => IsFileWorkspace ? null : Session;

    private async Task InitializeTerminalAsync()
    {
        try
        {
            ApplyTerminalAppearance();
            var configuration = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(_store.DirectoryPath, "WebView2"));
            if (_closing) return;
            await TerminalView.EnsureCoreWebView2Async(configuration);
            var web = TerminalView.CoreWebView2;
            web.SetVirtualHostNameToFolderMapping("terminal.remote-workbench.invalid", Path.Combine(AppContext.BaseDirectory, "Terminal"), CoreWebView2HostResourceAccessKind.DenyCors);
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.NavigationStarting += (_, e) => e.Cancel = e.Uri != TerminalOrigin;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.WebMessageReceived += TerminalMessage;
            web.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) return;
                _terminalFailed = true;
                Status("无法加载本地终端组件。");
                RenderTerminal();
            };
            web.Navigate(TerminalOrigin);
        }
        catch (Exception ex)
        {
            if (_closing) return;
            _terminalFailed = true;
            Status("终端初始化失败，请检查 WebView2 运行时。 " + ex.Message);
            RenderTerminal();
        }
    }

    private async void TerminalMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != TerminalOrigin || args.WebMessageAsJson.Length > 1_500_000 || _closing) return;
        try
        {
            using var json = JsonDocument.Parse(args.WebMessageAsJson);
            var message = json.RootElement;
            var type = message.GetProperty("type").GetString();
            if (type == "ready")
            {
                _terminalReady = true;
                ApplyTerminalAppearance();
                SendTerminal("workspace", data: !IsFileWorkspace);
                foreach (var pending in _pendingTerminal) TerminalView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(pending));
                _pendingTerminal.Clear();
                RenderTerminal();
                return;
            }
            var tab = _sessions.FirstOrDefault(x => x.Id == message.GetProperty("id").GetString());
            if (tab is null) return;
            switch (type)
            {
                case "data" when tab == ActiveTerminal:
                    var text = message.GetProperty("data").GetString();
                    if (text is not null) QueueTerminalInput(tab, text);
                    break;
                case "resize" when tab == ActiveTerminal:
                    tab.Columns = (uint)Math.Clamp(message.GetProperty("cols").GetInt32(), 2, 1000);
                    tab.Rows = (uint)Math.Clamp(message.GetProperty("rows").GetInt32(), 2, 500);
                    if (tab.Shell is { } shell)
                        _ = Task.Run(() =>
                        {
                            try { shell.ChangeWindowSize(tab.Columns, tab.Rows, 0, 0); }
                            catch (Exception ex) when (ex is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException) { }
                        });
                    break;
                case "copy" when tab == ActiveTerminal:
                    var selection = message.GetProperty("data").GetString();
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (!_closing && tab == ActiveTerminal) await WriteTerminalClipboardAsync(selection);
                    break;
                case "paste" when tab == ActiveTerminal:
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    await PasteTerminalAsync(tab);
                    break;
                case "commands" when tab == ActiveTerminal:
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (tab == ActiveTerminal) await ShowCommandsAsync();
                    break;
                case "searchResult" when tab == ActiveTerminal:
                    Status(message.GetProperty("found").GetBoolean() ? "已定位匹配项。" : "终端中没有匹配项。");
                    break;
                case "snapshot" when _snapshotRequested == tab.Id:
                    _snapshotRequested = null;
                    var snapshot = message.GetProperty("data").GetString() ?? "";
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (_closing || tab != ActiveTerminal) break;
                    var dialog = new SaveFileDialog { Filter = "文本|*.txt", FileName = "ssh-terminal.txt" };
                    if (dialog.ShowDialog(this) == true) Export(dialog.FileName, snapshot);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ExternalException or ArgumentException)
        {
            Status("终端操作未完成。 " + ex.Message);
        }
    }

    private void ApplyTerminalAppearance()
    {
        var color = ((System.Windows.Media.SolidColorBrush)FindResource("TerminalBackground")).Color;
        TerminalView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        if (_terminalReady) SendTerminal("appTheme", data: _lightPalette);
    }

    private string? _snapshotRequested;

    private void SendTerminal(string type, WorkspaceSession? tab = null, object? data = null)
    {
        if (_terminalFailed || _closing) return;
        var message = new { type, id = tab?.Id, data };
        if (_terminalReady) TerminalView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        else if (_pendingTerminal.Count < 256) _pendingTerminal.Add(message);
    }

    private void RenderTerminal()
    {
        _commandPalette?.RefreshTarget();
        if (IsFileWorkspace) return;
        var tab = ActiveTerminal;
        var show = _terminalReady && !_terminalFailed && tab is not null;
        CopyTerminalButton.IsEnabled = show;
        PasteTerminalButton.IsEnabled = show && tab?.Input is not null;
        TerminalView.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        TerminalEmpty.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        EmptyNewConnection.Visibility = !_terminalFailed && tab is null ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = _terminalFailed ? "无法初始化终端" : tab is null ? "打开服务器连接" : "正在初始化终端…";
        EmptyHint.Text = _terminalFailed ? "请检查 WebView2 运行时。SFTP 文件操作可继续使用。" : tab is null
            ? "双击左侧服务器，或新建一个 SSH 连接。" : "终端组件准备好后会显示此会话。";
        if (_terminalReady) SendTerminal("select", tab, tab is null ? null :
            new { fontSize = tab.FontSize, lightTheme = tab.TerminalLightOverride, plainPaste = tab.PasteWithCtrlV });
    }

    private bool _terminalCopyPending;
    private bool _terminalPastePending;

    private async void TerminalShortcut(object sender, KeyEventArgs args)
    {
        if (!_terminalReady || _terminalFailed || _closing || ActiveTerminal is not { } tab) return;
        var modifiers = Keyboard.Modifiers;
        if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
        var control = (modifiers & ModifierKeys.Control) != 0;
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var copy = control && (args.Key == Key.C || (args.Key == Key.Insert && !shift));
        var paste = (control && args.Key == Key.V && (shift || tab.PasteWithCtrlV)) ||
                    (!control && shift && args.Key == Key.Insert);
        if (!copy && !paste) return;

        args.Handled = true;
        if (args.IsRepeat) return;
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (copy) await CopyTerminalAsync(tab, interruptWhenEmpty: args.Key == Key.C && !shift);
        else await PasteTerminalAsync(tab);
    }

    private async void CopyTerminalClick(object sender, RoutedEventArgs args)
    {
        if (ActiveTerminal is { } tab) await CopyTerminalAsync(tab);
    }

    private async void PasteTerminalClick(object sender, RoutedEventArgs args)
    {
        if (ActiveTerminal is { } tab) await PasteTerminalAsync(tab);
    }

    private void QueueTerminalInput(WorkspaceSession tab, string data)
    {
        if (tab.Input is { } input && !input.Writer.TryWrite(System.Text.Encoding.UTF8.GetBytes(data)))
            Status("终端输入正在排队，请稍后重试。");
    }

    private async Task<T?> ReadTerminalAsync<T>(WorkspaceSession tab, string method)
    {
        var id = JsonSerializer.Serialize(tab.Id);
        var json = await TerminalView.CoreWebView2.ExecuteScriptAsync($"window.remoteWorkbenchClipboard.{method}({id})");
        return JsonSerializer.Deserialize<T>(json);
    }

    private async Task CopyTerminalAsync(WorkspaceSession tab, bool interruptWhenEmpty = false)
    {
        if (_terminalCopyPending || _closing || tab != ActiveTerminal || !_terminalReady || _terminalFailed) return;
        _terminalCopyPending = true;
        var input = tab.Input;
        try
        {
            var selected = await ReadTerminalAsync<string>(tab, "selection");
            if (_closing || tab != ActiveTerminal) return;
            if (selected is null)
            {
                Status("终端选区暂不可用，请重新选中文本。");
                return;
            }
            if (selected.Length == 0 && interruptWhenEmpty)
            {
                if (tab.Input == input) QueueTerminalInput(tab, "\u0003");
            }
            else
                await WriteTerminalClipboardAsync(selected);
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or JsonException)
        {
            Status("暂时无法获取终端选区，请重新选择后复制。");
        }
        finally
        {
            _terminalCopyPending = false;
        }
    }

    private async Task WriteTerminalClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            Status("请先选中要复制的终端文本。");
            return;
        }
        try
        {
            await ClipboardAccess.RunAsync(() => Clipboard.SetText(text, TextDataFormat.UnicodeText));
            Status("已复制终端文本。");
        }
        catch (ExternalException)
        {
            Status("无法写入 Windows 剪贴板，请重试。");
        }
    }

    private async Task PasteTerminalAsync(WorkspaceSession tab)
    {
        if (_terminalPastePending || _closing || tab != ActiveTerminal) return;
        if (!_terminalReady || _terminalFailed || tab.Input is not { } input)
        {
            Status("连接到 SSH 终端后可以粘贴文本。");
            return;
        }
        _terminalPastePending = true;
        try
        {
            var text = await ClipboardAccess.RunAsync(() => Clipboard.GetText(TextDataFormat.UnicodeText));
            if (string.IsNullOrEmpty(text)) { Status("剪贴板中没有可粘贴的文本。"); return; }
            if (text.Length > 256 * 1024) { Status("剪贴板文本过长，建议分段粘贴。"); return; }
            if (_closing || tab != ActiveTerminal || tab.Input != input) return;
            if (text.IndexOfAny(['\r', '\n']) >= 0 &&
                !Dialogs.Confirm(this, "确认多行粘贴", $"{tab.Access.Profile.Name} · {tab.Access.Profile.Endpoint}\n\n{text[..Math.Min(360, text.Length)]}" +
                    (text.Length > 360 ? "…" : ""), "粘贴")) return;
            if (_closing || tab != ActiveTerminal || tab.Input != input) return;
            await PasteTextAsync(tab, input, text);
        }
        catch (ExternalException)
        {
            Status("无法读取剪贴板或终端状态，请重试。");
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            Status("暂时无法读取终端状态，请重试粘贴。");
        }
        finally
        {
            _terminalPastePending = false;
        }
    }

    private async Task PasteTextAsync(WorkspaceSession tab, Channel<byte[]> input, string text)
    {
        var bracketed = await ReadTerminalAsync<bool>(tab, "bracketedPaste");
        if (_closing || tab != ActiveTerminal || tab.Input != input) return;
        var payload = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (bracketed) payload = "\u001b[200~" + payload + "\u001b[201~";
        FocusTerminal(tab);
        QueueTerminalInput(tab, payload);
    }

    private CommandPaletteWindow? _commandPalette;

    private async void OpenCommands(object sender, RoutedEventArgs args) => await ShowCommandsAsync();

    private async void CommandPaletteShortcut(object sender, KeyEventArgs args)
    {
        if (IsFileWorkspace || args.Key != Key.P || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return;
        args.Handled = true;
        if (args.IsRepeat) return;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await ShowCommandsAsync();
    }

    private async Task ShowCommandsAsync()
    {
        if (_closing || IsFileWorkspace || _commandPalette is not null) return;
        var tab = ActiveTerminal;
        var input = tab?.Input;
        bool CanInsert() => !_closing && _terminalReady && !_terminalFailed && input is not null &&
            tab == ActiveTerminal && tab?.Input == input;
        try
        {
            var endpoint = tab is null ? null : $"{tab.TabName} · {tab.Access.Profile.Username}@{tab.Access.Profile.Endpoint}";
            var library = new CommandLibrary(_store);
            _commandPalette = new CommandPaletteWindow(this, library, library.Load(), endpoint, CanInsert);
            if (_commandPalette.ShowDialog() == true && _commandPalette.Chosen is { } command && CanInsert())
                await PasteTextAsync(tab!, input!, command.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or InvalidOperationException or JsonException)
        {
            Status("常用命令操作未完成。 " + ex.Message);
        }
        finally { _commandPalette = null; }
    }

    private void FocusTerminal(object sender, RoutedEventArgs args)
    {
        if (ActiveTerminal is { } tab && _terminalReady) FocusTerminal(tab);
    }

    private void FocusTerminal(WorkspaceSession tab)
    {
        TerminalView.Focus();
        SendTerminal("focus", tab);
    }

    private void TerminalOptions(object sender, RoutedEventArgs args)
    {
        if (ActiveTerminal is not { } tab) return;
        var menu = Dialogs.Menu((FrameworkElement)sender);
        Dialogs.AddMenu(menu, "搜索终端输出…", () =>
        {
            var query = Dialogs.Text(this, "搜索终端内容", tab.TabName, "");
            if (!string.IsNullOrEmpty(query)) SendTerminal("search", tab, query);
        });
        Dialogs.AddMenu(menu, "复制选中文本", () => CopyTerminalAsync(tab), shortcut: "Ctrl+C").IsEnabled = CopyTerminalButton.IsEnabled;
        Dialogs.AddMenu(menu, "粘贴剪贴板文本", () => PasteTerminalAsync(tab), shortcut: "Ctrl+Shift+V");
        Dialogs.AddMenu(menu, tab.PasteWithCtrlV ? "将 Ctrl+V 交给远程程序" : "用 Ctrl+V 粘贴", () =>
        {
            tab.PasteWithCtrlV = !tab.PasteWithCtrlV;
            SendTerminal("pasteShortcut", tab, tab.PasteWithCtrlV);
            Status(tab.PasteWithCtrlV ? "Ctrl+V 用于粘贴。" : "Ctrl+V 将发送给远程程序，可用 Ctrl+Shift+V 粘贴。");
        });
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, "增大字号", () => SendTerminal("font", tab, tab.FontSize = Math.Min(30, tab.FontSize + 1)));
        Dialogs.AddMenu(menu, "减小字号", () => SendTerminal("font", tab, tab.FontSize = Math.Max(9, tab.FontSize - 1)));
        var terminalIsLight = tab.TerminalLightOverride ?? _lightPalette;
        Dialogs.AddMenu(menu, terminalIsLight ? "使用深色终端" : "使用浅色终端", () =>
        {
            tab.TerminalLightOverride = !terminalIsLight;
            SendTerminal("theme", tab, tab.TerminalLightOverride);
        });
        if (tab.TerminalLightOverride.HasValue)
            Dialogs.AddMenu(menu, "终端跟随应用主题", () =>
            {
                tab.TerminalLightOverride = null;
                SendTerminal("theme", tab);
            });
        Dialogs.AddMenu(menu, "重命名会话标签…", () =>
        {
            var label = Dialogs.Text(this, "重命名会话标签", tab.Access.Profile.Endpoint, tab.TabName);
            if (label is not null)
            {
                tab.Rename(label.Trim());
                RefreshWorkspace();
            }
        });
        Dialogs.AddMenu(menu, "保存终端记录…", () =>
        {
            if (!Dialogs.Confirm(this, "保存终端记录", "终端输出可能包含敏感信息。请验证内容后再与他人共享。", "保存")) return;
            _snapshotRequested = tab.Id;
            SendTerminal("snapshot", tab);
        });
        menu.IsOpen = true;
    }
}

