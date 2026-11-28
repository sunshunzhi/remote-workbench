using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public static class Dialogs
{
    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    private static (Window Window, StackPanel Body, StackPanel Actions) Frame(Window owner, string title, double width = 465)
    {
        var window = new Window
        {
            Owner = owner, Title = title, Width = width, MaxHeight = 820,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        window.SetResourceReference(Control.BackgroundProperty, "Surface");
        window.SetResourceReference(Control.ForegroundProperty, "ForegroundBrush");
        window.SourceInitialized += (_, _) =>
            Appearance.ApplyTitleBar(window, window.Background is SolidColorBrush brush && brush.Color.R > 128);
        var grid = new DockPanel { Margin = new Thickness(24), LastChildFill = true };
        var heading = new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 13) };
        DockPanel.SetDock(heading, Dock.Top);
        grid.Children.Add(heading);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        grid.Children.Add(actions);
        var body = new StackPanel();
        grid.Children.Add(new ScrollViewer { Content = body, MaxHeight = 660, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = grid;
        return (window, body, actions);
    }

    private static Button AddButton(StackPanel panel, string label, bool primary = false)
    {
        var button = new Button { Content = label, MinWidth = 76, Margin = new Thickness(7, 0, 0, 0) };
        if (primary) button.Style = (Style)Application.Current.FindResource("Primary");
        panel.Children.Add(button);
        return button;
    }

    private static TextBlock Message(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"),
        Margin = new Thickness(0, 0, 0, 9)
    };

    private static void Cancel(StackPanel actions)
    {
        var button = AddButton(actions, "取消");
        button.IsCancel = true;
    }

    public static bool Confirm(Window owner, string title, string message, string accept = "确认")
    {
        var (window, body, actions) = Frame(owner, title);
        body.Children.Add(Message(message));
        Cancel(actions);
        var button = AddButton(actions, accept, true);
        button.IsDefault = true;
        button.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true;
    }

    public static void Info(Window owner, string title, string message)
    {
        var (window, body, actions) = Frame(owner, title, 565);
        body.Children.Add(new TextBox
        {
            Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0), MaxHeight = 440,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        var button = AddButton(actions, "关闭", true);
        button.IsDefault = button.IsCancel = true;
        button.Click += (_, _) => window.Close();
        window.ShowDialog();
    }

    public static SavedCommand? EditCommand(Window owner, SavedCommand? original, Action<SavedCommand> save)
    {
        var (window, body, actions) = Frame(owner, original is null ? "新建常用命令" : "编辑常用命令", 535);
        var name = new TextBox { Text = original?.Name ?? "" };
        var command = new TextBox { Text = original?.Text ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinLines = 2, MaxLines = 5, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI") };
        body.Children.Add(new Label { Content = "名称", Target = name, Foreground = Brush("ForegroundBrush") });
        body.Children.Add(name);
        body.Children.Add(new Label { Content = "命令（单行）", Target = command, Foreground = Brush("ForegroundBrush") });
        body.Children.Add(command);
        var error = Message("");
        error.Foreground = Brush("Danger");
        error.Visibility = Visibility.Collapsed;
        body.Children.Add(error);
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        Cancel(actions);
        var button = AddButton(actions, "保存", true);
        button.IsDefault = true;
        SavedCommand? result = null;
        command.PreviewKeyDown += (_, key) =>
        {
            if (key.Key != Key.Enter) return;
            key.Handled = true;
            if (!key.IsRepeat) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        button.Click += (_, _) =>
        {
            var problem = SavedCommand.ValidationError(name.Text, command.Text);
            if (problem is null)
            {
                var value = new SavedCommand(original?.Id ?? Guid.NewGuid(), name.Text.Trim(), command.Text);
                try { save(value); result = value; window.DialogResult = true; return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = ex.Message; }
            }
            error.Text = problem;
            error.Visibility = Visibility.Visible;
        };
        return window.ShowDialog() == true ? result : null;
    }

    public static string? Text(Window owner, string title, string hint, string initial)
    {
        var (window, body, actions) = Frame(owner, title);
        if (hint.Length > 0) body.Children.Add(Message(hint));
        var input = new TextBox { Text = initial, MinHeight = 34 };
        AutomationProperties.SetName(input, title);
        body.Children.Add(input);
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        Cancel(actions);
        var button = AddButton(actions, "确认", true);
        button.IsDefault = true;
        button.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true ? input.Text : null;
    }

    internal static bool? OpenExistingFile(Window owner, string path)
    {
        var (window, body, actions) = Frame(owner, "文件名已存在");
        body.Children.Add(Message(path));
        Cancel(actions);
        bool? open = null;
        AddButton(actions, "换个名称").Click += (_, _) => { open = false; window.DialogResult = true; };
        AddButton(actions, "打开现有文件", true).Click += (_, _) => { open = true; window.DialogResult = true; };
        window.ShowDialog();
        return open;
    }

    public static (string Secret, bool Remember)? Secret(Window owner, HostProfile host, bool offerRemember)
    {
        var (window, body, actions) = Frame(owner, "连接身份验证");
        body.Children.Add(Message($"{host.Name} · {host.Username}@{host.Endpoint}"));
        var label = host.Authentication == AuthenticationKind.Password ? "密码" : "私钥口令（如有）";
        body.Children.Add(Message(label));
        var input = new PasswordBox { MinHeight = 34 };
        AutomationProperties.SetName(input, label);
        body.Children.Add(input);
        var remember = new CheckBox
        {
            Content = "记住密码", Margin = new Thickness(0, 8, 0, 0),
            ToolTip = "登录成功后加密保存在本机。可以在编辑连接中取消。"
        };
        if (offerRemember && host.Authentication == AuthenticationKind.Password)
            body.Children.Add(remember);
        window.Loaded += (_, _) => input.Focus();
        Cancel(actions);
        var button = AddButton(actions, "连接", true);
        button.IsDefault = true;
        button.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true ? (input.Password, remember.IsChecked == true) : null;
    }

    public static (HostProfile Profile, string? SessionSecret)? Host(Window owner, HostProfile? existing, bool copying = false)
    {
        var dialog = new HostProfileWindow(owner, existing, copying);
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public static (CollisionRule Rule, bool ApplyToBatch) ChooseCollision(Window owner, TransferPlan plan, TransferConflict conflict, CancellationToken ct)
    {
        var (window, body, actions) = Frame(owner, "目标已存在同名项目", 520);
        static string Describe(TransferEndpoint endpoint, FileEntry entry)
        {
            var kind = entry.TransferSkipReason ?? (entry.Directory ? "目录" : $"{entry.Size:N0} 字节");
            return $"{endpoint.HostLabel} · {entry.Path}\n{kind}  ·  {entry.ModifiedText}";
        }
        body.Children.Add(Message("传入项目　" + Describe(plan.Source, conflict.Source)));
        body.Children.Add(Message("现有项目　" + Describe(plan.Target, conflict.Target)));
        if (conflict.Source.Directory && conflict.CanReplace)
            body.Children.Add(Message("合并只处理目录本身，里面的同名文件可单独选择。"));
        var remember = new CheckBox
        {
            Content = conflict.Source.Directory ? "应用到本批次其余同名目录" : "应用到本批次其余同名文件",
            Margin = new Thickness(0, 4, 0, 0)
        };
        if (conflict.CanReplace) body.Children.Add(remember);
        var result = (CollisionRule.Skip, false);
        Button Choice(string label, CollisionRule rule, bool primary = false)
        {
            var button = AddButton(actions, label, primary);
            button.Click += (_, _) => { result = (rule, remember.IsChecked == true); window.DialogResult = true; };
            return button;
        }
        var skip = Choice("跳过", CollisionRule.Skip);
        window.Loaded += (_, _) => skip.Focus();
        window.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; window.Close(); } };
        Choice("保留两份", CollisionRule.KeepBoth);
        if (conflict.CanReplace)
            Choice(conflict.Source.Directory ? "合并目录" : "覆盖文件", CollisionRule.Replace, true);
        using var registration = ct.Register(() => window.Dispatcher.InvokeAsync(() => { if (window.IsVisible) window.Close(); }));
        ct.ThrowIfCancellationRequested();
        window.ShowDialog();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public static AppTheme? AppearanceTheme(Window owner, AppTheme selected)
    {
        var (window, body, actions) = Frame(owner, "外观主题", 420);
        var options = new (AppTheme Theme, string Title, string Description)[]
        {
            (AppTheme.System, "跟随系统", "随 Windows 应用外观自动切换"),
            (AppTheme.Light, "浅色", "白色面板和浅色终端"),
            (AppTheme.Dark, "深色", "深色面板和深色终端")
        };
        var buttons = new List<RadioButton>();
        foreach (var option in options)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = option.Title, FontWeight = FontWeights.SemiBold });
            var description = new TextBlock { Text = option.Description, FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0) };
            description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            text.Children.Add(description);
            var button = new RadioButton
            {
                Content = text, GroupName = "WorkbenchAppearance", IsChecked = selected == option.Theme,
                Tag = option.Theme, Padding = new Thickness(5, 0, 0, 0)
            };
            AutomationProperties.SetName(button, option.Title);
            button.SetResourceReference(Control.ForegroundProperty, "ForegroundBrush");
            var panel = new Border
            {
                Child = button, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 7)
            };
            panel.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            panel.SetResourceReference(Border.BackgroundProperty, button.IsChecked == true ? "Selected" : "BackgroundBrush");
            button.Checked += (_, _) => panel.SetResourceReference(Border.BackgroundProperty, "Selected");
            button.Unchecked += (_, _) => panel.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
            buttons.Add(button);
            body.Children.Add(panel);
        }
        if (buttons.All(button => button.IsChecked != true)) buttons[0].IsChecked = true;
        Cancel(actions);
        var save = AddButton(actions, "应用", true);
        save.IsDefault = true;
        save.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true
            ? (AppTheme)buttons.First(button => button.IsChecked == true).Tag
            : null;
    }

    public static HostProfile? HostMonitor(Window owner, HostProfile host, IEnumerable<int> intervals, bool globalEnabled)
    {
        var (window, body, actions) = Frame(owner, "监控设置", 420);
        body.Children.Add(Message($"{host.Name} · {host.Endpoint}"));
        var toggle = new CheckBox
        {
            Content = "监控此服务器", IsChecked = host.Monitor,
            Style = (Style)Application.Current.FindResource("Switch")
        };
        body.Children.Add(toggle);
        body.Children.Add(new TextBlock { Text = "刷新间隔", Margin = new Thickness(0, 14, 0, 5) });
        var options = intervals.ToList();
        var picker = new ComboBox { ItemsSource = options.Select(seconds => $"{seconds} 秒").ToList() };
        picker.SelectedIndex = Math.Max(options.IndexOf(host.MonitorSeconds), 0);
        AutomationProperties.SetName(picker, "刷新间隔");
        body.Children.Add(picker);
        if (!globalEnabled)
        {
            var hint = Message("全局监控开启后，此服务器的采集设置才会生效。");
            hint.Margin = new Thickness(0, 10, 0, 0);
            body.Children.Add(hint);
        }
        Cancel(actions);
        var save = AddButton(actions, "保存", true);
        save.IsDefault = true;
        save.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true
            ? host with { Monitor = toggle.IsChecked == true, MonitorSeconds = options[picker.SelectedIndex] }
            : null;
    }

    public static ContextMenu Menu(FrameworkElement target, PlacementMode placement = PlacementMode.Bottom) => new()
    {
        PlacementTarget = target, Placement = placement
    };

    public static void Divider(ContextMenu menu) =>
        menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("MenuDivider") });

    public static MenuItem AddMenu(ContextMenu menu, string label, Action action, string? icon = null,
        string? shortcut = null, bool dangerous = false)
    {
        var item = AddMenuItem(menu, label, icon, shortcut, dangerous);
        item.Click += (_, _) => action();
        return item;
    }

    public static MenuItem AddMenu(ContextMenu menu, string label, Func<Task> action, string? icon = null,
        string? shortcut = null, bool dangerous = false)
    {
        var item = AddMenuItem(menu, label, icon, shortcut, dangerous);
        item.Click += async (_, _) => await action();
        return item;
    }

    private static MenuItem AddMenuItem(ContextMenu menu, string label, string? icon, string? shortcut, bool dangerous)
    {
        var item = new MenuItem
        {
            Header = label,
            InputGestureText = shortcut ?? "",
            Style = (Style)Application.Current.FindResource("ActionMenuItem")
        };
        if (icon is not null)
            item.Icon = new TextBlock { Text = icon, FontSize = 13, FontFamily = new FontFamily("Segoe UI Symbol") };
        item.SetResourceReference(Control.ForegroundProperty, dangerous ? "Danger" : "ForegroundBrush");
        menu.Items.Add(item);
        return item;
    }
}

