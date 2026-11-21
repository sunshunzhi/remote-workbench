using System.Windows;
using System.Windows.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class TransferHistoryWindow : Window
{
    private readonly TransferHistory _history;
    private IReadOnlyList<TransferHistoryEntry> _rows = [];

    public TransferHistoryWindow(Window owner, TransferHistory history)
    {
        InitializeComponent();
        Owner = owner;
        _history = history;
        Loaded += Refresh;
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            _rows = await Task.Run(_history.Load);
            ApplyFilter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Summary.Text = "无法读取传输历史。 " + ex.Message; }
        finally { RefreshButton.IsEnabled = true; }
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) ApplyFilter();
    }

    private void ApplyFilter()
    {
        var term = Filter.Text.Trim();
        var selected = Entries.SelectedItem;
        bool Matches(string value) => value.Contains(term, StringComparison.OrdinalIgnoreCase);
        var visible = _rows.Where(r => Matches(r.Name) || Matches(r.Source) || Matches(r.Target) || Matches(r.Action)).ToList();
        Entries.ItemsSource = visible;
        if (selected is TransferHistoryEntry row && visible.Contains(row)) Entries.SelectedItem = row;
        else if (visible.Count > 0) Entries.SelectedIndex = 0;
        Summary.Text = _rows.Count == 0 ? "暂无传输记录" : visible.Count == 0 ? "没有匹配的记录" :
            $"显示 {visible.Count} / {_rows.Count} 条记录";
    }

    private void RowChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = Entries.SelectedItem as TransferHistoryEntry;
        Details.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        DetailText.Visibility = string.IsNullOrEmpty(row?.Detail) ? Visibility.Collapsed : Visibility.Visible;
    }
}
