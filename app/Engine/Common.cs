using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace PlaylistDownloader.Engine;

/// <summary>A message meant for the user; ends the current job.</summary>
public sealed class AppError(string message) : Exception(message);

public enum Level { Plain, Ok, Warn, Bad, Info }

/// <summary>Where the engine sends what it is doing. Called from background threads.</summary>
public interface IReporter
{
    void Log(string line, Level level = Level.Plain);
    void Progress(string what, int done, int total, string detail = "");
}

public sealed class Track
{
    public string uri { get; set; } = "";
    public string title { get; set; } = "";
    public List<string> artists { get; set; } = [];
    public string album { get; set; } = "";
    public List<string> album_artists { get; set; } = [];
    public int? year { get; set; }
    public int? track_no { get; set; }
    public int? disc_no { get; set; }
    public bool? @explicit { get; set; }
    public string? cover { get; set; }
    public int ms { get; set; }
}

public sealed class PlaylistInfo
{
    public string? id { get; set; }
    public string? name { get; set; }
    public string? description { get; set; }
    public string? image { get; set; }
    public int total { get; set; }
    public string? tracks_sha256 { get; set; }
}

public static partial class Common
{
    public static readonly HttpClient Http = NewClient("PlaylistDownloader/1.0 (personal music library tool)");

    public static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static HttpClient NewClient(string agent)
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", agent);
        return client;
    }

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1f]")] private static partial Regex Forbidden();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex Reserved();

    public static string SafeName(string text, int limit = 150)
    {
        text = Forbidden().Replace(text, "_");
        if (text.Length > limit) text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
        text = text.Trim(' ', '.');
        if (Reserved().IsMatch(text)) text = "_" + text;
        return text.Length == 0 ? "untitled" : text;
    }

    /// <summary>Lower-case letters and digits only, for comparing names.</summary>
    public static string Norm(string text)
    {
        var sb = new StringBuilder();
        foreach (var rune in text.ToLowerInvariant().Replace("ß", "ss").EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) sb.Append(rune.ToString());
        return sb.ToString();
    }

    public static void AtomicWrite(string path, byte[] data, bool replace = true)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "_part_" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, replace);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>Coordinates operations on a folder between app processes.</summary>
    public static IDisposable FolderLock(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd('\\').ToLowerInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)));
        var lockFolder = Path.Combine(Path.GetTempPath(), "PlaylistDownloader-locks");
        Directory.CreateDirectory(lockFolder);
        try
        {
            return new FileStream(Path.Combine(lockFolder, hash + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new AppError("Another Playlist Downloader operation is using this folder.");
        }
    }

    public static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    /// <summary>Looks beside the app (tools\), then on PATH, then where winget puts FFmpeg.</summary>
    public static string? FindTool(string name)
    {
        var exe = name + ".exe";
        var folders = new List<string> { Path.Combine(AppContext.BaseDirectory, "tools"), AppContext.BaseDirectory };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        foreach (var folder in folders)
        {
            try
            {
                var full = Path.Combine(folder.Trim('"'), exe);
                if (File.Exists(full)) return full;
            }
            catch (ArgumentException) { }
        }
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
        if (!Directory.Exists(packages)) return null;
        return Directory.GetDirectories(packages, "Gyan.FFmpeg*")
            .SelectMany(p => Directory.GetDirectories(p))
            .Select(p => Path.Combine(p, "bin", exe))
            .Where(File.Exists).Order().LastOrDefault();
    }

    public static string NeedTool(string name, string label) =>
        FindTool(name) ?? throw new AppError($"{label} wasn't found. Reinstall the app, or install {label} and try again.");

    /// <summary>Runs a helper program without a window. Stopping kills it and everything it started.</summary>
    public static async Task<(int Code, string Out, string Err)> Run(string exe, IEnumerable<string> args, CancellationToken stop)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        // The helpers get only their own folder and Windows. yt-dlp walks PATH, and one folder
        // it may not enter (WinError 448 on another program's junction) fails every download.
        info.Environment["PATH"] = string.Join(';', Path.GetDirectoryName(Path.GetFullPath(exe)),
            Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        using var process = Process.Start(info) ?? throw new AppError($"Couldn't start {Path.GetFileName(exe)}.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(stop);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(5000);
            throw;
        }
        return (process.ExitCode, await output, await error);
    }
}
