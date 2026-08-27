using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace VlcBulkClipper.Models;

public enum ClipState
{
    Queued,
    Exporting,
    Done,
    Failed,
    Cancelled
}

/// <summary>One marked in/out range queued for export.</summary>
public sealed class Clip : INotifyPropertyChanged
{
    public required string Uri { get; init; }
    public required string Name { get; init; }
    public double StartTime { get; init; }
    public double EndTime { get; init; }
    public double Duration => EndTime - StartTime;

    public string StartText => Format(StartTime);
    public string EndText => Format(EndTime);
    public string DurationText => Format(Duration);

    private static string Format(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0
            ? $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private ClipState _state = ClipState.Queued;
    public ClipState State
    {
        get => _state;
        set { _state = value; OnChanged(); OnChanged(nameof(StateIcon)); }
    }

    private double _progress;
    /// <summary>Export progress, 0-100.</summary>
    public double Progress
    {
        get => _progress;
        set { _progress = value; OnChanged(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set { _errorMessage = value; OnChanged(); }
    }

    public string StateIcon => State switch
    {
        ClipState.Queued => "⏳",
        ClipState.Exporting => "▶",
        ClipState.Done => "✓",
        ClipState.Failed => "✗",
        ClipState.Cancelled => "⊘",
        _ => "?"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
