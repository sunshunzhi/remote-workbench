using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class FilePanel
{
    private sealed class FileLocationTab(Guid? hostId, string title, string? sessionKey) : INotifyPropertyChanged
    {
        private int _historyIndex = -1;

        public Guid? HostId { get; } = hostId;
        public string? SessionKey { get; } = sessionKey;
        public string Title { get; } = title;
        public List<string> History { get; } = [];
        public int HistoryIndex
        {
            get => _historyIndex;
            set
            {
                _historyIndex = value;
                PropertyChanged?.Invoke(this, new(nameof(Caption)));
                PropertyChanged?.Invoke(this, new(nameof(LocationHint)));
            }
        }
        public string? Directory => HistoryIndex < 0 ? null : History[HistoryIndex];
        public string Caption
        {
            get
            {
                if (Directory is not { } path) return Title;
                var separator = HostId is null ? '\\' : '/';
                var trimmed = path.TrimEnd(separator);
                return trimmed.Length == 0 ? Title : $"{Title} · {trimmed[(trimmed.LastIndexOf(separator) + 1)..]}";
            }
        }
        public string LocationHint => Directory is { } path ? $"{Title}\n{path}" : Title;
        public string Filter { get; set; } = "";
        public bool FilterOpen { get; set; }
        public bool ShowHidden { get; set; }
        public FileSortField SortBy { get; set; }
        public bool SortDescending { get; set; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record TabDrag(FilePanel Origin, FileLocationTab Tab);
    private readonly ObservableCollection<FileLocationTab> _fileTabs = [];
    private IReadOnlyList<FilePlace> _places = [];
    private IReadOnlySet<string> _offlineSessions = new HashSet<string>();
    private FileLocationTab? _activeTab;
    private bool _initialLocalTabAdded;
    private bool _leftPane;
    private FileLocationTab? _tabToDrag;
    private Point _tabDragStart;
    private bool _tabDropHighlighted;

    internal FilePanel? OtherPane { get; set; }

    public void SetDirection(bool forward)
    {
        _leftPane = forward;
        SendButton.Content = forward ? "复制 →" : "← 复制";
        System.Windows.Automation.AutomationProperties.SetName(FileTabs, forward ? "左栏文件标签" : "右栏文件标签");
    }

    public void SetPlaces(IReadOnlyList<FilePlace> places, IReadOnlySet<string> offlineSessions)
    {
        _places = places;
        _offlineSessions = offlineSessions;
        if (_leftPane && !_initialLocalTabAdded && places.FirstOrDefault(place => place.HostId is null) is { } local)
        {
            _initialLocalTabAdded = true;
            AddTab(local.HostId, local.TabTitle, local.SessionKey, activate: true);
        }
        var available = FindPlace(_activeTab);
        if (_place != available) _ = ActivateTabAsync(_activeTab, available);
        else UpdateReconnectButton();
    }

    internal FilePaneLayout CaptureLayout() => new(_fileTabs.Select(tab => new FileTabLayout(
        tab.SessionKey, [.. tab.History], tab.HistoryIndex, tab.Filter, tab.FilterOpen, tab.ShowHidden,
        tab.SortBy, tab.SortDescending)).ToList(),
        FileTabs.SelectedIndex);

    internal void RestoreLayout(FilePaneLayout layout, IReadOnlyDictionary<string, WorkspaceSession> sessions)
    {
        FileLocationTab? selected = null;
        for (var index = 0; index < layout.Tabs.Count; index++)
        {
            var saved = layout.Tabs[index];
            if (saved is null) continue;
            WorkspaceSession? session = null;
            if (saved.SessionKey is { } key && !sessions.TryGetValue(key, out session)) continue;
            var tab = new FileLocationTab(session?.Access.Profile.Id, session?.FileTitle ?? "本地文件", saved.SessionKey)
            {
                Filter = saved.Filter ?? "", FilterOpen = saved.FilterOpen, ShowHidden = saved.ShowHidden,
                SortBy = Enum.IsDefined(saved.SortBy) ? saved.SortBy : FileSortField.Name, SortDescending = saved.SortDescending
            };
            if (saved.History is { Count: > 0 } history && saved.HistoryIndex >= 0 && saved.HistoryIndex < history.Count &&
                history.All(path => !string.IsNullOrWhiteSpace(path) && (session is null ? Path.IsPathFullyQualified(path) : path.StartsWith('/'))))
            {
                tab.History.AddRange(history);
                tab.HistoryIndex = saved.HistoryIndex;
            }
            _fileTabs.Add(tab);
            if (index == layout.SelectedIndex) selected = tab;
        }
        _initialLocalTabAdded = layout.Tabs.Count == 0 || _fileTabs.Count > 0;
        if ((selected ?? _fileTabs.FirstOrDefault()) is { } active) SelectTab(active);
    }

    internal bool HasSessionTab(string key) => _fileTabs.Any(tab => tab.SessionKey == key);

    internal void OpenHostTab(Guid id, string title, string sessionKey, bool activate = true)
    {
        if (_activeTab?.SessionKey == sessionKey) return;
        if (_fileTabs.FirstOrDefault(tab => tab.SessionKey == sessionKey) is { } existing)
        {
            if (activate) SelectTab(existing);
        }
        else AddTab(id, title, sessionKey, activate);
    }

    private FilePlace? FindPlace(FileLocationTab? tab) => tab is null
        ? null : _places.FirstOrDefault(place => place.SessionKey == tab.SessionKey);

    private void AddTab(Guid? hostId, string title, string? sessionKey, bool activate)
    {
        var tab = new FileLocationTab(hostId, title, sessionKey);
        _fileTabs.Add(tab);
        if (activate || FileTabs.SelectedItem is null) SelectTab(tab);
    }

    private void SelectTab(FileLocationTab tab)
    {
        FileTabs.SelectedItem = tab;
        FileTabs.ScrollIntoView(tab);
    }

    private async void FileTabChanged(object sender, SelectionChangedEventArgs args)
    {
        var tab = FileTabs.SelectedItem as FileLocationTab;
        await ActivateTabAsync(tab, FindPlace(tab));
    }

    private void NewFileTab(object sender, RoutedEventArgs args)
    {
        var menu = Dialogs.Menu((FrameworkElement)sender);
        foreach (var place in _places)
            Dialogs.AddMenu(menu, place.Label, () => AddTab(place.HostId, place.TabTitle, place.SessionKey, activate: true));
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }

    private void CloseFileTab(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: FileLocationTab tab }) RemoveTab(tab);
    }

    private bool RemoveTab(FileLocationTab tab)
    {
        var index = _fileTabs.IndexOf(tab);
        if (index < 0) return false;
        var selected = ReferenceEquals(FileTabs.SelectedItem, tab);
        _fileTabs.RemoveAt(index);
        if (selected && _fileTabs.Count > 0) SelectTab(_fileTabs[Math.Min(index, _fileTabs.Count - 1)]);
        return true;
    }

    private void MoveTabTo(FileLocationTab tab, FilePanel destination, int index)
    {
        if (!RemoveTab(tab)) return;
        destination._fileTabs.Insert(index, tab);
        destination.SelectTab(tab);
    }

    private ListBoxItem? FindTabItem(object source) => source is DependencyObject hit
        ? ItemsControl.ContainerFromElement(FileTabs, hit) as ListBoxItem : null;

    private void FileTabMenu(object sender, MouseButtonEventArgs args)
    {
        if (FindTabItem(args.OriginalSource) is not { Content: FileLocationTab tab } item) return;
        args.Handled = true;
        var menu = Dialogs.Menu(item, PlacementMode.MousePoint);
        if (OtherPane is { } destination)
            Dialogs.AddMenu(menu, _leftPane ? "移到右栏" : "移到左栏", () => MoveTabTo(tab, destination, destination._fileTabs.Count));
        Dialogs.AddMenu(menu, "关闭标签", () => { RemoveTab(tab); });
        menu.IsOpen = true;
    }

    private void RememberFileTabDrag(object sender, MouseButtonEventArgs args)
    {
        _tabToDrag = null;
        if (FindTabItem(args.OriginalSource) is not { Content: FileLocationTab tab } item) return;
        for (var part = args.OriginalSource as Visual; part is not null && part != item; part = VisualTreeHelper.GetParent(part) as Visual)
            if (part is ButtonBase) return;
        _tabToDrag = tab;
        _tabDragStart = args.GetPosition(FileTabs);
    }

    private void BeginFileTabDrag(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed || _tabToDrag is not { } tab) return;
        var point = args.GetPosition(FileTabs);
        if (Math.Abs(point.X - _tabDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - _tabDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _tabToDrag = null;
        var payload = new DataObject(typeof(TabDrag), new TabDrag(this, tab));
        DragDrop.DoDragDrop(FileTabs, payload, DragDropEffects.Move);
    }

    private static TabDrag? GetTabDrag(DragEventArgs args) => args.Data.GetDataPresent(typeof(TabDrag))
        ? args.Data.GetData(typeof(TabDrag)) as TabDrag : null;

    private bool CanMoveHere(TabDrag drag) => ReferenceEquals(drag.Origin, OtherPane) &&
        drag.Origin._fileTabs.Contains(drag.Tab);

    private void FileTabDragOver(object sender, DragEventArgs args)
    {
        if (GetTabDrag(args) is not { } drag) return;
        var canMove = CanMoveHere(drag);
        args.Effects = canMove ? DragDropEffects.Move : DragDropEffects.None;
        HighlightTabDrop(canMove);
        args.Handled = true;
    }

    private void FileTabDragLeave(object sender, DragEventArgs args) => HighlightTabDrop(false);

    private void FileTabDrop(object sender, DragEventArgs args)
    {
        if (GetTabDrag(args) is not { } drag) return;
        HighlightTabDrop(false);
        args.Effects = DragDropEffects.None;
        args.Handled = true;
        if (!CanMoveHere(drag)) return;
        var index = _fileTabs.Count;
        if (FindTabItem(args.OriginalSource) is { Content: FileLocationTab target } item)
            index = _fileTabs.IndexOf(target) + (args.GetPosition(item).X < item.ActualWidth / 2 ? 0 : 1);
        drag.Origin.MoveTabTo(drag.Tab, this, index);
        args.Effects = DragDropEffects.Move;
    }

    private void HighlightTabDrop(bool highlighted)
    {
        if (_tabDropHighlighted == highlighted) return;
        _tabDropHighlighted = highlighted;
        FileTabStrip.SetResourceReference(Border.BorderBrushProperty, highlighted ? "Accent" : "Stroke");
    }
}
