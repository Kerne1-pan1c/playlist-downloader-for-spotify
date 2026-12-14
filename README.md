<p align="center"><img src="docs/images/logo.png" width="112" alt="Logo"></p>

<h1 align="center">Playlist Downloader for Spotify</h1>

Paste a public Spotify playlist link, get the songs as tagged files on your PC.
A small Windows app; no Spotify account needed.

### [⬇ Download for Windows](https://github.com/Kerne1-pan1c/playlist-downloader-for-spotify/releases/latest)

![The Playlist Downloader for Spotify window](docs/images/main-window.png)

## Use

1. Run the setup file from the link above (Windows 10 or 11, 64-bit).
2. Paste a playlist link and press **Download**. On first run, a short wizard asks about the save folder, tags and conversion.
3. Press **Open folder** when it is done to view the downloaded playlist files.

The setup file is not code-signed, so Windows may say "Windows protected your PC".
Choose **More info → Run anyway** if you trust it, or [build it yourself](#build-it-yourself).

## Functionality

- M4A files with title, artist, album, year, track number and cover art
- Playlist art and an `.m3u8` file in the playlist's order
- Stop any time; running it again only fetches what is missing
- Optional copies in MP3, AAC, Opus, Ogg, FLAC, ALAC or WAV

## Screenshots

| First run: where to save | Tags and artwork |
|---|---|
| ![First-run setup](docs/images/wizard-1.png) | ![Tags and artwork settings](docs/images/settings-tags.png) |

**Convert to other formats**

<img src="docs/images/settings-convert.png" width="560" alt="Convert settings">

## Caveats

- The songs come from **YouTube Music**, not Spotify. Each one is matched by title, artist and
  length. Check the yellow lines: a live version or remix can slip through.
- Quality is YouTube's, about 128–160 kbps. Converting to FLAC cannot add quality.
- Spotify and YouTube change things, so the app can break until it is updated.
- Problems: [troubleshooting](docs/troubleshooting.md). Internals: [how it works](docs/how-it-works.md).

## Build it yourself

Install the [.NET 10 SDK or newer](https://dotnet.microsoft.com/download) and
[Inno Setup 6 or newer](https://jrsoftware.org/isinfo.php), then:

```powershell
.\tools\build_installer.ps1
```

It downloads pinned copies of yt-dlp, Node.js and FFmpeg, checks their hashes and writes the
setup file to `artifacts\installer\`. Tests: `dotnet run --project app/Tests`.

## Legal

Not affiliated with Spotify or YouTube. Downloading may break their terms and, where you live,
copyright law. Only download music you have the right to. Read the [disclaimer](DISCLAIMER.md).

Public domain ([Unlicense](LICENSE)); parts keep an MIT notice. Based on
[spotify-playlist-downloader](https://github.com/supersu-man/spotify-playlist-downloader).
Bundled software: [third-party notices](THIRD_PARTY_NOTICES.md).
