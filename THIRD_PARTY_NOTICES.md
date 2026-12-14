# Third-party notices

The Windows installer bundles the following separately licensed executables. Their full
license texts are installed in the app's `licenses` directory.

| Component | Bundled version | License | Source |
|---|---|---|---|
| yt-dlp | 2026.12.12 | Unlicense | [Release](https://github.com/yt-dlp/yt-dlp/releases/tag/2026.12.12) |
| Node.js | 26.15.0 x64 | MIT | [Official distribution](https://nodejs.org/dist/v26.15.0/) |
| FFmpeg | n8.1.4-24-ge1b5b997de, Windows x64 shared LGPL build | LGPL-3.0 | [Build](https://github.com/BtbN/FFmpeg-Builds/releases/tag/autobuild-2026-12-14-12-45), [FFmpeg source commit](https://github.com/FFmpeg/FFmpeg/commit/e1b5b997dee0661170964a965341a55672c39dcf) |
| BtbN FFmpeg-Builds | installer build source | MIT | [Source](https://github.com/BtbN/FFmpeg-Builds) |

The build downloads version-pinned binaries and verifies their SHA-256 checksums before
including them. The FFmpeg package uses the shared LGPL build, not a GPL build.

## Credits

- [spotify-playlist-downloader](https://github.com/supersu-man/spotify-playlist-downloader) by
  Sumanth Perambuduri (MIT): the way the playlist is read is based on it. Its notice is in
  [LICENSE](LICENSE).
- [ytmusicapi](https://github.com/sigma67/ytmusicapi) (MIT): the YouTube Music search request
  follows it.
- [MusicBrainz](https://musicbrainz.org) and the [Cover Art Archive](https://coverartarchive.org):
  optional genres and album covers. Images belong to their copyright holders.
