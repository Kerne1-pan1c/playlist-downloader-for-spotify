using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PlaylistDownloader.Engine;

public sealed record TagOptions(string Cover = "spotify", string CoverSize = "1200", string PlaylistArt = "spotify",
                                bool Genres = false, bool Keep = false, bool M3u = true);

public abstract class DiskCache
{
    private readonly string _file;
    private readonly object _lock = new();
    public Dictionary<string, string?> Cache { get; private set; } = [];
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _last = DateTime.MinValue;

    protected DiskCache(string file)
    {
        _file = file;
        try { Cache = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllBytes(file)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException) { }
    }

    public void Put(string key, string? value)
    {
        lock (_lock)
        {
            Cache[key] = value;
            Common.AtomicWrite(_file, JsonSerializer.SerializeToUtf8Bytes(Cache, Common.Json));
        }
    }

    /// <summary>One MusicBrainz search, at most one a second. Null on failure.</summary>
    protected static async Task<JsonNode?> MusicBrainz(string kind, string query, CancellationToken stop)
    {
        await Gate.WaitAsync(stop);
        try
        {
            var wait = TimeSpan.FromSeconds(1.1) - (DateTime.UtcNow - _last);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, stop);
            _last = DateTime.UtcNow;
            using var response = await Common.Http.GetAsync(
                $"https://musicbrainz.org/ws/2/{kind}?query={Uri.EscapeDataString(query)}&fmt=json&limit=5", stop);
            if ((int)response.StatusCode == 503) { await Task.Delay(5000, stop); return null; }
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(stop));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException) { return null; }
        finally { Gate.Release(); }
    }

    protected static string Lucene(string text) => Regex.Replace(text, @"([+\-&|!(){}\[\]^""~*?:\\/])", @"\$1");
}

/// <summary>Album covers from the Cover Art Archive, found through MusicBrainz.</summary>
public sealed class CoverArt(string folder, string size) : DiskCache(Path.Combine(folder, "_coverart.json"))
{
    public static string Key(Track t) => $"{t.album_artists.Concat(t.artists).FirstOrDefault()}|{t.album}".ToLowerInvariant();

    public async Task<string?> Url(Track t, CancellationToken stop)
    {
        if (string.IsNullOrEmpty(t.album) || t.artists.Count == 0) return null;
        var key = Key(t);
        if (!Cache.ContainsKey(key))
        {
            var artist = t.album_artists.Concat(t.artists).First();
            var data = await MusicBrainz("release-group", $"releasegroup:\"{Lucene(t.album)}\" AND artist:\"{Lucene(artist)}\"", stop);
            if (data == null) return null;  // network trouble: try again next run
            var match = (data["release-groups"] as JsonArray)?.FirstOrDefault(g =>
                (g?["score"]?.GetValue<int>() ?? 0) >= 90 && Common.Norm(g?["title"]?.GetValue<string>() ?? "") == Common.Norm(t.album));
            Put(key, match?["id"]?.GetValue<string>());
        }
        var id = Cache.GetValueOrDefault(key);
        return id == null ? null : $"https://coverartarchive.org/release-group/{id}/{(size == "full" ? "front" : "front-" + size)}";
    }

    public async Task<byte[]?> Picture(Track t, CancellationToken stop) => await Library.Image(await Url(t, stop), stop);
}

public sealed class Genres(string folder) : DiskCache(Path.Combine(folder, "_genres.json"))
{
    public async Task Lookup(string artist, CancellationToken stop)
    {
        var key = artist.ToLowerInvariant();
        if (Cache.ContainsKey(key)) return;
        var data = await MusicBrainz("artist", $"artist:\"{Lucene(artist)}\"", stop);
        if (data == null) return;
        var found = (data["artists"] as JsonArray)?.FirstOrDefault(a =>
            (a?["score"]?.GetValue<int>() ?? 0) >= 90 && (a?["name"]?.GetValue<string>() ?? "").ToLowerInvariant() == key);
        var tag = (found?["tags"] as JsonArray)?.OrderByDescending(x => x?["count"]?.GetValue<int>() ?? 0).FirstOrDefault();
        var name = tag?["name"]?.GetValue<string>();
        Put(key, name == null ? null : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name));
    }
}

/// <summary>Fills in tags, cover art and playlist files for a downloaded playlist folder.</summary>
public static class Tagger
{
    public static (PlaylistInfo Info, List<Track> Tracks) ReadFolder(string folder)
    {
        var tracksFile = Path.Combine(folder, "_tracks.json");
        var infoFile = Path.Combine(folder, "_playlist.json");
        if (!File.Exists(tracksFile)) throw new AppError($"No _tracks.json in {folder}. Pick a folder made by this app.");
        byte[] raw;
        List<Track> tracks;
        PlaylistInfo info;
        try
        {
            raw = File.ReadAllBytes(tracksFile);
            tracks = JsonSerializer.Deserialize<List<Track>>(raw)!;
            info = File.Exists(infoFile) ? JsonSerializer.Deserialize<PlaylistInfo>(File.ReadAllBytes(infoFile))! : new PlaylistInfo();
            if (tracks.Any(t => t?.uri == null || t.title == null || t.artists == null)) throw new JsonException("invalid playlist data");
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            throw new AppError($"Cannot read playlist metadata ({e.Message}). Restore a backup or use a new folder.");
        }
        if (File.Exists(Path.Combine(folder, "_playlist.pending"))
            || (info.tracks_sha256 != null && info.tracks_sha256 != Convert.ToHexStringLower(SHA256.HashData(raw))))
            throw new AppError("Incomplete playlist update. Run Download again before tagging.");
        return (info, tracks);
    }

    public static async Task<Summary> Run(string folder, TagOptions options, IReporter report, CancellationToken stop)
    {
        var (info, tracks) = ReadFolder(folder);
        var done = Library.ReadDone(folder, report);
        var loose = await Library.ExistingAudio(folder, tracks.Where(t => !done.ContainsKey(t.uri)),
            done.Values.Select(v => v.ToLowerInvariant()).ToHashSet(), recursive: false, stop);
        if (loose.Count > 0)
        {
            report.Log($"Matched {loose.Count} older files by name");
            foreach (var (uri, path) in loose) done[uri] = Path.GetFileName(path);
        }
        var have = tracks.Where(t => done.ContainsKey(t.uri) && File.Exists(Path.Combine(folder, done[t.uri]))).ToList();
        report.Log($"{info.name ?? Path.GetFileName(folder)}: {have.Count} of {tracks.Count} entries have local M4A files for tagging");

        var covers = options.Cover == "caa" || options.PlaylistArt == "mosaic" ? new CoverArt(folder, options.CoverSize) : null;
        var genres = options.Genres ? new Genres(folder) : null;
        if (genres != null)
        {
            var artists = have.Where(t => t.artists.Count > 0).Select(t => t.artists[0]).Distinct()
                .Where(a => !genres.Cache.ContainsKey(a.ToLowerInvariant())).Order().ToList();
            report.Log($"Looking up genres for {artists.Count} new artists (about {artists.Count * 1.1 / 60:0} min)...");
            for (var i = 0; i < artists.Count; i++)
            {
                await genres.Lookup(artists[i], stop);
                report.Progress("Looking up genres", i + 1, artists.Count, artists[i]);
            }
        }
        if (options.Cover == "caa")
        {
            var fresh = have.GroupBy(CoverArt.Key).Select(g => g.First())
                .Where(t => !covers!.Cache.ContainsKey(CoverArt.Key(t))).ToList();
            report.Log($"Finding {fresh.Count} albums on the Cover Art Archive (about {fresh.Count * 1.1 / 60:0} min)...");
            for (var i = 0; i < fresh.Count; i++)
            {
                await covers!.Url(fresh[i], stop);
                report.Progress("Finding album covers", i + 1, fresh.Count, fresh[i].album);
            }
        }

        // Repeated entries still belong in the playlist file, but each file is tagged once.
        var once = have.GroupBy(t => done[t.uri].ToLowerInvariant()).Select(g => g.Last()).ToList();
        int changed = 0, same = 0, errors = 0, n = 0;
        await Parallel.ForEachAsync(once, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = stop }, async (t, token) =>
        {
            var name = done[t.uri];
            var path = Path.Combine(folder, name);
            var index = Interlocked.Increment(ref n);
            try
            {
                var genre = genres != null && t.artists.Count > 0 ? genres.Cache.GetValueOrDefault(t.artists[0].ToLowerInvariant()) : null;
                byte[]? cover = null;
                if (options.Cover == "caa") cover = await covers!.Picture(t, token) ?? await Library.Image(t.cover, token);
                else if (options.Cover == "spotify") cover = await Library.Image(t.cover, token);
                var identity = Mp4Tags.Identity(path);
                if (identity != t.uri)
                    throw new InvalidDataException("Audio changed or conflicts with playlist ID. File left untouched.");
                if (Mp4Tags.Write(path, t, cover, genre, info.name, overwrite: !options.Keep))
                {
                    Interlocked.Increment(ref changed);
                    report.Log($"[{index}/{once.Count}] tagged {name}", Level.Ok);
                }
                else Interlocked.Increment(ref same);
                report.Progress("Adding tags and artwork", index, once.Count, name);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Interlocked.Increment(ref errors);
                report.Log($"[{index}/{once.Count}] FAILED {name}: {e.Message}", Level.Bad);
            }
        });
        report.Log($"Tags: {changed} updated, {same} already right, {errors} failed");
        await Library.WritePlaylistFiles(folder, info, tracks, done, report, options.PlaylistArt, covers, options.M3u, stop);
        report.Log("Finished tagging.");
        return new Summary(changed, errors);
    }
}
