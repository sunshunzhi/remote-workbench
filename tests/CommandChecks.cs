using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class CommandChecks
{
    public static void LibraryAndSearch(DirectoryInfo root)
    {
        var previousFolder = Environment.GetEnvironmentVariable("REMOTE_WORKBENCH_DATA");
        var folder = root.CreateSubdirectory("command-library").FullName;
        Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", folder);
        try
        {
            var first = new CommandLibrary(new StateStore());
            var second = new CommandLibrary(new StateStore());
            var path = new SavedCommand(Guid.NewGuid(), "显示路径", "pwd");
            var space = new SavedCommand(Guid.NewGuid(), "磁盘空间", "df -h");
            first.Update(null, path);
            second.Update(null, space);
            var updated = path with { Text = "pwd -P" };
            first.Update(path, updated);
            var reopened = new CommandLibrary(new StateStore());
            LocalChecks.Check(reopened.Load().SequenceEqual([updated, space]), "Saved commands survive reopening and preserve edits from two workbenches");
            try { second.Update(path, null); throw new Exception("Expected a stale edit conflict"); }
            catch (IOException) { LocalChecks.Check(second.Load().Contains(updated), "A stale command editor cannot erase a newer edit"); }

            var owner = new Window();
            new WindowInteropHelper(owner).EnsureHandle();
            var palette = new CommandPaletteWindow(owner, reopened, reopened.Load(), null, () => false);
            var query = (TextBox)palette.FindName("Query");
            var results = (ListBox)palette.FindName("Results");
            query.Text = "磁盘";
            LocalChecks.Check(results.Items.Count == 1 && Equals(results.SelectedItem, space), "The palette filters by Chinese command name");
            query.Text = "PwD";
            LocalChecks.Check(Equals(results.SelectedItem, updated) && !((Button)palette.FindName("Insert")).IsEnabled &&
                ((Button)palette.FindName("Edit")).IsEnabled, "The offline palette searches command text and allows management");
            palette.Close();
            owner.Close();
            first.Update(updated, null);
            LocalChecks.Check(reopened.Load().SequenceEqual([space]), "Deleting a command persists without changing its neighbors");
            foreach (var text in new[] { "pwd\r", "pwd\nwhoami", "pwd\t", "pwd\u001b", "pwd\u2028whoami" })
            {
                try { first.Update(null, path with { Text = text }); throw new Exception("Invalid input accepted"); }
                catch (ArgumentException) { }
            }
            LocalChecks.Check(reopened.Load().SequenceEqual([space]), "Saved commands reject line breaks and terminal control characters");
            var file = Path.Combine(folder, "commands.json");
            File.WriteAllText(file, "{broken");
            try { first.Update(null, path); throw new Exception("Unreadable library was overwritten"); }
            catch (IOException) { LocalChecks.Check(File.ReadAllText(file) == "{broken", "An unreadable command library is preserved"); }
        }
        finally { Environment.SetEnvironmentVariable("REMOTE_WORKBENCH_DATA", previousFolder); }
    }
}
