using System.Windows;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class FilePanel
{
    private async Task OpenFileEditorAsync(FilePlace place, FileEntry file, bool createNew = false)
    {
        if (_place != place || Window.GetWindow(this) is not { } owner) return;
        var preview = new FilePreviewWindow(owner, place, file, createNew);
        preview.ShowDialog();
        if (preview.WasSaved && _place == place) await RefreshIfIdleAsync();
    }

    private async Task NewTextFileAsync()
    {
        if (_place is not { } place || _path.Length == 0 || Window.GetWindow(this) is not { } owner) return;
        var tab = _activeTab;
        var directory = _path;
        var location = $"{place.Label} · {directory}";
        var hint = location;
        var name = "未命名.txt";
        bool StillHere() => _activeTab == tab && _place == place && _path == directory;

        while (StillHere())
        {
            var input = Dialogs.Text(owner, "新建文本文件", hint, name);
            if (input is null) return;
            name = input;
            string path;
            try { path = place.Files.Join(directory, name); }
            catch (IOException ex) { hint = location + "\n" + ex.Message; continue; }

            FileEntry? existing;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { existing = await place.Files.FindAsync(path, timeout.Token); }
            catch (Exception ex)
            {
                if (StillHere()) Dialogs.Info(owner, "无法检查文件名", SshTransport.Explain(ex));
                return;
            }
            if (!StillHere()) return;
            if (existing is null)
            {
                await OpenFileEditorAsync(place, new(name, path, false, false, 0, default), createNew: true);
                return;
            }
            if (existing.IsRegularFile)
            {
                var open = Dialogs.OpenExistingFile(owner, path);
                if (open is null) return;
                if (open == true) { await OpenFileEditorAsync(place, existing); return; }
            }
            hint = location + "\n此名称已被占用，请输入其他文件名。";
        }
    }
}
