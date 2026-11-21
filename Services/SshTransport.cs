using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteWorkbench.Services;

public sealed record HostIdentity(HostProfile Profile, string Algorithm, string Fingerprint);

public sealed class SshTransport(StateStore state, Func<HostIdentity, bool> confirm)
{
    public Task<SshClient> OpenShellConnectionAsync(ConnectionAccess access, CancellationToken ct)
        => ConnectAsync(access, info => new SshClient(info), ct);

    public async Task<SftpClient> OpenFilesAsync(ConnectionAccess access, CancellationToken ct)
    {
        var client = await ConnectAsync(access, info => new SftpClient(info)
        {
            OperationTimeout = TimeSpan.FromSeconds(20),
            BufferSize = 128 * 1024
        }, ct).ConfigureAwait(false);
        return client;
    }

    private async Task<T> ConnectAsync<T>(ConnectionAccess access, Func<ConnectionInfo, T> create, CancellationToken ct)
        where T : BaseClient
    {
        if (state.TrustError is { } error) throw new IOException(error);
        var host = access.Profile;
        using var key = host.Authentication == AuthenticationKind.PrivateKey
            ? new PrivateKeyFile(host.KeyPath, access.Secret)
            : null;
        AuthenticationMethod method = key is null
            ? new PasswordAuthenticationMethod(host.Username, access.Secret)
            : new PrivateKeyAuthenticationMethod(host.Username, key);
        var info = new ConnectionInfo(host.Host, host.Port, host.Username, method)
        {
            Timeout = TimeSpan.FromSeconds(host.TimeoutSeconds)
        };

        var client = create(info);
        client.KeepAliveInterval = TimeSpan.FromSeconds(host.KeepAliveSeconds);
        string? rejected = null;
        client.HostKeyReceived += (_, e) =>
        {
            // Explicitly fail closed, including if persistence or the dialog fails.
            e.CanTrust = false;
            var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            var trusted = state.Fingerprint(host.TrustKey);
            if (trusted is not null)
            {
                e.CanTrust = trusted == fingerprint;
                if (!e.CanTrust) rejected = $"主机指纹发生变化。已信任 {trusted}，新指纹 {fingerprint}。";
                return;
            }

            if (ct.IsCancellationRequested || !confirm(new(host, e.HostKeyName, fingerprint)))
            {
                rejected = "未确认服务器指纹，连接已停止。";
                return;
            }

            e.CanTrust = state.RememberFingerprint(host.TrustKey, fingerprint);
            if (!e.CanTrust) rejected = "该地址已保存不同的主机指纹。";
        };

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception exception)
        {
            client.Dispose();
            if (rejected is not null && !ct.IsCancellationRequested)
                throw new HostKeyRejectedException(rejected, exception);
            throw;
        }
    }

    public static string Explain(Exception error) => error switch
    {
        HostKeyRejectedException => error.Message,
        SshAuthenticationException => "认证失败，请检查用户名、密码或私钥。",
        SshOperationTimeoutException or TimeoutException => "请求超时，请检查网络和服务端响应。",
        SftpPermissionDeniedException => "服务器拒绝了文件操作。 " + error.Message,
        SftpPathNotFoundException => "远程路径不存在。 " + error.Message,
        System.Net.Sockets.SocketException socket => $"网络连接失败（{socket.SocketErrorCode}）。",
        UnauthorizedAccessException => "当前账户无权访问该文件或目录。 " + error.Message,
        _ => error.Message
    };
}

public sealed class HostKeyRejectedException(string message, Exception inner) : IOException(message, inner);

