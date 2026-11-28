using System.Windows;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class FilePreviewWindow : Window
{
    private readonly FilePlace _place;
    private readonly FileEntry _file;
    private CancellationTokenSource? _reading;
    private bool _closed;
    private bool _saving;
    private TextFileEdit? _edit;
    private string _baseline = "";
    public bool WasSaved { get; private set; }

    public FilePreviewWindow(Window owner, FilePlace place, FileEntry file, bool createNew = false)
    {
        InitializeComponent();
        Owner = owner;
        _place = place;
        _file = file;
        if (createNew) _edit = TextFileEdit.CreateDraft(place.Files, file.Path);
        FileName.Text = file.Name;
        Title = file.Name;
        Location.Text = place.Label + " · " + file.Path;
        SourceInitialized += (_, _) => Appearance.ApplyTitleBar(this,
            Background is SolidColorBrush brush && brush.Color.R > 128);
    }

    private async void LoadPreview(object sender, RoutedEventArgs args)
    {
        Loaded -= LoadPreview;
        using var reading = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _reading = reading;
        try
        {
            var result = _edit is { IsNew: true } draft
                ? new FilePreview("新文件 · UTF-8 · Ctrl+S 创建", draft.Text, Editor: draft)
                : await Task.Run(() => FilePreview.ReadAsync(_place.Files, _file, reading.Token, allowEdit: true), reading.Token);
            if (_closed) return;
            reading.Token.ThrowIfCancellationRequested();
            Details.Text = result.Description;
            if (result.Image is { } image)
            {
                Picture.Source = image;
                Picture.Visibility = Visibility.Visible;
            }
            else if (result.Text is { } text)
            {
                TextView.Text = text;
                if (result.Editor is { } editor)
                {
                    _baseline = TextView.Text;
                    _edit = editor;
                    TextView.IsReadOnly = false;
                    SaveButton.Visibility = Visibility.Visible;
                    DraftButton.Visibility = Visibility.Visible;
                    SaveButton.IsEnabled = editor.IsNew;
                    Title = _file.Name + " · 编辑";
                }
                else Details.Text += " · 只读";
                TextView.Visibility = Visibility.Visible;
                FindButton.Visibility = Visibility.Visible;
                TextView.Focus();
                if (result.Tail)
                {
                    if (_edit is not null) TextView.CaretIndex = text.Length;
                    TextView.ScrollToEnd();
                }
            }
            else { Message.Text = "文件内容为空。"; return; }
            Message.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            if (!_closed) Message.Text = "读取超时，请检查连接后重试。";
        }
        catch (Exception ex)
        {
            if (!_closed) Message.Text = "无法打开文件。" + SshTransport.Explain(ex);
        }
        finally { _reading = null; }
    }

    private void TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_edit is null || _saving) return;
        var dirty = TextView.Text != _baseline;
        SaveButton.IsEnabled = dirty || _edit.IsNew;
        Title = (dirty ? "* " : "") + _file.Name + " · 编辑";
        Details.Text = _edit.IsNew ? "新文件 · UTF-8 · Ctrl+S 创建" :
            dirty ? "有未保存的修改 · Ctrl+S 保存" : "没有未保存的修改";
    }

    private async void SaveClick(object sender, RoutedEventArgs args) => await SaveAsync();

    private async Task SaveAsync()
    {
        if (_edit is not { } edit || _saving || !SaveButton.IsEnabled) return;
        var text = TextView.Text;
        _saving = true;
        TextView.IsReadOnly = true;
        SaveButton.IsEnabled = false;
        Details.Text = "正在保存…";
        try
        {
            string? warning = null;
            if (edit.IsNew || text != _baseline)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                warning = await Task.Run(() => edit.SaveAsync(text, timeout.Token));
                WasSaved = true;
                _baseline = text;
            }
            Title = _file.Name + " · 编辑";
            Details.Text = warning ?? "已保存";
            CompareButton.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (ex is EditConflictException) CompareButton.Visibility = Visibility.Visible;
            Details.Text = "保存失败。 " + SshTransport.Explain(ex);
            SaveButton.IsEnabled = true;
        }
        finally { _saving = false; TextView.IsReadOnly = false; TextView.Focus(); }
    }

    private void CloseClick(object sender, RoutedEventArgs args) => Close();

    private async void CompareConflict(object sender, RoutedEventArgs args)
    {
        if (_saving || _edit is null) return;
        _saving = true;
        TextView.IsReadOnly = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var current = await Task.Run(() => TextFileEdit.OpenAsync(_place.Files, _file.Path, timeout.Token));
            var draft = TextView.Text;
            var changes = await Task.Run(() => LineDifference.Compare(current.Text, draft));
            if (new EditConflictWindow(this, current.Text, draft, changes).ShowDialog() != true) return;
            _edit = current;
            _baseline = current.Text;
            var dirty = draft != _baseline;
            SaveButton.IsEnabled = dirty;
            Title = (dirty ? "* " : "") + _file.Name + " · 编辑";
            CompareButton.Visibility = Visibility.Collapsed;
            Details.Text = dirty ? "已保留草稿。可继续修改，或按 Ctrl+S 保存到刚核对的版本。" : "草稿与当前版本一致";
        }
        catch (Exception ex) { Details.Text = "无法对比当前版本。 " + SshTransport.Explain(ex); }
        finally { _saving = false; TextView.IsReadOnly = false; }
    }

    private async void SaveDraft(object sender, RoutedEventArgs args)
    {
        if (_saving || _edit is not { } edit) return;
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat(_file.Name.Select(c => invalid.Contains(c) ? '_' : c));
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "另存本地草稿（新文件）",
            FileName = Path.GetFileNameWithoutExtension(name) + ".draft" + Path.GetExtension(name),
            OverwritePrompt = false };
        if (dialog.ShowDialog(this) != true) return;
        _saving = true;
        TextView.IsReadOnly = true;
        try
        {
            var draft = TextView.Text;
            await edit.SaveDraftAsync(dialog.FileName, draft, CancellationToken.None);
            Details.Text = "草稿已另存到 " + dialog.FileName;
        }
        catch (Exception ex) { Details.Text = "另存失败，请选择新的文件名。 " + ex.Message; }
        finally { _saving = false; TextView.IsReadOnly = false; }
    }

    private void OpenFindClick(object sender, RoutedEventArgs args) => OpenFind();
    private void OpenFind()
    {
        FindBar.Visibility = Visibility.Visible;
        if (TextView.SelectionLength is > 0 and < 256) FindInput.Text = TextView.SelectedText;
        FindInput.Focus();
        FindInput.SelectAll();
    }
    private void CloseFindClick(object sender, RoutedEventArgs args) => CloseFind();
    private void CloseFind() { FindBar.Visibility = Visibility.Collapsed; TextView.Focus(); }
    private void PreviousMatch(object sender, RoutedEventArgs args) => FindMatch(true);
    private void NextMatch(object sender, RoutedEventArgs args) => FindMatch(false);
    private void FindQueryChanged(object sender, TextChangedEventArgs args) => FindMatch(false, true);
    private void FindKey(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        FindMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }
    private void FindMatch(bool backwards, bool restart = false)
    {
        var query = FindInput.Text;
        if (query.Length == 0) { FindStatus.Text = ""; return; }
        var text = TextView.Text;
        var start = restart ? 0 : TextView.SelectionStart;
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        int index;
        if (backwards)
        {
            index = text.AsSpan(0, start).LastIndexOf(query, comparison);
            if (index < 0) index = text.LastIndexOf(query, comparison);
        }
        else
        {
            index = text.IndexOf(query, restart ? 0 : start + TextView.SelectionLength, comparison);
            if (index < 0) index = text.IndexOf(query, comparison);
        }
        FindStatus.Text = index < 0 ? "未找到" : $"第 {TextView.GetLineIndexFromCharacterIndex(index) + 1} 行";
        if (index < 0) return;
        TextView.Select(index, query.Length);
        var line = TextView.GetLineIndexFromCharacterIndex(index);
        if (line >= 0) TextView.ScrollToLine(line);
    }

    private void PreviewClosing(object? sender, CancelEventArgs args)
    {
        if (_saving) { args.Cancel = true; return; }
        if (_edit is not null && _baseline != TextView.Text)
            args.Cancel = !Dialogs.Confirm(this, "放弃未保存的修改？", _file.Path, "放弃修改");
    }

    private void PreviewClosed(object? sender, EventArgs args)
    {
        _closed = true;
        _reading?.Cancel();
    }

    private async void PreviewShortcut(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && TextView.IsVisible)
        {
            args.Handled = true;
            OpenFind();
            return;
        }
        if (args.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _edit is not null)
        {
            args.Handled = true;
            if (!args.IsRepeat) await SaveAsync();
            return;
        }
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        if (FindBar.IsVisible) CloseFind();
        else Close();
    }
}
