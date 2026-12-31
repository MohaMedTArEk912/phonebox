using System.Diagnostics;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Launches a local video file history entry on the host PC at the saved timestamp using player CLI flags
/// (via ProcessStartInfo.ArgumentList only, no shell) and a retryable auto-seek fallback.
/// </summary>
public sealed class VideoLauncher(VideoProgressStore progress, ILogger<VideoLauncher>? log = null)
{
    public sealed record LaunchResult(bool Ok, string? Target = null, long PosMs = 0, string? Method = null, string? Error = null);

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".msi", ".com", ".scr", ".lnk", ".pif", ".reg", ".wsf", ".hta",
    };

    /// <summary>
    /// Builds player executable name and timestamped launch arguments for supported local video players.
    /// Rejects non-video and executable/script file extensions.
    /// </summary>
    public static (string ExeName, string[] Args)? BuildLocalPlayerArgs(string filePath, string? app, long posMs)
    {
        if (string.IsNullOrWhiteSpace(filePath) || IsBlockedFile(filePath) || !VideoSourceResolver.HasVideoExtension(filePath)) return null;
        if (posMs < 1_000) return null;

        var clean = filePath.Trim().Trim('"');
        var posSec = Math.Max(1, (int)(posMs / 1000));
        var ts = TimeSpan.FromSeconds(posSec);
        var hhmmss = $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";

        return (app ?? "").Trim() switch
        {
            "VLC" => ("vlc.exe", [$"--start-time={posSec}", clean]),
            "mpv" => ("mpv.exe", [$"--start={posSec}", clean]),
            "MPC-HC" => ("mpc-hc64.exe", [clean, "/start", posMs.ToString()]),
            "MPC-BE" => ("mpc-be64.exe", [clean, "/start", posMs.ToString()]),
            "PotPlayer" => ("PotPlayerMini64.exe", [clean, $"/seek={hhmmss}"]),
            _ => null,
        };
    }

    private static bool IsBlockedFile(string path)
    {
        try { return BlockedExtensions.Contains(Path.GetExtension(path.Trim().Trim('"'))); }
        catch { return true; }
    }

    public LaunchResult Open(VideoProgressStore.Entry entry, bool fromStart = false)
    {
        if (string.IsNullOrWhiteSpace(entry.SourcePath))
            return new LaunchResult(false, Error: "No saved file path for this video.");

        var raw = entry.SourcePath.Trim();
        if (IsBlockedFile(raw) || !VideoSourceResolver.HasVideoExtension(raw))
            return new LaunchResult(false, Error: "Refusing to launch non-video or executable file type.");
        if (!File.Exists(raw))
            return new LaunchResult(false, Error: "File no longer exists on disk.");

        var targetPosMs = (fromStart || entry.Completed) ? 0L : Math.Max(0L, entry.PosMs);
        var fileToken = targetPosMs >= 5_000 ? progress.ArmAutoSeek(entry.Key, entry.Title, targetPosMs) : 0;

#if WINDOWS
        var spec = BuildLocalPlayerArgs(raw, entry.App, targetPosMs);
        if (spec is { } s)
        {
            var exePath = FindPlayerExe(s.ExeName);
            if (exePath is not null)
            {
                try
                {
                    var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
                    foreach (var a in s.Args) psi.ArgumentList.Add(a);
                    Process.Start(psi);
                    return new LaunchResult(true, Target: raw, PosMs: targetPosMs, Method: s.ExeName);
                }
                catch (Exception ex)
                {
                    log?.LogDebug("player launch via {Exe} failed, falling back: {Msg}", exePath, ex.Message);
                }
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
            log?.LogWarning("video-open file failed: {Msg}", ex.Message);
            return new LaunchResult(false, Error: ex.Message);
        }
    }

#if WINDOWS
    private static string? FindPlayerExe(string exeName)
    {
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

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string[] candidates = exeName.ToLowerInvariant() switch
        {
            "vlc.exe" => [Path.Combine(pf, "VideoLAN", "VLC", "vlc.exe"), Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe")],
            "mpv.exe" => [Path.Combine(pf, "mpv", "mpv.exe")],
            "mpc-hc64.exe" => [Path.Combine(pf, "MPC-HC", "mpc-hc64.exe"), Path.Combine(pf, "K-Lite Codec Pack", "MPC-HC64", "mpc-hc64.exe")],
            "mpc-be64.exe" => [Path.Combine(pf, "MPC-BE x64", "mpc-be64.exe")],
            "potplayermini64.exe" => [Path.Combine(pf, "DAUM", "PotPlayer", "PotPlayerMini64.exe")],
            _ => [],
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }
#endif
}
