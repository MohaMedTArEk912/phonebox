using System.Diagnostics;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Launches a video history entry (web URL or local video file) on the host PC immediately at the
/// saved timestamp, using site-specific URL timestamps, player CLI flags, and an auto-seek fallback.
/// </summary>
public sealed class VideoLauncher(VideoProgressStore progress, ILogger<VideoLauncher>? log = null)
{
    public sealed record LaunchResult(bool Ok, string? Target = null, long PosMs = 0, string? Method = null, string? Error = null);

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".msi", ".com", ".scr", ".lnk", ".pif", ".reg", ".wsf", ".hta",
    };

    /// <summary>
    /// Validates an HTTP(S) URL and injects a start timestamp parameter when the site supports it.
    /// Returns null for unsafe or invalid URLs.
    /// </summary>
    public static string? BuildTimestampedUrl(string? rawUrl, long posMs)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;

        var posSec = (int)Math.Max(0, posMs / 1000);
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        var pathLower = path.ToLowerInvariant();

        if (posSec <= 0)
        {
            if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be")
                return RemoveQueryParams(uri, ["t", "start"]);
            if ((host == "twitch.tv" || host.EndsWith(".twitch.tv", StringComparison.Ordinal))
                && pathLower.StartsWith("/videos/", StringComparison.Ordinal))
                return RemoveQueryParams(uri, ["t"]);
            if (host == "vimeo.com" || host.EndsWith(".vimeo.com", StringComparison.Ordinal))
                return new UriBuilder(uri) { Fragment = "" }.Uri.AbsoluteUri;
            if ((host == "dailymotion.com" || host.EndsWith(".dailymotion.com", StringComparison.Ordinal))
                && pathLower.StartsWith("/video/", StringComparison.Ordinal))
                return RemoveQueryParams(uri, ["start"]);
            if ((host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal))
                && pathLower.StartsWith("/video/", StringComparison.Ordinal))
                return RemoveQueryParams(uri, ["t"]);
            return uri.AbsoluteUri;
        }

        // YouTube (skip /shorts/).
        if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be")
        {
            if (pathLower.StartsWith("/shorts/", StringComparison.Ordinal))
                return uri.AbsoluteUri;
            return SetQueryParam(uri, ["t", "start"], "t", $"{posSec}s");
        }

        // Twitch VODs.
        if ((host == "twitch.tv" || host.EndsWith(".twitch.tv", StringComparison.Ordinal))
            && pathLower.StartsWith("/videos/", StringComparison.Ordinal))
        {
            var ts = TimeSpan.FromSeconds(posSec);
            var formatted = $"{(int)ts.TotalHours}h{ts.Minutes}m{ts.Seconds}s";
            return SetQueryParam(uri, ["t"], "t", formatted);
        }

        // Vimeo uses fragment #t=XXs.
        if (host == "vimeo.com" || host.EndsWith(".vimeo.com", StringComparison.Ordinal))
        {
            var ub = new UriBuilder(uri) { Fragment = $"t={posSec}s" };
            return ub.Uri.AbsoluteUri;
        }

        // Dailymotion uses start=XX.
        if ((host == "dailymotion.com" || host.EndsWith(".dailymotion.com", StringComparison.Ordinal))
            && pathLower.StartsWith("/video/", StringComparison.Ordinal))
        {
            return SetQueryParam(uri, ["start"], "start", posSec.ToString());
        }

        // Bilibili uses t=XX.
        if ((host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal))
            && pathLower.StartsWith("/video/", StringComparison.Ordinal))
        {
            return SetQueryParam(uri, ["t"], "t", posSec.ToString());
        }

        // Generic URLs are returned unchanged; auto-seek handles jumping once playback starts.
        return uri.AbsoluteUri;
    }

    private static string RemoveQueryParams(Uri uri, string[] removeKeys)
    {
        var rawQuery = uri.Query.TrimStart('?');
        var parts = new List<string>();
        if (rawQuery.Length > 0)
        {
            var removeSet = new HashSet<string>(removeKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var name = eq >= 0 ? Uri.UnescapeDataString(part[..eq]) : Uri.UnescapeDataString(part);
                if (!removeSet.Contains(name))
                    parts.Add(part);
            }
        }
        var ub = new UriBuilder(uri) { Query = string.Join('&', parts) };
        return ub.Uri.AbsoluteUri;
    }

    private static string SetQueryParam(Uri uri, string[] removeKeys, string key, string value)
    {
        var rawQuery = uri.Query.TrimStart('?');
        var parts = new List<string>();
        if (rawQuery.Length > 0)
        {
            var removeSet = new HashSet<string>(removeKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var name = eq >= 0 ? Uri.UnescapeDataString(part[..eq]) : Uri.UnescapeDataString(part);
                if (!removeSet.Contains(name))
                    parts.Add(part);
            }
        }
        parts.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        var ub = new UriBuilder(uri) { Query = string.Join('&', parts) };
        return ub.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Builds player executable name and timestamped launch arguments for supported local video players.
    /// Rejects executable/script file extensions for safety.
    /// </summary>
    public static (string ExeName, string[] Args)? BuildLocalPlayerArgs(string filePath, string? app, long posMs)
    {
        if (string.IsNullOrWhiteSpace(filePath) || IsBlockedFile(filePath) || !VideoSourceResolver.HasVideoExtension(filePath)) return null;
        if (posMs < 1_000) return null;

        var clean = filePath.Trim().Trim('"');
        var posSec = Math.Max(1, (int)(posMs / 1000));
        var ts = TimeSpan.FromSeconds(posSec);
        var hhmmss = $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";

        return (app ?? "").Trim().ToLowerInvariant() switch
        {
            "vlc" or "vlc.exe" => ("vlc.exe", [$"--start-time={posSec}", clean]),
            "mpv" or "mpv.exe" => ("mpv.exe", [$"--start={posSec}", clean]),
            "mpc-hc" or "mpc-hc64.exe" or "mpc-hc.exe" => ("mpc-hc64.exe", [clean, "/start", posMs.ToString()]),
            "mpc-be" or "mpc-be64.exe" or "mpc-be.exe" => ("mpc-be64.exe", [clean, "/start", posMs.ToString()]),
            "potplayer" or "potplayermini64.exe" or "potplayermini.exe" => ("PotPlayerMini64.exe", [clean, $"/seek={hhmmss}"]),
            _ => null,
        };
    }

    private static bool IsBlockedFile(string path)
    {
        try { return BlockedExtensions.Contains(Path.GetExtension(path.Trim().Trim('"'))); }
        catch { return true; }
    }

    /// <summary>
    /// Priority order of local video players to try when opening a local video file.
    /// Always prefers mpv first as the main local player, then the recorded app (if different), then fallbacks.
    /// </summary>
    internal static IReadOnlyList<string> LocalPlayerPriority(string? entryApp)
    {
        var preferred = new List<string>(6) { "mpv" };
        if (!string.IsNullOrWhiteSpace(entryApp))
        {
            var trimmed = entryApp.Trim();
            if (!preferred.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                preferred.Add(trimmed);
        }
        foreach (var fallback in new[] { "VLC", "MPC-HC", "MPC-BE", "PotPlayer" })
        {
            if (!preferred.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                preferred.Add(fallback);
        }
        return preferred;
    }

    public LaunchResult Open(VideoProgressStore.Entry entry, bool fromStart = false)
    {
        if (string.IsNullOrWhiteSpace(entry.SourcePath))
            return new LaunchResult(false, Error: "No saved file path or URL for this video.");

        var targetPosMs = (fromStart || entry.Completed) ? 0L : Math.Max(0L, entry.PosMs);
        var raw = entry.SourcePath.Trim();
        var isUrl = string.Equals(entry.SourceKind, "url", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        if (isUrl)
        {
            var targetUrl = BuildTimestampedUrl(raw, targetPosMs);
            if (targetUrl is null)
                return new LaunchResult(false, Error: "Invalid or unsupported URL.");

            var token = targetPosMs >= 5_000 ? progress.ArmAutoSeek(entry.Key, entry.Title, targetPosMs) : 0;
            if (targetPosMs < 5_000) progress.DisarmAutoSeek();

            try
            {
                Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
                return new LaunchResult(true, Target: targetUrl, PosMs: targetPosMs, Method: "url");
            }
            catch (Exception ex)
            {
                progress.ClearAutoSeek(token);
                log?.LogWarning("video-open url failed: {Msg}", ex.Message);
                return new LaunchResult(false, Error: ex.Message);
            }
        }

        // Local file launch.
        if (IsBlockedFile(raw) || !VideoSourceResolver.HasVideoExtension(raw))
            return new LaunchResult(false, Error: "Refusing to launch non-video or executable file type.");
        if (!File.Exists(raw))
            return new LaunchResult(false, Error: "File no longer exists on disk.");

        long fileToken;
        if (targetPosMs >= 5_000)
        {
            fileToken = progress.ArmAutoSeek(entry.Key, entry.Title, targetPosMs);
        }
        else
        {
            progress.DisarmAutoSeek();
            fileToken = 0;
        }

#if WINDOWS
        var preferred = LocalPlayerPriority(entry.App);

        foreach (var app in preferred)
        {
            var spec = targetPosMs >= 1_000
                ? BuildLocalPlayerArgs(raw, app, targetPosMs)
                : BuildStartArgs(raw, app);
            if (spec is not { } s) continue;
            var exePath = FindPlayerExe(s.ExeName);
            if (exePath is null) continue;
            try
            {
                var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
                var dir = Path.GetDirectoryName(raw);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    psi.WorkingDirectory = dir;
                foreach (var a in s.Args) psi.ArgumentList.Add(a);
                Process.Start(psi);
                return new LaunchResult(true, Target: raw, PosMs: targetPosMs, Method: s.ExeName);
            }
            catch (Exception ex)
            {
                log?.LogDebug("player launch via {Exe} failed: {Msg}", exePath, ex.Message);
            }
        }
#endif

        try
        {
            Process.Start(new ProcessStartInfo(raw) { UseShellExecute = true });
            return new LaunchResult(true, Target: raw, PosMs: targetPosMs, Method: "default");
        }
        catch (Exception ex)
        {
            progress.ClearAutoSeek(fileToken);
            log?.LogWarning("video-open default failed: {Msg}", ex.Message);
            return new LaunchResult(false, Error: ex.Message);
        }
    }

    private static (string ExeName, string[] Args)? BuildStartArgs(string filePath, string? app)
    {
        if (string.IsNullOrWhiteSpace(filePath) || IsBlockedFile(filePath) || !VideoSourceResolver.HasVideoExtension(filePath)) return null;
        var clean = filePath.Trim().Trim('"');
        return (app ?? "").Trim().ToLowerInvariant() switch
        {
            "vlc" or "vlc.exe" => ("vlc.exe", [clean]),
            "mpv" or "mpv.exe" => ("mpv.exe", [clean]),
            "mpc-hc" or "mpc-hc64.exe" or "mpc-hc.exe" => ("mpc-hc64.exe", [clean]),
            "mpc-be" or "mpc-be64.exe" or "mpc-be.exe" => ("mpc-be64.exe", [clean]),
            "potplayer" or "potplayermini64.exe" or "potplayermini.exe" => ("PotPlayerMini64.exe", [clean]),
            _ => null,
        };
    }

#if WINDOWS
    private static string? FindPlayerExe(string exeName)
    {
        // 1. App Paths in registry (HKCU then HKLM).
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                var val = k?.GetValue("") as string;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    var clean = val.Trim().Trim('"');
                    if (File.Exists(clean)) return clean;
                }
            }
            catch { }
        }

        // 1b. Applications\{exeName}\shell\open\command (HKCU, HKLM, HKCR) for portable/user-registered players.
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey($@"Software\Classes\Applications\{exeName}\shell\open\command");
                var exe = ExtractExeFromCommand(k?.GetValue("") as string);
                if (exe is not null && File.Exists(exe)) return exe;
            }
            catch { }
        }
        try
        {
            using var k = Registry.ClassesRoot.OpenSubKey($@"Applications\{exeName}\shell\open\command");
            var exe = ExtractExeFromCommand(k?.GetValue("") as string);
            if (exe is not null && File.Exists(exe)) return exe;
        }
        catch { }

        // 2. Standard Program Files and user install locations.
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates = exeName.ToLowerInvariant() switch
        {
            "vlc.exe" => [Path.Combine(pf, "VideoLAN", "VLC", "vlc.exe"), Path.Combine(pfx86, "VideoLAN", "VLC", "vlc.exe")],
            "mpv.exe" => [
                Path.Combine(pf, "mpv", "mpv.exe"),
                Path.Combine(pfx86, "mpv", "mpv.exe"),
                Path.Combine(localApp, "Programs", "mpv", "mpv.exe"),
                Path.Combine(localApp, "Microsoft", "WinGet", "Links", "mpv.exe"),
                Path.Combine(userProfile, "scoop", "apps", "mpv", "current", "mpv.exe"),
            ],
            "mpc-hc64.exe" => [Path.Combine(pf, "MPC-HC", "mpc-hc64.exe"), Path.Combine(pfx86, "MPC-HC", "mpc-hc.exe")],
            "mpc-be64.exe" => [Path.Combine(pf, "MPC-BE x64", "mpc-be64.exe"), Path.Combine(pf, "MPC-BE", "mpc-be64.exe"), Path.Combine(pfx86, "MPC-BE", "mpc-be.exe")],
            "potplayermini64.exe" => [Path.Combine(pf, "DAUM", "PotPlayer", "PotPlayerMini64.exe"), Path.Combine(pfx86, "DAUM", "PotPlayer", "PotPlayerMini.exe")],
            _ => [],
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // 3. PATH environment variable.
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }

        return null;
    }

    internal static string? ExtractExeFromCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var s = cmd.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }
        var space = s.IndexOf(' ');
        return space > 0 ? s[..space] : s;
    }
#endif
}
