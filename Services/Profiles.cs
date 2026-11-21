using System.Security.Cryptography;
using System.Text;

namespace RemoteWorkbench.Services;

public enum AuthenticationKind { Password, PrivateKey }

public sealed record HostProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 22;
    public string Username { get; init; } = "";
    public string Group { get; init; } = "";
    public string StartPath { get; init; } = "";
    public AuthenticationKind Authentication { get; init; }
    public string KeyPath { get; init; } = "";
    public string? ProtectedSecret { get; init; }
    public bool Favorite { get; init; }
    public bool Monitor { get; init; }
    public int MonitorSeconds { get; init; } = 5;
    public int TimeoutSeconds { get; init; } = 12;
    public int KeepAliveSeconds { get; init; } = 20;
    public string Endpoint => $"{Host}:{Port}";
    public string TrustKey => $"{Host.TrimEnd('.').ToLowerInvariant()}:{Port}";
    public override string ToString() => Name;

    public bool HasSameAuthenticationAs(HostProfile other) => TrustKey == other.TrustKey &&
        Username == other.Username && Authentication == other.Authentication && KeyPath == other.KeyPath;

    public string SavedSecret() => ProtectedSecret is null ? "" :
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedSecret), null, DataProtectionScope.CurrentUser));

    public HostProfile WithSecret(string? secret) => this with
    {
        ProtectedSecret = secret is null ? null :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser))
    };
}

public sealed record ConnectionAccess(HostProfile Profile, string Secret);

public enum AppTheme { System, Light, Dark }
public enum WorkspaceMode { Terminal, Files }

public sealed class Settings
{
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public List<HostProfile> Hosts { get; init; } = [];
    public bool MonitorEnabled { get; set; }
    public bool ShowMonitor { get; set; } = true;
    public WorkspaceMode Workspace { get; set; }
    public HashSet<string> DirectoryBookmarks { get; init; } = [];
    public int TransferConcurrency { get; set; } = 3;
    public Guid? SelectedHost { get; set; }
    public string? LocalPath { get; set; }
}

