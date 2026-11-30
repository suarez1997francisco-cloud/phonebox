using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Videos widget's agent side: reading YouTube's answers, the player window's commands, what the phone may reach.</summary>
public sealed class VideoBrowserTests
{
    private sealed class Answers(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(request), Encoding.UTF8, "application/json") });
        }
    }

    private static VideoBrowser Browser(Func<HttpRequestMessage, string>? answer = null) =>
        new(NullLogger<VideoBrowser>.Instance, 8765, new Answers(answer ?? (_ => "{}")),
            Path.Combine(Path.GetTempPath(), "phonebox-videos-" + Guid.NewGuid().ToString("N"), "videos.json"));

    private const string Search = """
    { "contents": { "sectionListRenderer": { "contents": [
      { "itemSectionRenderer": { "contents": [
        { "videoRenderer": { "videoId": "abcdefghijk", "title": { "runs": [ { "text": "Derby " }, { "text": "highlights" } ] },
          "ownerText": { "runs": [ { "text": "Sports Daily", "navigationEndpoint": { "browseEndpoint": { "browseId": "UCsportsdaily0000000000" } } } ] },
          "lengthText": { "simpleText": "12:48" }, "shortViewCountText": { "simpleText": "49 K views" }, "publishedTimeText": { "simpleText": "2 days ago" } } },
        { "reelShelfRenderer": { "items": [ { "videoRenderer": { "videoId": "shortshort1" } } ] } },
        { "videoRenderer": { "videoId": "livelivelive", "title": { "simpleText": "News live" }, "badges": [ { "metadataBadgeRenderer": { "label": "LIVE" } } ] } },
        { "videoRenderer": { "videoId": "abcdefghijk", "title": { "simpleText": "the same one again" } } },
        { "lockupViewModel": { "contentType": "LOCKUP_CONTENT_TYPE_VIDEO", "contentId": "lockup00001",
          "metadata": { "lockupMetadataViewModel": { "title": { "content": "From a lockup" }, "metadata": { "contentMetadataViewModel": { "metadataRows": [
            { "metadataParts": [ { "text": { "content": "Lofi Room" } } ] },
            { "metadataParts": [ { "text": { "content": "1.2 M views" } }, { "text": { "content": "1 year ago" } } ] } ] } } } },
          "contentImage": { "thumbnailViewModel": { "overlays": [ { "thumbnailOverlayBadgeViewModel": { "thumbnailBadges": [ { "thumbnailBadgeViewModel": { "text": "3:01:00" } } ] } } ] } } } },
        { "lockupViewModel": { "contentType": "LOCKUP_CONTENT_TYPE_PLAYLIST", "contentId": "PLplaylist" } }
      ] } },
      { "continuationItemRenderer": { "continuationEndpoint": { "continuationCommand": { "token": "NEXT-PAGE" } } } }
    ] } } }
    """;

    [Fact]
    public void ASearchAnswerBecomesAShortListWithoutShorts()
    {
        var page = VideoBrowser.Collect(JsonNode.Parse(Search));
        Assert.Equal(["abcdefghijk", "livelivelive", "lockup00001"], page.Items.Select(x => (string)x["id"]!));
        var first = page.Items[0];
        Assert.Equal("Derby highlights", (string)first["t"]!);
        Assert.Equal("Sports Daily", (string)first["c"]!);
        Assert.Equal("UCsportsdaily0000000000", (string)first["ch"]!);
        Assert.Equal("12:48", (string)first["d"]!);
        Assert.Equal("LIVE", (string)page.Items[1]["d"]!);
        Assert.Equal("Lofi Room", (string)page.Items[2]["c"]!);
        Assert.Equal("3:01:00", (string)page.Items[2]["d"]!);
        Assert.Equal("1 year ago", (string)page.Items[2]["p"]!);
        Assert.Equal("NEXT-PAGE", page.Token);
    }

    [Fact]
    public void YouTubeMusicSongsKeepArtistAlbumLengthAndCover()
    {
        var songs = VideoBrowser.CollectSongs(JsonNode.Parse("""
        { "x": [ { "musicResponsiveListItemRenderer": { "playlistItemData": { "videoId": "song0000001" },
          "thumbnail": { "musicThumbnailRenderer": { "thumbnail": { "thumbnails": [
            { "url": "https://lh3.googleusercontent.com/a=w60-h60", "width": 60 }, { "url": "https://lh3.googleusercontent.com/a=w120-h120", "width": 120 } ] } } },
          "flexColumns": [
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "Neon Coast" } ] } } },
            { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "The Harbors" }, { "text": " • " }, { "text": "Night Album" }, { "text": " • " }, { "text": "3:33" } ] } } } ] } } ] }
        """));
        var s = Assert.Single(songs);
        Assert.Equal(("ytm", "song0000001", "Neon Coast", "The Harbors", "Night Album", "3:33", "https://lh3.googleusercontent.com/a=w120-h120"),
            ((string)s["s"]!, (string)s["id"]!, (string)s["t"]!, (string)s["c"]!, (string)s["al"]!, (string)s["d"]!, (string)s["img"]!));
    }

    [Fact]
    public void AChannelFeedLeavesShortsOut()
    {
        var feed = VideoBrowser.ParseFeed("""
            <feed><author><name>Home &amp; Kitchen</name></author>
            <entry><yt:videoId>bread000001</yt:videoId><title>Bread at home</title><link href="https://www.youtube.com/watch?v=bread000001"/><published>2026-11-29T10:00:00+00:00</published><media:statistics views="1500"/></entry>
            <entry><yt:videoId>short000001</yt:videoId><title>A short</title><link href="https://www.youtube.com/shorts/short000001"/></entry>
            </feed>
            """, "UChomekitchen000000000");
        var v = Assert.Single(feed);
        Assert.Equal(("bread000001", "Bread at home", "Home & Kitchen", "1 K"), ((string)v["id"]!, (string)v["t"]!, (string)v["c"]!, (string)v["v"]!));
    }

    [Fact]
    public void ThePhoneSendsOnlyAVideoIdAndShortTexts()
    {
        Assert.Null(VideoBrowser.Clean("""{ "id": "../../etc" }"""));
        Assert.Null(VideoBrowser.Clean("not json"));
        var v = VideoBrowser.Clean("""{ "id": "abcdefghijk", "t": "Title", "img": "https://evil.example/x.png", "extra": 1 }""")!;
        Assert.Equal("", (string)v["img"]!);
        Assert.False(v.ContainsKey("extra"));
        Assert.Equal("https://i.ytimg.com/vi/x/mq.jpg", (string)VideoBrowser.Clean("""{ "id": "abcdefghijk", "img": "https://i.ytimg.com/vi/x/mq.jpg" }""")!["img"]!);
    }

    [Fact]
    public async Task AVideoPickedOnThePhoneReachesThePlayerWindowAndItsReportsComeBack()
    {
        using var v = Browser();
        // the player window says hello first: from then on it is connected
        var hello = await v.WaitAsync(-1, CancellationToken.None);
        var since = (long)hello["seq"]!;
        v.Play(VideoBrowser.Clean("""{ "id": "abcdefghijk", "t": "Derby", "c": "Sports Daily" }""")!);
        var load = await v.WaitAsync(since, CancellationToken.None);
        var cmd = Assert.Single(load["cmds"]!.AsArray())!;
        Assert.Equal(("load", "abcdefghijk"), ((string)cmd["cmd"]!, (string)cmd["id"]!));
        Assert.True(v.Control("pause", null, null));
        Assert.Equal("pause", (string)(await v.WaitAsync((long)load["seq"]!, CancellationToken.None))["cmds"]![0]!["cmd"]!);
        v.Report("paused", 61.5, 768, 70, false, null);
        var state = v.State();
        Assert.Equal(("paused", 61.5, 768.0, 70, true), ((string)state["state"]!, (double)state["t"]!, (double)state["dur"]!, (int)state["vol"]!, (bool)state["tv"]!));
        Assert.False(v.Control("format-disk", null, null));
    }

    [Fact]
    public async Task AWaitingPlayerWindowWakesUpOnTheNextCommand()
    {
        using var v = Browser();
        var since = (long)(await v.WaitAsync(-1, CancellationToken.None))["seq"]!;
        var waiting = v.WaitAsync(since, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        v.Control("volume", 140, null);
        var got = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, (int)got["cmds"]![0]!["v"]!);   // clamped
    }

    [Fact]
    public async Task TheQueuePlaysNextWhenAVideoEnds()
    {
        using var v = Browser();
        await v.WaitAsync(-1, CancellationToken.None);
        v.Play(VideoBrowser.Clean("""{ "id": "first000001" }""")!);
        v.Enqueue(VideoBrowser.Clean("""{ "id": "second00001" }""")!, next: false);
        Assert.Single(v.State()["queue"]!.AsArray());
        v.Report("ended", 100, 100, null, null, null);
        await Task.Delay(100);
        Assert.Equal("second00001", (string)v.State()["item"]!["id"]!);
        Assert.Empty(v.State()["queue"]!.AsArray());
    }

    [Fact]
    public async Task SearchesAskYouTubeOnceAndComeFromTheCacheAfter()
    {
        var asked = 0;
        using var v = Browser(_ => { asked++; return Search; });
        var a = await v.SearchAsync("derby", null, CancellationToken.None);
        var b = await v.SearchAsync("derby", null, CancellationToken.None);
        Assert.Equal(3, a.Items.Count);
        Assert.Same(a, b);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void OnlyWebAndStremioLinksOpen()
    {
        using var v = Browser();
        Assert.Null(v.Open("file:///C:/Windows/System32/calc.exe", false));
        Assert.Null(v.Open("javascript:alert(1)", false));
        Assert.Null(v.Open("stremio:///addon/evil", false));
        // a YouTube link plays in the player window instead of opening the browser
        Assert.Equal("tv", v.Open("https://youtu.be/abcdefghijk", false));
    }

    [Theory]
    [InlineData("/api/videos/search", true)]
    [InlineData("/api/videos/play", true)]
    [InlineData("/api/videos/state", true)]
    [InlineData("/api/videos/tv/wait", false)]
    [InlineData("/api/videos/tv/state", false)]
    [InlineData("/videos/tv", false)]
    public void ThePhoneReachesTheBrowserButNotThePlayerWindowsPaths(string path, bool allowed) =>
        Assert.Equal(allowed, Lan.AllowedOverLan(new PathString(path)));
}
