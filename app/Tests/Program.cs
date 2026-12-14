// Engine checks.   dotnet run --project app/Tests               offline
//                  dotnet run --project app/Tests -- --live DIR   two real songs into DIR
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaylistDownloader.Engine;

var none = CancellationToken.None;
var ffmpeg = Common.FindTool("ffmpeg");
int passed = 0, failed = 0, skipped = 0;

if (args is ["--live", var liveFolder]) return await Live(liveFolder);

async Task Test(string name, Func<string, Task> body, bool needsFfmpeg = false)
{
    if (needsFfmpeg && ffmpeg == null) { skipped++; Console.WriteLine($"skip  {name} (needs FFmpeg)"); return; }
    var dir = Directory.CreateTempSubdirectory("pldl_test_").FullName;
    try { await body(dir); passed++; Console.WriteLine($"ok    {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}: {e.Message}"); }
    finally
    {
        try { Directory.Delete(dir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

static void Check(bool condition, string what) { if (!condition) throw new Exception(what); }

static async Task Fails(Func<Task> action, string contains)
{
    try { await action(); }
    catch (Exception e) when (e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)) { return; }
    throw new Exception($"expected an error mentioning '{contains}'");
}

static Track Song(string uri = "spotify:track:synthetic", string title = "Title", int ms = 0) =>
    new() { uri = uri, title = title, artists = ["Artist"], album = "Album", year = 2026, track_no = 3, ms = ms };

async Task<string> Tone(string dir, string name, double seconds = 2, bool faststart = false)
{
    var path = Path.Combine(dir, name);
    List<string> a = ["-loglevel", "error", "-f", "lavfi", "-i", $"sine=duration={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}:sample_rate=44100", "-ac", "2"];
    if (faststart) a.AddRange(["-movflags", "+faststart"]);
    a.Add(path);
    var (code, _, error) = await Common.Run(ffmpeg!, a, none);
    Check(code == 0, error);
    return path;
}

async Task<bool> Decodes(string path)
{
    var (code, _, error) = await Common.Run(ffmpeg!, ["-v", "error", "-i", path, "-f", "null", "-"], none);
    return code == 0 && error.Trim().Length == 0;
}

await Test("helpers do not get the user's PATH", async dir =>
{
    var before = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", dir + ";" + before);
    try
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var (_, seen, _) = await Common.Run(cmd, ["/d", "/c", "echo %PATH%"], CancellationToken.None);
        if (seen.Contains(dir, StringComparison.OrdinalIgnoreCase)) throw new Exception("helper saw " + dir);
    }
    finally { Environment.SetEnvironmentVariable("PATH", before); }
});

await Test("playlist links", _ =>
{
    var id = new string('a', 22);
    foreach (var good in new[] { id, "spotify:playlist:" + id, $"https://open.spotify.com/playlist/{id}?si=x" })
        Check(Spotify.PlaylistId(good) == id, good);
    foreach (var bad in new[] { id + "b", $"https://example.org/playlist/{id}", $"https://open.spotify.com/album/{id}" })
        Check(Spotify.PlaylistId(bad) == null, bad);
    return Task.CompletedTask;
});

await Test("safe file names", _ =>
{
    Check(Common.SafeName("a/b:c?") == "a_b_c_", "forbidden characters");
    Check(Common.SafeName("CON") == "_CON", "reserved name");
    Check(Common.SafeName(string.Concat(Enumerable.Repeat("\U0001F600", 150))).Length <= 150, "length limit");
    Check(Common.SafeName(" . ") == "untitled", "empty");
    return Task.CompletedTask;
});

await Test("duplicate names get their own files", dir =>
{
    var d = new Downloader(dir, new Quiet());
    var names = Enumerable.Range(0, 4).Select(_ => d.ClaimName(Song(), new string('a', 11))).ToHashSet();
    Check(names.Count == 4, "names collided");
    return Task.CompletedTask;
});

await Test("broken resume log rows are ignored", dir =>
{
    File.WriteAllText(Path.Combine(dir, "song.m4a"), "");
    var log = Path.Combine(dir, "_done.jsonl");
    File.WriteAllText(log, "null\n[]\n{}\n{\"file\":1,\"uri\":\"x\"}\n{\"file\":\"../o.m4a\",\"uri\":\"x\"}\n{");
    Check(new Downloader(dir, new Quiet()).Done.Count == 0, "bad rows accepted");
    Check(File.ReadAllText(log).EndsWith('\n'), "log not terminated");
    return Task.CompletedTask;
});

await Test("tags survive and audio still plays", async dir =>
{
    foreach (var faststart in new[] { false, true })
    {
        var file = await Tone(dir, $"t{faststart}.m4a", faststart: faststart);
        var cover = Path.Combine(dir, "c.jpg");
        await Common.Run(ffmpeg!, ["-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=red:s=64x64", "-frames:v", "1", cover], none);
        var track = Song(title: "Beyoncé — 日本");
        Check(Mp4Tags.Write(file, track, File.ReadAllBytes(cover), "Jazz", "List"), "nothing written");
        var tags = Mp4Tags.Load(file);
        Check(tags.Text("©nam") == track.title && tags.SpotifyUri == track.uri, "tags lost");
        Check(tags.Cover!.Length == new FileInfo(cover).Length && tags.Seconds > 1.9, "cover or length");
        Check(await Decodes(file), "audio broken after tagging");
        Check(!Mp4Tags.Write(file, track, File.ReadAllBytes(cover), "Jazz", "List"), "second write changed the file");
    }
}, needsFfmpeg: true);

await Test("renamed songs are recognised after a crash", async dir =>
{
    var file = await Tone(dir, "renamed (2).m4a");
    Mp4Tags.Write(file, Song());
    var d = new Downloader(dir, new Quiet());
    await d.ScanExisting([Song()], none);
    Check(d.AlreadyHave(Song()), "not found");
}, needsFfmpeg: true);

await Test("another song's file is not taken", async dir =>
{
    await Tone(dir, "Art - istTitle.m4a");
    var d = new Downloader(dir, new Quiet());
    Check((await d.ScanExisting([Song()], none)).Count == 0, "wrong match");
}, needsFfmpeg: true);

await Test("a replaced file is not treated as done", async dir =>
{
    var file = await Tone(dir, "Artist - Title.m4a");
    Mp4Tags.Write(file, Song("spotify:track:other", "Other"));
    File.WriteAllText(Path.Combine(dir, "_done.jsonl"), $"{{\"uri\":\"{Song().uri}\",\"file\":\"Artist - Title.m4a\"}}\n");
    Check(!new Downloader(dir, new Quiet()).AlreadyHave(Song()), "accepted a mismatched file");
}, needsFfmpeg: true);

await Test("download saves, tags and resumes", async dir =>
{
    var source = await Tone(Directory.CreateTempSubdirectory("pldl_src_").FullName, "src.m4a");
    var tracks = new List<Track> { Song("spotify:track:one", "One", 2000), Song("spotify:track:two", "Two", 2000) };
    var fake = new FakeDownloader(dir, new Quiet(), source);
    var summary = await fake.All(tracks, 2, none);
    Check(summary is { Saved: 2, Failed: 0 }, $"{summary}");
    Check(File.Exists(Path.Combine(dir, "Artist - One.m4a")), "file name");
    Check(!Directory.GetDirectories(dir, "_part_*").Any(), "temporary folder left");
    Check((await new FakeDownloader(dir, new Quiet(), source).All(tracks, 2, none)).Saved == 0, "downloaded twice");
    File.Delete(source);
}, needsFfmpeg: true);

await Test("best search result wins", async dir =>
{
    var d = new Downloader(dir, new Quiet())
    {
        Search = (_, _) => Task.FromResult(new List<Hit>
        {
            new("wrong", "Title (live)", [], 123), new("right", "Title", ["Artist"], 124),
        }),
    };
    var (video, lengthOk, uncertain) = await d.Match(Song(ms: 123000), none);
    Check(video == "right" && lengthOk && !uncertain, video);
});

await Test("search result parsing", _ =>
{
    var json = JsonNode.Parse("""
    {"a":[{"musicResponsiveListItemRenderer":{"playlistItemData":{"videoId":"abcdefghijk"},"flexColumns":[
     {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"Name"}]}}},
     {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"A"},{"text":" & "},{"text":"B"},{"text":" • "},{"text":"Album"},{"text":" • "},{"text":"3:05"}]}}}]}}]}
    """);
    var hit = YtMusic.Parse(json, 5).Single();
    Check(hit.Title == "Name" && hit.Artists.SequenceEqual(["A", "B"]) && hit.Seconds == 185, $"{hit}");
    return Task.CompletedTask;
});

await Test("only YouTube and Google cookies are kept", _ =>
{
    var rows = new[] { ".youtube.com", "exampleyoutube.com", "google.com", "other.example" }
        .Select(h => $"{h}\tTRUE\t/\tTRUE\t0\tLOGIN_INFO\tdummy");
    var kept = Downloader.FilterCookies(string.Join("\n", rows)).Split('\n').Select(l => l.Split('\t')[0]).ToList();
    Check(kept.SequenceEqual([".youtube.com", "google.com"]), string.Join(",", kept));
    return Task.CompletedTask;
});

static HttpResponseMessage Reply(HttpStatusCode code, string body = "", string? retryAfter = null)
{
    var r = new HttpResponseMessage(code) { Content = new StringContent(body) };
    if (retryAfter != null) r.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
    return r;
}

await Test("Spotify rate limit: waits, then gives up", async _ =>
{
    var waits = new List<double>();
    var sp = new FakeSpotify(new Canned(_ => Reply(HttpStatusCode.TooManyRequests, retryAfter: "999")));
    sp.Delay = (t, _) => { waits.Add(t.TotalSeconds); return Task.CompletedTask; };
    await Fails(() => sp.Query("x", [], none), "429");
    Check(waits.Count == 4 && waits.All(w => w == 60), string.Join(",", waits));
});

await Test("incomplete playlist is refused", async _ =>
{
    var sp = new FakeSpotify(new Canned(url => Reply(HttpStatusCode.OK, url.Contains("Metadata")
        ? """{"data":{"playlistV2":{"content":{"totalCount":2}}}}"""
        : url.Contains("offset%22%3A0")
            ? """{"data":{"playlistV2":{"content":{"items":[{"itemV2":{"data":{"name":"a"}}}]}}}}"""
            : """{"data":{"playlistV2":{"content":{"items":[]}}}}""")));
    sp.Delay = (_, _) => Task.CompletedTask;
    await Fails(() => sp.Tracks(none, readPage: false), "Incomplete playlist");
});

await Test("missing track fields are tolerated", async _ =>
{
    var sp = new FakeSpotify(new Canned(url => Reply(HttpStatusCode.OK, url.Contains("Metadata")
        ? """{"data":{"playlistV2":{"content":{"totalCount":1}}}}"""
        : """{"data":{"playlistV2":{"content":{"items":[{"itemV2":{"data":{"name":"Title","artists":{"items":[{},{"profile":null}]},"trackDuration":{"totalMilliseconds":null}}}}]}}}}""")));
    var (_, tracks) = await sp.Tracks(none, readPage: false);
    Check(tracks.Count == 1 && tracks[0].artists.Count == 0 && tracks[0].ms == 0, "parse");
});

await Test("a failed track list save keeps the old one", dir =>
{
    var list = Path.Combine(dir, "_tracks.json");
    File.WriteAllText(list, "[]");
    Directory.CreateDirectory(Path.Combine(dir, "_playlist.json"));  // makes the second write fail
    try { Spotify.SaveTrackList(dir, "demo", new PlaylistInfo { name = "Demo" }, [Song()]); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    Check(File.ReadAllText(list) == "[]", "old list lost");
    return Task.CompletedTask;
});

await Test("genre cache", dir =>
{
    File.WriteAllText(Path.Combine(dir, "_genres.json"), "[]");
    var g = new Genres(dir);
    Check(g.Cache.Count == 0, "bad cache accepted");
    g.Put("x", "Jazz");
    Check(new Genres(dir).Cache["x"] == "Jazz", "not saved");
    return Task.CompletedTask;
});

await Test("playlist file includes songs in subfolders", async dir =>
{
    Directory.CreateDirectory(Path.Combine(dir, "MP3"));
    await Tone(dir, "MP3/Artist - Title.mp3");
    await Library.WritePlaylistFiles(dir, new PlaylistInfo { name = "Demo" }, [Song()], [], new Quiet(), art: "none");
    Check(File.ReadAllText(Path.Combine(dir, "Demo.m3u8")).Contains("MP3/Artist - Title.mp3"), "missing");
}, needsFfmpeg: true);

await Test("folder lock", dir =>
{
    using var first = Common.FolderLock(dir);
    try { using var second = Common.FolderLock(dir); throw new Exception("locked twice"); }
    catch (AppError) { }
    return Task.CompletedTask;
});

await Test("stopping kills the helper program", async _ =>
{
    using var stop = new CancellationTokenSource(500);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    try { await Common.Run(Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "30", "127.0.0.1"], stop.Token); }
    catch (OperationCanceledException) { }
    Check(watch.Elapsed.TotalSeconds < 10, "still running");
});

Task<Summary> ConvertIn(string dir, ConvertOptions? o = null) => Converter.Run(dir, o ?? new ConvertOptions(), new Quiet(), none);

await Test("every format converts", async dir =>
{
    Mp4Tags.Write(await Tone(dir, "song.m4a"), Song());
    foreach (var (name, format) in Converter.Formats)
    {
        await ConvertIn(dir, new ConvertOptions(name, Normalize: name is "flac" or "mp3"));
        var output = Path.Combine(dir, name.ToUpperInvariant(), "song" + format.Ext);
        Check(File.Exists(output) && await Decodes(output), name);
    }
}, needsFfmpeg: true);

await Test("conversion refuses a bad source or folder", async dir =>
{
    await Fails(() => ConvertIn(dir), "No M4A");
    var file = Path.Combine(dir, "song.m4a");
    File.WriteAllText(file, "broken");
    await Fails(() => ConvertIn(dir, new ConvertOptions("aac", Out: dir, Overwrite: true)), "different");
    await Fails(() => ConvertIn(dir), "failed");
    Check(File.ReadAllText(file) == "broken", "source changed");
}, needsFfmpeg: true);

await Test("a damaged song is reported", async dir =>
{
    var file = await Tone(dir, "song.m4a", 10, faststart: true);
    var bytes = File.ReadAllBytes(file);
    File.WriteAllBytes(file, bytes[..(bytes.Length / 2)]);
    await Fails(() => ConvertIn(dir), "failed");
    Check(!File.Exists(Path.Combine(dir, "MP3", "song.mp3")), "half a song saved");
}, needsFfmpeg: true);

await Test("your own playlist edits are kept", async dir =>
{
    await Tone(dir, "#Artist - Title.m4a");
    var list = Path.Combine(dir, "Demo.m3u8");
    File.WriteAllText(list, "#EXTM3U\n./#Artist - Title.m4a\n");
    var target = Path.Combine(dir, "MP3", "Demo.m3u8");
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllText(target, "unrelated");
    await Fails(() => ConvertIn(dir), "untouched");
    Check(File.ReadAllText(target) == "unrelated", "overwritten");
    await ConvertIn(dir, new ConvertOptions(Overwrite: true));
    Check(File.ReadAllText(target).Contains("./#Artist - Title.mp3"), "entry not renamed");
    File.WriteAllText(list, "#EXTM3U\n#PLAYLIST:Changed\n./#Artist - Title.m4a\n");
    await ConvertIn(dir);
    Check(File.ReadAllText(target).Contains("Changed"), "own export not updated");
    File.WriteAllText(target, "user edits");
    await Fails(() => ConvertIn(dir), "untouched");
}, needsFfmpeg: true);

await Test("leftovers of a stopped conversion are removed", async dir =>
{
    await Tone(dir, "song.m4a");
    var stale = Directory.CreateDirectory(Path.Combine(dir, "MP3", "_part_stale")).FullName;
    File.WriteAllText(Path.Combine(stale, "_part_audio.mp3"), "half");
    var mine = Directory.CreateDirectory(Path.Combine(dir, "MP3", "_part_mine")).FullName;
    File.WriteAllText(Path.Combine(mine, "keep.txt"), "user file");
    await ConvertIn(dir);
    Check(!Directory.Exists(stale) && File.Exists(Path.Combine(mine, "keep.txt")), "cleanup");
}, needsFfmpeg: true);

Console.WriteLine($"\n{passed} passed, {failed} failed, {skipped} skipped");
return failed == 0 ? 0 : 1;

// Today's Top Hits, a public Spotify editorial playlist; only its first two songs are fetched.
async Task<int> Live(string folder)
{
    const string id = "37i9dQZF1DXcBWIGoYBM5M";
    var report = new Loud();
    var (info, tracks) = await new Spotify(id, report).Tracks(none);
    Spotify.SaveTrackList(folder, id, info, tracks);
    var summary = await new Downloader(folder, report).All(tracks.Take(2).ToList(), 2, none);
    await Tagger.Run(folder, new TagOptions(), report, none);
    await Converter.Run(folder, new ConvertOptions(), report, none);
    Console.WriteLine($"\nplaylist entries {tracks.Count}, saved {summary.Saved}, failed {summary.Failed}");
    foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        Console.WriteLine($"{new FileInfo(f).Length,10}  {Path.GetRelativePath(folder, f)}");
    foreach (var f in Directory.GetFiles(folder, "*.m4a"))
    {
        var tags = Mp4Tags.Load(f);
        Console.WriteLine($"{tags.Text("©ART")} - {tags.Text("©nam")}: {tags.Seconds:0} s, cover {tags.Cover?.Length ?? 0} bytes, plays {await Decodes(f)}");
    }
    return summary is { Saved: 2, Failed: 0 } ? 0 : 1;
}

sealed class Quiet : IReporter
{
    public void Log(string line, Level level = Level.Plain) { }
    public void Progress(string what, int done, int total, string detail = "") { }
}

sealed class Loud : IReporter
{
    public void Log(string line, Level level = Level.Plain) => Console.WriteLine(line);
    public void Progress(string what, int done, int total, string detail = "") { }
}

sealed class Canned(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) =>
        Task.FromResult(reply(request.RequestUri!.AbsoluteUri));
}

sealed class FakeSpotify(HttpMessageHandler handler) : Spotify(new string('a', 22), new Quiet(), new HttpClient(handler))
{
    protected override Task<string> Token(CancellationToken stop) => Task.FromResult("test");
}

/// <summary>Downloads nothing: every song is a copy of one test tone.</summary>
sealed class FakeDownloader : Downloader
{
    private readonly string _source;

    public FakeDownloader(string folder, IReporter report, string source) : base(folder, report)
    {
        _source = source;
        Search = (query, _) => Task.FromResult(new List<Hit> { new("abcdefghijk", query.Split(' ')[0], ["Artist"], 2) });
    }

    protected override Task Fetch(string videoId, string work, string part, CancellationToken stop)
    {
        File.Copy(_source, part);
        return Task.CompletedTask;
    }
}
