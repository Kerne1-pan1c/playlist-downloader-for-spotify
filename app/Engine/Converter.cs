using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlaylistDownloader.Engine;

public sealed record ConvertOptions(string Format = "mp3", int Bitrate = 192, int SampleRate = 0, bool Normalize = false,
                                    bool Cover = true, string? Out = null, bool Overwrite = false, int Workers = 0);

/// <summary>Makes copies of a playlist folder in another format with FFmpeg, keeping tags and covers.</summary>
public static class Converter
{
    public static readonly Dictionary<string, (string Ext, string[] Codec, bool Bitrate, bool Cover)> Formats = new()
    {
        ["mp3"] = (".mp3", ["-c:a", "libmp3lame"], true, true),
        ["aac"] = (".m4a", ["-c:a", "aac"], true, true),
        ["alac"] = (".m4a", ["-c:a", "alac"], false, true),
        ["flac"] = (".flac", ["-c:a", "flac", "-compression_level", "8"], false, true),
        ["opus"] = (".opus", ["-c:a", "libopus", "-vbr", "on"], true, false),
        ["ogg"] = (".ogg", ["-c:a", "libvorbis"], true, false),
        ["wav"] = (".wav", ["-c:a", "pcm_s16le"], false, false),
    };

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static void RemoveStaleParts(string dest)
    {
        foreach (var work in Directory.GetDirectories(dest, "_part_*"))
        {
            if (Common.IsLink(work) || Directory.EnumerateFileSystemEntries(work).Select(Path.GetFileName)
                    .Any(f => f != "lock" && !f!.StartsWith("_part_audio"))) continue;
            try
            {
                File.Delete(Path.Combine(work, "lock"));  // fails while another conversion holds it open
                Directory.Delete(work, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string ReadPlaylist(string path)
    {
        var data = File.ReadAllBytes(path);
        try { return new UTF8Encoding(false, true).GetString(data).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }  // written by another program
    }

    private static async Task<(double Seconds, int Rate)> Probe(string path, CancellationToken stop)
    {
        var (_, output, _) = await Common.Run(Common.NeedTool("ffprobe", "FFmpeg"),
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "format=duration:stream=sample_rate", "-of", "json", path], stop);
        try
        {
            var json = JsonNode.Parse(output);
            double.TryParse(json?["format"]?["duration"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, out var s);
            var streams = json?["streams"] as JsonArray;
            int.TryParse(streams is { Count: > 0 } ? streams[0]?["sample_rate"]?.GetValue<string>() : null, out var r);
            return (s, r);
        }
        catch (JsonException) { return (0, 0); }
    }

    public static async Task<Summary> Run(string folder, ConvertOptions options, IReporter report, CancellationToken stop)
    {
        var ffmpeg = Common.NeedTool("ffmpeg", "FFmpeg");
        var format = Formats[options.Format];
        var src = Path.GetFullPath(folder).TrimEnd('\\');
        var dest = Path.GetFullPath(string.IsNullOrWhiteSpace(options.Out)
            ? Path.Combine(src, options.Format.ToUpperInvariant()) : options.Out).TrimEnd('\\');
        if (string.Equals(dest, src, StringComparison.OrdinalIgnoreCase))
            throw new AppError("The output folder must be different from the songs folder.");
        using var sourceLock = Common.FolderLock(src);
        using var destLock = Common.FolderLock(dest);
        var files = Directory.Exists(src)
            ? Directory.GetFiles(src, "*.m4a").Where(f => !Path.GetFileName(f).StartsWith("_part_"))
                .Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        if (files.Count == 0) throw new AppError("No M4A songs found in the source folder.");
        if (options.Format == "opus" && options.SampleRate == 44100) throw new AppError("Opus requires 48000 or the default sample rate.");
        if (format.Bitrate && options.Bitrate < 1) throw new AppError("Bitrate must be positive.");
        Directory.CreateDirectory(dest);
        RemoveStaleParts(dest);

        // Only replace art and playlists that this export made and that are still unchanged.
        var owner = Hash(Encoding.UTF8.GetBytes(src.ToLowerInvariant()));
        var receipt = Path.Combine(dest, $"_export_{owner[..16]}.json");
        var previous = new Dictionary<string, List<string>>();
        try { previous = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllBytes(receipt)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException) { }

        var sidecars = new Dictionary<string, byte[]>();
        foreach (var name in new[] { "cover.jpg", "folder.jpg" })
            if (File.Exists(Path.Combine(src, name))) sidecars[name] = File.ReadAllBytes(Path.Combine(src, name));
        var outputs = files.ToDictionary(f => Path.GetFileName(f).ToLowerInvariant(),
                                         f => Path.GetFileNameWithoutExtension(f) + format.Ext);
        foreach (var m3u in Directory.GetFiles(src, "*.m3u8"))
        {
            var lines = new List<string>();
            foreach (var raw in ReadPlaylist(m3u).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
            {
                var line = raw;
                if (line.Length > 0 && !line.StartsWith('#'))
                {
                    var parts = line.Replace('\\', '/').Split('/').Where(p => p is not ("" or ".")).ToArray();
                    if (Path.IsPathRooted(line) || parts.Contains("..") || line.Contains(':'))
                        throw new AppError($"Unsafe playlist entry in {Path.GetFileName(m3u)}: {line}");
                    if (parts.Length == 1 && outputs.TryGetValue(parts[0].ToLowerInvariant(), out var output))
                        line = output.StartsWith('#') ? "./" + output : output;
                    else
                    {
                        // Audio in another format stays where it is.
                        var source = Path.GetFullPath(Path.Combine(src, line));
                        if (!source.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase)
                            || await Library.IdentityAsync(source, stop) == null)
                            throw new AppError($"Missing or unreadable playlist entry in {Path.GetFileName(m3u)}: {line}");
                        line = Path.GetRelativePath(dest, source).Replace('\\', '/');
                    }
                }
                lines.Add(line);
            }
            sidecars[Path.GetFileName(m3u)] = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        }

        bool Conflict(string name, byte[] data)
        {
            var path = Path.Combine(dest, name);
            if (options.Overwrite || !File.Exists(path)) return false;
            var current = File.ReadAllBytes(path);
            return !current.SequenceEqual(data) && !(previous.GetValueOrDefault(name)?.Contains(Hash(current)) ?? false);
        }

        foreach (var (name, data) in sidecars)
            if (Conflict(name, data)) throw new AppError($"Existing {name} left untouched. Choose a new output folder, or use Redo all.");
        if (!options.Overwrite)
            foreach (var f in files)
            {
                var output = Path.Combine(dest, Path.GetFileNameWithoutExtension(f) + format.Ext);
                if (File.Exists(output) && await Library.IdentityAsync(output, stop) == null)
                    throw new AppError($"Unreadable output {Path.GetFileName(output)}. Choose a new folder, or use Redo all to repair it.");
            }
        report.Log($"Converting {files.Count} songs to {options.Format.ToUpperInvariant()}"
            + $"{(format.Bitrate ? $" {options.Bitrate} kbps" : "")} into {dest}");

        int n = 0, ok = 0, skip = 0, fail = 0;
        var workers = options.Workers > 0 ? options.Workers : Math.Max(1, Environment.ProcessorCount / 2);
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = stop }, async (f, token) =>
        {
            var output = Path.Combine(dest, Path.GetFileNameWithoutExtension(f) + format.Ext);
            if (File.Exists(output) && !options.Overwrite)
            {
                Interlocked.Increment(ref n);
                Interlocked.Increment(ref skip);
                return;
            }
            var work = Path.Combine(dest, "_part_" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(work);
            string error;
            try
            {
                using (new FileStream(Path.Combine(work, "lock"), FileMode.Create))
                    error = await One(ffmpeg, f, output, Path.Combine(work, "_part_audio" + format.Ext), options, token);
            }
            finally
            {
                try { Directory.Delete(work, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            var index = Interlocked.Increment(ref n);
            if (error.Length == 0)
            {
                Interlocked.Increment(ref ok);
                report.Log($"[{index}/{files.Count}] {Path.GetFileName(output)}", Level.Ok);
            }
            else
            {
                Interlocked.Increment(ref fail);
                report.Log($"[{index}/{files.Count}] FAILED {Path.GetFileName(f)}: {error}", Level.Bad);
            }
            report.Progress("Converting song", index, files.Count, Path.GetFileName(output));
        });

        if (fail > 0) throw new AppError($"Conversion incomplete. {fail} failed. Playlist and folder art left unchanged.");
        var pending = new Dictionary<string, byte[]>();
        foreach (var (name, data) in sidecars)
        {
            var path = Path.Combine(dest, name);
            if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(data)) continue;
            if (Conflict(name, data)) throw new AppError($"Output changed during conversion: {name}. Left untouched.");
            pending[name] = data;
        }
        if (pending.Count > 0)
        {
            var replaceable = previous.Keys.ToHashSet();
            // Record old and new first, so an interrupted run does not disown its own files.
            foreach (var (name, data) in pending)
            {
                var path = Path.Combine(dest, name);
                previous[name] = File.Exists(path) ? [Hash(File.ReadAllBytes(path)), Hash(data)] : [Hash(data)];
            }
            Common.AtomicWrite(receipt, JsonSerializer.SerializeToUtf8Bytes(previous));
            foreach (var (name, data) in pending)
            {
                Common.AtomicWrite(Path.Combine(dest, name), data, options.Overwrite || replaceable.Contains(name));
                previous[name] = [Hash(data)];
            }
            Common.AtomicWrite(receipt, JsonSerializer.SerializeToUtf8Bytes(previous));
        }
        if (skip > 0) report.Log("Existing audio was skipped. New settings only apply to new files unless you choose Redo all.");
        report.Log($"Finished converting. {ok} converted, {skip} already done. Folder: {dest}");
        return new Summary(ok, fail);
    }

    /// <summary>Converts one song. Returns "" or what went wrong.</summary>
    private static async Task<string> One(string ffmpeg, string source, string output, string tmp, ConvertOptions options, CancellationToken stop)
    {
        var format = Formats[options.Format];
        Mp4Tags? tags = null;
        try { tags = Mp4Tags.Load(source); }
        catch (Exception e) when (Mp4Tags.Damaged(e)) { }
        var cover = options.Cover ? tags?.Cover : null;
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y", "-i", source];
        var picture = cover != null && !format.Cover && options.Format is "opus" or "ogg";
        if (picture)
        {
            // Opus/Vorbis covers live in a comment too long for a command line, so it goes through a file.
            var meta = Path.ChangeExtension(tmp, ".txt");
            File.WriteAllText(meta, ";FFMETADATA1\nMETADATA_BLOCK_PICTURE=" + PictureBlock(cover!) + "\n");
            args.AddRange(["-f", "ffmetadata", "-i", meta]);
        }
        args.AddRange(["-map", "0:a:0"]);
        if (cover != null && format.Cover) args.AddRange(["-map", "0:v:0?", "-c:v", "copy", "-disposition:v:0", "attached_pic"]);
        args.AddRange(["-map_metadata", "0"]);
        if (picture) args.AddRange(["-map_metadata:s:a:0", "1:g"]);
        args.AddRange(format.Codec);
        if (format.Bitrate) args.AddRange(["-b:a", $"{options.Bitrate}k"]);
        if (options.SampleRate > 0) args.AddRange(["-ar", options.SampleRate.ToString()]);
        else if (options.Format == "opus") args.AddRange(["-ar", "48000"]);
        else if (options.Normalize)
        {
            var (_, rate) = await Probe(source, stop);  // loudnorm upsamples; put the input rate back
            if (rate > 0) args.AddRange(["-ar", rate.ToString()]);
        }
        if (options.Normalize)
            args.AddRange(["-af", "loudnorm=I=-14:TP=-1.5:LRA=11" + (options.Format == "flac" ? ",asetnsamples=n=4096:p=0" : "")]);
        if (options.Format == "mp3") args.AddRange(["-id3v2_version", "3", "-write_id3v1", "1"]);
        args.Add(tmp);
        var (code, _, stderr) = await Common.Run(ffmpeg, args, stop);
        if (code != 0 || !File.Exists(tmp))
        {
            var first = stderr.Trim().Split('\n')[0].Trim();
            return first.Length == 0 ? "unknown error" : first[..Math.Min(first.Length, 300)];
        }
        var expected = tags?.Seconds ?? 0;
        var (made, _) = await Probe(tmp, stop);
        if (made < expected - Math.Max(1.0, expected * 0.02))
            return $"only {made:0} of {expected:0} seconds came out; the song file looks damaged";
        File.Move(tmp, output, options.Overwrite);
        return "";
    }

    private static string PictureBlock(byte[] cover)
    {
        var mime = Encoding.ASCII.GetBytes(cover.Length > 1 && cover[0] == 0x89 ? "image/png" : "image/jpeg");
        static byte[] Be(int v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
        byte[] block = [.. Be(3), .. Be(mime.Length), .. mime, .. Be(5), .. "Cover"u8,
                        .. Be(0), .. Be(0), .. Be(0), .. Be(0), .. Be(cover.Length), .. cover];
        return Convert.ToBase64String(block).Replace("=", "\\=");
    }
}
