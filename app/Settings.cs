using System.IO;
using System.Text.Json;
using PlaylistDownloader.Engine;

namespace PlaylistDownloader;

public sealed class AppSettings
{
    public string url { get; set; } = "";
    public string @out { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "spotify");
    public int workers { get; set; } = 3;
    public bool auto_tag { get; set; } = true;
    public bool genres { get; set; }
    public bool keep { get; set; }
    public string cover { get; set; } = "Spotify";
    public string cover_size { get; set; } = "1200";
    public string playlist_art { get; set; } = "Playlist image";
    public bool m3u { get; set; } = true;
    public string format { get; set; } = "mp3";
    public string bitrate { get; set; } = "192";
    public string samplerate { get; set; } = "keep";
    public bool normalize { get; set; }
    public bool embed_cover { get; set; } = true;
    public string conv_out { get; set; } = "";
    public bool after_dl { get; set; }
    public string yt_browser { get; set; } = "None";
    public string yt_cookies { get; set; } = "";
    public bool setup_done { get; set; }

    // PLAYLISTDOWNLOADER_DATA points tests and screenshots at a folder of their own.
    private static readonly string DirectoryPath = Environment.GetEnvironmentVariable("PLAYLISTDOWNLOADER_DATA") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlaylistDownloader");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "spotify_dl_gui.json");
    private static readonly string LegacyFilePath = Path.Combine(AppContext.BaseDirectory, "spotify_dl_gui.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath) && File.Exists(LegacyFilePath))
            {
                Directory.CreateDirectory(DirectoryPath);
                File.Copy(LegacyFilePath, FilePath, overwrite: false);
            }
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(FilePath)) ?? new AppSettings();
                cfg.url = cfg.url?.Trim() ?? "";
                cfg.@out = NormalizePath(cfg.@out, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "spotify"));
                cfg.conv_out = NormalizeOptionalPath(cfg.conv_out);
                cfg.yt_cookies = NormalizeOptionalPath(cfg.yt_cookies);
                cfg.workers = Math.Clamp(cfg.workers, 1, 8);
                if (cfg.cover is not ("Spotify" or "Cover Art Archive")) cfg.cover = "Spotify";
                if (cfg.cover_size is not ("250" or "500" or "1200" or "full")) cfg.cover_size = "1200";
                if (cfg.playlist_art is not ("Playlist image" or "Album mosaic" or "None")) cfg.playlist_art = "Playlist image";
                if (!Converter.Formats.ContainsKey(cfg.format)) cfg.format = "mp3";
                if (cfg.bitrate is not ("96" or "128" or "160" or "192" or "256" or "320")) cfg.bitrate = "192";
                if (cfg.samplerate is not ("keep" or "44100" or "48000")) cfg.samplerate = "keep";
                if (cfg.yt_browser is not ("None" or "Firefox" or "cookies.txt file")) cfg.yt_browser = "None";
                return cfg;
            }
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return new AppSettings();
    }

    private static string NormalizeOptionalPath(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) return "";
        try { return Path.GetFullPath(text); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return ""; }
    }

    private static string NormalizePath(string? value, string fallback)
    {
        var normalized = NormalizeOptionalPath(value);
        return normalized.Length == 0 ? fallback : normalized;
    }

    public bool Save()
    {
        try
        {
            workers = Math.Clamp(workers, 1, 8);
            @out = NormalizePath(@out, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "spotify"));
            conv_out = NormalizeOptionalPath(conv_out);
            yt_cookies = NormalizeOptionalPath(yt_cookies);
            Directory.CreateDirectory(DirectoryPath);
            Common.AtomicWrite(FilePath, JsonSerializer.SerializeToUtf8Bytes(this, Common.Json));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public AppSettings Snapshot() => new()
    {
        url = url,
        @out = @out,
        workers = workers,
        auto_tag = auto_tag,
        genres = genres,
        keep = keep,
        cover = cover,
        cover_size = cover_size,
        playlist_art = playlist_art,
        m3u = m3u,
        format = format,
        bitrate = bitrate,
        samplerate = samplerate,
        normalize = normalize,
        embed_cover = embed_cover,
        conv_out = conv_out,
        after_dl = after_dl,
        yt_browser = yt_browser,
        yt_cookies = yt_cookies,
        setup_done = setup_done,
    };

    public SignIn ToSignIn() => yt_browser switch
    {
        "Firefox" => new SignIn(Browser: "firefox"),
        "cookies.txt file" when !string.IsNullOrWhiteSpace(yt_cookies) => new SignIn(CookieFile: yt_cookies),
        _ => new SignIn(),
    };

    public TagOptions ToTagOptions() => new(
        Cover: cover == "Cover Art Archive" ? "caa" : "spotify",
        CoverSize: cover_size,
        PlaylistArt: playlist_art switch { "Album mosaic" => "mosaic", "None" => "none", _ => "spotify" },
        Genres: genres,
        Keep: keep,
        M3u: m3u);

    public ConvertOptions ToConvertOptions(bool overwrite = false) => new(
        Format: format,
        Bitrate: int.TryParse(bitrate, out var b) && b > 0 ? b : 192,
        SampleRate: int.TryParse(samplerate, out var sr) ? sr : 0,
        Normalize: normalize,
        Cover: embed_cover,
        Out: string.IsNullOrWhiteSpace(conv_out) ? null : conv_out.Trim(),
        Overwrite: overwrite);
}
