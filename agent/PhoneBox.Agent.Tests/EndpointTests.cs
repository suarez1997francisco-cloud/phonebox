using PhoneBox.Agent;
using Xunit;

public sealed class EndpointTests
{
    [Fact]
    public void DefaultsAndIsolatedInstancesHaveDistinctUrlsAndMutexes()
    {
        var standard = AgentEndpoint.FromArgs([]);
        var isolated = AgentEndpoint.FromArgs(["--config", "test.json", "--port", "18765"]);
        Assert.Equal(8765, standard.Port);
        Assert.Equal(@"Local\PhoneBox.Agent", standard.MutexName);
        Assert.Equal("http://127.0.0.1:18765/", isolated.SettingsUrl);
        Assert.NotEqual(standard.MutexName, isolated.MutexName);
    }

    [Fact]
    public void PortTakenByAnotherProgramFallsBackOutsideTheWifiPorts()
    {
        // 8765 held by something else (another local server): the first free fallback port
        var e = AgentEndpoint.FromArgs([], port => port != 8765 && port != 8775, _ => false);
        Assert.Equal(8776, e.Port);
        Assert.DoesNotContain(e.Port, new[] { 8766, 8767, 8768, 8769 });
        // a PhoneBox already on 8765 is found there, even though its port is not free
        Assert.Equal(8765, AgentEndpoint.FromArgs([], _ => false, port => port == 8765).Port);
        // a PhoneBox already on a fallback port is found there too
        Assert.Equal(8775, AgentEndpoint.FromArgs([], _ => false, port => port == 8775).Port);
        // an explicit --port is never changed
        Assert.Equal(8766, AgentEndpoint.FromArgs(["--port", "8766"], _ => false, _ => false).Port);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("not-a-port")]
    [InlineData("8765; command")]
    public void InvalidPortsAreRejected(string value) => Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port", value]));

    [Fact]
    public void MissingAndRepeatedPortsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port"]));
        Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port", "18765", "--port", "18766"]));
    }

    [Fact]
    public void RestartPreservesTheConfigPathAndPortAsSeparateArguments()
    {
        var info = AppRestart.StartInfo("PhoneBoxAgent.exe", ["--config", "C:/test folder/config.json", "--port", "18765", "--restart"]);
        Assert.Equal(new[] { "--config", "C:/test folder/config.json", "--port", "18765", "--restart" }, info.ArgumentList);
        Assert.False(info.UseShellExecute);
        var hosted = AppRestart.StartInfo("dotnet", ["--port", "18765"]);
        Assert.EndsWith("PhoneBoxAgent.dll", hosted.ArgumentList[0]);
    }
}
