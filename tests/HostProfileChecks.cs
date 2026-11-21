using System.Windows;
using System.Windows.Controls;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

internal static class HostProfileChecks
{
    public static void Run(Window owner, HostProfile original)
    {
        var saved = original with { ProtectedSecret = "opaque-test-value" };
        foreach (var reuse in new[] { false, true })
        {
            var dialog = new HostProfileWindow(owner, saved, copying: true);
            bool invalidPortRejected = false;
            bool privateKeyRejected = false;
            dialog.ContentRendered += (_, _) =>
            {
                var auth = (ComboBox)dialog.FindName("Authentication");
                var port = (TextBox)dialog.FindName("Port");
                var save = (Button)dialog.FindName("SaveButton");
                void ClickSave() => save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                port.Text = "65536";
                ClickSave();
                invalidPortRejected = dialog.Result is null && ((TextBlock)dialog.FindName("ErrorText")).Text.Contains("端口");
                port.Text = "2222";
                auth.SelectedIndex = 1;
                ClickSave();
                privateKeyRejected = dialog.Result is null && ((FrameworkElement)dialog.FindName("KeyRow")).IsVisible &&
                    ((TextBlock)dialog.FindName("ErrorText")).Text.Contains("私钥");
                auth.SelectedIndex = 0;
                ((CheckBox)dialog.FindName("ReusePassword")).IsChecked = reuse;
                ClickSave();
                if (dialog.IsVisible) dialog.Close();
            };
            var accepted = dialog.ShowDialog();
            LocalChecks.Check(invalidPortRejected && privateKeyRejected && accepted == true &&
                dialog.Result is { } result && result.Profile.Port == 2222 &&
                result.Profile.ProtectedSecret == (reuse ? saved.ProtectedSecret : null) && result.SessionSecret is null,
                "Profile dialog validates the port and private key and respects explicit password reuse (" + reuse + ")");
        }
    }
}
