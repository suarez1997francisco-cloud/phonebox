using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The Videos widget: the phone browses YouTube, YouTube Music and Stremio's public catalogs, and what it picks plays on
/// this computer (the TV on HDMI), never on the phone. The agent does the searching (the phone only gets a short list),
/// and a player window of its own (/videos/tv, local port only) plays YouTube with the official embedded player and takes
/// the phone's play, pause, seek, volume and queue. Stremio titles open in the Stremio app, other sites in the browser.
/// No account or API key: YouTube's own web API (InnerTube) as NewPipe uses it, the channels' public RSS feeds, and
/// Stremio's public catalog add-ons (Cinemeta, Kitsu).
/// </summary>
internal sealed partial class VideoBrowser : IDisposable
{
    private const string YT = "https://www.youtube.com";
    private const string Ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ILogger log;
    private readonly HttpClient http;
    private readonly string dataPath;
    private readonly int port;
    private readonly object gate = new();
    private readonly ConcurrentDictionary<string, (DateTime At, object Value)> cache = new();
    private string clientVersion = "2.20251120.01.00";

    // what the phone sees
    private Data data;
    private JsonObject? item;
    private string state = "stopped";
    private double pos, dur;
    private int volume = 100;
    private bool muted;
    private string message = "";
    private long revision;

    // the player window: a long poll for its commands
    private readonly List<(long Seq, JsonObject Cmd)> commands = [];
    private long seq;
    private TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long tvSeenMs, openedMs;
    private JsonObject? pending;
    private Process? window;
    private int saveQueued;

    private sealed class Data
    {
        public List<JsonObject> History { get; set; } = [];
        public List<JsonObject> Queue { get; set; } = [];
        public List<JsonObject> Following { get; set; } = [];
        public bool Auto { get; set; } = true;
    }

    public VideoBrowser(ILogger<VideoBrowser> log, int port, HttpMessageHandler? handler = null, string? dataPath = null)
    {
        this.log = log;
        this.port = port;
        this.dataPath = dataPath ?? Path.Combine(AppPaths.ConfigDir, "videos.json");
        http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Ua);
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-419,es;q=0.9,en;q=0.5");
        try { data = JsonSerializer.Deserialize<Data>(File.ReadAllText(this.dataPath), Json) ?? new(); } catch { data = new(); }
    }

    public void Dispose() => http.Dispose();

    // ------------------------------------------------------------------ cache

    private async Task<T> Cached<T>(string key, TimeSpan life, Func<Task<T>> load) where T : class
    {
        if (cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < life && c.Value is T hit) return hit;
        var v = await load();
        cache[key] = (DateTime.UtcNow, v);
        if (cache.Count > 300) foreach (var old in cache.OrderBy(x => x.Value.At).Take(100)) cache.TryRemove(old.Key, out _);
        return v;
    }

    // ------------------------------------------------------------------ YouTube

    private async Task<JsonNode?> InnerTube(string endpoint, JsonObject body, CancellationToken ct, string host = YT, string client = "WEB", string? version = null)
    {
        body["context"] = new JsonObject { ["client"] = new JsonObject { ["clientName"] = client, ["clientVersion"] = version ?? clientVersion, ["hl"] = "es-419", ["gl"] = "AR" } };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{host}/youtubei/v1/{endpoint}?prettyPrint=false")
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Add("Origin", host);
        req.Headers.Add("Cookie", "CONSENT=YES+; SOCS=CAI");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Plan B: the results page carries the same data inline (ytInitialData), and the current client version.</summary>
    private async Task<JsonNode?> ResultsPage(string query, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{YT}/results?hl=es-419&gl=AR&search_query={Uri.EscapeDataString(query)}");
        req.Headers.Add("Cookie", "CONSENT=YES+; SOCS=CAI");
        using var res = await http.SendAsync(req, ct);
        var html = await res.Content.ReadAsStringAsync(ct);
        if (ClientVersionRx().Match(html) is { Success: true } v) clientVersion = v.Groups[1].Value;
        const string marker = "var ytInitialData = ";
        var i = html.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) return null;
        i += marker.Length;
        var end = html.IndexOf(";</script>", i, StringComparison.Ordinal);
        return end < 0 ? null : JsonNode.Parse(html[i..end]);
    }

    internal static string Text(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o when o["simpleText"] is { } st => Text(st),
        JsonObject o when o["content"] is { } c => Text(c),
        JsonObject o when o["runs"] is JsonArray runs => string.Concat(runs.Select(r => Text(r?["text"]))),
        _ => "",
    };

    private static JsonNode? Find(JsonNode? n, Func<JsonObject, bool> match, int depth = 0)
    {
        if (n is null || depth > 16) return null;
        if (n is JsonObject o)
        {
            if (match(o)) return o;
            foreach (var kv in o) if (Find(kv.Value, match, depth + 1) is { } r) return r;
        }
        else if (n is JsonArray a) foreach (var x in a) if (Find(x, match, depth + 1) is { } r) return r;
        return null;
    }

    private static JsonObject Video(string id, string title, string channel, string channelId, string length, string views, string when) =>
        new() { ["s"] = "yt", ["id"] = id, ["t"] = title, ["c"] = channel, ["ch"] = channelId, ["d"] = length, ["v"] = views, ["p"] = when };

    private static JsonObject? FromRenderer(JsonObject v)
    {
        var id = Text(v["videoId"]);
        if (id.Length == 0) return null;
        var owner = v["ownerText"] ?? v["longBylineText"] ?? v["shortBylineText"];
        var live = (v["badges"] ?? v["thumbnailOverlays"])?.ToJsonString().Contains("LIVE", StringComparison.Ordinal) == true;
        var length = Text(v["lengthText"]);
        return Video(id, Text(v["title"]), Text(owner),
            Text(owner?["runs"]?[0]?["navigationEndpoint"]?["browseEndpoint"]?["browseId"]),
            length.Length > 0 ? length : live ? "LIVE" : "", Text(v["shortViewCountText"] ?? v["viewCountText"]), Text(v["publishedTimeText"]));
    }

    private static JsonObject? FromLockup(JsonObject l)
    {
        if (Text(l["contentType"]) != "LOCKUP_CONTENT_TYPE_VIDEO" || Text(l["contentId"]) is not { Length: > 0 } id) return null;
        var meta = l["metadata"]?["lockupMetadataViewModel"];
        var rows = (meta?["metadata"]?["contentMetadataViewModel"]?["metadataRows"] as JsonArray ?? [])
            .Select(r => (r?["metadataParts"] as JsonArray ?? []).Select(p => Text(p?["text"])).Where(s => s.Length > 0).ToList()).ToList();
        var rest = rows.Skip(1).SelectMany(x => x).ToList();
        var badge = Find(l["contentImage"], o => o.ContainsKey("thumbnailBadgeViewModel"))?["thumbnailBadgeViewModel"];
        var channel = Find(l, o => Text(o["browseId"]).StartsWith("UC", StringComparison.Ordinal));
        return Video(id, Text(meta?["title"]), rows.FirstOrDefault()?.FirstOrDefault() ?? "", Text(channel?["browseId"]),
            Text(badge?["text"]), rest.ElementAtOrDefault(0) ?? "", rest.ElementAtOrDefault(1) ?? "");
    }

    /// <summary>The videos in a search or "up next" answer (Shorts left out) and the token for the next page.</summary>
    internal static VideoPage Collect(JsonNode? root)
    {
        var items = new List<JsonObject>();
        var seen = new HashSet<string>();
        string? token = null;
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 40) return;
            if (n is JsonArray a) { foreach (var x in a) Walk(x, depth + 1); return; }
            if (n is not JsonObject o) return;
            if (o.ContainsKey("reelShelfRenderer") || o.ContainsKey("shortsLockupViewModel") || o.ContainsKey("reelItemRenderer")) return;
            JsonObject? found = null;
            var isItem = true;
            if (o["videoRenderer"] is JsonObject vr) found = FromRenderer(vr);
            else if (o["compactVideoRenderer"] is JsonObject cr) found = FromRenderer(cr);
            else if (o["lockupViewModel"] is JsonObject lv) found = FromLockup(lv);
            else isItem = false;
            if (isItem)
            {
                if (found is not null && seen.Add(Text(found["id"]))) items.Add(found);
                return;
            }
            if (o["continuationItemRenderer"] is JsonObject cont)
            {
                if (Find(cont, x => x.ContainsKey("continuationCommand"))?["continuationCommand"]?["token"] is { } tk) token = Text(tk);
                return;
            }
            foreach (var kv in o) Walk(kv.Value, depth + 1);
        }
        Walk(root, 0);
        return new VideoPage(items, token);
    }

    internal sealed record VideoPage(List<JsonObject> Items, string? Token);

    public Task<VideoPage> SearchAsync(string query, string? token, CancellationToken ct) =>
        Cached($"s:{query}:{token}", TimeSpan.FromMinutes(10), async () =>
        {
            if (!string.IsNullOrEmpty(token)) return Collect(await InnerTube("search", new JsonObject { ["continuation"] = token }, ct));
            try { return Collect(await InnerTube("search", new JsonObject { ["query"] = query }, ct)); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogDebug("Videos: search API failed ({Error}), reading the results page", e.Message);
                return Collect(await ResultsPage(query, ct));
            }
        });

    public Task<VideoPage> RelatedAsync(string id, CancellationToken ct) =>
        Cached("r:" + id, TimeSpan.FromMinutes(30), async () =>
        {
            var page = Collect(await InnerTube("next", new JsonObject { ["videoId"] = id }, ct));
            page.Items.RemoveAll(x => Text(x["id"]) == id);
            return page with { Token = null };
        });

    /// <summary>YouTube Music songs: the same API with the music client and the "Songs" filter.</summary>
    public Task<VideoPage> MusicAsync(string query, CancellationToken ct) =>
        Cached("m:" + query, TimeSpan.FromMinutes(15), async () =>
        {
            var root = await InnerTube("search", new JsonObject { ["query"] = query, ["params"] = "EgWKAQIIAWoKEAkQBRAKEAMQBA==" }, ct,
                "https://music.youtube.com", "WEB_REMIX", "1.20251119.01.00");
            return new VideoPage(CollectSongs(root), null);
        });

    internal static List<JsonObject> CollectSongs(JsonNode? root)
    {
        var items = new List<JsonObject>();
        var seen = new HashSet<string>();
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 40) return;
            if (n is JsonArray a) { foreach (var x in a) Walk(x, depth + 1); return; }
            if (n is not JsonObject o) return;
            if (o["musicResponsiveListItemRenderer"] is JsonObject m)
            {
                var id = Text(m["playlistItemData"]?["videoId"]);
                if (id.Length == 0) id = Text(Find(m["overlay"], x => x["videoId"] is JsonValue)?["videoId"]);
                var cols = (m["flexColumns"] as JsonArray ?? []).Select(c => Text(c?["musicResponsiveListItemFlexColumnRenderer"]?["text"])).ToList();
                var parts = (cols.ElementAtOrDefault(1) ?? "").Split(" • ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var pics = (m["thumbnail"]?["musicThumbnailRenderer"]?["thumbnail"]?["thumbnails"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var pic = pics.FirstOrDefault(p => (p["width"]?.GetValue<int>() ?? 0) >= 120) ?? pics.LastOrDefault();
                var last = parts.LastOrDefault() ?? "";
                if (id.Length > 0 && seen.Add(id))
                    items.Add(new JsonObject
                    {
                        ["s"] = "ytm", ["id"] = id, ["t"] = cols.FirstOrDefault() ?? "", ["c"] = parts.FirstOrDefault() ?? "",
                        ["al"] = parts.Length > 2 ? parts[1] : "", ["d"] = DurationRx().IsMatch(last) ? last : "", ["img"] = Text(pic?["url"]),
                    });
                return;
            }
            foreach (var kv in o) Walk(kv.Value, depth + 1);
        }
        Walk(root, 0);
        return items;
    }

    /// <summary>A followed channel's latest videos from its public RSS feed (no Shorts).</summary>
    private Task<List<JsonObject>> FeedAsync(string channel, CancellationToken ct) =>
        Cached("f:" + channel, TimeSpan.FromMinutes(20), async () =>
        {
            var xml = await http.GetStringAsync($"{YT}/feeds/videos.xml?channel_id={Uri.EscapeDataString(channel)}", ct);
            return ParseFeed(xml, channel);
        });

    internal static List<JsonObject> ParseFeed(string xml, string channel)
    {
        var name = WebUtility.HtmlDecode(AuthorRx().Match(xml).Groups[1].Value);
        return xml.Split("<entry>").Skip(1).Where(e => !e.Contains("/shorts/", StringComparison.Ordinal)).Take(8).Select(e =>
        {
            var o = Video(VideoIdRx().Match(e).Groups[1].Value, WebUtility.HtmlDecode(TitleRx().Match(e).Groups[1].Value), name, channel, "",
                Views(ViewsRx().Match(e).Groups[1].Value), "");
            o["at"] = PublishedRx().Match(e).Groups[1].Value;
            return o;
        }).Where(o => Text(o["id"]).Length > 0).ToList();
    }

    private static string Views(string n) => long.TryParse(n, out var v) && v > 0
        ? v >= 1_000_000 ? $"{v / 1_000_000.0:0.#} M" : v >= 1000 ? $"{v / 1000} K" : v.ToString() : "";

    public async Task<JsonObject> HomeAsync(CancellationToken ct)
    {
        List<JsonObject> following, history;
        lock (gate) { following = [.. data.Following]; history = [.. data.History]; }
        var feeds = await Task.WhenAll(following.Take(25).Select(async c =>
        {
            try { return await FeedAsync(Text(c["id"]), ct); } catch { return []; }
        }));
        var latest = feeds.SelectMany(f => f).OrderByDescending(x => Text(x["at"])).Take(30).Select(x => x.DeepClone()).ToList();
        bool Unfinished(JsonObject h) => (h["pos"]?.GetValue<double>() ?? 0) is var p && p > 20
            && ((h["dur"]?.GetValue<double>() ?? 0) is var d && (d == 0 || p < d - 30));
        return new JsonObject
        {
            ["resume"] = new JsonArray([.. history.Where(Unfinished).Take(8).Select(x => x.DeepClone())]),
            ["recent"] = new JsonArray([.. history.Take(12).Select(x => x.DeepClone())]),
            ["channels"] = new JsonArray([.. latest]),
            ["following"] = new JsonArray([.. following.Select(x => x.DeepClone())]),
        };
    }

    // ------------------------------------------------------------------ Stremio (public catalog add-ons)

    private static readonly string[] MovieCatalogs = ["top", "imdbRating"];
    private static readonly string[] AnimeCatalogs = ["kitsu-anime-trending", "kitsu-anime-popular", "kitsu-anime-rating", "kitsu-anime-airing"];

    public Task<List<JsonObject>> CatalogAsync(string kind, string? catalog, string? query, int skip, CancellationToken ct)
    {
        var anime = kind == "anime";
        var type = anime ? "anime" : kind == "series" ? "series" : "movie";
        var cat = anime ? (!string.IsNullOrEmpty(query) ? "kitsu-anime-list" : AnimeCatalogs.Contains(catalog) ? catalog! : AnimeCatalogs[0])
            : !string.IsNullOrEmpty(query) ? "top" : MovieCatalogs.Contains(catalog) ? catalog! : "top";
        var extra = string.Join("&", new[] { string.IsNullOrEmpty(query) ? null : "search=" + Uri.EscapeDataString(query), skip > 0 ? "skip=" + skip : null }.Where(x => x is not null));
        var url = $"{(anime ? "https://anime-kitsu.strem.fun" : "https://v3-cinemeta.strem.io")}/catalog/{type}/{cat}{(extra.Length > 0 ? "/" + extra : "")}.json";
        return Cached("c:" + url, TimeSpan.FromHours(1), async () => ParseCatalog(await http.GetStringAsync(url, ct)));
    }

    internal static List<JsonObject> ParseCatalog(string json) =>
        (JsonNode.Parse(json)?["metas"] as JsonArray ?? []).OfType<JsonObject>().Take(40).Select(m => new JsonObject
        {
            ["s"] = "st", ["id"] = Text(m["id"]), ["type"] = Text(m["type"]), ["t"] = Text(m["name"]), ["img"] = Text(m["poster"]),
            ["year"] = Text(m["releaseInfo"]) is { Length: > 0 } r ? r : m["year"]?.ToString() ?? "", ["rating"] = Text(m["imdbRating"]),
        }).Where(m => Text(m["id"]).Length > 0).ToList();

    // ------------------------------------------------------------------ playing on the TV

    private static readonly Regex IdOk = IdRx();

    /// <summary>A video the phone sent, kept to the fields the player and the lists need.</summary>
    internal static JsonObject? Clean(string? json)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(json ?? "") as JsonObject; } catch { return null; }
        if (o is null || !IdOk.IsMatch(Text(o["id"]))) return null;
        string Cut(string k, int n) { var s = Text(o[k]); return s.Length > n ? s[..n] : s; }
        var img = Cut("img", 400);
        return new JsonObject
        {
            ["s"] = Text(o["s"]) == "ytm" ? "ytm" : "yt", ["id"] = Text(o["id"]), ["t"] = Cut("t", 200), ["c"] = Cut("c", 80),
            ["ch"] = Cut("ch", 40), ["d"] = Cut("d", 12),
            ["img"] = ImageHostRx().IsMatch(img) ? img : "",
        };
    }

    private long Now => Environment.TickCount64;
    private bool TvConnected => Now - Interlocked.Read(ref tvSeenMs) < 35_000;

    public JsonObject State()
    {
        lock (gate)
            return new JsonObject
            {
                ["item"] = item?.DeepClone(), ["state"] = state, ["t"] = pos, ["dur"] = dur, ["vol"] = volume, ["mute"] = muted,
                ["msg"] = message, ["tv"] = TvConnected, ["auto"] = data.Auto, ["rev"] = revision,
                ["queue"] = new JsonArray([.. data.Queue.Select(x => x.DeepClone())]),
            };
    }

    private void Changed() { revision++; StateSignal.Poke(); }

    public void Play(JsonObject video)
    {
        lock (gate)
        {
            var id = Text(video["id"]);
            var before = data.History.FirstOrDefault(h => Text(h["id"]) == id);
            double p = before?["pos"]?.GetValue<double>() ?? 0, d = before?["dur"]?.GetValue<double>() ?? 0;
            var from = p > 20 && (d == 0 || p < d - 30) ? Math.Floor(p) : 0;
            var entry = (JsonObject)video.DeepClone();
            entry["pos"] = from;
            entry["dur"] = d;
            data.History.RemoveAll(h => Text(h["id"]) == id);
            data.History.Insert(0, entry);
            if (data.History.Count > 60) data.History.RemoveRange(60, data.History.Count - 60);
            item = (JsonObject)video.DeepClone();
            state = "loading";
            pos = from;
            dur = d;
            message = "";
            ToTv(new JsonObject { ["cmd"] = "load", ["id"] = id, ["from"] = from, ["t"] = Text(video["t"]), ["c"] = Text(video["c"]) });
            Changed();
        }
        Save();
    }

    public void Enqueue(JsonObject video, bool next)
    {
        bool idle;
        lock (gate)
        {
            if (next) data.Queue.Insert(0, video); else data.Queue.Add(video);
            if (data.Queue.Count > 50) data.Queue.RemoveRange(50, data.Queue.Count - 50);
            idle = item is null || state == "stopped";
            Changed();
        }
        Save();
        if (idle) _ = NextAsync();
    }

    public async Task NextAsync()
    {
        JsonObject? next = null;
        string? after = null;
        lock (gate)
        {
            if (data.Queue.Count > 0) { next = data.Queue[0]; data.Queue.RemoveAt(0); }
            else if (data.Auto && item is not null) after = Text(item["id"]);
        }
        if (next is null && after is not null)
        {
            try
            {
                HashSet<string> recent;
                lock (gate) recent = [.. data.History.Take(25).Select(h => Text(h["id"]))];
                next = (await RelatedAsync(after, CancellationToken.None)).Items.FirstOrDefault(x => !recent.Contains(Text(x["id"])) && Text(x["d"]) != "LIVE");
            }
            catch (Exception e) { log.LogDebug("Videos: no related video ({Error})", e.Message); }
        }
        if (next is not null) { Play(next); return; }
        lock (gate) { state = "stopped"; ToTv(new JsonObject { ["cmd"] = "stop" }); Changed(); }
    }

    /// <summary>A button on the phone's remote.</summary>
    public bool Control(string action, double? value, int? index)
    {
        lock (gate)
        {
            switch (action)
            {
                case "pause": ToTv(new JsonObject { ["cmd"] = "pause" }); state = "paused"; break;
                case "play": ToTv(new JsonObject { ["cmd"] = "play" }); state = "playing"; break;
                case "seek": ToTv(new JsonObject { ["cmd"] = "seek", ["s"] = value ?? 0 }); break;
                case "skip": ToTv(new JsonObject { ["cmd"] = "skip", ["s"] = Math.Clamp(value ?? 0, -600, 600) }); break;
                case "volume": volume = (int)Math.Clamp(value ?? volume, 0, 100); ToTv(new JsonObject { ["cmd"] = "volume", ["v"] = volume }); break;
                case "mute": ToTv(new JsonObject { ["cmd"] = "mute" }); break;
                case "next": _ = NextAsync(); return true;
                case "stop": item = null; state = "stopped"; ToTv(new JsonObject { ["cmd"] = "stop" }); break;
                case "close": item = null; state = "stopped"; ToTv(new JsonObject { ["cmd"] = "close" }, open: false); CloseWindow(); break;
                case "auto": data.Auto = !data.Auto; break;
                case "unqueue": if (index is >= 0 && index < data.Queue.Count) data.Queue.RemoveAt(index.Value); break;
                default: return false;
            }
            Changed();
        }
        if (action is "auto" or "unqueue") Save();
        return true;
    }

    public bool Follow(string channel, string name, bool remove)
    {
        if (!ChannelRx().IsMatch(channel)) return false;
        lock (gate)
        {
            data.Following.RemoveAll(c => Text(c["id"]) == channel);
            if (!remove) data.Following.Insert(0, new JsonObject { ["id"] = channel, ["name"] = name.Length > 80 ? name[..80] : name });
        }
        Save();
        return true;
    }

    /// <summary>
    /// "Open on the computer": a YouTube link plays in the player window (unless <paramref name="inBrowser"/>), a Stremio
    /// title opens in the Stremio app, anything else on the web in the default browser. Only http(s) and Stremio detail
    /// links: never a file, a program or another scheme.
    /// </summary>
    public string? Open(string? url, bool inBrowser)
    {
        url = (url ?? "").Trim();
        if (!inBrowser && YouTubeLinkRx().Match(url) is { Success: true } yt)
        {
            Play(new JsonObject { ["s"] = "yt", ["id"] = yt.Groups[1].Value, ["t"] = "YouTube", ["c"] = "" });
            return "tv";
        }
        if (StremioRx().IsMatch(url) || url == "stremio:///") return Launch(url) ? "pc" : null;
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return null;
        return Launch(uri.AbsoluteUri) ? "pc" : null;
    }

    private bool Launch(string url)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
        catch (Exception e) { log.LogWarning("Videos: could not open {Url}: {Error}", url, e.Message); return false; }
    }

    // ------------------------------------------------------------------ the player window

    private void ToTv(JsonObject cmd, bool open = true)
    {
        // called with the gate held
        if (!TvConnected)
        {
            if (!open) return;
            if (Text(cmd["cmd"]) == "load") pending = cmd;
            OpenWindow();
            return;
        }
        commands.Add((++seq, cmd));
        if (commands.Count > 30) commands.RemoveRange(0, commands.Count - 30);
        var s = signal;
        signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        s.TrySetResult();
    }

    /// <summary>The player window's long poll: the commands after <paramref name="since"/> (-1 on its first call).</summary>
    public async Task<JsonObject> WaitAsync(long since, CancellationToken ct)
    {
        Interlocked.Exchange(ref tvSeenMs, Now);
        Task wake;
        lock (gate)
        {
            if (since < 0)
            {
                var first = new JsonArray();
                if (pending is not null) first.Add(pending);
                pending = null;
                Changed();
                return new JsonObject { ["seq"] = seq, ["cmds"] = first };
            }
            if (commands.Any(c => c.Seq > since)) return Batch(since);
            wake = signal.Task;
        }
        try { await Task.WhenAny(wake, Task.Delay(25_000, ct)); } catch (OperationCanceledException) { }
        Interlocked.Exchange(ref tvSeenMs, Now);
        lock (gate) return Batch(since);
    }

    private JsonObject Batch(long since) =>
        new() { ["seq"] = seq, ["cmds"] = new JsonArray([.. commands.Where(c => c.Seq > since).Select(c => c.Cmd.DeepClone())]) };

    /// <summary>What the player window reports about once a second while playing.</summary>
    public void Report(string? reported, double? t, double? duration, int? vol, bool? mute, int? error)
    {
        Interlocked.Exchange(ref tvSeenMs, Now);
        var finished = false;
        lock (gate)
        {
            if (error is { } code)
            {
                var id = item is null ? null : Text(item["id"]);
                if (code is 101 or 150 or 152 or 153 && id is not null)
                {
                    // the uploader does not allow the embedded player: the video opens on YouTube in the browser instead
                    Launch(Text(item!["s"]) == "ytm" ? $"https://music.youtube.com/watch?v={id}" : $"{YT}/watch?v={id}");
                    state = "outside";
                    message = "embed";
                }
                else { state = "error"; message = "error"; }
                Changed();
                return;
            }
            var before = state;
            if (reported is "playing" or "paused" or "loading" or "ended") state = reported;
            pos = t ?? pos;
            if (duration > 0) dur = duration.Value;
            if (vol is { } v) volume = v;
            if (mute is { } m) muted = m;
            message = "";
            if (item is not null && data.History.FirstOrDefault() is { } h && Text(h["id"]) == Text(item["id"]))
            {
                h["pos"] = reported == "ended" ? 0 : pos;
                h["dur"] = dur;
            }
            finished = reported == "ended" && before != "ended";
            Changed();
        }
        if (Interlocked.Increment(ref saveQueued) % 15 == 0 || finished) Save();
        if (finished) _ = NextAsync();
    }

    private void OpenWindow()
    {
        if (Now - openedMs < 15_000) return;
        openedMs = Now;
        state = "opening";
        var url = $"http://127.0.0.1:{port}/videos/tv";
        try
        {
            if (OperatingSystem.IsWindows() && Browser() is { } exe)
            {
                var (x, y) = TvScreen();
                var profile = Path.Combine(AppPaths.LocalDir, "tv-videos");
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                foreach (var a in new[] { $"--user-data-dir={profile}", "--kiosk", $"--app={url}", $"--window-position={x},{y}", "--no-first-run",
                             "--disable-session-crashed-bubble", "--noerrdialogs", "--autoplay-policy=no-user-gesture-required" })
                    psi.ArgumentList.Add(a);
                window = Process.Start(psi);
            }
            else Launch(url);
        }
        catch (Exception e) { log.LogWarning("Videos: could not open the player window: {Error}", e.Message); }
    }

    private void CloseWindow()
    {
        try { if (window is { HasExited: false }) window.Kill(entireProcessTree: true); } catch { }
        window = null;
        Interlocked.Exchange(ref tvSeenMs, 0);
    }

    private static string? Browser()
    {
        string Env(string v) => Environment.GetEnvironmentVariable(v) ?? "";
        return new[]
        {
            Path.Combine(Env("ProgramFiles"), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Env("ProgramFiles(x86)"), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Env("LOCALAPPDATA"), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Env("ProgramFiles(x86)"), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Env("ProgramFiles"), @"Microsoft\Edge\Application\msedge.exe"),
        }.FirstOrDefault(File.Exists);
    }

    /// <summary>The top-left corner of the screen that is not the main one (the TV), or of the main one.</summary>
    private static (int X, int Y) TvScreen()
    {
#if WINDOWS
        var screens = System.Windows.Forms.Screen.AllScreens;
        var tv = screens.FirstOrDefault(s => !s.Primary) ?? screens.FirstOrDefault();
        if (tv is not null) return (tv.Bounds.X, tv.Bounds.Y);
#endif
        return (0, 0);
    }

    private void Save()
    {
        string json;
        lock (gate) json = JsonSerializer.Serialize(data, Json);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
            var tmp = dataPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, dataPath, overwrite: true);
        }
        catch (Exception e) { log.LogDebug("Videos: could not save {Path}: {Error}", dataPath, e.Message); }
    }

    [GeneratedRegex("\"INNERTUBE_CLIENT_VERSION\":\"([^\"]+)\"")] private static partial Regex ClientVersionRx();
    [GeneratedRegex(@"^\d+:\d+")] private static partial Regex DurationRx();
    [GeneratedRegex(@"<author>\s*<name>([^<]*)</name>")] private static partial Regex AuthorRx();
    [GeneratedRegex(@"<yt:videoId>([^<]+)")] private static partial Regex VideoIdRx();
    [GeneratedRegex(@"<title>([^<]*)")] private static partial Regex TitleRx();
    [GeneratedRegex(@"views=""(\d+)""")] private static partial Regex ViewsRx();
    [GeneratedRegex(@"<published>([^<]+)")] private static partial Regex PublishedRx();
    [GeneratedRegex(@"^[\w-]{6,20}$")] private static partial Regex IdRx();
    [GeneratedRegex(@"^UC[\w-]{10,40}$")] private static partial Regex ChannelRx();
    [GeneratedRegex(@"^https://[\w.-]+\.(googleusercontent|ytimg|ggpht)\.com/")] private static partial Regex ImageHostRx();
    [GeneratedRegex(@"^(?:https?://)?(?:www\.|m\.|music\.)?(?:youtube\.com/(?:watch\?(?:.*&)?v=|shorts/|live/)|youtu\.be/)([\w-]{11})")] private static partial Regex YouTubeLinkRx();
    [GeneratedRegex(@"^stremio:///detail/(movie|series|anime)/[\w:.-]{1,40}$")] private static partial Regex StremioRx();
}
