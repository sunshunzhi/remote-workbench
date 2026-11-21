using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

public partial class HostProfileWindow : Window
{
    private readonly HostProfile _original;
    private readonly bool _canReusePassword;

    public (HostProfile Profile, string? SessionSecret)? Result { get; private set; }

    public HostProfileWindow(Window owner, HostProfile? existing, bool copying)
    {
        InitializeComponent();
        Owner = owner;
        Title = copying ? "复制连接配置" : existing is null ? "新建连接" : "编辑连接";
        MaxHeight = SystemParameters.WorkArea.Height;
        SourceInitialized += (_, _) =>
            Appearance.ApplyTitleBar(this, Background is SolidColorBrush brush && brush.Color.R > 128);

        _original = existing ?? new HostProfile();
        ProfileName.Text = _original.Name;
        GroupName.Text = _original.Group;
        Address.Text = _original.Host;
        Port.Text = _original.Port.ToString();
        Username.Text = _original.Username;
        StartPath.Text = _original.StartPath;
        Timeout.Text = _original.TimeoutSeconds.ToString();
        KeepAlive.Text = _original.KeepAliveSeconds.ToString();
        KeyPath.Text = _original.KeyPath;
        Remember.IsChecked = _original.ProtectedSecret is not null;
        Authentication.SelectedIndex = (int)_original.Authentication;
        _canReusePassword = copying && _original.Authentication == AuthenticationKind.Password && _original.ProtectedSecret is not null;
        ReusePassword.Visibility = _canReusePassword ? Visibility.Visible : Visibility.Collapsed;

        Authentication.SelectionChanged += (_, _) => UpdateAuthentication();
        Remember.Checked += (_, _) => UpdateAuthentication();
        Remember.Unchecked += (_, _) => UpdateAuthentication();
        UpdateAuthentication();
        Loaded += (_, _) =>
        {
            ProfileName.Focus();
            ProfileName.SelectAll();
        };
    }

    private AuthenticationKind SelectedKind => Authentication.SelectedIndex == 1 ? AuthenticationKind.PrivateKey : AuthenticationKind.Password;

    private void UpdateAuthentication()
    {
        var privateKey = SelectedKind == AuthenticationKind.PrivateKey;
        KeyRow.Visibility = privateKey ? Visibility.Visible : Visibility.Collapsed;
        ReusePassword.IsEnabled = !privateKey && Remember.IsChecked == true;
        var label = privateKey ? "私钥口令" : "密码";
        SecretLabel.Content = _original.ProtectedSecret is not null && SelectedKind == _original.Authentication
            ? label + "（登录信息相同可留空）" : label;
    }

    private void BrowseKey(object sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog { Title = "选择 OpenSSH 私钥", CheckFileExists = true, Filter = "所有文件|*.*" };
        if (dialog.ShowDialog(this) == true) KeyPath.Text = dialog.FileName;
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        var profile = ReadProfile();
        if (profile is null) return;

        var entered = Secret.Password;
        try
        {
            if (Remember.IsChecked != true)
                profile = profile with { ProtectedSecret = null };
            else if (entered.Length > 0)
                profile = profile.WithSecret(entered);
            else if (!profile.HasSameAuthenticationAs(_original) &&
                     !(_canReusePassword && SelectedKind == AuthenticationKind.Password && ReusePassword.IsChecked == true))
                profile = profile with { ProtectedSecret = null };
        }
        catch (CryptographicException)
        {
            ShowError("无法加密保存凭据。可取消勾选本机保存后重试。", Remember);
            return;
        }

        Result = (profile, entered.Length > 0 ? entered : null);
        DialogResult = true;
    }

    private HostProfile? ReadProfile()
    {
        var name = ProfileName.Text.Trim();
        var address = Address.Text.Trim().TrimStart('[').TrimEnd(']');
        var username = Username.Text.Trim();
        var key = KeyPath.Text.Trim();
        if (name.Length == 0) ShowError("请填写连接名称。", ProfileName);
        else if (Uri.CheckHostName(address) == UriHostNameType.Unknown) ShowError("请输入有效的主机名或 IP 地址。", Address);
        else if (!int.TryParse(Port.Text, out var port) || port is < 1 or > 65535) ShowError("SSH 端口范围为 1–65535。", Port);
        else if (username.Length == 0) ShowError("请填写用户名。", Username);
        else if (SelectedKind == AuthenticationKind.PrivateKey && !File.Exists(key)) ShowError("请选择存在的私钥文件。", KeyPath);
        else if (!int.TryParse(Timeout.Text, out var timeout) || timeout is < 1 or > 120) ShowError("连接超时范围为 1–120 秒。", Timeout);
        else if (!int.TryParse(KeepAlive.Text, out var keepAlive) || keepAlive is < 1 or > 300) ShowError("保活间隔范围为 1–300 秒。", KeepAlive);
        else return _original with
        {
            Name = name,
            Host = address,
            Port = port,
            Username = username,
            Group = GroupName.Text.Trim(),
            StartPath = StartPath.Text.Trim(),
            Authentication = SelectedKind,
            KeyPath = SelectedKind == AuthenticationKind.PrivateKey ? key : "",
            TimeoutSeconds = timeout,
            KeepAliveSeconds = keepAlive
        };

        return null;
    }

    private void ShowError(string message, Control field)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        field.BringIntoView();
        field.Focus();
        if (field is TextBox input) input.SelectAll();
    }
}
