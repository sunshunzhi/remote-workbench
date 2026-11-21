using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using RemoteWorkbench;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class CommandUiChecks
{
    private static IEnumerable<T> Children<T>(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    public static async Task RunAsync(string temporaryFolder)
    {
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", Path.Combine(temporaryFolder, "command-ui"));
        try { await WindowChecks.OnDispatcherAsync(ExerciseAsync); }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
    }

    private static async Task ExerciseAsync()
    {
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var command = new SavedCommand(Guid.NewGuid(), "查看路径", "echo '工作目录'");
        new CommandLibrary(new StateStore()).Update(null, command);
        var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        var view = (WebView2)window.FindName("TerminalView");
        window.Show();
        try
        {
            while (!(bool)typeof(MainWindow).GetField("_terminalReady", fields)!.GetValue(window)!)
            {
                if ((bool)typeof(MainWindow).GetField("_terminalFailed", fields)!.GetValue(window)!)
                    throw new InvalidOperationException(((TextBlock)window.FindName("StatusLine")).Text);
                await Task.Delay(50, timeout.Token);
            }
            var sessions = (ObservableCollection<WorkspaceSession>)typeof(MainWindow).GetField("_sessions", fields)!.GetValue(window)!;
            var a = new WorkspaceSession(new(new HostProfile { Name = "A", Host = "test-a" }, "")) { Input = Channel.CreateUnbounded<byte[]>() };
            var b = new WorkspaceSession(new(new HostProfile { Name = "B", Host = "test-b" }, "")) { Input = Channel.CreateUnbounded<byte[]>() };
            sessions.Add(a);
            sessions.Add(b);
            ((ListBox)window.FindName("SessionTabs")).SelectedItem = b;
            var button = (Button)window.FindName("CommandPaletteButton");

            async Task UsePaletteAsync(Action<CommandPaletteWindow> interact)
            {
                var action = window.Dispatcher.InvokeAsync(() =>
                {
                    var palette = window.OwnedWindows.OfType<CommandPaletteWindow>().Single();
                    try { interact(palette); }
                    finally { if (palette.IsVisible) palette.Close(); }
                }, DispatcherPriority.Background);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await action.Task;
            }

            await UsePaletteAsync(palette =>
            {
                var editorAction = window.Dispatcher.InvokeAsync(() =>
                {
                    var editor = palette.OwnedWindows.Cast<Window>().Single();
                    try
                    {
                        var labels = Children<Label>(editor).ToDictionary(label => label.Content.ToString()!);
                        ((TextBox)labels["名称"].Target).Text = "运行时间";
                        ((TextBox)labels["命令（单行）"].Target).Text = "uptime";
                        Children<Button>(editor).Single(btn => Equals(btn.Content, "保存")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally { if (editor.IsVisible) editor.Close(); }
                });
                Children<Button>(palette).Single(btn => Equals(btn.Content, "新建命令")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                editorAction.Task.GetAwaiter().GetResult();
                LocalChecks.Check(new CommandLibrary(new StateStore()).Load().Any(c => c.Name == "运行时间" && c.Text == "uptime"),
                    "The live command editor saves a new command to the local library");
            });
            await UsePaletteAsync(palette =>
            {
                ((TextBox)palette.FindName("Query")).Text = "工作目录";
                ((Button)palette.FindName("Insert")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            var bytes = await b.Input.Reader.ReadAsync(timeout.Token);
            LocalChecks.Check(Encoding.UTF8.GetString(bytes) == command.Text && !a.Input.Reader.TryRead(out _),
                "Choosing a command in the live palette inserts UTF-8 into the selected terminal without Enter");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var old = b.Input;
            await UsePaletteAsync(palette =>
            {
                b.Input = Channel.CreateUnbounded<byte[]>();
                ((Button)palette.FindName("Insert")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                LocalChecks.Check(palette.Chosen is null && !((Button)palette.FindName("Insert")).IsEnabled &&
                    !old.Reader.TryRead(out _) && !b.Input.Reader.TryRead(out _),
                    "Reconnecting while the palette is open invalidates its original input target");
            });

            async Task DismissFromShortcutAsync()
            {
                CommandPaletteWindow? palette;
                while ((palette = window.OwnedWindows.OfType<CommandPaletteWindow>().FirstOrDefault()) is null)
                    await Task.Delay(20, timeout.Token);
                palette.Close();
            }
            var dismissed = DismissFromShortcutAsync();
            await view.CoreWebView2.ExecuteScriptAsync("""
                document.querySelector('.pane.active textarea').dispatchEvent(new KeyboardEvent('keydown',
                  {key:'P',code:'KeyP',keyCode:80,bubbles:true,cancelable:true,shiftKey:true,ctrlKey:true}));
                """);
            await dismissed;
            LocalChecks.Check(!b.Input.Reader.TryRead(out _), "Ctrl+Shift+P opens the palette inside xterm without sending a terminal keystroke");
        }
        finally
        {
            var environment = view.CoreWebView2?.Environment;
            var browserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (environment is not null) environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(6));
            if (environment is not null) await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
