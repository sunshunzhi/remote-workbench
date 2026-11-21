using System.Runtime.InteropServices;

namespace RemoteWorkbench.Controls;

internal static class ClipboardAccess
{
    private const int CannotOpenClipboard = unchecked((int)0x800401D0);

    // WPF clipboard access must continue on the calling UI thread.
    public static async Task<T> RunAsync<T>(Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (ExternalException ex) when (ex.HResult == CannotOpenClipboard && attempt < 3)
            {
                await Task.Delay(45 * (attempt + 1));
            }
        }
    }

    public static Task RunAsync(Action operation) => RunAsync(() =>
    {
        operation();
        return true;
    });
}

