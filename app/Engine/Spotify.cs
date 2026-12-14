using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PlaylistDownloader.Engine;

/// <summary>Reads a public playlist through Spotify's web player API.</summary>
public partial class Spotify
{
    private const string Agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
    private const string Api = "https://api-partner.spotify.com/pathfinder/v1/query";
    // Used only if they can't be read from the live web player.
    private const string FallbackSecret = ",7/*F(\"rLJ2oxaKL^f+E1xvP@N";
    private const int FallbackSecretVersion = 61;
    private const string FallbackHash = "86dde7b9d9356e2369414647cf6950cfed96e778e129cfdfc99aea6c1613b3b0";

    private readonly string _id;
    private readonly HttpClient _http;
    private readonly IReporter _report;
    private readonly Dictionary<string, string> _hashes = [];
    private (string Secret, int Version) _secret = (FallbackSecret, FallbackSecretVersion);
    private string _clientVersion = "1.3.2.52.g20a9e685";
    private long? _serverTime;
    private string? _token;
    private long _expires;

    /// <summary>Tests replace this so retries don't really wait.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

    public Spotify(string playlistId, IReporter report, HttpClient? http = null)
    {
        _id = playlistId;
        _report = report;
        _http = http ?? Common.NewClient(Agent);
    }

    [GeneratedRegex(@"^(?:spotify:playlist:)?([A-Za-z0-9]{22})$")] private static partial Regex BareId();
    [GeneratedRegex(@"^https?://open\.spotify\.com/(?:intl-[a-z-]+/)?(?:embed/)?playlist/([A-Za-z0-9]{22})/?(?:[?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LinkId();

    public static string? PlaylistId(string value)
    {
        value = value.Trim();
        var m = BareId().Match(value);
        if (!m.Success) m = LinkId().Match(value);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string Totp(string secret, long seconds)
    {
        var key = Encoding.UTF8.GetBytes(string.Concat(secret.Select((c, i) => ((int)c ^ (i % 33 + 9)).ToString())));
        var counter = BitConverter.GetBytes(seconds / 30);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var mac = HMACSHA1.HashData(key, counter);
        var off = mac[^1] & 0x0F;
        var code = ((mac[off] & 0x7F) << 24) | (mac[off + 1] << 16) | (mac[off + 2] << 8) | mac[off + 3];
        return (code % 1000000).ToString("D6");
    }

    private async Task ReadPlayerPage(CancellationToken stop)
    {
        var page = await _http.GetStringAsync($"https://open.spotify.com/playlist/{_id}", stop);
        var cfg = Regex.Match(page, @"<script[^>]*id=['""]appServerConfig['""][^>]*>([A-Za-z0-9+/=\s]+)</script>");
        if (cfg.Success)
        {
            var data = JsonNode.Parse(Convert.FromBase64String(cfg.Groups[1].Value.Trim()));
            _serverTime = data?["serverTime"]?.GetValue<long>();
            _clientVersion = data?["clientVersion"]?.GetValue<string>() ?? _clientVersion;
        }
        var src = Regex.Match(page, @"src=['""](https://open\.spotifycdn\.com/cdn/build/web-player/web-player\.[a-f0-9]+\.js)['""]");
        if (!src.Success) return;
        var js = await _http.GetStringAsync(src.Groups[1].Value, stop);
        var best = Regex.Matches(js, @"\{secret:\s*(['""])((?:\\.|(?!\1)[^\\])*)\1\s*,\s*version:\s*(\d+)\s*\}")
            .MaxBy(m => int.Parse(m.Groups[3].Value));
        if (best != null) _secret = (Regex.Replace(best.Groups[2].Value, @"\\(.)", "$1"), int.Parse(best.Groups[3].Value));
        foreach (var op in new[] { "fetchPlaylistContents", "fetchPlaylistMetadata" })
        {
            var h = Regex.Match(js, $@"""{op}""\s*,\s*""query""\s*,\s*""([a-f0-9]{{64}})""");
            if (h.Success) _hashes[op] = h.Groups[1].Value;
        }
    }

    protected virtual async Task<string> Token(CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_token != null && now < _expires - 60000) return _token;
        var url = "https://open.spotify.com/api/token?reason=init&productType=web_player"
            + $"&totp={Totp(_secret.Secret, now / 1000)}"
            + $"&totpServer={(_serverTime is long t ? Totp(_secret.Secret, t) : "unavailable")}"
            + $"&totpVer={_secret.Version}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("app-platform", "WebPlayer");
        request.Headers.TryAddWithoutValidation("spotify-app-version", _clientVersion);
        request.Headers.TryAddWithoutValidation("Referer", $"https://open.spotify.com/playlist/{_id}");
        using var response = await _http.SendAsync(request, stop);
        if (!response.IsSuccessStatusCode)
            throw new AppError($"Spotify refused the guest token (HTTP {(int)response.StatusCode}). Try again later.");
        var data = JsonNode.Parse(await response.Content.ReadAsStringAsync(stop))!;
        _token = data["accessToken"]!.GetValue<string>();
        _expires = data["accessTokenExpirationTimestampMs"]?.GetValue<long>() ?? now + 3600000;
        return _token;
    }

    public async Task<JsonNode> Query(string op, JsonObject variables, CancellationToken stop = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var extensions = new JsonObject
            {
                ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = _hashes.GetValueOrDefault(op, FallbackHash) },
            };
            var url = $"{Api}?operationName={op}&variables={Uri.EscapeDataString(variables.ToJsonString())}"
                + $"&extensions={Uri.EscapeDataString(extensions.ToJsonString())}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + await Token(stop));
            request.Headers.TryAddWithoutValidation("app-platform", "WebPlayer");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await _http.SendAsync(request, stop);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(stop))?["data"]?["playlistV2"]
                    ?? throw new AppError("Playlist not found or private.");
            if (status == 401) _token = null;
            var wait = response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.First(), out var s)
                ? s : 1 << attempt;
            if (attempt >= 4) throw new AppError($"Spotify didn't answer (HTTP {status}). Try again later.");
            var delay = Math.Clamp(wait, 1, 60);
            _report.Log($"Spotify HTTP {status}. Retrying in {delay} s ({attempt + 2}/5).", Level.Warn);
            await Delay(TimeSpan.FromSeconds(delay), stop);
        }
    }

    private static JsonObject Map(JsonNode? node) => node as JsonObject ?? [];
    private static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>() ?? [];
    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    private static int? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue(out int n) ? n : null;
    private static List<string> ArtistNames(JsonObject record) =>
        Objects(Map(record["artists"])["items"]).Select(a => Text(Map(a["profile"])["name"]))
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
    private static string? Widest(JsonNode? sources) =>
        Text(Objects(sources).OrderByDescending(c => Number(c["width"]) ?? 0).FirstOrDefault()?["url"]);

    public async Task<(PlaylistInfo Info, List<Track> Tracks)> Tracks(CancellationToken stop = default, bool readPage = true)
    {
        if (readPage) await ReadPlayerPage(stop);
        var uri = $"spotify:playlist:{_id}";
        var meta = Map(await Query("fetchPlaylistMetadata", new JsonObject
        {
            ["uri"] = uri, ["offset"] = 0, ["limit"] = 25, ["enableWatchFeedEntrypoint"] = false,
        }, stop));
        if (!meta.ContainsKey("content")) throw new AppError("Playlist not found. It may be private, deleted or mistyped.");
        var total = Number(Map(meta["content"])["totalCount"]);
        if (total is not >= 0) throw new AppError("Spotify did not return a valid track count. Try again.");
        var images = Objects(Map(meta["images"])["items"]).SelectMany(i => Objects(i["sources"]));
        var info = new PlaylistInfo
        {
            id = _id,
            name = string.IsNullOrEmpty(Text(meta["name"])) ? _id : Text(meta["name"]),
            description = Text(meta["description"]) ?? "",
            image = Text(images.OrderByDescending(c => Number(c["width"]) ?? 0).FirstOrDefault()?["url"]),
            total = total.Value,
        };
        var tracks = new List<Track>();
        for (var offset = 0; offset < total;)
        {
            JsonArray? items = null;
            for (var attempt = 0; attempt < 3 && items is not { Count: > 0 }; attempt++)
            {
                if (attempt > 0) await Delay(TimeSpan.FromSeconds(attempt), stop);
                var page = await Query("fetchPlaylistContents", new JsonObject
                {
                    ["uri"] = uri, ["offset"] = offset, ["limit"] = Math.Min(50, total.Value - offset),
                    ["includeEpisodeContentRatingsV2"] = false,
                }, stop);
                items = Map(Map(page)["content"])["items"] as JsonArray;
            }
            if (items is not { Count: > 0 })
                throw new AppError($"Incomplete playlist ({offset}/{total}). Previous files unchanged. Try again.");
            foreach (var item in items)
            {
                var d = Map(Map(Map(item)["itemV2"])["data"]);
                var title = Text(d["name"]);
                if (string.IsNullOrWhiteSpace(title)) continue;
                var album = Map(d["albumOfTrack"]);
                var date = Text(Map(album["date"])["isoString"]) ?? "";
                var ms = Number(Map(d["trackDuration"] ?? d["duration"])["totalMilliseconds"]);
                tracks.Add(new Track
                {
                    uri = Text(d["uri"]) ?? $"{title}|{offset}|{tracks.Count}",
                    title = title,
                    artists = ArtistNames(d),
                    album = Text(album["name"]) ?? "",
                    album_artists = ArtistNames(album),
                    year = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : null,
                    track_no = Number(d["trackNumber"]),
                    disc_no = Number(d["discNumber"]),
                    @explicit = Text(Map(d["contentRating"])["label"]) == "EXPLICIT",
                    cover = Widest(Map(album["coverArt"])["sources"]),
                    ms = ms > 0 ? ms.Value : 0,
                });
            }
            offset += items.Count;
            _report.Progress("Reading the playlist", Math.Min(offset, total.Value), total.Value);
        }
        if (total > 0 && tracks.Count == 0) throw new AppError("No readable songs returned. Previous files unchanged.");
        if (total != tracks.Count) _report.Log($"Warning: skipped {total - tracks.Count} unavailable playlist entries.", Level.Warn);
        return (info, tracks);
    }

    /// <summary>Saves _tracks.json and _playlist.json.</summary>
    public static void SaveTrackList(string folder, string playlistId, PlaylistInfo info, List<Track> tracks)
    {
        if (Common.IsLink(folder)) throw new AppError("Choose a playlist folder that is not a link.");
        Directory.CreateDirectory(folder);
        var metadata = Path.Combine(folder, "_playlist.json");
        if (File.Exists(metadata))
        {
            PlaylistInfo previous;
            try { previous = JsonSerializer.Deserialize<PlaylistInfo>(File.ReadAllBytes(metadata))!; }
            catch (Exception e) when (e is IOException or JsonException)
            {
                throw new AppError($"Cannot read _playlist.json ({e.Message}). Restore a backup or choose another folder.");
            }
            if (previous.id != null && previous.id != playlistId)
                throw new AppError("A different playlist uses this folder. Choose another output folder.");
        }
        var target = Path.Combine(folder, "_tracks.json");
        var old = File.Exists(target) ? File.ReadAllBytes(target) : null;
        var data = JsonSerializer.SerializeToUtf8Bytes(tracks, Common.Json);
        info.tracks_sha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        var marker = Path.Combine(folder, "_playlist.pending");
        var owner = Encoding.UTF8.GetBytes(playlistId);
        if (File.Exists(marker) && !File.ReadAllBytes(marker).SequenceEqual(owner))
            throw new AppError("Another playlist update owns this folder. Choose a different folder.");
        Common.AtomicWrite(marker, owner);
        try
        {
            Common.AtomicWrite(target, data);
            Common.AtomicWrite(metadata, JsonSerializer.SerializeToUtf8Bytes(info, Common.Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (old == null) File.Delete(target);
            else if (!File.Exists(target) || !File.ReadAllBytes(target).SequenceEqual(old)) Common.AtomicWrite(target, old);
            File.Delete(marker);
            throw;
        }
        File.Delete(marker);
    }
}
