using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RemoteWorkbench.Services;

public sealed class TransferJob(TransferPlan plan) : INotifyPropertyChanged
{
    public TransferPlan Plan { get; } = plan;
    internal BatchCollisionChoices CollisionChoices { get; set; } = new();
    public ConcurrentDictionary<string, TransferReceipt> Receipts { get; init; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, TransferPartial> Partials { get; init; } = new(StringComparer.Ordinal);
    public string Name => Plan.Entry.Name;
    public string Source => $"{Plan.Source.HostLabel} · {Plan.Entry.Path}";
    public string Target => $"{Plan.Target.HostLabel} · {Plan.Target.Directory}";
    public string PartialDetails => string.Join(Environment.NewLine, Partials.Select(pair =>
        $"{pair.Key} · 已确认 {FileSystem.FormatBytes(pair.Value.Bytes)} · " +
        (Plan.Target.HostId is null ? Path.Combine(pair.Value.Parent, pair.Value.StageName) : pair.Value.Parent.TrimEnd('/') + "/" + pair.Value.StageName)));
    public string Size => Plan.Entry.SizeText;
    public string State { get => _state; set => Set(ref _state, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public double Percent { get => _percent; set => Set(ref _percent, value); }
    public int? ScanCount { get => _scanCount; set => Set(ref _scanCount, value); }
    public string Speed { get => _speed; set => Set(ref _speed, value); }
    public string Remaining { get => _remaining; set => Set(ref _remaining, value); }
    public string Current { get => _current; set => Set(ref _current, value); }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    private string _state = TransferStates.Queued;
    private string _detail = "";
    private double _percent;
    private int? _scanCount;
    private string _speed = "—";
    private string _remaining = "—";
    private string _current = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
