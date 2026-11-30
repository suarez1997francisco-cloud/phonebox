using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// "Modo conectar": pairing without QR codes or cables. Starting it makes a one-time pairing code (the same
/// <see cref="PairingCodes"/> the QR code uses) and announces it on the local network with a UDP broadcast every second
/// while the code is valid (5 minutes) or until a phone claims it. The PhoneBox app on a phone on the same Wi-Fi listens
/// for the announcement, shows "Conectar", and claims the code over TLS pinned to the fingerprint in the announcement,
/// exactly as it would after scanning the QR code.
/// The announcement carries no secret: the phone also needs the six-digit PIN the PC shows on screen, which the
/// person types on the phone. The phone sends it over TLS pinned to the fingerprint in the announcement; ten wrong
/// PINs end the pairing.
/// </summary>
public sealed class ConnectMode : IDisposable
{
    /// <summary>The UDP port the phone listens on for announcements.</summary>
    public const int BeaconPort = 8769;

    private readonly ConfigStore _config;
    private readonly PairingCodes _codes;
    private readonly X509Certificate2? _cert;
    private readonly int _lanPort;
    private readonly ILogger<ConnectMode> _log;
    private readonly Lock _lock = new();
    private CancellationTokenSource? _beacon;

    public ConnectMode(ConfigStore config, PairingCodes codes, X509Certificate2? cert, int lanPort, ILogger<ConnectMode> log)
    {
        _config = config;
        _codes = codes;
        _cert = cert;
        _lanPort = lanPort;
        _log = log;
    }

    /// <summary>True when Wi-Fi is on and listening, so connect mode can work.</summary>
    public bool Available => _config.Get().Lan.Enabled && _cert is not null;

    /// <summary>True while an announcement is being sent.</summary>
    public bool Active { get { lock (_lock) return _beacon is { IsCancellationRequested: false }; } }

    public sealed record Started(string Code, string Pin, long ExpiresAt, long Attempt, string Fingerprint, IReadOnlyList<string> Hosts, string Link);

    /// <summary>Makes a new code (the previous one stops working) and starts announcing it. Null when Wi-Fi is off.</summary>
    public Started? Start()
    {
        if (!Available) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (code, expiresAt, attempt) = _codes.Start(now);
        var hosts = Lan.Addresses();
        var fingerprint = Lan.Fingerprint(_cert!);
        var link = PairingCodes.Link(Environment.MachineName, fingerprint, _lanPort, hosts, code);
        var pin = _codes.Pin ?? "";
        var payload = Payload(Environment.MachineName, fingerprint, _lanPort, hosts, expiresAt);

        CancellationTokenSource cts;
        lock (_lock)
        {
            _beacon?.Cancel();
            _beacon = cts = new CancellationTokenSource();
        }
        var claimsAtStart = _codes.Claims;
        _ = Task.Run(() => AnnounceAsync(payload, expiresAt, claimsAtStart, cts.Token));
        _log.LogInformation("connect mode on until {Expires:HH:mm:ss}", DateTimeOffset.FromUnixTimeMilliseconds(expiresAt).ToLocalTime());
        return new Started(code, pin, expiresAt, attempt, fingerprint, hosts, link);
    }

    /// <summary>Stops announcing and drops the code of that attempt (the settings dialog closed).</summary>
    public void Cancel(long attempt)
    {
        _codes.Cancel(attempt);
        Stop();
    }

    public void Stop()
    {
        lock (_lock) { _beacon?.Cancel(); _beacon = null; }
    }

    /// <summary>The announcement: small JSON, versioned, with everything a pairing link carries.</summary>
    internal static byte[] Payload(string pc, string fingerprint, int port, IEnumerable<string> hosts, long expiresAt) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["phonebox"] = 1,
            ["pc"] = pc,
            ["fp"] = fingerprint,
            ["port"] = port,
            ["h"] = string.Join(",", hosts),
            ["exp"] = expiresAt,
        }));

    private async Task AnnounceAsync(byte[] payload, long expiresAt, long claimsAtStart, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            while (!ct.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expiresAt) break;
                if (_codes.Claims != claimsAtStart) { _log.LogInformation("connect mode: a phone paired"); break; }
                foreach (var target in Targets())
                {
                    try { await udp.SendAsync(payload, new IPEndPoint(target, BeaconPort), ct); }
                    catch (SocketException) { /* an adapter that went away: try the others */ }
                }
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _log.LogWarning("connect mode stopped: {Error}", e.Message); }
        finally
        {
            lock (_lock) if (_beacon?.Token == ct) _beacon = null;
        }
    }

    /// <summary>The limited broadcast address plus each private network's own broadcast address (some routers drop one of them).</summary>
    internal static IEnumerable<IPAddress> Targets()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                var ip = ua.Address.GetAddressBytes();
                if (!(ip[0] == 10 || (ip[0] == 172 && ip[1] is >= 16 and <= 31) || (ip[0] == 192 && ip[1] == 168))) continue;
                var mask = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (var i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                list.Add(new IPAddress(b));
            }
        }
        return list.Distinct();
    }

    public void Dispose() => Stop();

    /// <summary>The flag the installer and the tray start the agent with: Wi-Fi on, then the pairing dialog opens.</summary>
    public const string StartArg = "--modo-conectar";

    /// <summary>
    /// Turns Wi-Fi on in the config before the agent opens its ports, so "Modo conectar" works right after installing,
    /// with no trip to Settings. A Wi-Fi port equal to the local one (or to the phone page, 8768, or the beacon) moves to
    /// 8767. Returns the save error, or null when nothing had to change or it was saved.
    /// </summary>
    public static string? EnableWifi(ConfigStore config, int localPort)
    {
        var lan = config.Get().Lan;
        var port = lan.Port == localPort || lan.Port is 8768 or BeaconPort ? (localPort == 8767 ? 8766 : 8767) : lan.Port;
        if (lan.Enabled && port == lan.Port) return null;
        var node = JsonSerializer.SerializeToNode(config.Get(), ConfigStore.WriteOpts)!.AsObject();
        if (node["lan"] is not System.Text.Json.Nodes.JsonObject json) return "no lan section";
        json["enabled"] = true;
        json["port"] = port;
        return config.Save(node.ToJsonString(ConfigStore.WriteOpts));
    }
}
