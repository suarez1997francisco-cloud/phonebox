namespace PhoneBox.Agent;

/// <summary>A separate local port allows development checks beside an installed agent.</summary>
public sealed record AgentEndpoint(int Port = 8765)
{
    public const int DefaultPort = 8765;

    /// <summary>
    /// Local ports tried when 8765 is held by another program and no --port was given. They skip 8766-8769, which the
    /// Wi-Fi port (8766 by default, 8767 here), the phone page and the connect-mode beacon (UDP 8769) use.
    /// </summary>
    internal static readonly int[] FallbackPorts = [8775, 8776, 8777, 8778, 8779];

    public string SettingsUrl => $"http://127.0.0.1:{Port}/";
    public string MutexName => MutexFor(Port);

    internal static string MutexFor(int port) => port == DefaultPort ? @"Local\PhoneBox.Agent" : $@"Local\PhoneBox.Agent.{port}";

    public static AgentEndpoint FromArgs(string[] args) => FromArgs(args, PortFree, InstanceRunning);

    /// <summary>
    /// Without --port: 8765, unless another program (not PhoneBox) holds it; then the first fallback port that is free or
    /// already has a PhoneBox on it (so a second launch still finds the running one and opens its settings).
    /// </summary>
    internal static AgentEndpoint FromArgs(string[] args, Func<int, bool> portFree, Func<int, bool> instanceRunning)
    {
        var positions = args.Select((arg, i) => (arg, i)).Where(x => x.arg == "--port").ToArray();
        if (positions.Length == 0)
        {
            if (instanceRunning(DefaultPort) || portFree(DefaultPort)) return new();
            foreach (var port in FallbackPorts)
                if (instanceRunning(port) || portFree(port)) return new(port);
            return new(); // all taken: start on 8765 and say why (Tray.ShowPortProblem)
        }
        var index = positions[0].i;
        if (positions.Length != 1 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out var port1) || port1 is < 1024 or > 65535)
            throw new ArgumentException("--port requires one integer between 1024 and 65535");
        return new(port1);
    }

    private static bool PortFree(int port) => Lan.PortProblem(port, System.Net.IPAddress.Loopback) is null;

    private static bool InstanceRunning(int port)
    {
        try
        {
            if (!Mutex.TryOpenExisting(MutexFor(port), out var m)) return false;
            m.Dispose();
            return true;
        }
        catch { return false; }
    }
}
