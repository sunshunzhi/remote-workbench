using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class FilePanelInteractionChecks
{
    internal static async Task RunAsync(DirectoryInfo root)
    {
        var previous = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", root.CreateSubdirectory("file-panel-state").FullName);
        try
        {
            var left = root.CreateSubdirectory("file-panel-left");
            var right = root.CreateSubdirectory("file-panel-right");
            left.CreateSubdirectory("folder");
            var names = new[] { "a.txt", "b.txt", "c.txt" };
            var lengths = new[] { 3210, 12, 200 };
            for (var i = 0; i < names.Length; i++)
            {
                var path = Path.Combine(left.FullName, names[i]);
                File.WriteAllBytes(path, new byte[lengths[i]]);
                File.SetLastWriteTimeUtc(path, new DateTime(2025, 1, i + 1, 0, 0, 0, DateTimeKind.Utc));
            }
            var original = Path.Combine(right.FullName, "a.txt");
            File.WriteAllText(original, "right original");
            var originalTime = File.GetLastWriteTimeUtc(original);
            static FileTabLayout Tab(string directory) => new(null, [directory], 0, "", false, false);
            new StateStore().Write("workspace.json", new WorkspaceLayout([], null,
                new([Tab(left.FullName), Tab(root.FullName)], 0), new([Tab(right.FullName)], 0), true));
            var window = WorkspaceChecks.OpenWindow();
            new WindowInteropHelper(window).EnsureHandle();
            var legacyEntry = (await new FileSystem().FindAsync(Path.Combine(left.FullName, "a.txt"), default))!;
            var legacy = new TransferPlan(Guid.NewGuid(), new(null, "left", left.FullName), new(null, "right", right.FullName),
                legacyEntry, CollisionRule.KeepBoth);
            var part = new TransferPartial(Guid.NewGuid(), right.FullName, "a (2).txt", legacyEntry.Size, legacyEntry.Modified, null, null, 5, "test");
            new StateStore().Write("transfers.json", new[] { new TransferRecord(legacy, "待重试", "", DateTimeOffset.Now,
                Partials: new() { [legacyEntry.Name] = part }) });
            window.GetType().GetMethod("LoadQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            var recovered = new StateStore().Read<List<TransferRecord>>("transfers.json")!.Single();
            LocalChecks.Check(recovered.Plan.Collision == CollisionRule.Ask && recovered.Partials!["a.txt"] == (part with { DestinationName = "a.txt" }),
                "Legacy automatic renames recover the original name while retaining the resume checkpoint");
            var a = (FilePanel)window.FindName("SourcePanel");
            var b = (FilePanel)window.FindName("TargetPanel");
            var grid = (DataGrid)a.FindName("FileGrid");
            var sort = (Button)a.FindName("SortButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            async Task Until(Func<bool> condition)
            {
                while (!condition()) await Task.Delay(10, timeout.Token);
            }
            await Until(() => a.CurrentPath == left.FullName && b.CurrentPath == right.FullName);
            ((FrameworkElement)window.FindName("FileWorkspace")).Visibility = Visibility.Visible;
            void LayoutList()
            {
                a.Measure(new Size(650, 420));
                a.Arrange(new Rect(0, 0, 650, 420));
                a.UpdateLayout();
            }
            DataGridColumnHeader Header(string field)
            {
                LayoutList();
                return Visuals<DataGridColumnHeader>(grid).Single(h => h.Column?.SortMemberPath == field);
            }
            bool ShowsHeader(string field, string text) => Visuals<TextBlock>(Header(field)).Any(t => t.Text == text);
            void ChooseSort(string label)
            {
                sort.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var menu = sort.ContextMenu!;
                menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
            }
            string[] Order() => grid.Items.OfType<FileEntry>().Select(f => f.Name).ToArray();
            ChooseSort("大小");
            LocalChecks.Check(Order().SequenceEqual(["folder", "a.txt", "c.txt", "b.txt"]), "The size menu sorts raw bytes with directories first");
            LocalChecks.Check(ShowsHeader("Size", "大小 ↓") && ShowsHeader("Name", "名称") && Equals(sort.Content, "排序 ↓"),
                "The active header and sort button display the descending arrow");
            ChooseSort("升序");
            await a.RefreshAsync();
            LocalChecks.Check(Order().SequenceEqual(["folder", "b.txt", "c.txt", "a.txt"]), "Ascending size order survives folder refresh");
            LocalChecks.Check(ShowsHeader("Size", "大小 ↑") && Equals(sort.Content, "排序 ↑"), "The visible ascending arrow survives refresh");
            typeof(DataGridColumnHeader).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Header("Size"), null);
            LocalChecks.Check(ShowsHeader("Size", "大小 ↓") && Equals(sort.Content, "排序 ↓") &&
                Order().SequenceEqual(["folder", "a.txt", "c.txt", "b.txt"]), "Clicking the active header switches its arrow and row order together");
            ChooseSort("修改时间");
            var tabs = (ListBox)a.FindName("FileTabs");
            tabs.SelectedIndex = 1;
            await Until(() => a.CurrentPath == root.FullName);
            tabs.SelectedIndex = 0;
            await Until(() => a.CurrentPath == left.FullName);
            LocalChecks.Check(ShowsHeader("Modified", "修改时间 ↓") && ShowsHeader("Size", "大小") &&
                Equals(((Button)b.FindName("SortButton")).Content, "排序 ↑"), "Returning to a tab restores only its active arrow independently of the opposite pane");
            LocalChecks.Check(Order().SequenceEqual(["folder", "c.txt", "b.txt", "a.txt"]) &&
                ((Button)b.FindName("SortButton")).ToolTip!.ToString()!.Contains("名称升序"),
                "Each tab retains its own time order independently of the opposite pane");
            ChooseSort("名称");
            ChooseSort("降序");
            var filter = (TextBox)a.FindName("NameFilter");
            filter.Text = ".txt";
            LocalChecks.Check(Order().SequenceEqual(["c.txt", "b.txt", "a.txt"]), "Descending name order coexists with filtering");
            filter.Clear();

            void Send(FilePanel from, params string[] namesToSend)
            {
                var list = (DataGrid)from.FindName("FileGrid");
                list.SelectedItems.Clear();
                foreach (var name in namesToSend)
                    list.SelectedItems.Add(list.Items.OfType<FileEntry>().Single(f => f.Name == name));
                ((Button)from.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task Decide(string choice, bool applyToBatch = false, bool waitForIdle = true)
            {
                Window? dialog = null;
                await Until(() => (dialog = window.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.IsVisible && w.Title == "目标已存在同名项目")) != null);
                var buttons = ((DockPanel)dialog!.Content).Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                var check = Visuals<CheckBox>(dialog).Single();
                if (check.IsChecked == true) throw new InvalidOperationException("A new prompt must default to one item");
                check.IsChecked = applyToBatch;
                buttons.Single(button => Equals(button.Content, choice)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!waitForIdle) return;
                var queue = (DataGrid)window.FindName("QueueGrid");
                await Until(() => !queue.Items.OfType<TransferJob>().Any(j => j.State is "传输中" or "等待"));
            }
            Send(a, "a.txt");
            await Decide("跳过");
            LocalChecks.Check(File.ReadAllText(original) == "right original" && right.GetFiles().Length == 1,
                "Skipping a left-to-right conflict leaves the destination unchanged and creates no renamed file");
            Send(b, "a.txt");
            await Decide("保留两份");
            LocalChecks.Check(File.ReadAllText(Path.Combine(left.FullName, "a (2).txt")) == "right original",
                "Right-to-left copying keeps both files only after the corresponding dialog choice");
            Send(a, "a.txt");
            await Decide("覆盖文件");
            LocalChecks.Check(File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes(Path.Combine(left.FullName, "a.txt"))) &&
                right.GetFiles().Length == 1, "Choosing overwrite replaces the original name without creating another file");
            Send(a, "b.txt");
            await Until(() => File.Exists(Path.Combine(right.FullName, "b.txt")));
            LocalChecks.Check(!window.OwnedWindows.Cast<Window>().Any(w => w.IsVisible), "A new filename transfers without a collision dialog");
            var jobs = (DataGrid)window.FindName("QueueGrid");
            await Until(() => !jobs.Items.OfType<TransferJob>().Any(j => j.State is "传输中" or "等待"));
            var history = new TransferHistory(new StateStore()).Load();
            LocalChecks.Check(history.Select(row => row.Action).SequenceEqual(["新建", "覆盖", "保留两份", "跳过"]) &&
                history[2].Source.EndsWith(original) && history[2].Target.EndsWith(Path.Combine(left.FullName, "a (2).txt")),
                "Persistent history records the final path and user decision for transfers in both directions");
            LocalChecks.Check(File.GetLastWriteTimeUtc(original) == legacyEntry.Modified &&
                File.GetLastWriteTimeUtc(Path.Combine(left.FullName, "a (2).txt")) == originalTime,
                "Local overwrite and keep-both retain the respective source timestamps");
            var openHistory = window.Dispatcher.InvokeAsync(() =>
                ((Button)window.FindName("HistoryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            TransferHistoryWindow? historyWindow = null;
            try
            {
                await Until(() => (historyWindow = window.OwnedWindows.OfType<TransferHistoryWindow>().SingleOrDefault())?.IsVisible == true);
                var rows = (DataGrid)historyWindow!.FindName("Entries");
                await Until(() => rows.Items.Count == 4);
                ((TextBox)historyWindow.FindName("Filter")).Text = "a (2).txt";
                LocalChecks.Check(rows.Items.OfType<TransferHistoryEntry>().Single().Action == "保留两份",
                    "Recent transfers can be opened from the workspace and searched by the final filename");
            }
            finally { historyWindow?.Close(); }
            await openHistory;
            File.WriteAllText(original, "old A");
            var bPath = Path.Combine(right.FullName, "b.txt");
            File.WriteAllText(bPath, "old B");
            Send(a, "a.txt", "b.txt");
            await Decide("覆盖文件", applyToBatch: true);
            LocalChecks.Check(File.ReadAllBytes(original).Length == lengths[0] && File.ReadAllBytes(bPath).Length == lengths[1],
                "One explicit batch decision resolves both top-level file conflicts");
            File.WriteAllText(original, "next batch");
            Send(a, "a.txt");
            await Decide("跳过");
            LocalChecks.Check(File.ReadAllText(original) == "next batch", "A new transfer asks again after a batch overwrite");

            var nestedLeft = left.CreateSubdirectory("folder/nested");
            var nestedRight = right.CreateSubdirectory("folder/nested");
            File.WriteAllText(Path.Combine(nestedLeft.FullName, "shared.txt"), "incoming");
            File.WriteAllText(Path.Combine(nestedRight.FullName, "shared.txt"), "existing");
            Send(a, "folder");
            await Decide("合并目录", applyToBatch: true, waitForIdle: false);
            await Decide("跳过");
            LocalChecks.Check(File.ReadAllText(Path.Combine(nestedRight.FullName, "shared.txt")) == "existing",
                "Remembering a directory merge still prompts for a nested file conflict");
            await CheckNewTextActionAsync(window, b, right);
            window.Close();
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
    }

    private static async Task CheckNewTextActionAsync(Window owner, FilePanel panel, DirectoryInfo directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<Window> WaitForDialog(string title)
        {
            while (true)
            {
                var dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.IsVisible && w.Title == title);
                if (dialog is not null) return dialog;
                await Task.Delay(10, timeout.Token);
            }
        }
        void Click(Window dialog, string label) => Visuals<Button>(dialog).Single(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var command = typeof(FilePanel).GetMethod("NewTextFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var openExisting in new[] { true, false })
        {
            var run = owner.Dispatcher.InvokeAsync(() => (Task)command.Invoke(panel, null)!);
            var naming = await WaitForDialog("新建文本文件");
            Visuals<TextBox>(naming).Single().Text = "a.txt";
            Click(naming, "确认");
            var conflict = await WaitForDialog("文件名已存在");
            Click(conflict, openExisting ? "打开现有文件" : "换个名称");
            if (!openExisting)
            {
                naming = await WaitForDialog("新建文本文件");
                Visuals<TextBox>(naming).Single().Text = "notes.txt";
                Click(naming, "确认");
            }
            var editor = await WaitForDialog((openExisting ? "a.txt" : "notes.txt") + " · 编辑");
            var content = (TextBox)editor.FindName("TextView");
            if (openExisting)
                LocalChecks.Check(content.Text == "next batch", "Naming an existing file can open its original content for editing");
            else
            {
                content.Text = "笔记";
                Click(editor, "保存");
                while (content.IsReadOnly) await Task.Delay(10, timeout.Token);
            }
            editor.Close();
            await (await run);
        }
        LocalChecks.Check(File.ReadAllText(Path.Combine(directory.FullName, "a.txt")) == "next batch" &&
            File.ReadAllText(Path.Combine(directory.FullName, "notes.txt")) == "笔记" &&
            ((DataGrid)panel.FindName("FileGrid")).Items.OfType<FileEntry>().Any(f => f.Name == "notes.txt"),
            "Choosing a different name saves the new draft and refreshes the active file panel");
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Visuals<T>(child)) yield return descendant;
        }
    }
}
