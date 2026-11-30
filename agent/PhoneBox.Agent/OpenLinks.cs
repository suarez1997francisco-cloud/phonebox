using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>
/// Which web addresses the phone may open in this computer's browser (POST /api/open?url=). Unlike a shortcut, the phone
/// sends the address itself (a video it found, say), so only http(s) addresses on the sites listed here are opened.
/// </summary>
public sealed class OpenLinksConfig
{
    /// <summary>Off: /api/open refuses every address.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Sites the phone may open; a site also covers its subdomains (youtube.com covers m.youtube.com).</summary>
    public List<string> Hosts { get; set; } = [.. DefaultHosts];

    public static readonly string[] DefaultHosts =
    [
        "youtube.com", "youtu.be", "twitch.tv", "kick.com", "vimeo.com", "dailymotion.com",
        "netflix.com", "primevideo.com", "disneyplus.com", "max.com", "hbomax.com", "paramountplus.com", "plus.espn.com",
        "crunchyroll.com", "pluto.tv", "tubitv.com", "flow.com.ar", "open.spotify.com", "music.youtube.com", "soundcloud.com",
    ];
}

public static class OpenLinks
{
    internal const int MaxLength = 2048;

    /// <summary>Tests record what would be opened instead of opening it.</summary>
    internal static Action<string>? TestOpen;

    private static readonly object Gate = new();
    private static long _last;

    /// <summary>The address to open, normalized, or null with the reason it is refused.</summary>
    internal static string? Check(OpenLinksConfig cfg, string? url, out string? refusal)
    {
        refusal = null;
        if (!cfg.Enabled) { refusal = "Opening addresses from the phone is off in the settings."; return null; }
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxLength) { refusal = "No address, or one that is too long."; return null; }
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns)
        {
            refusal = "Only http and https web addresses can be opened.";
            return null;
        }
        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (!cfg.Hosts.Any(h => Matches(host, h))) { refusal = $"{host} is not in the list of sites the phone may open."; return null; }
        return uri.AbsoluteUri;
    }

    private static bool Matches(string host, string allowed)
    {
        var a = allowed.Trim().ToLowerInvariant().TrimEnd('.');
        if (a.StartsWith("*.")) a = a[2..];
        return a.Length > 0 && (host == a || host.EndsWith("." + a, StringComparison.Ordinal));
    }

    /// <summary>Opens a checked address in the default browser; at most two a second, so a stuck button cannot flood it.</summary>
    internal static bool Open(string checkedUrl)
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _last < 500) return false;
            _last = now;
        }
        if (TestOpen is { } t) { t(checkedUrl); return true; }
#if WINDOWS
        Shortcuts.LetTheNewWindowComeForward();
#endif
        Process.Start(new ProcessStartInfo(checkedUrl) { UseShellExecute = true })?.Dispose();
        return true;
    }

    internal static void ResetRateForTests() { lock (Gate) _last = 0; }
}
