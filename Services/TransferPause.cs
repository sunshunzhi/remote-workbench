using System.Diagnostics;

namespace RemoteWorkbench.Services;

public sealed class TransferPause(Action? onParked = null)
{
    private TaskCompletionSource? _resume;
    private TaskCompletionSource? _parked;
    public bool IsParked => Volatile.Read(ref _parked) is { } gate && gate == Volatile.Read(ref _resume);
    public TimeSpan Elapsed { get; private set; }

    public void Pause() => Interlocked.CompareExchange(ref _resume, new(TaskCreationOptions.RunContinuationsAsynchronously), null);

    public void Resume() => Interlocked.Exchange(ref _resume, null)?.TrySetResult();

    internal async ValueTask WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (Volatile.Read(ref _resume) is { } pending)
        {
            Volatile.Write(ref _parked, pending);
            onParked?.Invoke();
            var start = Stopwatch.GetTimestamp();
            await pending.Task.WaitAsync(ct).ConfigureAwait(false);
            Elapsed += Stopwatch.GetElapsedTime(start);
        }
    }
}
