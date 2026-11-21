using System.Text.Json;
using Microsoft.Win32;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private void OpenConnectionBackup()
    {
        var dialog = new OpenFileDialog { Title = "选择远程工作台连接备份", Filter = "JSON|*.json" };
        if (dialog.ShowDialog(this) == true) ImportConnectionBackup(dialog.FileName);
    }

    private void ImportConnectionBackup(string path)
    {
        ConnectionImport import;
        try
        {
            using var file = File.OpenRead(path);
            import = ConnectionImport.Read(file, Settings.Hosts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Dialogs.Info(this, "无法导入连接配置", "请选择从远程工作台导出的 JSON 文件。\n" + ex.Message);
            return;
        }

        var skipped = $"跳过 {import.Duplicates} 项重复配置和 {import.Invalid} 项无效配置。";
        if (import.Profiles.Count == 0)
        {
            Dialogs.Info(this, "导入连接配置", "没有可添加的连接。" + skipped);
            return;
        }

        const int previewLimit = 15;
        var preview = string.Join("\n", import.Profiles.Take(previewLimit).Select(host =>
            $"{host.Name} · {host.Username}@{host.Endpoint}" + (host.Authentication == AuthenticationKind.PrivateKey ? "（需选择私钥）" : "")));
        if (import.Profiles.Count > previewLimit) preview += $"\n另有 {import.Profiles.Count - previewLimit} 个连接";
        if (!Dialogs.Confirm(this, "导入连接配置",
                $"将添加 {import.Profiles.Count} 个连接。{skipped}\n\n{preview}\n\n首次连接时需填写密码或选择本机私钥。", "导入")) return;

        var countBeforeImport = Settings.Hosts.Count;
        Settings.Hosts.AddRange(import.Profiles);
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Settings.Hosts.RemoveRange(countBeforeImport, import.Profiles.Count);
            Dialogs.Info(this, "无法保存连接配置", ex.Message);
            return;
        }
        FillHosts();
        Status($"已导入 {import.Profiles.Count} 个连接。{skipped}");
    }
}
