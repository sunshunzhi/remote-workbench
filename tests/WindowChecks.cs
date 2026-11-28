using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteWorkbench;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class WindowChecks
{
    public static Task RunAsync(DirectoryInfo root) => OnDispatcherAsync(async () =>
    {
        await ExerciseAsync(root);
        await WorkspaceChecks.LocalAsync(root);
        await FilePanelInteractionChecks.RunAsync(root);
        CommandChecks.LibraryAndSearch(root);
        CheckDamagedQueue(root);
    });

    private static void CheckDamagedQueue(DirectoryInfo root)
    {
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        try
        {
            foreach (var invalid in new[] { "{", "null", "[null]", """[{"Plan":{}}]""" })
            {
                var folder = root.CreateSubdirectory(Guid.NewGuid().ToString()).FullName;
                Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", folder);
                var file = Path.Combine(folder, "transfers.json");
                File.WriteAllText(file, invalid);
                var window = new MainWindow();
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                typeof(MainWindow).GetMethod("LoadQueue", flags)!.Invoke(window, null);
                typeof(MainWindow).GetMethod("PersistQueue", flags)!.Invoke(window, null);
                LocalChecks.Check(File.ReadAllText(file) == invalid && File.ReadAllText(file + ".corrupt") == invalid,
                    "An unreadable queue survives loading and saving (" + invalid + ")");
            }
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
    }

    internal static Task OnDispatcherAsync(Func<Task> check)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var app = new Application();
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("/RemoteWorkbench;component/Theme.xaml", UriKind.Relative)
                    });
                    await check();
                    finished.TrySetResult();
                }
                catch (Exception error) { finished.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task ExerciseAsync(DirectoryInfo root)
    {
        // Drive the same WPF command handlers as the context menus, without opening a window.
        var window = new MainWindow();
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, fields)!.GetValue(window)!;
        void Invoke(string name, params object?[] args) =>
            typeof(MainWindow).GetMethod(name, fields)!.Invoke(window, args);
        var fs = new RemoteWorkbench.Services.FileSystem();
        var profile = new HostProfile { Host = "a.example", Name = "fixture", Username = "test" };
        new WindowInteropHelper(window).EnsureHandle();
        HostProfileChecks.Run(window, profile);
        var sessions = Field<ObservableCollection<WorkspaceSession>>("_sessions");
        var a = new WorkspaceSession(new(profile, ""));
        var b = new WorkspaceSession(new(profile with { Host = "b.example" }, ""));
        foreach (var tab in new[] { a, b })
        {
            tab.Place = new(profile.Id, tab.FileTitle, fs, root.FullName, tab.FileTitle, tab.FileSessionKey);
            sessions.Add(tab);
        }
        var panel = (FilePanel)window.FindName("TargetPanel");
        Invoke("UpdateFilePlaces", b);
        LocalChecks.Check(panel.Place == b.Place, "File panel selects session B after the profile endpoint changes");
        Invoke("UpdateFilePlaces", a);
        LocalChecks.Check(panel.Place == a.Place, "Session A retains its own file tab");

        var jobs = Field<ObservableCollection<TransferJob>>("_jobs");
        Field<StateStore>("_store").Settings.TransferConcurrency = 1;
        var target = root.CreateSubdirectory("queue-target");
        var entries = new List<FileEntry>();
        foreach (var name in new[] { "first.txt", "second.txt" })
        {
            var path = Path.Combine(root.FullName, name);
            File.WriteAllText(path, name);
            entries.Add((await fs.FindAsync(path, default))!);
        }
        var editPath = Path.Combine(root.FullName, "edit-fixture.txt");
        File.WriteAllText(editPath, "edit-fixture.txt");
        await CheckPreviewWindowAsync(window, a.Place!, (await fs.FindAsync(editPath, default))!);
        await CheckDirectoryCompareAsync(window, root, fs);
        Invoke("Enqueue", new TransferEndpoint(null, "source", root.FullName),
            new TransferEndpoint(null, "target", target.FullName), entries);
        var first = jobs[0];
        var second = jobs[1];
        bool resumed = false;
        second.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(TransferJob.State) || second.State != "传输中") return;
            // Run after the scheduler has registered the second task and before its copy completes.
            window.Dispatcher.InvokeAsync(() =>
            {
                Invoke("ContinueJobs", (object)new[] { first });
                resumed = first.State == "等待";
            }, DispatcherPriority.Send);
        };
        Invoke("PauseJobs", (object)new[] { first });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (jobs.Count != 0) await Task.Delay(10, limit.Token);
        LocalChecks.Check(resumed && target.GetFiles().Length == 2,
            "Pausing releases the sole slot, and resuming waits until that slot is free");
    }

    private static async Task CheckPreviewWindowAsync(Window owner, FilePlace place, FileEntry file)
    {
        new WindowInteropHelper(owner).EnsureHandle();
        const string original = "one\r\ntwo\nthree\rfour";
        File.WriteAllText(file.Path, original);
        var preview = new FilePreviewWindow(owner, place, file);
        var handle = new WindowInteropHelper(preview).EnsureHandle();
        var content = (TextBox)preview.FindName("TextView");
        preview.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (content.Visibility != Visibility.Visible) await Task.Delay(10, timeout.Token);
        LocalChecks.Check(!content.IsReadOnly && content.Text == original && !((Button)preview.FindName("SaveButton")).IsEnabled,
            "The unified window opens text immediately editable without marking it modified");
        content.Select(0, 3);
        content.SelectedText = "ONE";
        ((Button)preview.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (content.IsReadOnly) await Task.Delay(10, timeout.Token);
        LocalChecks.Check(preview.WasSaved && File.ReadAllText(file.Path) == "ONE\r\ntwo\nthree\rfour",
            "The WPF editor saves through the toolbar and preserves existing mixed line endings");
        ((Button)preview.FindName("FindButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((TextBox)preview.FindName("FindInput")).Text = "T";
        LocalChecks.Check(content.SelectedText == "t" && content.SelectionStart == content.Text.IndexOf("two", StringComparison.Ordinal),
            "Editor search selects a case-insensitive match in the draft");
        ((DockPanel)preview.FindName("FindBar")).Visibility = Visibility.Collapsed;
        File.WriteAllText(file.Path, "changed elsewhere");
        content.Text = "my draft";
        ((Button)preview.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (content.IsReadOnly) await Task.Delay(10, timeout.Token);
        var compare = (Button)preview.FindName("CompareButton");
        LocalChecks.Check(compare.Visibility == Visibility.Visible && content.Text == "my draft" && File.ReadAllText(file.Path) == "changed elsewhere",
            "A failed save exposes conflict comparison and retains the editable draft");
        var accept = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        accept.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<EditConflictWindow>().FirstOrDefault(w => w.IsVisible);
            if (dialog is null) return;
            accept.Stop();
            ((Button)dialog.FindName("AcceptVersion")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        accept.Start();
        compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (content.IsReadOnly) await Task.Delay(10, timeout.Token);
        ((Button)preview.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (content.IsReadOnly) await Task.Delay(10, timeout.Token);
        LocalChecks.Check(File.ReadAllText(file.Path) == "my draft", "A reviewed version becomes the baseline for the next explicit save");
        var closed = false;
        preview.Closed += (_, _) => closed = true;
        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, HwndSource.FromHwnd(handle), 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        preview.RaiseEvent(escape);
        LocalChecks.Check(escape.Handled && closed, "Escape closes the WPF preview");
        File.WriteAllBytes(file.Path, []);
        var direct = new FilePreviewWindow(owner, place, file);
        new WindowInteropHelper(direct).EnsureHandle();
        direct.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var empty = (TextBox)direct.FindName("TextView");
        while (empty.IsReadOnly) await Task.Delay(10, timeout.Token);
        LocalChecks.Check(empty.Text.Length == 0 && empty.Visibility == Visibility.Visible,
            "Direct edit opens an empty file as an editable document");
        direct.Close();

        var newPath = place.Files.Join(place.Files.Parent(file.Path), "empty-draft.txt");
        FilePreviewWindow NewDraft()
        {
            var draft = new FilePreviewWindow(owner, place, new("empty-draft.txt", newPath, false, false, 0, default), createNew: true);
            new WindowInteropHelper(draft).EnsureHandle();
            draft.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            return draft;
        }
        NewDraft().Close();
        LocalChecks.Check(!File.Exists(newPath), "Closing an untouched new document leaves no file");
        var newWindow = NewDraft();
        var saveEmpty = (Button)newWindow.FindName("SaveButton");
        LocalChecks.Check(saveEmpty.IsEnabled, "The unified editor can save a new empty text file");
        saveEmpty.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (((TextBox)newWindow.FindName("TextView")).IsReadOnly) await Task.Delay(10, timeout.Token);
        LocalChecks.Check(newWindow.WasSaved && new FileInfo(newPath).Length == 0 && !saveEmpty.IsEnabled,
            "The first explicit save creates the empty file and clears the pending-save state");
        newWindow.Close();
    }

    private static async Task CheckDirectoryCompareAsync(Window owner, DirectoryInfo root, FileSystem fs)
    {
        var left = root.CreateSubdirectory("compare-left");
        var right = root.CreateSubdirectory("compare-right");
        var instant = DateTime.UtcNow.AddDays(-1);
        foreach (var directory in new[] { left, right })
        {
            var common = Path.Combine(directory.FullName, "common");
            File.WriteAllText(common, "same");
            File.SetLastWriteTimeUtc(common, instant);
            directory.CreateSubdirectory("nested");
        }
        File.WriteAllText(Path.Combine(left.FullName, ".left"), "");
        File.WriteAllText(Path.Combine(right.FullName, "right"), "");
        var location = new FilePlace(null, "local", fs, left.FullName, "local");
        var dialog = new DirectoryCompareWindow(owner, location, left.FullName, location, right.FullName);
        new WindowInteropHelper(dialog).EnsureHandle();
        dialog.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var rows = (DataGrid)dialog.FindName("Entries");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (rows.ItemsSource is null) await Task.Delay(10, timeout.Token);
        rows.SelectedIndex = 0;
        LocalChecks.Check(rows.Items.Count == 2 && ((ComparedEntry)rows.Items[0]).Name == ".left" &&
            ((Button)dialog.FindName("ToRight")).IsEnabled && !((Button)dialog.FindName("ToLeft")).IsEnabled,
            "Directory comparison shows one-sided hidden entries and enables the matching copy direction");
        var filter = (CheckBox)dialog.FindName("DifferencesOnly");
        filter.IsChecked = false;
        filter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        LocalChecks.Check(rows.Items.OfType<ComparedEntry>().Any(x => x.Status == "同名目录") &&
            rows.Items.OfType<ComparedEntry>().Any(x => x.Status == "属性相同"), "Comparison distinguishes matched directories from matching file metadata");
        dialog.Close();
    }
}
