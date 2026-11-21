using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public sealed record FilePlace(Guid? HostId, string Label, FileSystem Files, string Start, string TabTitle, string? SessionKey = null);

public partial class FilePanel : UserControl
{
    private HashSet<string> _bookmarks = [];
    private Point? _dragStart;
    private sealed record DragSelection(FilePanel Origin, IReadOnlyList<FileEntry> Entries);

    public event Action? BookmarksChanged;
    public void UseBookmarks(HashSet<string> bookmarks) => _bookmarks = bookmarks;
    private CancellationTokenSource? _navigation;
    private int _tabActivation;
    private FilePlace? _place;
    private string _path = "";

    public event Action<FilePanel, IReadOnlyList<FileEntry>>? TransferRequested;
    public event Action<FilePanel, string[]>? UploadRequested;
    public event Action<FilePanel, IReadOnlyList<FileEntry>>? CopyRequested;
    public event Action<FilePanel>? PasteRequested;
    public event Action<string>? StatusChanged;
    public event Action<string>? LocalPathChanged;
    public event Action<string>? ReconnectRequested;

    public FilePlace? Place => _place;
    public string CurrentPath => _path;

    public FilePanel()
    {
        InitializeComponent();
        FileTabs.ItemsSource = _fileTabs;
    }

    public Task RefreshAsync() => _place is null || _path.Length == 0
        ? Task.CompletedTask : NavigateAsync(_path, record: false);

    internal Task RefreshIfIdleAsync() => _navigation is null ? RefreshAsync() : Task.CompletedTask;

    private async Task ActivateTabAsync(FileLocationTab? tab, FilePlace? place)
    {
        var activation = ++_tabActivation;
        _navigation?.Cancel();
        _activeTab = tab;
        _place = place;
        _path = "";
        PathInput.Text = "";
        FileGrid.ItemsSource = null;
        if (tab is not null) ApplySort(tab);
        NameFilter.Text = tab?.Filter ?? "";
        NameFilterRow.Visibility = tab?.FilterOpen == true ? Visibility.Visible : Visibility.Collapsed;
        PermissionsColumn.Visibility = place?.Files.IsRemote == true ? Visibility.Visible : Visibility.Collapsed;
        var available = tab is not null && place is not null;
        FileActions.Visibility = FileGrid.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        FileEmpty.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        UpdateReconnectButton();
        if (tab is null || place is null)
        {
            FileEmptyTitle.Text = tab is null ? "打开文件位置" : "文件连接已断开";
            FileEmptyHint.Text = tab?.LocationHint ?? "浏览本地目录或已连接的服务器。";
            FileStatus.Text = tab is null ? "点击＋新建文件标签" : "该服务器的 SFTP 当前不可用，请重新连接。";
            return;
        }

        var initial = tab.Directory ?? place.Start;
        var candidates = new[] { initial, place.Start, place.Files.Start }.Distinct();
        foreach (var candidate in candidates)
        {
            var navigated = await NavigateAsync(candidate);
            if (_tabActivation != activation || _navigation is not null) return;
            if (navigated)
            {
                if (candidate != initial) FileStatus.Text = $"无法打开 {initial}，已转到 {candidate}。";
                return;
            }
            if (_path.Length > 0) return;
        }
    }

    private void UpdateReconnectButton() => ReconnectFilesButton.Visibility =
        _activeTab?.SessionKey is { } key && _offlineSessions.Contains(key) ? Visibility.Visible : Visibility.Collapsed;

    private void ReconnectFiles(object sender, RoutedEventArgs args)
    {
        if (_activeTab?.SessionKey is { } key && _offlineSessions.Contains(key)) ReconnectRequested?.Invoke(key);
    }

    private async Task<bool> NavigateAsync(string input, bool record = true, int? historyIndex = null)
    {
        if (_activeTab is not { } tab || _place is not { } place || string.IsNullOrWhiteSpace(input)) return false;
        _navigation?.Cancel();
        using var request = new CancellationTokenSource();
        _navigation = request;
        try
        {
            var selected = place.Files.Normalize(_path.Length > 0 ? _path : place.Files.Start, input);
            FileStatus.Text = "正在读取目录…";
            var entries = await place.Files.ListAsync(selected, request.Token);
            if (request.IsCancellationRequested || _activeTab != tab || _place != place) return false;
            var directoryChanged = tab.Directory != selected;
            _path = selected;
            PathInput.Text = selected;
            var data = entries.Where(e => tab.ShowHidden || !e.Hidden && !e.Name.StartsWith('.')).ToList();
            FileGrid.ItemsSource = data;
            ApplySort(tab);
            if (directoryChanged) NameFilter.Clear();
            ApplyNameFilter();
            if (historyIndex is int index) tab.HistoryIndex = index;
            else if (record && directoryChanged)
            {
                tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - tab.HistoryIndex - 1);
                tab.History.Add(selected);
                tab.HistoryIndex++;
            }
            if (!place.Files.IsRemote) LocalPathChanged?.Invoke(selected);
            return true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                FileStatus.Text = SshTransport.Explain(ex);
                StatusChanged?.Invoke(FileStatus.Text);
            }
            return false;
        }
        finally
        {
            if (ReferenceEquals(_navigation, request)) _navigation = null;
        }
    }

    private void ApplyNameFilter()
    {
        if (FileGrid?.ItemsSource is not List<FileEntry> entries || _place is not { } place) return;
        var query = NameFilter.Text.Trim();
        var view = CollectionViewSource.GetDefaultView(entries);
        if (query.Length > 0)
            view.Filter = item => item is FileEntry entry && entry.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        else if (view.Filter is not null)
            view.Filter = null;
        FileStatus.Text = query.Length == 0 ? $"{entries.Count} 项  ·  {place.Label}" :
            $"显示 {FileGrid.Items.Count} / {entries.Count} 项  ·  {place.Label}";
    }

    private void NameFilterChanged(object sender, TextChangedEventArgs args)
    {
        if (_activeTab is { } tab) tab.Filter = NameFilter.Text;
        ApplyNameFilter();
    }

    private void OpenNameFilter()
    {
        if (_activeTab is not { } tab) return;
        tab.FilterOpen = true;
        NameFilterRow.Visibility = Visibility.Visible;
        NameFilter.Focus();
        NameFilter.SelectAll();
    }

    private void CloseNameFilter()
    {
        if (_activeTab is { } tab) tab.FilterOpen = false;
        NameFilter.Clear();
        NameFilterRow.Visibility = Visibility.Collapsed;
        FileGrid.Focus();
    }

    private void ToggleNameFilter(object sender, RoutedEventArgs args)
    {
        if (NameFilterRow.Visibility == Visibility.Visible) CloseNameFilter();
        else OpenNameFilter();
    }

    private void NameFilterKey(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        CloseNameFilter();
    }

    private async void EnterPath(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        await NavigateAsync(PathInput.Text);
    }

    private async void GoUp(object sender, RoutedEventArgs args)
    {
        if (_place is { } place && _path.Length > 0) await NavigateAsync(place.Files.Parent(_path));
    }

    private async void GoBack(object sender, RoutedEventArgs args) => await VisitAsync(-1);
    private async void GoForward(object sender, RoutedEventArgs args) => await VisitAsync(1);

    private async Task VisitAsync(int delta)
    {
        if (_activeTab is not { } tab) return;
        var index = tab.HistoryIndex + delta;
        if (index >= 0 && index < tab.History.Count)
            await NavigateAsync(tab.History[index], record: false, historyIndex: index);
    }

    private async void Refresh(object sender, RoutedEventArgs args) => await RefreshAsync();

    private async void OpenOrTransferEntry(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left || args.OriginalSource is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(FileGrid, hit) is not DataGridRow { Item: FileEntry { Link: false } entry }) return;
        args.Handled = true;
        if (entry.Directory) await NavigateAsync(entry.Path);
        else TransferRequested?.Invoke(this, [entry]);
    }

    private async void FileKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && FileGrid.SelectedItem is FileEntry { Directory: true, Link: false } entry)
        {
            args.Handled = true;
            await NavigateAsync(entry.Path);
        }
        if (args.Key == Key.Delete)
        {
            args.Handled = true;
            await DeleteSelectedAsync();
        }
    }

    private void FileShortcut(object sender, KeyEventArgs args)
    {
        if (args.Key is Key.Space or Key.F4 && Keyboard.Modifiers == ModifierKeys.None &&
            FileGrid.SelectedItems.Count == 1 && FileGrid.SelectedItem is FileEntry { Directory: false, Link: false, Special: false } file &&
            _place is { } place)
        {
            args.Handled = true;
            if (!args.IsRepeat) OpenFileEditor(place, file);
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control || args.Key is not (Key.C or Key.V or Key.F)) return;
        args.Handled = true;
        if (args.IsRepeat) return;
        if (args.Key == Key.C) CopySelection();
        else if (args.Key == Key.F) OpenNameFilter();
        else PasteRequested?.Invoke(this);
    }

    private async void OpenFileEditor(FilePlace place, FileEntry file)
    {
        if (_place != place || Window.GetWindow(this) is not { } owner) return;
        var preview = new FilePreviewWindow(owner, place, file);
        preview.ShowDialog();
        if (preview.WasSaved && _place == place) await RefreshIfIdleAsync();
    }

    private void PasteFilesClick(object sender, RoutedEventArgs args) => PasteRequested?.Invoke(this);

    private void CopySelection()
    {
        var selected = SelectedEntries();
        if (selected.Count == 0) StatusChanged?.Invoke("请选择要复制的文件或文件夹。");
        else CopyRequested?.Invoke(this, selected);
    }

    private IReadOnlyList<FileEntry> SelectedEntries() => FileGrid.SelectedItems.Cast<FileEntry>().ToList();

    private void Send(object sender, RoutedEventArgs args)
    {
        var selected = SelectedEntries();
        if (selected.Count == 0) StatusChanged?.Invoke("请先在目录列表中选择文件或文件夹。");
        else TransferRequested?.Invoke(this, selected);
    }

    private void RememberDragStart(object sender, MouseButtonEventArgs args)
    {
        var target = args.OriginalSource as DependencyObject;
        var clickedRow = target is Visual && ItemsControl.ContainerFromElement(FileGrid, target) is DataGridRow;
        _dragStart = clickedRow ? args.GetPosition(FileGrid) : null;
        if (!clickedRow && FileGrid.Items.Count == 0) Keyboard.Focus(FileGrid);
    }

    private void BeginDrag(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start) return;
        var point = args.GetPosition(FileGrid);
        if (Math.Abs(start.X - point.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(start.Y - point.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStart = null;
        var selected = SelectedEntries();
        if (selected.Count > 0) DragDrop.DoDragDrop(FileGrid, new DataObject(typeof(DragSelection), new DragSelection(this, selected)), DragDropEffects.Copy);
    }

    private void HandleDrag(object sender, DragEventArgs args)
    {
        var internalDrag = args.Data.GetData(typeof(DragSelection)) as DragSelection;
        args.Effects = (internalDrag is not null && internalDrag.Origin != this && _place is not null) ||
                       (_place?.Files.IsRemote == true && args.Data.GetDataPresent(DataFormats.FileDrop))
            ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private void HandleDrop(object sender, DragEventArgs args)
    {
        if (args.Data.GetData(typeof(DragSelection)) is DragSelection drag && drag.Origin != this && _place is not null)
            drag.Origin.TransferRequested?.Invoke(drag.Origin, drag.Entries);
        else if (_place?.Files.IsRemote == true && args.Data.GetData(DataFormats.FileDrop) is string[] paths)
            UploadRequested?.Invoke(this, paths);
        args.Handled = true;
    }

    private void More(object sender, RoutedEventArgs args)
        => ShowFileActions((FrameworkElement)sender, PlacementMode.Bottom);

    private void OpenFileContextMenu(object sender, MouseButtonEventArgs args)
    {
        if (_place is null || _path.Length == 0) return;
        if (args.OriginalSource is DependencyObject hit &&
            ItemsControl.ContainerFromElement(FileGrid, hit) is DataGridRow { IsSelected: false } row)
            FileGrid.SelectedItem = row.Item;
        args.Handled = true;
        ShowFileActions(FileGrid, PlacementMode.MousePoint);
    }

    private void ShowFileActions(FrameworkElement target, PlacementMode placement)
    {
        if (_activeTab is not { } tab || _place is not { } place || _path.Length == 0) return;
        var directory = _path;
        var selected = SelectedEntries();
        var menu = Dialogs.Menu(target, placement);
        if (selected is [ { Directory: false, Link: false, Special: false } file ])
            Dialogs.AddMenu(menu, "编辑", () => OpenFileEditor(place, file), shortcut: "F4");
        Dialogs.AddMenu(menu, _leftPane ? "传输到右栏" : "传输到左栏", () =>
        {
            if (_activeTab == tab && _place == place && _path == directory)
                TransferRequested?.Invoke(this, selected);
            else StatusChanged?.Invoke("源目录已变更，请重新选择要传输的项目。");
        }).IsEnabled = selected.Count > 0;
        Dialogs.AddMenu(menu, "复制文件", CopySelection, shortcut: "Ctrl+C").IsEnabled = FileGrid.SelectedItems.Count > 0;
        Dialogs.AddMenu(menu, "粘贴到此目录", () => PasteRequested?.Invoke(this), shortcut: "Ctrl+V");
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, tab.ShowHidden ? "隐藏点文件" : "显示点文件", async () =>
        {
            tab.ShowHidden = !tab.ShowHidden;
            if (_activeTab == tab) await RefreshAsync();
        });
        Dialogs.AddMenu(menu, "添加目录书签", () =>
        {
            _bookmarks.Add($"{_place.HostId}/{_path}");
            BookmarksChanged?.Invoke();
            StatusChanged?.Invoke($"已添加书签：{_path}");
        });
        if (_bookmarks.Contains($"{_place.HostId}/{_path}"))
            Dialogs.AddMenu(menu, "移除此目录书签", () =>
            {
                _bookmarks.Remove($"{_place.HostId}/{_path}");
                BookmarksChanged?.Invoke();
            });
        foreach (var mark in _bookmarks.Where(s => s.StartsWith($"{_place.HostId}/")).Order().ToList())
        {
            var path = mark[(mark.IndexOf('/') + 1)..];
            Dialogs.AddMenu(menu, path, async () => { await NavigateAsync(path); });
        }
        if (!_place.Files.IsRemote)
            Dialogs.AddMenu(menu, "选择本地文件夹…", async () =>
            {
                var dialog = new OpenFolderDialog { InitialDirectory = _path, Title = "选择本地文件夹" };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true) await NavigateAsync(dialog.FolderName);
            });
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, "新建文件夹…", NewDirectoryAsync);
        Dialogs.AddMenu(menu, "重命名…", () => RenameAsync(false));
        Dialogs.AddMenu(menu, "移动…", () => RenameAsync(true));
        Dialogs.AddMenu(menu, "删除选中项…", DeleteSelectedAsync);
        menu.IsOpen = true;
    }

    private async Task NewDirectoryAsync()
    {
        if (_place is not { } place) return;
        var name = Dialogs.Text(Window.GetWindow(this), "新建文件夹", $"{place.Label} · {_path}", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        await ApplyAsync(async ct => await place.Files.CreateDirectoryAsync(place.Files.Join(_path, name), ct));
    }

    private async Task RenameAsync(bool move)
    {
        if (_place is not { } place || FileGrid.SelectedItems.Count != 1 || FileGrid.SelectedItem is not FileEntry entry)
        {
            StatusChanged?.Invoke("此操作需要选择一个项目。");
            return;
        }
        if (place.Files.IsRemote && entry.Link)
        {
            StatusChanged?.Invoke("此操作只适用于普通文件和目录。");
            return;
        }
        var input = Dialogs.Text(Window.GetWindow(this), move ? "移动到完整路径" : "重命名",
            $"{place.Label} · {entry.Path}", move ? entry.Path : entry.Name);
        if (string.IsNullOrWhiteSpace(input)) return;
        await ApplyAsync(async ct =>
        {
            var target = move ? place.Files.Normalize(_path, input) : place.Files.Join(_path, input);
            if (target == entry.Path) return;
            if (await place.Files.FindAsync(target, ct) is not null) throw new IOException("目标路径已存在。");
            await place.Files.RenameAsync(entry.Path, target, false, ct);
        });
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedEntries();
        if (_place is not { } place || selected.Count == 0) return;
        var paths = string.Join(Environment.NewLine, selected.Take(12).Select(x => x.Path));
        if (selected.Count > 12) paths += Environment.NewLine + "…";
        if (!Dialogs.Confirm(Window.GetWindow(this), "删除文件", $"{place.Label} · {selected.Count} 项\n{paths}\n\n目录内的内容也会删除。")) return;
        await ApplyAsync(async ct =>
        {
            var errors = new List<string>();
            foreach (var item in selected)
                try { await place.Files.DeleteAsync(item, ct); }
                catch (Exception ex) { errors.Add($"{item.Path}  {SshTransport.Explain(ex)}"); }
            if (errors.Count > 0) Dialogs.Info(Window.GetWindow(this), "部分项目无法删除", string.Join(Environment.NewLine, errors));
        });
    }

    private async Task ApplyAsync(Func<CancellationToken, Task> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await action(timeout.Token); }
        catch (Exception ex) { Dialogs.Info(Window.GetWindow(this), "文件操作失败", SshTransport.Explain(ex)); }
        finally { await RefreshAsync(); }
    }
}

