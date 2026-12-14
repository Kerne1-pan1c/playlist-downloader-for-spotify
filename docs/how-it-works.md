# How it works

A C# / .NET 10 WPF app in `app/`. The window is in `app/`, everything else in `app/Engine/`.

1. **Read the playlist.** The app does what Spotify's web player does for a logged-out visitor:
   it gets an anonymous token and asks for the playlist 50 songs at a time. This relies on
   undocumented internals and is the part most likely to break.
2. **Match.** It searches YouTube Music's songs for "title artist" and ranks up to five results
   by title, artist, version words (live, remix, ...) and length.
3. **Download.** yt-dlp fetches the best M4A stream, without re-encoding where possible. Each song
   is written under a temporary `_part_` name, tagged, then renamed.
4. **Tag.** Tags and covers are written into the M4A file. Genres (MusicBrainz) and larger covers
   (Cover Art Archive) are optional.
5. **Convert** (optional). FFmpeg makes copies in another format in a subfolder.

Each playlist folder keeps `_tracks.json`, `_playlist.json` and `_done.jsonl`. They are the track
list and the record of what is done; keep them so that running again works.
