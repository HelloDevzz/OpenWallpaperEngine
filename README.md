# OpenWallpaperEngine

An independent, open-source live wallpaper application for Windows 10 and Windows 11. The goal is to build a capable desktop wallpaper platform with web, video, interactive, multi-monitor and plugin support.

This project is **not affiliated with Wallpaper Engine**. It does not use its source code, proprietary assets, branding or private package formats.

> **Windows 10 compatibility note:** Microsoft currently limits .NET 10 support on Windows 10 to listed LTSC/Enterprise releases. Windows 11 is the primary target. Other Windows 10 editions may not be officially supported by the .NET runtime.

> **Development status: prototype / early scaffold.** The current build provides a WPF library shell, local wallpaper manifest scanning, a preview window for HTML wallpapers on a chosen display (through the web renderer in `WallpaperHost`), and Windows monitor enumeration. It does **not** yet set wallpapers behind desktop icons, play video wallpapers, or provide production-grade isolation for third-party wallpaper content.

## Features in this starter

- Windows 10 / 11 WPF desktop shell (.NET 10)
- Wallpaper library in `Documents\OpenWallpaperEngine\Wallpapers`
- JSON package manifests (`wallpaper.json`)
- HTML/CSS/JavaScript wallpaper preview in a normal window on the selected display, using the WebView2 web renderer (each package on its own origin, with the security policy below); minimizing the window pauses the wallpaper
- Safe exit: closing the app disposes every wallpaper and waits for WebView2; if that takes over 10 seconds, a **Force exit (unsafe)** button appears. If the app itself stops responding while it waits, a separate force-exit question appears instead. The app never force-exits without your confirmation
- Package validation: required fields, supported type (`web`), 64 KiB manifest limit, duplicate ids, rooted/traversal/invalid entry paths, and rejection of any symbolic link or junction inside a package
- Per-package diagnostics: each rejected package reports an error code and a fixed message (no paths or manifest content). The main window status bar is wired to show the number of rejected packages, with the reasons in a tooltip; this UI code compiles but has not yet been verified in a running app
- Basic monitor enumeration through Win32 APIs
- Renderer contracts in Core (`IWallpaperRenderer`, `IRendererFactory`, lifecycle base class); the web renderer is the only implementation, and no video renderer exists
- GPL-3.0-only license

## Planned feature set

| Area | Planned capability | Status |
|---|---|---|
| Wallpaper formats | HTML/CSS/JS, MP4/WebM, GIF, images, 2D/3D scenes | Web preview prototype only |
| Desktop hosting | Wallpaper behind desktop icons (WorkerW/Progman) | Not implemented; research spikes done (see below) |
| Displays | Per-monitor wallpaper and mixed-DPI handling | Enumeration prototype only |
| Playback | Pause on fullscreen apps, games, battery saver, lock screen | Not implemented |
| Library | Import/export, playlists, tags, search and favorites | Basic scan only |
| Customization | Per-wallpaper properties and settings | Not implemented |
| Extensions | Renderer/plugin API | Planned |
| Distribution | Installer, portable build and update channel | Not implemented |

## Milestone status

| Milestone | Status |
|---|---|
| M0–M3.3: scaffold, package validation, renderer contracts, web renderer, security hardening, app preview integration | Complete |
| M4: Desktop Host | In progress |
| ├ M4.0 WorkerW behavior spike | Spike completed |
| ├ M4.0.1 WebView2 compatibility spike | Spike completed |
| ├ M4.0.2 Lifecycle and virtual desktop spike | Spike completed; Explorer restart test Partial |
| └ M4.1 Desktop host implementation | Not started |
| M5: DPI and PerMonitorV2 | Planned |

The spikes ran on Windows 11 only, with one monitor at 96 DPI. Windows 10, multiple monitors and mixed DPI have not been tested. Results, limitations and the design decisions for M4.1 are in [docs/M4-DESKTOP-HOST-SPIKES.md](docs/M4-DESKTOP-HOST-SPIKES.md).

## Requirements

- Windows 11, or a Windows 10 edition/version listed in the current .NET 10 support matrix (Windows 10 support is limited to LTSC and Enterprise editions)
- .NET 10 SDK (LTS)
- Microsoft Edge WebView2 Runtime (usually preinstalled on current Windows 10/11 systems)
- Visual Studio with .NET 10 and WPF support is optional; the .NET CLI is sufficient

## Build and run

Open PowerShell in the repository folder:

```powershell
dotnet restore .\OpenWallpaperEngine.sln
dotnet build .\OpenWallpaperEngine.sln -c Release
dotnet run --project .\src\OpenWallpaperEngine.App\OpenWallpaperEngine.App.csproj
```

Run tests:

```powershell
dotnet test .\OpenWallpaperEngine.sln -c Release
```

## Add a web wallpaper

Create a folder under:

```text
%USERPROFILE%\Documents\OpenWallpaperEngine\Wallpapers\my-wallpaper\
```

Create `wallpaper.json`:

```json
{
  "id": "my-wallpaper",
  "title": "My Wallpaper",
  "type": "web",
  "entry": "index.html",
  "description": "A custom animated web wallpaper"
}
```

Add `index.html` to the same folder. Return to the app and select **Refresh library**, choose a display, then **Preview**. You can open several previews, on the same or different displays.

## Architecture

- `src/OpenWallpaperEngine.Core`: wallpaper manifest and library discovery logic; no UI dependencies.
- `src/OpenWallpaperEngine.Platform.Windows`: Windows-specific services such as monitor enumeration and, later, desktop hosting.
- `src/OpenWallpaperEngine.App`: WPF desktop UI; preview windows that host web renderers. It does not use WebView2 directly.
- `src/OpenWallpaperEngine.WallpaperHost`: web renderer (WebView2, per-package origin, resource limits, Content-Security-Policy and security hardening), session start/stop and ordered shutdown.
- `tests/OpenWallpaperEngine.Core.Tests`: unit tests for core validation logic.
- `tests/OpenWallpaperEngine.WallpaperHost.Tests`: unit and WebView2 integration tests for the web renderer.
- `docs/ARCHITECTURE.md`: architecture decisions and desktop-hosting notes.
- `docs/M4-DESKTOP-HOST-SPIKES.md`: results of the M4.0–M4.0.2 desktop-host research spikes.

## Important security note

Wallpaper packages can contain executable JavaScript or other active content. Treat downloaded wallpapers as untrusted. Package loading rejects links and paths that leave the package folder, but this is a load-time check: a package folder changed after scanning is not re-checked, and hard links are not detected. The preview uses the web renderer in `WallpaperHost`: each package is served on its own origin (never `file://`), with no host objects, no navigation or popups outside the package, a Content-Security-Policy, and blocked workers, downloads, permissions, screen capture, external URI schemes and script dialogs; the Chromium sandbox stays on. Wallpapers that need web workers do not work. Network egress is not fully prevented: blocked navigations can still open TCP connections and trigger DNS lookups, and WebRTC is not blocked. These and other residual risks are listed in [docs/KNOWN-ISSUES.md](docs/KNOWN-ISSUES.md). This is **not a complete security sandbox** and does not make arbitrary third-party wallpaper packages safe. Do not use this prototype as a security boundary.

## Contributing

New renderers should implement a documented abstraction in Core/WallpaperHost and keep OS-specific code in `Platform.Windows`.

## License

Licensed under the **GNU General Public License v3.0 only (GPL-3.0-only)**. See [LICENSE](LICENSE).
