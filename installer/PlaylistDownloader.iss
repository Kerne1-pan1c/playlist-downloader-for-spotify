#ifndef AppVersion
  #define AppVersion "0.1.1"
#endif
#ifndef PayloadDir
  #error "Pass /DPayloadDir=<installer payload directory>."
#endif
#ifndef OutputDir
  #error "Pass /DOutputDir=<installer output directory>."
#endif
#ifndef RepoDir
  #error "Pass /DRepoDir=<repository root>."
#endif

[Setup]
AppId={{ED07C22C-47C3-4906-8C5E-0A93A93F7136}
AppName=Playlist Downloader for Spotify
AppVersion={#AppVersion}
AppPublisher=playlist-dl contributors
DefaultDirName={localappdata}\Programs\Playlist Downloader for Spotify
DefaultGroupName=Playlist Downloader for Spotify
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
UninstallDisplayIcon={app}\PlaylistDownloader.exe
SetupIconFile={#RepoDir}\assets\icon.ico
LicenseFile={#RepoDir}\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=PlaylistDownloaderForSpotify-Setup-{#AppVersion}-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Playlist Downloader for Spotify"; Filename: "{app}\PlaylistDownloader.exe"
Name: "{autodesktop}\Playlist Downloader for Spotify"; Filename: "{app}\PlaylistDownloader.exe"; Tasks: desktopicon

[Run]
; Started through Explorer so the app does not inherit Setup's RedirectionGuard, which would stop
; it and its helpers from following the user's own folder links.
Filename: "{win}\explorer.exe"; Parameters: """{app}\PlaylistDownloader.exe"""; Description: "Launch Playlist Downloader for Spotify"; Flags: postinstall nowait skipifsilent
