using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class FilePanel
{
    private static string SortArrow(bool descending) => descending ? "↓" : "↑";

    private static string SortLabel(FileSortField field) => field switch
    {
        FileSortField.Modified => "修改时间", FileSortField.Size => "大小", FileSortField.Permissions => "权限", _ => "名称"
    };

    private void OpenSortMenu(object sender, RoutedEventArgs args)
    {
        if (_activeTab is not { } tab) return;
        var menu = Dialogs.Menu(SortButton);
        foreach (var field in Enum.GetValues<FileSortField>())
        {
            if (field == FileSortField.Permissions && _place?.Files.IsRemote != true) continue;
            Dialogs.AddMenu(menu, SortLabel(field), () => SetSort(tab, field, tab.SortBy == field ? tab.SortDescending :
                field is FileSortField.Size or FileSortField.Modified), icon: tab.SortBy == field ? SortArrow(tab.SortDescending) : null);
        }
        Dialogs.Divider(menu);
        Dialogs.AddMenu(menu, "升序", () => SetSort(tab, tab.SortBy, false), icon: !tab.SortDescending ? "✓" : null);
        Dialogs.AddMenu(menu, "降序", () => SetSort(tab, tab.SortBy, true), icon: tab.SortDescending ? "✓" : null);
        SortButton.ContextMenu = menu;
        menu.Closed += (_, _) => { if (SortButton.ContextMenu == menu) SortButton.ContextMenu = null; };
        menu.IsOpen = true;
    }

    private void SortByColumn(object sender, DataGridSortingEventArgs args)
    {
        if (_activeTab is not { } tab || !Enum.TryParse<FileSortField>(args.Column.SortMemberPath, out var field)) return;
        args.Handled = true;
        SetSort(tab, field, tab.SortBy == field ? !tab.SortDescending : field is FileSortField.Modified or FileSortField.Size);
    }

    private void SetSort(FileLocationTab tab, FileSortField field, bool descending)
    {
        if (_activeTab != tab) return;
        tab.SortBy = field;
        tab.SortDescending = descending;
        ApplySort(tab);
    }

    private void ApplySort(FileLocationTab tab)
    {
        var field = tab.SortBy;
        var descending = tab.SortDescending;
        var arrow = SortArrow(descending);
        foreach (var column in FileGrid.Columns)
        {
            if (!Enum.TryParse<FileSortField>(column.SortMemberPath, out var columnField)) continue;
            var active = columnField == field;
            column.SortDirection = active ? (descending ? ListSortDirection.Descending : ListSortDirection.Ascending) : null;
            var label = SortLabel(columnField);
            column.Header = active ? $"{label} {arrow}" : label;
        }
        SortButton.Content = $"排序 {arrow}";
        SortButton.ToolTip = $"按{SortLabel(field)}{(descending ? "降序" : "升序")}排列";

        if (CollectionViewSource.GetDefaultView(FileGrid.ItemsSource) is not ListCollectionView view) return;
        var names = StringComparer.CurrentCultureIgnoreCase;
        view.CustomSort = Comparer<FileEntry>.Create((a, b) =>
        {
            if (a.Directory != b.Directory) return a.Directory ? -1 : 1;
            var byName = names.Compare(a.Name, b.Name);
            if (byName == 0) byName = string.CompareOrdinal(a.Name, b.Name);
            var order = field switch
            {
                FileSortField.Size when !a.Directory => a.Size.CompareTo(b.Size),
                FileSortField.Modified => a.Modified.CompareTo(b.Modified),
                FileSortField.Permissions => string.CompareOrdinal(a.Permissions, b.Permissions),
                _ => byName
            };
            return order == 0 ? byName : descending ? -Math.Sign(order) : order;
        });
    }
}
