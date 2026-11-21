using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using RemoteWorkbench.Services;

namespace RemoteWorkbench.Controls;

internal static class Appearance
{
    private const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool UsesLightPalette(AppTheme theme)
    {
        if (theme == AppTheme.Light) return true;
        if (theme == AppTheme.Dark) return false;
        try { return Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 1) is not 0; }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException) { return true; }
    }

    public static void ApplyPalette(bool light)
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var source = new Uri($"/RemoteWorkbench;component/Themes/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative);
        var existing = dictionaries.FirstOrDefault(dictionary =>
            dictionary.Source?.OriginalString.Contains("Themes/", StringComparison.OrdinalIgnoreCase) == true);
        if (existing?.Source == source) return;
        var palette = new ResourceDictionary { Source = source };
        if (existing is null) dictionaries.Insert(0, palette);
        else dictionaries[dictionaries.IndexOf(existing)] = palette;
    }

    public static void ApplyTitleBar(Window window, bool light)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var useDark = light ? 0 : 1;
        DwmSetWindowAttribute(handle, 20, ref useDark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int data, int size);
}

