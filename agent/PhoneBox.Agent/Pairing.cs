using System.Security.Cryptography;
using System.Text;
using QRCoder;

namespace PhoneBox.Agent;

/// <summary>
/// Pairing a phone over Wi-Fi without USB. The settings page asks for a one-time code and shows a QR code with a
/// pairing link: the computer's name, addresses, Wi-Fi port, the TLS certificate fingerprint and the code. The phone
/// opens the link, pins the certificate from the fingerprint, and trades the code for the Wi-Fi key over TLS
/// (<c>POST /api/pair/claim</c>). The key itself is never in the QR code; a code works once, for a few minutes.
/// </summary>
public sealed class PairingCodes
{
    public const long LifetimeMs = 5 * 60_000;
    /// <summary>Wrong codes before the current one is dropped (a code has 128 random bits; this only stops noise).</summary>
    public const int MaxFailures = 10;

    private readonly Lock _lock = new();
    private byte[]? _code;
    private byte[]? _pin; // "Modo conectar": six digits shown on the PC and typed on the phone (the announcement carries no code)
    private string? _pinText;
    private long _expiresAt;
    private int _failures;
    private long _claims;
    private long _attempt; // numbers each Start, so a late cancel from an old dialog cannot end a newer pairing

    /// <summary>How many phones have paired with a code since the agent started (the settings page watches it).</summary>
    public long Claims => Interlocked.Read(ref _claims);

    /// <summary>The PIN of the current pairing (shown on the PC in connect mode), or null.</summary>
    public string? Pin { get { lock (_lock) return _code is null ? null : _pinText; } }

    /// <summary>Starts a new pairing; the previous code stops working.</summary>
    public (string Code, long ExpiresAt, long Attempt) Start(long nowMs)
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var code = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (_lock)
        {
            _code = Encoding.UTF8.GetBytes(code);
            _pinText = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            _pin = Encoding.UTF8.GetBytes(_pinText);
            _expiresAt = nowMs + LifetimeMs;
            _failures = 0;
            return (code, _expiresAt, ++_attempt);
        }
    }

    /// <summary>Ends a pairing when its dialog closes; a newer pairing (another attempt) is left alone.</summary>
    public void Cancel(long attempt) { lock (_lock) if (attempt == _attempt) _code = null; }

    /// <summary>True once for the current, unexpired code; a used, expired or wrong code returns false.</summary>
    public bool Claim(string? code, long nowMs)
    {
        lock (_lock)
        {
            if (_code is null || string.IsNullOrEmpty(code)) return false;
            if (nowMs > _expiresAt) { _code = null; return false; }
            var given = Encoding.UTF8.GetBytes(code);
            // the long code (QR link) or the PIN the person read on the PC screen; ten wrong tries end the pairing,
            // so guessing six digits has a 1 in 100 000 chance
            if (!CryptographicOperations.FixedTimeEquals(given, _code)
                && !(_pin is not null && CryptographicOperations.FixedTimeEquals(given, _pin)))
            {
                if (++_failures >= MaxFailures) _code = null;
                return false;
            }
            _code = null; // one phone per code
            _pin = null;
            Interlocked.Increment(ref _claims);
            return true;
        }
    }

    /// <summary>
    /// The code from a <c>POST /api/pair/claim</c> body, or null for anything else. Anyone on the Wi-Fi can send this
    /// request without the key, so every bad body (wrong or missing Content-Type, unknown charset, malformed or
    /// oversized JSON) must end as a plain refusal, not as an unhandled exception that is logged to agent.log.
    /// </summary>
    internal static async Task<string?> ReadClaimCodeAsync(HttpRequest req)
    {
        string? code = null;
        // the body limit (1 KB, set by the middleware for keyless requests) also stops chunked uploads without a length
        try { code = (await req.ReadFromJsonAsync<PairClaim>())?.Code; }
        catch (Exception e) when (e is System.Text.Json.JsonException or BadHttpRequestException or IOException
            or InvalidOperationException) { } // InvalidOperationException: not JSON, or a charset .NET does not know
        return code is { Length: > 0 and <= 64 } ? code : null;
    }

    /// <summary>
    /// The link in the QR code. Everything is in the fragment (after <c>#</c>), which browsers never send to a server,
    /// so opening the link in a browser instead of the app does not leak the code to the web page's host.
    /// </summary>
    public static string Link(string pc, string fingerprint, int port, IEnumerable<string> hosts, string code) =>
        "https://ersinkoc.github.io/phonebox/pair/#v=1"
        + "&pc=" + Uri.EscapeDataString(pc)
        + "&fp=" + fingerprint
        + "&port=" + port
        + "&h=" + string.Join(",", hosts.Select(Uri.EscapeDataString))
        + "&c=" + code;

    /// <summary>
    /// The start of the certificate fingerprint ("AB12 CD34"): the settings page shows it next to the QR code and the
    /// phone shows it in its confirmation, so a pairing link from anyone else is easy to spot.
    /// </summary>
    public static string Check(string fingerprint) =>
        fingerprint.Length < 8 ? fingerprint.ToUpperInvariant() : $"{fingerprint[..4]} {fingerprint[4..8]}".ToUpperInvariant();

    /// <summary>A QR code as SVG markup (shown through an &lt;img&gt;, so it cannot run anything).</summary>
    public static string Svg(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(8, "#000000", "#ffffff", drawQuietZones: true);
    }
}
