# Contributing

- Keep changes small and say how you tested them.
- `dotnet run --project app/Tests` must pass (put FFmpeg on PATH, or some tests are skipped).
  `dotnet run --project app/Tests -- --live <empty folder>` downloads two real songs.
- No telemetry. The app must keep working without any login.
- Nothing aimed at getting around paywalls or DRM.
- The bundled tools are pinned in `tools/build_installer.ps1` by URL and SHA-256. FFmpeg build
  downloads get removed upstream after a while; if the build fails there, update the pin.

By contributing you release your work into the public domain under the Unlicense.
