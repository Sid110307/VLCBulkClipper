using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;

namespace VlcBulkClipper;

public sealed record VlcStatus(double Time, double Length, double Position, string State);

public sealed record VlcCurrentItem(string Uri, string Name);

public sealed class VlcController : IDisposable
{
    private readonly HttpClient _http;
    private readonly int _port;
    private readonly string _password;
    private Process? _process;

    public bool IsRunning => _process is { HasExited: false };

    private VlcController(int port, string password)
    {
        _port = port;
        _password = password;
        _http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/requests/"),
            Timeout = TimeSpan.FromSeconds(2)
        };
        var authBytes = System.Text.Encoding.ASCII.GetBytes($":{password}");
        _http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
    }

    public static VlcController Create() => new(FindFreePort(), Guid.NewGuid().ToString("N"));

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static string? FindVlcExecutable()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VideoLAN\VLC")
                             ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\VideoLAN\VLC");
            if (key?.GetValue("InstallDir") is string dir)
            {
                var candidate = Path.Combine(dir, "vlc.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { /* best effort */ }

        string[] commonPaths =
        [
            @"C:\Program Files\VideoLAN\VLC\vlc.exe",
            @"C:\Program Files (x86)\VideoLAN\VLC\vlc.exe"
        ];
        foreach (var p in commonPaths)
            if (File.Exists(p)) return p;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir, "vlc.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed entry */ }
        }

        return null;
    }

    public async Task<bool> LaunchAsync(string vlcExePath, string? initialFile = null)
    {
        var args = new List<string>
        {
            "--extraintf", "http",
            "--http-host", "127.0.0.1",
            "--http-port", _port.ToString(),
            "--http-password", _password,
            "--no-qt-privacy-ask",
            "--no-qt-updates-notif"
        };
        if (initialFile is not null)
            args.Add(initialFile);

        var psi = new ProcessStartInfo
        {
            FileName = vlcExePath,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        _process = Process.Start(psi);
        if (_process is null) return false;

        for (var i = 0; i < 40; i++)
        {
            if (_process.HasExited) return false;
            await Task.Delay(150);
            if (await PingAsync()) return true;
        }
        return false;
    }

    private async Task<bool> PingAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("status.json");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<VlcStatus?> GetStatusAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("status.json");
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            return new VlcStatus(
                Time: root.TryGetProperty("time", out var t) ? t.GetDouble() : 0,
                Length: root.TryGetProperty("length", out var l) ? l.GetDouble() : 0,
                Position: root.TryGetProperty("position", out var p) ? p.GetDouble() : 0,
                State: root.TryGetProperty("state", out var s) ? s.GetString() ?? "unknown" : "unknown");
        }
        catch
        {
            return null;
        }
    }

    public async Task<VlcCurrentItem?> GetCurrentItemAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("playlist.json");
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync());
            return FindCurrent(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    private static VlcCurrentItem? FindCurrent(JsonElement node)
    {
        if (node.TryGetProperty("current", out _) &&
            node.TryGetProperty("uri", out var uriEl) &&
            node.TryGetProperty("name", out var nameEl))
        {
            return new VlcCurrentItem(uriEl.GetString() ?? "", nameEl.GetString() ?? "video");
        }
        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                var found = FindCurrent(child);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private Task<bool> SendCommandAsync(string command, params (string Key, string Value)[] extra)
    {
        var url = $"status.json?command={Uri.EscapeDataString(command)}";
        foreach (var (key, value) in extra)
            url += $"&{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
        return SendAsync(url);
    }

    private async Task<bool> SendAsync(string relativeUrl)
    {
        try
        {
            using var resp = await _http.GetAsync(relativeUrl);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> SeekAsync(double seconds) =>
        SendCommandAsync("seek", ("val", seconds.ToString("0.###")));

    public Task<bool> EnsurePlayingAsync() => SendCommandAsync("pl_forceresume");

    public Task<bool> EnsurePausedAsync() => SendCommandAsync("pl_forcepause");

    public Task<bool> OpenAsync(string pathOrUri)
    {
        var uri = pathOrUri.Contains("://") ? pathOrUri : new Uri(Path.GetFullPath(pathOrUri)).AbsoluteUri;
        return SendCommandAsync("in_play", ("input", uri));
    }

    public static string ToFileUri(string localPath) => new Uri(Path.GetFullPath(localPath)).AbsoluteUri;

    public void Dispose()
    {
        _http.Dispose();
    }
}
