using PhoneBox.Agent;
using Xunit;

/// <summary>The installer and the tray start the agent with --modo-conectar: Wi-Fi has to come on by itself.</summary>
public sealed class ConnectModeSetupTests
{
    private static string Config(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-connect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void WifiIsTurnedOnAndKeepsItsPort()
    {
        var store = new ConfigStore(Config("""{ "lan": { "enabled": false, "port": 8767 } }"""));
        Assert.Null(ConnectMode.EnableWifi(store, 8765));
        Assert.True(store.Get().Lan.Enabled);
        Assert.Equal(8767, store.Get().Lan.Port);
        // already on: nothing to save
        Assert.Null(ConnectMode.EnableWifi(store, 8765));
    }

    [Fact]
    public void AWifiPortOnTheLocalPortMovesAway()
    {
        var store = new ConfigStore(Config("""{ "lan": { "enabled": true, "port": 8775 } }"""));
        Assert.Null(ConnectMode.EnableWifi(store, 8775));
        Assert.Equal(8767, store.Get().Lan.Port);
    }

    [Fact]
    public void UpdatesComeFromTheFork()
    {
        var store = new ConfigStore(Config("""{ "updates": { "repo": "ersinkoc/phonebox" } }"""));
        Assert.Equal(UpdateConfig.ForkRepo, store.Get().Updates.Repo);
    }

    [Fact]
    public void TheConnectFlagIsPassedOnOnlyWhenAsked()
    {
        var plain = AppRestart.StartInfo("PhoneBoxAgent.exe", ["--port", "8775", ConnectMode.StartArg]);
        Assert.Equal(new[] { "--port", "8775", "--restart" }, plain.ArgumentList);
        var again = AppRestart.StartInfo("PhoneBoxAgent.exe", ["--port", "8775"], [ConnectMode.StartArg]);
        Assert.Equal(new[] { "--port", "8775", ConnectMode.StartArg, "--restart" }, again.ArgumentList);
    }
}
