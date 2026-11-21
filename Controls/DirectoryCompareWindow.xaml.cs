using System.Windows;
using System.Windows.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class DirectoryCompareWindow : Window
{
    private readonly FilePlace _left, _right;
    private readonly string _leftPath, _rightPath;
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(45));
    private List<ComparedEntry> _rows = [];
    public bool FromLeft { get; private set; }
    public List<FileEntry> Chosen { get; private set; } = [];

    public DirectoryCompareWindow(Window owner, FilePlace left, string leftPath, FilePlace right, string rightPath)
    {
        InitializeComponent();
        Owner = owner;
        (_left, _leftPath, _right, _rightPath) = (left, leftPath, right, rightPath);
        LeftPath.Text = $"左侧　{left.Label} · {leftPath}";
        RightPath.Text = $"右侧　{right.Label} · {rightPath}";
        Loaded += LoadRows;
        Closed += (_, _) => _stop.Cancel();
    }

    private async void LoadRows(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadRows;
        Summary.Text = "正在读取目录…";
        DifferencesOnly.IsEnabled = false;
        var ct = _stop.Token;
        try
        {
            var both = await Task.WhenAll(_left.Files.ListAsync(_leftPath, ct), _right.Files.ListAsync(_rightPath, ct));
            _rows = await Task.Run(() => ComparedEntry.Compare(both[0], both[1], _left.Files.IsRemote || _right.Files.IsRemote), ct);
            ct.ThrowIfCancellationRequested();
            DifferencesOnly.IsEnabled = true;
            ApplyFilter();
        }
        catch (Exception ex) { if (IsVisible) Summary.Text = "读取失败。 " + SshTransport.Explain(ex); }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _stop.Dispose();
    }

    private void ApplyFilter()
    {
        var differences = _rows.Where(x => x.Different).ToList();
        Entries.ItemsSource = DifferencesOnly.IsChecked == true ? differences : _rows;
        Summary.Text = $"共 {_rows.Count} 项，{differences.Count} 项差异";
    }

    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();
    private List<FileEntry> Selected(bool left) => Entries.SelectedItems.Cast<ComparedEntry>()
        .Select(x => left ? x.Left : x.Right).OfType<FileEntry>().Where(x => x.TransferSkipReason is null).ToList();
    private void SelectionChangedInGrid(object sender, SelectionChangedEventArgs e)
    {
        ToRight.IsEnabled = Selected(true).Count > 0;
        ToLeft.IsEnabled = Selected(false).Count > 0;
    }
    private void CopyRight(object sender, RoutedEventArgs e) => Copy(true);
    private void CopyLeft(object sender, RoutedEventArgs e) => Copy(false);
    private void Copy(bool fromLeft)
    {
        FromLeft = fromLeft;
        Chosen = Selected(fromLeft);
        if (Chosen.Count > 0) DialogResult = true;
    }
}
