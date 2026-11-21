using System.Windows;
using System.Windows.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class EditConflictWindow : Window
{
    private readonly List<LineDifference> _changes;
    private int _index;

    public EditConflictWindow(Window owner, string current, string draft, List<LineDifference> changes)
    {
        InitializeComponent();
        Owner = owner;
        CurrentText.Text = current.ReplaceLineEndings(Environment.NewLine);
        DraftText.Text = draft.ReplaceLineEndings(Environment.NewLine);
        _changes = changes;
        ContentRendered += (_, _) => ShowChange();
    }

    private void ShowChange()
    {
        Previous.IsEnabled = _index > 0;
        Next.IsEnabled = _index + 1 < _changes.Count;
        PositionText.Text = _changes.Count == 0 ? "文本行内容一致" : $"差异 {_index + 1} / {_changes.Count}";
        if (_changes.Count == 0) return;
        var change = _changes[_index];
        SelectLines(CurrentText, change.CurrentStart, change.CurrentCount);
        SelectLines(DraftText, change.DraftStart, change.DraftCount);
    }

    private static void SelectLines(TextBox box, int line, int count)
    {
        if (box.LineCount <= 0) return;
        int Offset(int index) => index >= box.LineCount ? box.Text.Length : box.GetCharacterIndexFromLineIndex(index);
        var start = Offset(line);
        box.Select(start, Offset(line + count) - start);
        box.ScrollToLine(Math.Min(line, box.LineCount - 1));
    }

    private void PreviousClick(object sender, RoutedEventArgs e) { _index--; ShowChange(); }
    private void NextClick(object sender, RoutedEventArgs e) { _index++; ShowChange(); }
    private void UseCurrent(object sender, RoutedEventArgs e) => DialogResult = true;
}
