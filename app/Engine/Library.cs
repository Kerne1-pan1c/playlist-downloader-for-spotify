using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlaylistDownloader.Engine;

/// <summary>What is already in a playlist folder, and the files written around the songs.</summary>
public static class Library
{
    public static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { ".m4a", ".mp3", ".opus", ".ogg", ".flac", ".wav", ".aac", ".webm" };

    private static readonly ConcurrentDictionary<string, byte[]> Images = new();

    public static async Task<byte[]?> Image(string? url, CancellationToken stop)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (Images.TryGetValue(url, out var cached)) return cached;
        try
        {
            var data = await Common.Http.GetByteArrayAsync(url, stop);
            if (Images.Count > 200) Images.Clear();
            return Images[url] = data;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            return null;  // not remembered, so it is tried again
        }
    }

    public static async Task<string?> IdentityAsync(string path, CancellationToken stop = default)
    {
        if (Path.GetExtension(path).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
            return Mp4Tags.Identity(path);
        if (!File.Exists(path) || Common.IsLink(path) || new FileInfo(path).Length == 0) return null;
        var probe = Common.FindTool("ffprobe");
        if (probe == null) return "";
        var (code, output, _) = await Common.Run(probe,
            ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path], stop);
        return code == 0 && double.TryParse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0
            ? "" : null;
    }

    public static bool InRoot(string file, string folder) => string.Equals(
        Path.GetDirectoryName(Path.GetFullPath(file)), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Match embedded IDs first; use unambiguous "Artist - Title" names for older files.</summary>
    public static async Task<Dictionary<string, string>> ExistingAudio(string folder, IEnumerable<Track> tracks, HashSet<string> known, bool recursive, CancellationToken stop = default)
    {
        var keys = new Dictionary<(string, string), HashSet<string>>();
        var uris = new HashSet<string>();
        foreach (var t in tracks)
        {
            uris.Add(t.uri);
            var title = Common.Norm(t.title);
            foreach (var n in new[] { 1, 2, int.MaxValue })
            {
                var artist = Common.Norm(string.Join(", ", t.artists.Take(n)));
                if (artist.Length == 0 || title.Length == 0) continue;
                if (!keys.TryGetValue((artist, title), out var set)) keys[(artist, title)] = set = [];
                set.Add(t.uri);
            }
        }
        var found = new Dictionary<string, string>();
        if (uris.Count == 0 || !Directory.Exists(folder)) return found;
        var candidates = new Dictionary<string, List<string>>();
        var root = Path.GetFullPath(folder).TrimEnd('\\');
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFiles(root, "*", options).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(f);
            var ext = Path.GetExtension(f);
            var m4a = ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase);
            if (!Audio.Contains(ext) || (!recursive && !m4a) || known.Contains(name.ToLowerInvariant())
                || Path.GetRelativePath(root, f).Split('\\').Any(p => p.StartsWith("_part_")))
                continue;
            var rootSong = m4a && InRoot(f, root);
            var stem = Regex.Replace(Path.GetFileNameWithoutExtension(f), @" \[[\w-]{11}\](?: \(\d+\))?$", "");
            var dash = stem.IndexOf(" - ", StringComparison.Ordinal);
            var key = dash < 0 ? (Common.Norm(stem), "") : (Common.Norm(stem[..dash]), Common.Norm(stem[(dash + 3)..]));
            var matches = keys.GetValueOrDefault(key) ?? [];
            if (!rootSong && matches.Count != 1) continue;
            var embedded = await IdentityAsync(f, stop);
            if (embedded == null) continue;
            if (embedded.Length > 0)
            {
                if (uris.Contains(embedded) && (rootSong || !found.ContainsKey(embedded))) found[embedded] = f;
            }
            else if (matches.Count == 1)
            {
                var uri = matches.First();
                if (!candidates.TryGetValue(uri, out var list)) candidates[uri] = list = [];
                list.Add(f);
            }
        }
        foreach (var (uri, hits) in candidates)
        {
            var roots = hits.Where(f => InRoot(f, root) && f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)).ToList();
            var choices = roots.Count > 0 ? roots : hits;
            if (choices.Count == 1) found.TryAdd(uri, choices[0]);
        }
        return found;
    }

    /// <summary>The resume log: Spotify ID to file name, only for files that are really there.</summary>
    public static Dictionary<string, string> ReadDone(string folder, IReporter? report = null)
    {
        var done = new Dictionary<string, string>();
        var log = Path.Combine(folder, "_done.jsonl");
        if (File.Exists(log))
            foreach (var line in File.ReadAllLines(log))
            {
                try
                {
                    var row = JsonNode.Parse(line) as JsonObject;
                    var uri = row?["uri"]?.GetValue<string>();
                    var name = row?["file"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(uri) || name == null || name.IndexOfAny(['/', '\\', ':', '\r', '\n', '\0']) >= 0
                        || !name.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) continue;
                    var path = Path.Combine(folder, name);
                    if (File.Exists(path) && !Common.IsLink(path)) done[uri] = name;
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
            }
        foreach (var (uri, name) in done.ToList())
        {
            var identity = Mp4Tags.Identity(Path.Combine(folder, name));
            if (identity == uri) continue;
            report?.Log($"Warning: ignored unreadable or mismatched resume entry for {name}", Level.Warn);
            done.Remove(uri);
        }
        return done;
    }

    /// <summary>A 2x2 grid of covers, like Spotify's own playlist art.</summary>
    public static byte[]? Mosaic(List<byte[]> images, int size = 1200)
    {
        var tiles = new List<BitmapSource>();
        foreach (var data in images)
        {
            try
            {
                var bitmap = BitmapFrame.Create(new MemoryStream(data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var side = Math.Min(bitmap.PixelWidth, bitmap.PixelHeight);
                var crop = new CroppedBitmap(bitmap,
                    new Int32Rect((bitmap.PixelWidth - side) / 2, (bitmap.PixelHeight - side) / 2, side, side));
                crop.Freeze();
                tiles.Add(crop);
            }
            catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException) { }
        }
        if (tiles.Count == 0) return null;
        var n = tiles.Count < 4 ? 1 : 2;
        var cell = size / n;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            for (var i = 0; i < n * n; i++)
                dc.DrawImage(tiles[i], new Rect(i % n * cell, i / n * cell, cell, cell));
        var render = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        render.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(render));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>cover.jpg/folder.jpg and an .m3u8 in Spotify order. art: spotify, mosaic or none.</summary>
    public static async Task WritePlaylistFiles(string folder, PlaylistInfo info, List<Track> tracks, Dictionary<string, string> done,
        IReporter report, string art = "spotify", CoverArt? covers = null, bool m3u = true, CancellationToken stop = default)
    {
        byte[]? image = null;
        if (art == "spotify") image = await Image(info.image, stop);
        else if (art == "mosaic")
        {
            var top = tracks.Where(t => done.ContainsKey(t.uri) && !string.IsNullOrEmpty(t.cover))
                .GroupBy(t => (t.album, t.cover)).OrderByDescending(g => g.Count()).Take(4).Select(g => g.First());
            var pictures = new List<byte[]>();
            foreach (var t in top)
            {
                var picture = (covers != null ? await covers.Picture(t, stop) : null) ?? await Image(t.cover, stop);
                if (picture != null) pictures.Add(picture);
            }
            image = Mosaic(pictures);
        }
        if (image != null)
        {
            foreach (var file in new[] { "cover.jpg", "folder.jpg" }) Common.AtomicWrite(Path.Combine(folder, file), image);
            report.Log($"Saved playlist art ({art}) as cover.jpg and folder.jpg");
        }
        if (!m3u) return;
        // Audio in subfolders is playable but never becomes a tag-edit target.
        var missing = tracks.Where(t => !done.ContainsKey(t.uri));
        var playback = (await ExistingAudio(folder, missing, done.Values.Select(v => v.ToLowerInvariant()).ToHashSet(), recursive: true, stop))
            .ToDictionary(p => p.Key, p => Path.GetRelativePath(Path.GetFullPath(folder), p.Value).Replace('\\', '/'));
        foreach (var (uri, name) in done) playback[uri] = name;
        var folderName = Path.GetFileName(Path.GetFullPath(folder).TrimEnd('\\'));
        var lines = new List<string> { "#EXTM3U", $"#PLAYLIST:{info.name ?? folderName}" };
        if (File.Exists(Path.Combine(folder, "cover.jpg"))) lines.Add("#EXTIMG:cover.jpg");
        var count = 0;
        foreach (var t in tracks)
        {
            if (!playback.TryGetValue(t.uri, out var name) || !File.Exists(Path.Combine(folder, name))) continue;
            if (name.StartsWith('#')) name = "./" + name;
            lines.Add($"#EXTINF:{(int)Math.Round(t.ms / 1000.0)},{string.Join(", ", t.artists)} - {t.title}");
            lines.Add(name);
            count++;
        }
        var safe = Common.SafeName(info.name ?? folderName);
        var target = Path.Combine(folder, safe + ".m3u8");
        if (tracks.Count > 0 && count == 0 && File.Exists(target))
        {
            report.Log("Warning: no playable entries found. Existing playlist left unchanged.", Level.Warn);
            return;
        }
        var text = string.Join("\n", lines.Select(l => l.ReplaceLineEndings(" "))) + "\n";
        Common.AtomicWrite(target, Encoding.UTF8.GetBytes(text));
        report.Log($"Wrote {safe}.m3u8 with {count} songs in playlist order");
    }
}
