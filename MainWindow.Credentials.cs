using System.Security.Cryptography;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private readonly Dictionary<Guid, string> _secrets = [];
    private readonly Dictionary<Guid, ConnectionAccess> _rememberRequests = [];

    private ConnectionAccess? GetAccess(HostProfile host, bool prompt, bool offerRemember = false)
    {
        host = Settings.Hosts.Find(profile => profile.Id == host.Id) ?? host;
        if (host.Authentication == AuthenticationKind.PrivateKey && string.IsNullOrWhiteSpace(host.KeyPath))
        {
            const string message = "请右键服务器，选择「编辑连接」，然后选择本机的 OpenSSH 私钥文件。";
            if (prompt) Dialogs.Info(this, "需要配置私钥", message);
            else Status(message);
            return null;
        }
        if (_secrets.TryGetValue(host.Id, out var cached)) return new(host, cached);
        try
        {
            if (host.ProtectedSecret is not null) return new(host, host.SavedSecret());
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            Status("无法读取本机保存的凭据，请重新输入。");
        }
        if (!prompt || Dialogs.Secret(this, host, offerRemember) is not { } supplied) return null;

        var access = new ConnectionAccess(host, supplied.Secret);
        if (offerRemember) _rememberRequests.Remove(host.Id);
        if (supplied.Remember) _rememberRequests[host.Id] = access;
        else _secrets[host.Id] = supplied.Secret;
        return access;
    }

    private bool IsRememberRequest(ConnectionAccess access) =>
        ReferenceEquals(_rememberRequests.GetValueOrDefault(access.Profile.Id), access);

    private int MatchingCredentialIndex(HostProfile attempted) => Settings.Hosts.FindIndex(current =>
        current.Id == attempted.Id && current.HasSameAuthenticationAs(attempted) &&
        current.ProtectedSecret == attempted.ProtectedSecret);

    private string? RememberConnectedPassword(ConnectionAccess access)
    {
        if (!IsRememberRequest(access)) return null;
        var index = MatchingCredentialIndex(access.Profile);
        if (index < 0) return null;
        var current = Settings.Hosts[index];
        _secrets[current.Id] = access.Secret;
        try
        {
            Settings.Hosts[index] = current.WithSecret(access.Secret);
            _store.Save();
            return " 密码已加密保存。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Settings.Hosts[index] = current;
            return " 本机无法保存密码，下次启动时需要重新输入。";
        }
    }

    private string? RejectConnectionSecret(ConnectionAccess access)
    {
        var attempted = access.Profile;
        if (_secrets.TryGetValue(attempted.Id, out var cached) && cached == access.Secret)
            _secrets.Remove(attempted.Id);
        if (attempted.ProtectedSecret is null) return null;
        var index = MatchingCredentialIndex(attempted);
        if (index < 0) return null;
        try
        {
            if (attempted.SavedSecret() != access.Secret) return null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }

        Settings.Hosts[index] = Settings.Hosts[index] with { ProtectedSecret = null };
        try
        {
            _store.Save();
            return "服务器拒绝了已保存的凭据。已清除该凭据，请重新连接并输入新凭据。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "服务器拒绝了已保存的凭据。请重新连接并输入新凭据。本机暂时无法更新保存的配置。";
        }
    }
}
