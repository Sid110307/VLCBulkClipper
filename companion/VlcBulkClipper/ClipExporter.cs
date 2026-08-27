using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using VlcBulkClipper.Models;

namespace VlcBulkClipper;

public sealed class ExportOptions
{
    public required string OutputFolder { get; init; }
    public bool Accurate { get; init; }
    public bool Overwrite { get; init; }
    public int Concurrency { get; init; } = 2;
    public int VideoBitrateKbps { get; init; } = 4000;
    public int AudioBitrateKbps { get; init; } = 192;
}

public sealed class ClipExporter
{
    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    public static string? FindFfmpeg()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed entry */ }
        }

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var wingetLink = Path.Combine(localApp, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (File.Exists(wingetLink)) return wingetLink;

        return null;
    }

    public static string SanitizeName(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "video" : name;
        var invalid = Regex.Escape("\\/:*?\"<>|");
        name = Regex.Replace(name, $"[{invalid}]", "_");
        name = Regex.Replace(name, @"[\x00-\x1f]", "_");
        name = name.Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(name)) name = "video";
        if (ReservedNames.Contains(name.ToUpperInvariant())) name += "_";
        return name;
    }

    public static string UniqueOutputPath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var n = 1;
        while (true)
        {
            var candidate = Path.Combine(dir, $"{stem}({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
            n++;
        }
    }

    public string BuildOutputPath(string folder, Clip clip, int index, bool overwrite)
    {
        var safe = SanitizeName(Path.GetFileNameWithoutExtension(clip.Name));
        var filename = $"{safe}_clip_{index:D3}.mp4";
        var path = Path.Combine(folder, filename);
        return overwrite ? path : UniqueOutputPath(path);
    }

    public async Task ExportAllAsync(
        string ffmpegPath, IReadOnlyList<Clip> clips, ExportOptions options,
        Action<string> logLine, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.OutputFolder);

        using var gate = new SemaphoreSlim(Math.Max(1, options.Concurrency));
        var tasks = clips.Select(async (clip, i) =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var outputPath = BuildOutputPath(options.OutputFolder, clip, i + 1, options.Overwrite);
                await ExportOneAsync(ffmpegPath, clip, outputPath, options, logLine, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    private static async Task ExportOneAsync(
        string ffmpegPath, Clip clip, string outputPath, ExportOptions options,
        Action<string> logLine, CancellationToken cancellationToken)
    {
        clip.State = ClipState.Exporting;
        clip.Progress = 0;

        var localPath = UriToLocalPath(clip.Uri);
        var args = new List<string> { "-y" };

        if (options.Accurate)
        {
            args.AddRange([
                "-i", localPath,
                "-ss", clip.StartTime.ToString("0.###", CultureInfo.InvariantCulture),
                "-to", clip.EndTime.ToString("0.###", CultureInfo.InvariantCulture),
                "-c:v", "libx264", "-b:v", $"{options.VideoBitrateKbps}k",
                "-c:a", "aac", "-b:a", $"{options.AudioBitrateKbps}k"
            ]);
        }
        else
        {
            args.AddRange([
                "-ss", clip.StartTime.ToString("0.###", CultureInfo.InvariantCulture),
                "-to", clip.EndTime.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", localPath,
                "-c", "copy"
            ]);
        }
        args.AddRange(["-progress", "pipe:1", "-nostats", outputPath]);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        logLine($"ffmpeg: {string.Join(' ', args)}");

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderrBuffer = new StringBuilder();
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderrBuffer.AppendLine(e.Data); };

        process.Start();
        process.BeginErrorReadLine();

        var totalSeconds = Math.Max(0.001, clip.Duration);
        var stdoutTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(cancellationToken)) is not null)
            {
                if (line.StartsWith("out_time_ms=") &&
                    long.TryParse(line.AsSpan("out_time_ms=".Length), out var us))
                {
                    var doneSeconds = us / 1_000_000.0;
                    clip.Progress = Math.Clamp(doneSeconds / totalSeconds * 100.0, 0, 100);
                }
            }
        }, cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await stdoutTask;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            clip.State = ClipState.Cancelled;
            return;
        }

        if (process.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            clip.Progress = 100;
            clip.State = ClipState.Done;
        }
        else
        {
            clip.State = ClipState.Failed;
            var tail = stderrBuffer.ToString();
            clip.ErrorMessage = tail.Length > 400 ? tail[^400..] : tail;
            logLine($"ffmpeg failed (exit {process.ExitCode}) for {clip.Name}: {clip.ErrorMessage}");
        }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { /* best effort */ }
    }

    private static string UriToLocalPath(string uri)
    {
        if (uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return new Uri(uri).LocalPath;
        return uri;
    }
}
