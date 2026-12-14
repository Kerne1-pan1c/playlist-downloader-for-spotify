# Troubleshooting

| What you see | Likely cause | What to do |
|---|---|---|
| `Spotify refused the guest token` | Spotify changed something | Check for a newer release, or open an issue |
| `Playlist not found or private` | Private playlist, or an album or song link | Make it public and use a playlist link |
| Many `FAILED ... HTTP Error 403`, or "confirm you're not a bot" | YouTube is limiting you | Stop, wait an hour, try again with 2–3 parallel downloads |
| `age-restricted, needs a YouTube sign-in` | The video is 18+ | Settings → sign in with Firefox or a cookies.txt file, then Download again |
| `no YouTube Music results` | The song is not on YouTube Music | Find it elsewhere |
| The wrong version of a song | The search matched another one | Move the file out of the playlist folder and Download again |
| `FFmpeg wasn't found` or `yt-dlp wasn't found` | The install is incomplete | Reinstall |

**Conversion stops because artwork or a playlist was edited:** convert into a new, empty folder,
or use **Redo all** if you are happy to replace your edits.
