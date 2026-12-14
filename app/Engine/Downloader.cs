using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PlaylistDownloader.Engine;

public sealed record SignIn(string? Browser = null, string? CookieFile = null)
{
    public bool Any => Browser != null || CookieFile != null;
}

public sealed record Summary(int Saved, int Failed);

/// <summary>Finds each song on YouTube Music and saves it with yt-dlp.</summary>
public class Downloader
{
    private static readonly string[] AgeHints = ["confirm your age", "age-restricted", "inappropriate for some users", "age restricted"];

    private readonly string _folder;
    private readonly IReporter _report;
    private readonly string _doneFile;
    private readonly HashSet<string> _taken;
    private readonly object _lock = new();
    private int _count, _total, _ageBlocked;

    public Dictionary<string, string> Done { get; }
    public SignIn SignIn { get; set; } = new();
    public Func<string, CancellationToken, Task<List<Hit>>> Search = YtMusic.Search;

    public Downloader(string folder, IReporter report)
    {
        (_folder, _report) = (folder, report);
        _doneFile = Path.Combine(folder, "_done.jsonl");
        if (Common.IsLink(_doneFile)) throw new AppError("The resume log cannot be a link.");
        Done = Library.ReadDone(folder, report);
        if (File.Exists(_doneFile) && new FileInfo(_doneFile).Length > 0)
        {
            using var f = new FileStream(_doneFile, FileMode.Open, FileAccess.ReadWrite);
            f.Seek(-1, SeekOrigin.End);
            if (f.ReadByte() != '\n') f.WriteByte((byte)'\n');
        }
        _taken = Done.Values.Select(v => v.ToLowerInvariant()).ToHashSet();
    }

    public bool AlreadyHave(Track t)
    {
        if (!Done.TryGetValue(t.uri, out var name)) return false;
        var file = new FileInfo(Path.Combine(_folder, name));
        return file.Exists && file.Length > 0;
    }

    private void Record(string uri, string file, string? video, bool? lengthOk)
    {
        var row = new JsonObject { ["uri"] = uri, ["file"] = file, ["video"] = video, ["length_match"] = lengthOk };
        File.AppendAllText(_doneFile, row.ToJsonString() + "\n", new UTF8Encoding(false));
    }

    /// <summary>Songs already in the folder that the resume log doesn't know about.</summary>
    public async Task<Dictionary<string, string>> ScanExisting(IEnumerable<Track> tracks, CancellationToken stop)
    {
        var found = await Library.ExistingAudio(_folder, tracks, _taken, recursive: true, stop);
        foreach (var (uri, path) in found)
        {
            var name = Path.GetFileName(path);
            if (!Library.InRoot(path, _folder) || !name.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
                || _taken.Contains(name.ToLowerInvariant())) continue;
            Record(uri, name, null, null);
            Done[uri] = name;
            _taken.Add(name.ToLowerInvariant());
        }
        return found;
    }

    public async Task<(string VideoId, bool LengthOk, bool Uncertain)> Match(Track track, CancellationToken stop)
    {
        var hits = await Search($"{track.title} {string.Join(" ", track.artists)}", stop);
        if (hits.Count == 0) throw new InvalidOperationException("no YouTube Music results");
        var want = track.ms / 1000.0;
        var title = Common.Norm(track.title);
        var artists = track.artists.Select(Common.Norm).ToHashSet();
        static string Versions(string text) => string.Join(",", Regex
            .Matches(text.ToLowerInvariant(), @"\b(live|remix|acoustic|instrumental|karaoke|cover|sped up|slowed)\b")
            .Select(m => m.Value).Distinct().Order());
        (double Score, double Delta) Rank(Hit h)
        {
            var similar = YtMusic.Similarity(title, Common.Norm(h.Title));
            var artistOk = h.Artists.Any(a => artists.Contains(Common.Norm(a)));
            var versionOk = Versions(h.Title) == Versions(track.title);
            var delta = want > 0 ? Math.Abs(h.Seconds - want) : double.PositiveInfinity;
            return (5 * similar + (artistOk ? 3 : 0) + (versionOk ? 2 : 0) + (delta <= 7 ? 2 : 0), delta);
        }
        var best = hits.Select(h => (Hit: h, R: Rank(h))).OrderByDescending(x => x.R.Score).ThenBy(x => x.R.Delta).First();
        var uncertain = Common.Norm(best.Hit.Title) != title || !best.Hit.Artists.Any(a => artists.Contains(Common.Norm(a)));
        return (best.Hit.VideoId, best.R.Delta <= 7, uncertain);
    }

    public string ClaimName(Track track, string videoId)
    {
        var name = Common.SafeName($"{string.Join(", ", track.artists.Take(2))} - {track.title}");
        lock (_lock)
        {
            var file = name + ".m4a";
            for (var n = 1; _taken.Contains(file.ToLowerInvariant()) || File.Exists(Path.Combine(_folder, file)); n++)
                file = n == 1 ? $"{name} [{videoId}].m4a" : $"{name} [{videoId}] ({n}).m4a";
            _taken.Add(file.ToLowerInvariant());
            return file;
        }
    }

    /// <summary>Only the YouTube/Google lines of a cookies.txt file.</summary>
    public static string FilterCookies(string text) => string.Join("\n", text.Split('\n')
        .Select(l => l.TrimEnd('\r'))
        .Where(line =>
        {
            var row = line.StartsWith("#HttpOnly_") ? line[10..] : line;
            if (row.StartsWith('#') || !row.Contains('\t')) return false;
            var host = row.Split('\t')[0].TrimStart('.');
            return host is "youtube.com" or "google.com" || host.EndsWith(".youtube.com") || host.EndsWith(".google.com");
        }));

    private static List<string> CookieArgs(SignIn signIn, string work)
    {
        if (signIn.Browser != null) return ["--cookies-from-browser", signIn.Browser];
        if (signIn.CookieFile == null) return [];
        var copy = Path.Combine(work, "cookies.txt");  // yt-dlp rewrites the file it is given
        File.WriteAllText(copy, "# Netscape HTTP Cookie File\n" + FilterCookies(File.ReadAllText(signIn.CookieFile)) + "\n");
        return ["--cookies", copy];
    }

    private static List<string> BaseArgs()
    {
        List<string> args = ["--ignore-config", "--no-warnings", "--no-progress", "--encoding", "utf-8"];
        var node = Common.FindTool("node");
        if (node != null) args.AddRange(["--js-runtimes", "node:" + node]);
        return args;
    }

    public static async Task<(bool Ok, string Message)> CheckSignIn(SignIn signIn, CancellationToken stop)
    {
        if (!signIn.Any) return (false, "Not signed in.");
        var source = signIn.Browser != null ? "Firefox" : Path.GetFileName(signIn.CookieFile!);
        var work = Directory.CreateTempSubdirectory("pldl_").FullName;
        try
        {
            // the Liked videos list only opens when signed in
            var args = BaseArgs();
            args.AddRange(CookieArgs(signIn, work));
            args.AddRange(["--flat-playlist", "--simulate", "-I", "1", "https://www.youtube.com/playlist?list=LL"]);
            var (code, _, error) = await Common.Run(Common.NeedTool("yt-dlp", "yt-dlp"), args, stop);
            if (code == 0) return (true, $"Signed in ({source}).");
            return error.Contains("cookies", StringComparison.OrdinalIgnoreCase) && error.Contains("could not", StringComparison.OrdinalIgnoreCase)
                ? (false, $"Couldn't read YouTube cookies from {source}.")
                : (false, $"Not signed in to YouTube in {source}.");
        }
        finally { Directory.Delete(work, true); }
    }

    /// <summary>Saves one video's audio as part (an .m4a path inside work).</summary>
    protected virtual async Task Fetch(string videoId, string work, string part, CancellationToken stop)
    {
        var ffmpeg = Common.FindTool("ffmpeg");
        var args = BaseArgs();
        args.AddRange(["--quiet", "--no-playlist", "--no-mtime", "--retries", "3",
            "-f", ffmpeg != null ? "bestaudio[ext=m4a]/bestaudio/best" : "bestaudio[ext=m4a]",
            "-o", Path.ChangeExtension(part, null).Replace("%", "%%") + ".%(ext)s"]);
        if (ffmpeg != null) args.AddRange(["--ffmpeg-location", ffmpeg, "-x", "--audio-format", "m4a"]);
        // the filtered cookie copy goes in the temp folder, never in the music folder
        var secrets = SignIn.CookieFile != null ? Directory.CreateTempSubdirectory("pldl_").FullName : null;
        int code;
        string error;
        try
        {
            args.AddRange(CookieArgs(SignIn, secrets ?? work));
            args.Add($"https://music.youtube.com/watch?v={videoId}");
            (code, _, error) = await Common.Run(Common.NeedTool("yt-dlp", "yt-dlp"), args, stop);
        }
        finally
        {
            if (secrets != null) Directory.Delete(secrets, true);
        }
        if (code == 0 && File.Exists(part)) return;
        var lines = error.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        throw new InvalidOperationException(lines.FirstOrDefault(l => l.StartsWith("ERROR:")) ?? lines.FirstOrDefault() ?? "download failed");
    }

    private async Task<(string Name, string Video, bool LengthOk, bool Uncertain)> One(Track track, CancellationToken stop)
    {
        var (video, lengthOk, uncertain) = await Match(track, stop);
        if (!Regex.IsMatch(video, "^[A-Za-z0-9_-]{11}$")) throw new InvalidOperationException("Invalid video ID");
        var work = Path.Combine(_folder, "_part_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(work);
        try
        {
            var part = Path.Combine(work, "_part_audio.m4a");
            await Fetch(video, work, part, stop);
            Mp4Tags.Write(part, track, await Library.Image(track.cover, stop), playlist: Path.GetFileName(_folder));
            var name = ClaimName(track, video);
            File.Move(part, Path.Combine(_folder, name));  // refuses an existing file
            return (name, video, lengthOk, uncertain);
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<bool> Run(Track track, CancellationToken stop)
    {
        var label = $"{track.artists.FirstOrDefault() ?? "?"} - {track.title}";
        var error = "";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            string? name = null;
            try
            {
                var result = await One(track, stop);
                name = result.Name;
                lock (_lock)
                {
                    Record(track.uri, name, result.Video, result.LengthOk);
                    var note = !result.LengthOk ? "   (length differs: check it)" : result.Uncertain ? "   (check title or artist)" : "";
                    Say($"{label}{note}", note.Length > 0 ? Level.Warn : Level.Ok);
                }
                return true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (AppError) { throw; }
            catch (Exception e)
            {
                if (name != null)
                {
                    // The song is already saved; fetching again would duplicate it.
                    _report.Log($"FAILED to record {name}: {e.Message}. Run it again to recover from tags.", Level.Bad);
                    return false;
                }
                error = e.Message.Split('\n')[0];
                if (error.Length > 200) error = error[..200];
                if (AgeHints.Any(h => e.Message.Contains(h, StringComparison.OrdinalIgnoreCase)))
                {
                    lock (_lock)
                    {
                        _ageBlocked++;
                        Say($"FAILED {label}: age-restricted, needs a YouTube sign-in", Level.Bad);
                    }
                    return false;
                }
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(10 * attempt), stop);
            }
        }
        lock (_lock) Say($"FAILED {label}: {error}", Level.Bad);
        return false;
    }

    private void Say(string text, Level level)
    {
        _count++;
        _report.Log($"[{_count}/{_total}] {text}", level);
        _report.Progress("Downloading song", _count, _total, text);
    }

    /// <summary>Downloads every song that isn't in the folder yet.</summary>
    public async Task<Summary> All(List<Track> tracks, int workers, CancellationToken stop)
    {
        var found = await ScanExisting(tracks.Where(t => !AlreadyHave(t)).ToList(), stop);
        var seen = new HashSet<string>();
        var todo = tracks.Where(t => !AlreadyHave(t) && !found.ContainsKey(t.uri) && seen.Add(t.uri)).ToList();
        _report.Log($"{tracks.Count - todo.Count} already downloaded"
            + (found.Count > 0 ? $" ({found.Count} found by scanning the folder)." : "."));
        _total = todo.Count;
        var failed = 0;
        if (todo.Count > 0) Common.NeedTool("yt-dlp", "yt-dlp");
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(workers, 1, 8), CancellationToken = stop },
            async (t, token) => { if (!await Run(t, token)) Interlocked.Increment(ref failed); });
        if (_ageBlocked > 0)
            _report.Log($"{_ageBlocked} songs are age-restricted on YouTube. Sign in to YouTube in Settings, then press Download again to get just those.", Level.Warn);
        return new Summary(todo.Count - failed, failed);
    }
}
