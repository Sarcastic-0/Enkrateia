using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Enkrateia.Platform.Linux.Desktop;

/// <summary>
/// Passive Linux desktop idle &amp; foreground application monitor.
/// Supports X11 (xprintidle / xdotool), GNOME (Mutter IdleMonitor via gdbus), and KDE (ScreenSaver via qdbus),
/// degrading gracefully on headless/WSL sessions with zero errors.
/// </summary>
public sealed partial class LinuxDesktopMonitor
{
    public TimeSpan GetUserIdleDuration()
    {
        if (!OperatingSystem.IsLinux())
        {
            return TimeSpan.Zero;
        }

        // 1. X11 fast path: xprintidle outputs idle milliseconds
        string? xprint = TryRunQuick("xprintidle", 400);
        if (long.TryParse(xprint, out long xMs) && xMs >= 0)
        {
            return TimeSpan.FromMilliseconds(xMs);
        }

        // 2. GNOME Wayland/X11: org.gnome.Mutter.IdleMonitor.GetIdletime -> "(uint64 12345,)"
        string? gnome = TryRunQuick(
            "gdbus",
            600,
            "call", "--session",
            "--dest", "org.gnome.Mutter.IdleMonitor",
            "--object-path", "/org/gnome/Mutter/IdleMonitor/Core",
            "--method", "org.gnome.Mutter.IdleMonitor.GetIdletime");
        if (!string.IsNullOrEmpty(gnome))
        {
            Match m = FirstNumberRegex().Match(gnome);
            if (m.Success && long.TryParse(m.Value, out long gMs) && gMs >= 0)
            {
                return TimeSpan.FromMilliseconds(gMs);
            }
        }

        // 3. KDE Plasma: org.freedesktop.ScreenSaver.GetSessionIdleTime -> milliseconds
        string? kde = TryRunQuick("qdbus", 600, "org.freedesktop.ScreenSaver", "/ScreenSaver", "GetSessionIdleTime");
        if (long.TryParse(kde, out long kMs) && kMs >= 0)
        {
            return TimeSpan.FromMilliseconds(kMs);
        }

        return TimeSpan.Zero;
    }

    public bool IsMediaPlaying()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        // 1. PulseAudio / PipeWire-Pulse: check for any RUNNING sink-input stream
        string? pactl = TryRunQuick("pactl", 500, "list", "sink-inputs");
        if (HasUncorkedSinkInput(pactl))
        {
            return true;
        }

        // 2. WirePlumber (PipeWire native): check active audio streams
        string? wpctl = TryRunQuick("wpctl", 500, "status");
        if (!string.IsNullOrEmpty(wpctl) &&
            wpctl.Contains("[active]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Parses `pactl list sink-inputs`: a playing stream is a sink input whose property is `Corked: no`
    /// (sink inputs never expose `State: RUNNING`; that field belongs to sinks).
    /// </summary>
    public static bool HasUncorkedSinkInput(string? pactlSinkInputsOutput)
    {
        if (string.IsNullOrWhiteSpace(pactlSinkInputsOutput)) return false;
        return Regex.IsMatch(pactlSinkInputsOutput, @"^\s*Corked:\s*no\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }

    public (string? ExecutableName, string? DisplayName) CaptureForegroundApp()
    {
        if (!OperatingSystem.IsLinux())
        {
            return (null, null);
        }

        string? pidStr = TryRunQuick("xdotool", 400, "getactivewindow", "getwindowpid");
        if (int.TryParse(pidStr, out int pid) && pid > 0)
        {
            try
            {
                string commPath = $"/proc/{pid}/comm";
                if (File.Exists(commPath))
                {
                    string procName = File.ReadAllText(commPath).Trim();
                    if (!string.IsNullOrWhiteSpace(procName))
                    {
                        return (procName, procName);
                    }
                }
            }
            catch
            {
            }
        }

        return (null, null);
    }

    public (string? WindowId, string? WindowTitle) CaptureForegroundWindowTitle()
    {
        if (!OperatingSystem.IsLinux())
        {
            return (null, null);
        }

        string? winId = TryRunQuick("xdotool", 350, "getactivewindow");
        if (string.IsNullOrWhiteSpace(winId))
        {
            return (null, null);
        }

        string? title = TryRunQuick("xdotool", 350, "getwindowname", winId);
        return (winId, string.IsNullOrWhiteSpace(title) ? null : title);
    }

    public bool TryCloseActiveTabForWindow(string windowId)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(windowId))
        {
            return false;
        }

        // Re-verify active window matches before sending Ctrl+W
        string? currentWinId = TryRunQuick("xdotool", 300, "getactivewindow");
        if (!string.Equals(currentWinId, windowId, StringComparison.Ordinal))
        {
            return false;
        }

        return TryRunQuick("xdotool", 400, "key", "--window", windowId, "ctrl+w") is not null;
    }

    private static string? TryRunQuick(string fileName, int timeoutMs, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string a in args) psi.ArgumentList.Add(a);

            using Process? proc = Process.Start(psi);
            if (proc is null) return null;
            // Drain both pipes concurrently so large output can never block the child and cause a false timeout.
            Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch { }
                return null;
            }
            Task.WaitAll(new Task[] { stdout, stderr }, 500);
            return proc.ExitCode == 0 && stdout.IsCompletedSuccessfully ? stdout.Result.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex("\\d+")]
    private static partial Regex FirstNumberRegex();
}
