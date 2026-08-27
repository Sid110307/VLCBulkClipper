using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using VlcBulkClipper.Models;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace VlcBulkClipper;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private VlcController? _vlc;
    private string? _vlcExePath;
    private string? _ffmpegPath;
    private HotkeyManager? _hotkeys;
    private Forms.NotifyIcon? _trayIcon;
    private readonly DispatcherTimer _pollTimer;
    private CancellationTokenSource? _exportCts;

    private VlcStatus? _lastStatus;
    private VlcCurrentItem? _lastItem;

    private double? _markInTime;
    private string? _markUri;
    private string? _markName;

    private double? _previewArmedUntil;
    private (string Uri, double Start, double End)? _pendingPreview;

    public ObservableCollection<Clip> Clips { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        OutputFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "VLC-Clips");

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _pollTimer.Tick += async (_, _) => await PollAsync();

        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
    }

    private string _statusText = "Ready.";
    public string StatusText { get => _statusText; private set { _statusText = value; OnChanged(); } }

    private Brush _statusBrush = Brushes.CornflowerBlue;
    public Brush StatusBrush { get => _statusBrush; private set { _statusBrush = value; OnChanged(); } }

    private string _nowPlayingText = "No video loaded.";
    public string NowPlayingText { get => _nowPlayingText; private set { _nowPlayingText = value; OnChanged(); } }

    private double _durationSeconds;
    public double DurationSeconds { get => _durationSeconds; private set { _durationSeconds = value; OnChanged(); } }

    private double _playheadSeconds;
    public double PlayheadSeconds { get => _playheadSeconds; private set { _playheadSeconds = value; OnChanged(); } }

    private double? _markInSeconds;
    public double? MarkInSeconds { get => _markInSeconds; private set { _markInSeconds = value; OnChanged(); } }

    private string _outputFolder = "";
    public string OutputFolder { get => _outputFolder; set { _outputFolder = value; OnChanged(); } }

    public bool AccurateMode { get; set; }
    public bool OverwriteExisting { get; set; }
    public string ConcurrencyText { get; set; } = "2";
    public string VideoBitrateText { get; set; } = "4000";
    public string AudioBitrateText { get; set; } = "192";

    private bool _isExporting;
    public bool IsExporting { get => _isExporting; private set { _isExporting = value; OnChanged(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void SetStatus(string text)
    {
        StatusText = text;
        var lower = text.ToLowerInvariant();
        StatusBrush = lower.Contains("error") || lower.Contains("could not") ||
                      lower.Contains("fail") || lower.Contains("must")
            ? Brushes.IndianRed
            : lower.Contains("done") || lower.Contains("added") || lower.Contains("deleted") ||
              lower.Contains("cleared") || lower.Contains("marked")
                ? Brushes.LimeGreen
                : Brushes.CornflowerBlue;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _vlcExePath = VlcController.FindVlcExecutable();
        _ffmpegPath = ClipExporter.FindFfmpeg();

        if (_vlcExePath is null)
            SetStatus("Couldn't find VLC. Please install it, then restart this app.");
        else if (_ffmpegPath is null)
            SetStatus("Ready to preview clips. Exporting needs ffmpeg - see the README.");
        else
            SetStatus("Ready. Click Open Video to start.");

        SetupTrayIcon();
        SetupHotkeys();
    }

    private void SetupHotkeys()
    {
        _hotkeys = new HotkeyManager(this);
        const HotkeyModifiers mods = HotkeyModifiers.Control | HotkeyModifiers.Alt;
        _hotkeys.Register(mods, Forms.Keys.I, () => Dispatcher.Invoke(MarkIn));
        _hotkeys.Register(mods, Forms.Keys.O, () => Dispatcher.Invoke(MarkOutAndAdd));
        _hotkeys.Register(mods, Forms.Keys.P, () => Dispatcher.Invoke(PreviewSelected));
        _hotkeys.Register(mods, Forms.Keys.E, () => Dispatcher.Invoke(async () => await ExportAllAsync()));
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Bulk Clipper",
            Visible = false
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Exit", null, (_, _) => { _trayIcon!.Visible = false; System.Windows.Application.Current.Shutdown(); });
        _trayIcon.ContextMenuStrip = menu;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _trayIcon!.Visible = false;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _trayIcon is not null)
        {
            Hide();
            _trayIcon.Visible = true;
            _trayIcon.ShowBalloonTip(1500, "Bulk Clipper", "Still running - VLC keeps playing.", Forms.ToolTipIcon.Info);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _exportCts?.Cancel();
        _pollTimer.Stop();
        _hotkeys?.Dispose();
        _trayIcon?.Dispose();
        _vlc?.Dispose();
    }

    private async void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open video",
            Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.flv;*.wmv;*.m4v|All files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        if (_vlcExePath is null)
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Title = "Locate vlc.exe", Filter = "vlc.exe|vlc.exe" };
            if (pick.ShowDialog(this) != true) return;
            _vlcExePath = pick.FileName;
        }

        try
        {
            if (_vlc is null || !_vlc.IsRunning)
            {
                _vlc = VlcController.Create();
                SetStatus("Launching VLC...");
                var ok = await _vlc.LaunchAsync(_vlcExePath, dlg.FileName);
                if (!ok)
                {
                    SetStatus("Could not launch or connect to VLC.");
                    return;
                }
                _pollTimer.Start();
                SetStatus("Connected to VLC.");
            }
            else
            {
                await _vlc.OpenAsync(dlg.FileName);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open video: {ex.Message}");
        }
    }

    private async Task PollAsync()
    {
        try
        {
            await PollCoreAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"Status update failed: {ex.Message}");
        }
    }

    private async Task PollCoreAsync()
    {
        if (_vlc is null) return;

        if (!_vlc.IsRunning)
        {
            _pollTimer.Stop();
            SetStatus("VLC closed. Click Open Video to start it again.");
            return;
        }

        _lastStatus = await _vlc.GetStatusAsync();
        _lastItem = await _vlc.GetCurrentItemAsync();

        if (_lastStatus is not null)
        {
            DurationSeconds = _lastStatus.Length;
            PlayheadSeconds = _lastStatus.Time;
        }
        NowPlayingText = _lastItem is not null
            ? $"{_lastItem.Name}  ({FormatTime(_lastStatus?.Time ?? 0)} / {FormatTime(_lastStatus?.Length ?? 0)})"
            : "No video loaded.";

        Timeline.Duration = DurationSeconds;
        Timeline.Playhead = PlayheadSeconds;
        Timeline.MarkIn = _markInTime;
        Timeline.InvalidateVisual();

        if (_pendingPreview is { } pending && _lastItem?.Uri == pending.Uri)
        {
            _pendingPreview = null;
            await ArmPreviewAsync(pending.Start, pending.End);
        }

        if (_previewArmedUntil is { } until && _lastStatus is { State: "playing" } && _lastStatus.Time >= until)
        {
            await _vlc.EnsurePausedAsync();
            _previewArmedUntil = null;
            SetStatus("Preview reached the OUT point and paused.");
        }
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0
            ? $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void MarkIn()
    {
        if (_vlc is null || _lastItem is null || _lastStatus is null)
        {
            SetStatus("No active video.");
            return;
        }

        _markInTime = _lastStatus.Time;
        _markUri = _lastItem.Uri;
        _markName = _lastItem.Name;
        MarkInSeconds = _markInTime;
        SetStatus($"IN marked at {FormatTime(_markInTime.Value)}");
    }

    private void MarkOutAndAdd()
    {
        if (_markInTime is null)
        {
            SetStatus("Mark IN first.");
            return;
        }
        if (_vlc is null || _lastItem is null || _lastStatus is null)
        {
            SetStatus("No active video.");
            return;
        }
        if (_lastItem.Uri != _markUri)
        {
            SetStatus("The video changed after Mark IN. Mark IN again on this video.");
            return;
        }
        if (_lastStatus.Time <= _markInTime)
        {
            SetStatus("OUT must be after IN.");
            return;
        }

        Clips.Add(new Clip
        {
            Uri = _markUri!,
            Name = _markName ?? "video",
            StartTime = _markInTime.Value,
            EndTime = _lastStatus.Time
        });

        SetStatus($"Added clip {Clips.Count}: {FormatTime(_markInTime.Value)} -> {FormatTime(_lastStatus.Time)}");
        _markInTime = null;
        _markUri = null;
        _markName = null;
        MarkInSeconds = null;
    }

    private void MarkIn_Click(object sender, RoutedEventArgs e) => MarkIn();
    private void MarkOutAndAdd_Click(object sender, RoutedEventArgs e) => MarkOutAndAdd();

    private async void PreviewSelected_Click(object sender, RoutedEventArgs e) => await PreviewSelectedAsync();
    private async void PreviewSelected() => await PreviewSelectedAsync();

    private async Task PreviewSelectedAsync()
    {
        if (IsExporting)
        {
            SetStatus("Export in progress. Preview isn't available until it finishes.");
            return;
        }
        if (_vlc is null)
        {
            SetStatus("Open a video first.");
            return;
        }
        if (ClipList.SelectedItem is not Clip clip)
        {
            SetStatus("Select a queued clip first, then click Preview Clip.");
            return;
        }

        if (_lastItem?.Uri != clip.Uri)
        {
            _pendingPreview = (clip.Uri, clip.StartTime, clip.EndTime);
            await _vlc.OpenAsync(clip.Uri);
            SetStatus("Loading source video for preview...");
            return;
        }

        await ArmPreviewAsync(clip.StartTime, clip.EndTime);
    }

    private async Task ArmPreviewAsync(double start, double end)
    {
        if (_vlc is null) return;
        await _vlc.SeekAsync(start);
        await _vlc.EnsurePlayingAsync();
        _previewArmedUntil = end;
        SetStatus($"Previewing clip {FormatTime(start)} -> {FormatTime(end)} (auto-pauses at OUT).");
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (IsExporting)
        {
            SetStatus("Export in progress. Wait for it to finish before editing the queue.");
            return;
        }
        var selected = ClipList.SelectedItems.Cast<Clip>().ToList();
        if (selected.Count == 0)
        {
            SetStatus("Select one or more queued clips first.");
            return;
        }
        foreach (var c in selected) Clips.Remove(c);
        SetStatus("Deleted selected clip(s).");
    }

    private void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        if (IsExporting)
        {
            SetStatus("Export in progress. Wait for it to finish before clearing the queue.");
            return;
        }
        Clips.Clear();
        _markInTime = null; _markUri = null; _markName = null;
        MarkInSeconds = null;
        SetStatus("Queue cleared.");
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = OutputFolder };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
            OutputFolder = dlg.SelectedPath;
    }

    private async void ExportAll_Click(object sender, RoutedEventArgs e) => await ExportAllAsync();

    private async Task ExportAllAsync()
    {
        if (IsExporting) { SetStatus("An export is already running."); return; }
        if (Clips.Count == 0) { SetStatus("Queue is empty."); return; }
        if (_ffmpegPath is null)
        {
            SetStatus("Can't export - ffmpeg is missing. See the README for the one-step fix.");
            return;
        }
        if (string.IsNullOrWhiteSpace(OutputFolder))
        {
            SetStatus("Set an output folder first.");
            return;
        }

        var concurrency = int.TryParse(ConcurrencyText, out var c) ? Math.Clamp(c, 1, 8) : 2;
        var vbitrate = int.TryParse(VideoBitrateText, out var vb) ? Math.Clamp(vb, 100, 50000) : 4000;
        var abitrate = int.TryParse(AudioBitrateText, out var ab) ? Math.Clamp(ab, 32, 512) : 192;

        var options = new ExportOptions
        {
            OutputFolder = OutputFolder,
            Accurate = AccurateMode,
            Overwrite = OverwriteExisting,
            Concurrency = concurrency,
            VideoBitrateKbps = vbitrate,
            AudioBitrateKbps = abitrate
        };

        _exportCts = new CancellationTokenSource();
        IsExporting = true;
        SetStatus($"Exporting {Clips.Count} clip(s), up to {concurrency} concurrent...");

        var exporter = new ClipExporter();
        try
        {
            await exporter.ExportAllAsync(_ffmpegPath, Clips.ToList(), options,
                line => Dispatcher.BeginInvoke(() => { }), _exportCts.Token);

            var failed = Clips.Count(cl => cl.State == ClipState.Failed);
            SetStatus(failed == 0
                ? $"Done. Exported {Clips.Count} clip(s) to {OutputFolder}"
                : $"Finished with {failed} failure(s). Check the queue for details.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Export cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Export failed: {ex.Message}");
        }
        finally
        {
            IsExporting = false;
            _exportCts.Dispose();
            _exportCts = null;
        }
    }

    private void CancelExport_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(OutputFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = OutputFolder,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open output folder: {ex.Message}");
        }
    }
}
