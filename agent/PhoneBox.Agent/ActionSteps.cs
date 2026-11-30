using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// The macro steps that act on programs and sound rather than on the keyboard:
///   open:target      opens a web address, file, folder or program through the shell (like a plain shortcut)
///   focus:name       brings the window of a running program (process name, without .exe) to the front
///   close:name       asks a running program's windows to close (like clicking X; never kills it)
///   volume:50        sets the computer's volume; volume:+5 / volume:-5 steps it; volume:mute toggles mute
///   media:play       media keys: play / pause / playpause / next / prev
///   output:tv        makes the sound output whose name contains "tv" the default; output:next goes to the next one
/// Each throws with a short reason when it cannot do its part, so the macro stops there.
/// </summary>
internal static class ActionSteps
{
    /// <summary>Tests record what a step would do instead of doing it.</summary>
    internal static Action<string, string>? Test;

    internal static readonly string[] Kinds = ["open", "focus", "close", "volume", "media", "output"];

    /// <summary>Switches the sound output (set by the agent to the Control Deck's); null in tests and tools without one.</summary>
    internal static Func<string, string?>? Output;

    /// <summary>Checks a step's value before any step of the macro runs; null when it is fine.</summary>
    internal static string? Check(string kind, string value) => kind switch
    {
        "open" or "focus" or "close" or "output" when value.Length == 0 => $"\"{kind}:\" needs a value",
        "focus" or "close" when ProgramName(value).Length == 0 => $"\"{kind}:\" needs a program name",
        "volume" when ParseVolume(value) is null => "\"volume:\" takes 0 to 100, +N, -N or mute",
        "media" when MediaKey(value) is null => "\"media:\" takes play, pause, playpause, next or prev",
        _ => null,
    };

    internal static void Run(string kind, string value, AudioControl? audio)
    {
        if (Check(kind, value) is { } bad) throw new InvalidOperationException(bad);
        if (Test is { } t) { t(kind, value); return; }
        switch (kind)
        {
            case "open":
                Process.Start(new ProcessStartInfo(Shortcuts.Home(value)) { UseShellExecute = true })?.Dispose();
                break;
            case "focus":
                if (!Focus(ProgramName(value))) throw new InvalidOperationException($"no window of {value} to bring to the front");
                break;
            case "close":
                if (!Close(ProgramName(value))) throw new InvalidOperationException($"no window of {value} to close");
                break;
            case "volume":
                var (set, step, mute) = ParseVolume(value)!.Value;
                var a = audio ?? new AudioControl();
                var ok = mute ? a.ToggleMute() : set is { } level ? a.SetVolume(level) : a.Step(step);
                if (!ok) throw new InvalidOperationException("could not change the volume");
                break;
            case "media":
                KeySender.SendKeys(MediaKey(value)!);
                break;
            case "output":
                if ((Output ?? throw new InvalidOperationException("switching the sound output is not available")) (value) is { } why)
                    throw new InvalidOperationException(why);
                break;
        }
    }

    internal static (int? Set, int Step, bool Mute)? ParseVolume(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (v == "mute") return (null, 0, true);
        if (v.Length > 1 && v[0] is '+' or '-' && int.TryParse(v[1..], out var d) && d is > 0 and <= 100) return (null, v[0] == '+' ? d : -d, false);
        if (v.Length > 0 && char.IsAsciiDigit(v[0]) && int.TryParse(v, out var n) && n is >= 0 and <= 100) return (n, 0, false);
        return null;
    }

    /// <summary>The key name <see cref="KeySender"/> presses for a media step, or null.</summary>
    internal static string? MediaKey(string value) => value.Trim().ToLowerInvariant() switch
    {
        "play" or "pause" or "playpause" or "play/pause" => "playpause",
        "next" or "nexttrack" => "nexttrack",
        "prev" or "previous" or "prevtrack" => "prevtrack",
        _ => null,
    };

    private static string ProgramName(string program)
    {
        var p = program.Trim();
        return p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4].Trim() : p;
    }

#if WINDOWS
    private static bool Focus(string name)
    {
        var handle = MainWindows(name).FirstOrDefault();
        if (handle == 0) return false;
        // like a started program (see Shortcuts): the agent is in the background, so it first becomes the process with the
        // last input, which lets it hand the foreground to the window
        try { KeySender.NudgeInput(); } catch { }
        if (IsIconic(handle)) ShowWindow(handle, 9 /* SW_RESTORE */);
        return SetForegroundWindow(handle);
    }

    private static bool Close(string name)
    {
        var any = false;
        foreach (var handle in MainWindows(name)) any |= PostMessage(handle, 0x0010 /* WM_CLOSE */, 0, 0);
        return any;
    }

    private static List<nint> MainWindows(string name)
    {
        var found = Process.GetProcessesByName(name);
        try { return found.Select(p => { try { return p.MainWindowHandle; } catch { return 0; } }).Where(h => h != 0).ToList(); }
        finally { foreach (var p in found) p.Dispose(); }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);
#else
    // Linux (X11): wmctrl matches the window class; macOS: AppleScript by application name
    private static bool Focus(string name) => OperatingSystem.IsMacOS()
        ? Sh.Run("osascript", "-e", $"tell application \"{name.Replace("\"", "")}\" to activate") is not null
        : Sh.Run("wmctrl", "-x", "-a", name) is not null;

    private static bool Close(string name) => OperatingSystem.IsMacOS()
        ? Sh.Run("osascript", "-e", $"tell application \"{name.Replace("\"", "")}\" to quit") is not null
        : Sh.Run("wmctrl", "-x", "-c", name) is not null;
#endif
}
