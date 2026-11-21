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

            void Send(FilePanel from, string name)
            {
                var list = (DataGrid)from.FindName("FileGrid");
                list.SelectedItem = list.Items.OfType<FileEntry>().Single(f => f.Name == name);
                ((Button)from.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task Decide(string choice)
            {
                Window? dialog = null;
                await Until(() => (dialog = window.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.IsVisible && w.Title == "目标已存在同名项目")) != null);
                var buttons = ((DockPanel)dialog!.Content).Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                buttons.Single(button => Equals(button.Content, choice)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
            window.Close();
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previous); }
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
