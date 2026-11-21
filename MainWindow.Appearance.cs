using Microsoft.Win32;
using RemoteWorkbench.Controls;
using RemoteWorkbench.Services;

namespace RemoteWorkbench;

public partial class MainWindow
{
    private bool _lightPalette;

    private void EditAppearance()
    {
        if (Dialogs.AppearanceTheme(this, Settings.Theme) is not { } theme || Settings.Theme == theme) return;
        Settings.Theme = theme;
        UpdateAppearance();
        SaveSettings();
    }

    private void FollowWindowsAppearance(object sender, UserPreferenceChangedEventArgs args)
    {
        if (args.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_closing && Settings.Theme == AppTheme.System) UpdateAppearance();
        });
    }

    private void UpdateAppearance()
    {
        var light = Appearance.UsesLightPalette(Settings.Theme);
        if (_lightPalette == light) return;
        _lightPalette = light;
        Appearance.ApplyPalette(light);
        Appearance.ApplyTitleBar(this, light);
        foreach (var tab in _sessions) tab.NotifyAppearanceChanged();
        FillHosts();
        UpdateSessionForeground();
        ShowMonitor();
        if (_terminalReady) ApplyTerminalAppearance();
    }
}

