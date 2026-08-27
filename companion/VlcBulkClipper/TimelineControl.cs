using System.Windows;
using System.Windows.Media;
using VlcBulkClipper.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;

namespace VlcBulkClipper;

public sealed class TimelineControl : FrameworkElement
{
    public static readonly DependencyProperty DurationProperty =
        DependencyProperty.Register(nameof(Duration), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayheadProperty =
        DependencyProperty.Register(nameof(Playhead), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MarkInProperty =
        DependencyProperty.Register(nameof(MarkIn), typeof(double?), typeof(TimelineControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ClipsProperty =
        DependencyProperty.Register(nameof(Clips), typeof(IReadOnlyList<Clip>), typeof(TimelineControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Duration
    {
        get => (double)GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    public double Playhead
    {
        get => (double)GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public double? MarkIn
    {
        get => (double?)GetValue(MarkInProperty);
        set => SetValue(MarkInProperty, value);
    }

    public IReadOnlyList<Clip>? Clips
    {
        get => (IReadOnlyList<Clip>?)GetValue(ClipsProperty);
        set => SetValue(ClipsProperty, value);
    }

    private static readonly Brush TrackBrush = new SolidColorBrush(Color.FromRgb(0x48, 0x48, 0x4c));
    private static readonly Brush QueuedBrush = new SolidColorBrush(Color.FromRgb(0xf0, 0xad, 0x4e));
    private static readonly Brush ExportingBrush = new SolidColorBrush(Color.FromRgb(0x5b, 0xc0, 0xde));
    private static readonly Brush DoneBrush = new SolidColorBrush(Color.FromRgb(0x5c, 0xb8, 0x5c));
    private static readonly Brush FailedBrush = new SolidColorBrush(Color.FromRgb(0xd9, 0x53, 0x4f));
    private static readonly Brush MarkInBrush = new SolidColorBrush(Color.FromRgb(0x9b, 0x59, 0xb6));
    private static readonly Pen PlayheadPen = new(Brushes.White, 2);
    private static readonly Typeface Typeface = new("Segoe UI");

    static TimelineControl()
    {
        TrackBrush.Freeze(); QueuedBrush.Freeze(); ExportingBrush.Freeze();
        DoneBrush.Freeze(); FailedBrush.Freeze(); MarkInBrush.Freeze(); PlayheadPen.Freeze();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        if (width <= 0 || ActualHeight <= 0) return;

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double trackHeight = 28;
        const double rulerHeight = 16;
        var trackTop = rulerHeight;

        dc.DrawRectangle(TrackBrush, null, new Rect(0, trackTop, width, trackHeight));

        var duration = Duration;
        if (duration <= 0)
        {
            DrawText(dc, "Open a video to see its timeline here.", new Point(4, trackTop + 6), Brushes.Gray, pixelsPerDip);
            return;
        }

        double X(double seconds) => Math.Clamp(seconds / duration, 0, 1) * width;

        foreach (var clip in Clips ?? [])
        {
            var brush = clip.State switch
            {
                ClipState.Exporting => ExportingBrush,
                ClipState.Done => DoneBrush,
                ClipState.Failed => FailedBrush,
                _ => QueuedBrush
            };
            var x0 = X(clip.StartTime);
            var x1 = X(clip.EndTime);
            dc.DrawRectangle(brush, null, new Rect(x0, trackTop, Math.Max(1, x1 - x0), trackHeight));
        }

        if (MarkIn is { } markIn)
        {
            var x = X(markIn);
            dc.DrawRectangle(MarkInBrush, null, new Rect(x, trackTop, 3, trackHeight));
        }

        DrawText(dc, FormatTime(0), new Point(2, 0), Brushes.Gray, pixelsPerDip);
        var mid = FormatTime(duration / 2);
        var midWidth = MeasureText(mid, pixelsPerDip).Width;
        DrawText(dc, mid, new Point(width / 2 - midWidth / 2, 0), Brushes.Gray, pixelsPerDip);
        var end = FormatTime(duration);
        var endWidth = MeasureText(end, pixelsPerDip).Width;
        DrawText(dc, end, new Point(width - endWidth - 2, 0), Brushes.Gray, pixelsPerDip);

        var px = X(Playhead);
        dc.DrawLine(PlayheadPen, new Point(px, trackTop - 2), new Point(px, trackTop + trackHeight + 2));
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0
            ? $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private static FormattedText MeasureText(string text, double pixelsPerDip) => new(
        text, System.Globalization.CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
        Typeface, 11, Brushes.Gray, pixelsPerDip);

    private static void DrawText(DrawingContext dc, string text, Point origin, Brush brush, double pixelsPerDip)
    {
        var ft = new FormattedText(
            text, System.Globalization.CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
            Typeface, 11, brush, pixelsPerDip);
        dc.DrawText(ft, origin);
    }
}
