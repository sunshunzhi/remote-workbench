using System.Runtime.InteropServices;
using System.Windows;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private const string FileClipboardFormat = "RemoteWorkbench.FileSelection";
    private sealed record FileClipboardCopy(string Token, TransferEndpoint Source, IReadOnlyList<FileEntry> Entries);

    private FileClipboardCopy? _copiedFiles;
    private bool _fileClipboardPending;

    private async void CopyFiles(FilePanel origin, IReadOnlyList<FileEntry> items)
    {
        if (_closing || _fileClipboardPending || origin.Place is null || origin.CurrentPath.Length == 0) return;
        var snapshot = new FileClipboardCopy(Guid.NewGuid().ToString("N"), Endpoint(origin), items.ToArray());
        _fileClipboardPending = true;
        try
        {
            var clipboardValue = new DataObject();
            clipboardValue.SetData(FileClipboardFormat, snapshot.Token, autoConvert: false);
            if (snapshot.Source.HostId is null)
                clipboardValue.SetData(DataFormats.FileDrop, snapshot.Entries.Select(entry => entry.Path).ToArray());
            await ClipboardAccess.RunAsync(() => Clipboard.SetDataObject(clipboardValue, copy: true));
            _copiedFiles = snapshot;
            Status($"已复制 {snapshot.Entries.Count} 项。打开目标目录后粘贴。");
        }
        catch (ExternalException)
        {
            Status("无法写入 Windows 剪贴板，请重试。");
        }
        finally
        {
            _fileClipboardPending = false;
        }
    }

    private async void PasteFiles(FilePanel destination)
    {
        if (_closing || _fileClipboardPending) return;
        if (destination.Place is not { } place || destination.CurrentPath.Length == 0)
        {
            Status("请先打开目标目录。");
            return;
        }

        var target = Endpoint(destination);
        _fileClipboardPending = true;
        try
        {
            var clipboardValue = await ClipboardAccess.RunAsync(() =>
            {
                var data = Clipboard.GetDataObject();
                return (
                    Token: data?.GetData(FileClipboardFormat, autoConvert: false) as string,
                    Paths: data?.GetData(DataFormats.FileDrop, autoConvert: false) as string[]
                );
            });
            if (_closing || destination.Place != place || destination.CurrentPath != target.Directory) return;

            if (_copiedFiles is { } snapshot && snapshot.Token == clipboardValue.Token)
                Enqueue(snapshot.Source, target, snapshot.Entries);
            else if (clipboardValue.Paths is { Length: > 0 } paths)
                await EnqueueLocalFilesAsync(target, paths);
            else
                Status("剪贴板中没有可粘贴的文件。");
        }
        catch (ExternalException)
        {
            Status("无法读取 Windows 剪贴板，请重试。");
        }
        finally
        {
            _fileClipboardPending = false;
        }
    }
}

