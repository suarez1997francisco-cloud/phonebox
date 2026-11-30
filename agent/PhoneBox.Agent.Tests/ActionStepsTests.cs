using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The open:, focus:, close:, volume: and media: macro steps, and the addresses the phone may open.</summary>
[Collection("Macro recorders")]
public sealed class ActionStepsTests : IDisposable
{
    private readonly List<string> _events = [];

    public ActionStepsTests()
    {
        Shortcuts.TestKeys = k => _events.Add("keys:" + k);
        ActionSteps.Test = (kind, value) => _events.Add(kind + ":" + value);
        OpenLinks.TestOpen = u => _events.Add("browser:" + u);
        OpenLinks.ResetRateForTests();
    }

    public void Dispose()
    {
        Shortcuts.TestKeys = null; ActionSteps.Test = null; OpenLinks.TestOpen = null;
        OpenLinks.ResetRateForTests();
    }

    private static string? Macro(params string[] steps) =>
        Shortcuts.Execute(new Shortcut { Id = "m", Label = "m", Cmd = "builtin:macro", Steps = [.. steps] }, NullLogger.Instance, new AgentConfig(), audio: new AudioControl(() => null));

    [Fact]
    public void TheNewStepsRunInOrderBetweenTheOldOnes()
    {
        Assert.Null(Macro("open:https://www.youtube.com", "wait:0", "focus:chrome.exe", "volume:+5", "media:next", "keys:f11", "close:notepad"));
        Assert.Equal(["open:https://www.youtube.com", "focus:chrome.exe", "volume:+5", "media:next", "keys:f11", "close:notepad"], _events);
    }

    [Theory]
    [InlineData("volume:loud")]
    [InlineData("volume:101")]
    [InlineData("volume:+0")]
    [InlineData("media:rewind")]
    [InlineData("focus:")]
    [InlineData("close:.exe")]
    [InlineData("open:")]
    [InlineData("output:")]
    public void ABadValueStopsTheMacroBeforeAnyStepRuns(string bad)
    {
        Assert.NotNull(Macro("keys:a", bad));
        Assert.Empty(_events);
    }

    [Theory]
    [InlineData("50", 50, 0, false)]
    [InlineData("0", 0, 0, false)]
    [InlineData("+10", null, 10, false)]
    [InlineData("-5", null, -5, false)]
    [InlineData("MUTE", null, 0, true)]
    public void VolumeValues(string text, int? set, int step, bool mute) =>
        Assert.Equal((set, step, mute), ActionSteps.ParseVolume(text)!.Value);

    [Theory]
    [InlineData("play", "playpause")]
    [InlineData("Pause", "playpause")]
    [InlineData("next", "nexttrack")]
    [InlineData("previous", "prevtrack")]
    public void MediaNamesBecomeTheMediaKeys(string name, string key) => Assert.Equal(key, ActionSteps.MediaKey(name));

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", true)]
    [InlineData("https://m.youtube.com/", true)]
    [InlineData("http://youtu.be/abc", true)]
    [InlineData("https://www.netflix.com/browse", true)]
    [InlineData("https://evil-youtube.com/", false)]
    [InlineData("https://youtube.com.evil.net/", false)]
    [InlineData("https://user:pw@youtube.com/", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("C:\\Windows\\notepad.exe", false)]
    [InlineData("https://127.0.0.1/", false)]
    [InlineData("", false)]
    public void OnlyWebAddressesOnTheListedSitesAreOpened(string url, bool allowed) =>
        Assert.Equal(allowed, OpenLinks.Check(new OpenLinksConfig(), url, out _) is not null);

    [Fact]
    public void OffRefusesEverything_AndAnOwnListReplacesTheDefaults()
    {
        Assert.Null(OpenLinks.Check(new OpenLinksConfig { Enabled = false }, "https://www.youtube.com/", out var why));
        Assert.NotNull(why);
        var own = new OpenLinksConfig { Hosts = ["*.example.org"] };
        Assert.NotNull(OpenLinks.Check(own, "https://tv.example.org/x", out _));
        Assert.Null(OpenLinks.Check(own, "https://www.youtube.com/", out _));
    }

    [Fact]
    public void ACheckedAddressOpensInTheBrowser_AtMostTwiceASecond()
    {
        var url = OpenLinks.Check(new OpenLinksConfig(), "https://www.youtube.com/watch?v=x", out _)!;
        Assert.True(OpenLinks.Open(url));
        Assert.False(OpenLinks.Open(url));
        Assert.Equal(["browser:https://www.youtube.com/watch?v=x"], _events);
    }

    [Fact]
    public void ThePhoneMayOpenAddressesOverWifi() => Assert.True(Lan.AllowedOverLan("/api/open"));
}
