using System.ComponentModel;
using System.Windows;
using System.Threading.Channels;
using System.Windows.Media;
using Renci.SshNet;
using RemoteWorkbench.Controls;

namespace RemoteWorkbench.Services;

public sealed class WorkspaceSession(ConnectionAccess access) : INotifyPropertyChanged
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public ConnectionAccess Access { get; set; } = access;
    public string FileSessionKey => $"{Id}/{Access.Profile.Username}@{Access.Profile.TrustKey}";
    public string FileTitle => $"{Access.Profile.Name} · {Access.Profile.Username}@{Access.Profile.Endpoint}";
    public string TabName => string.IsNullOrWhiteSpace(Alias) ? Access.Profile.Name : Alias;
    public string? Alias { get; private set; }
    public string Status { get; private set; } = "已断开";
    public string Description { get; private set; } = "";
    public Brush Indicator => StatusPalette.Brush(Status);
    public bool IsOnline => Client?.IsConnected == true && Shell is not null || Sftp?.IsConnected == true;
    public CancellationTokenSource? Lifetime { get; set; }
    public SshClient? Client { get; set; }
    public ShellStream? Shell { get; set; }
    public SftpClient? Sftp { get; set; }
    public FilePlace? Place { get; set; }
    public Channel<byte[]>? Input { get; set; }
    public uint Columns { get; set; } = 80;
    public uint Rows { get; set; } = 24;
    public int FontSize { get; set; } = 14;
    public bool? TerminalLightOverride { get; set; }
    public bool PasteWithCtrlV { get; set; } = true;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetStatus(string status, string description = "")
    {
        Status = status;
        Description = description;
        foreach (var property in new[] { nameof(Status), nameof(Description), nameof(Indicator), nameof(IsOnline), nameof(TabName) })
            PropertyChanged?.Invoke(this, new(property));
    }

    public void NotifyAppearanceChanged() => PropertyChanged?.Invoke(this, new(nameof(Indicator)));

    public void Rename(string label)
    {
        Alias = label;
        PropertyChanged?.Invoke(this, new(nameof(TabName)));
    }
}

public sealed record HostRow(HostProfile Profile, string State)
{
    public string Label => (Profile.Favorite ? "★  " : "") + Profile.Name;
    public string EndpointLabel => Profile.Endpoint;
    public string GroupLabel => string.IsNullOrWhiteSpace(Profile.Group) ? "" : Profile.Group;
    public Brush Indicator => StatusPalette.Brush(State);
}

internal static class StatusPalette
{
    public static Brush Brush(string status)
    {
        var key = status switch
        {
            "在线" or "SFTP 在线" or "SSH 在线" => "StatusOnline",
            "连接中" or "重连中" => "Warn",
            "连接失败" => "Danger",
            _ => "Muted"
        };
        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }
}

