using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class CommandPaletteWindow : Window
{
    private readonly CommandLibrary _library;
    private readonly string? _endpoint;
    private readonly Func<bool> _canInsert;
    private List<SavedCommand> _commands;
    public SavedCommand? Chosen { get; private set; }

    public CommandPaletteWindow(Window owner, CommandLibrary library, List<SavedCommand> commands, string? endpoint, Func<bool> canInsert)
    {
        _library = library;
        _endpoint = endpoint;
        _canInsert = canInsert;
        _commands = commands;
        InitializeComponent();
        Owner = owner;
        SourceInitialized += (_, _) => Appearance.ApplyTitleBar(this, Background is SolidColorBrush brush && brush.Color.R > 128);
        Loaded += (_, _) => Query.Focus();
        Filter();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => Filter();

    private void Filter(Guid? preferred = null)
    {
        preferred ??= (Results.SelectedItem as SavedCommand)?.Id;
        var query = Query.Text.Trim();
        var matches = _commands.Where(c => c.Matches(query)).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Results.ItemsSource = matches;
        Results.SelectedItem = matches.FirstOrDefault(c => c.Id == preferred) ?? matches.FirstOrDefault();
        if (Results.SelectedItem is { } selected) Results.ScrollIntoView(selected);
        Empty.Text = _commands.Count == 0 ? "还没有常用命令。点击「新建命令」添加。" : "没有匹配的命令。";
        Empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshTarget();
    }

    internal void RefreshTarget()
    {
        var connected = _canInsert();
        var selected = Results.SelectedItem is SavedCommand;
        Target.Text = connected ? "当前终端 · " + _endpoint : "连接 SSH 终端后可填入命令";
        Insert.IsEnabled = selected && connected;
        Edit.IsEnabled = Remove.IsEnabled = selected;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args) => RefreshTarget();
    private void NewCommand(object sender, RoutedEventArgs args) => EditEntry(null);
    private void EditCommand(object sender, RoutedEventArgs args)
    {
        if (Results.SelectedItem is SavedCommand command) EditEntry(command);
    }

    private void EditEntry(SavedCommand? original)
    {
        var saved = Dialogs.EditCommand(this, original, command => _commands = _library.Update(original, command));
        if (saved is null) return;
        if (!saved.Matches(Query.Text.Trim())) Query.Clear();
        Filter(saved.Id);
    }

    private void RemoveCommand(object sender, RoutedEventArgs args)
    {
        if (Results.SelectedItem is not SavedCommand command ||
            !Dialogs.Confirm(this, "删除常用命令", command.Name, "删除")) return;
        try { _commands = _library.Update(command, null); Filter(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Dialogs.Info(this, "无法删除命令", ex.Message); }
    }

    private void Choose()
    {
        RefreshTarget();
        if (!Insert.IsEnabled || Results.SelectedItem is not SavedCommand command) return;
        Chosen = command;
        DialogResult = true;
    }

    private void InsertCommand(object sender, RoutedEventArgs args) => Choose();
    private void ActivateRow(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left && args.OriginalSource is DependencyObject hit &&
            ItemsControl.ContainerFromElement(Results, hit) is ListBoxItem) Choose();
    }

    private void SearchKey(object sender, KeyEventArgs args)
    {
        if (args.Key is Key.Down or Key.Up && Results.Items.Count > 0)
        {
            Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (args.Key == Key.Down ? 1 : -1), 0, Results.Items.Count - 1);
            Results.ScrollIntoView(Results.SelectedItem);
            args.Handled = true;
        }
        else ListKey(sender, args);
    }

    private void ListKey(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        if (!args.IsRepeat) Choose();
    }
}
