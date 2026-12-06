# Claude Code instructions — OpenWallpaperEngine

## Project mission
Build an independent, open-source live wallpaper application for Windows 10 and Windows 11. The intended breadth of features is comparable to desktop wallpaper products (web, video, interactive, multi-monitor, playback policies, playlists and extensions), but all code, names, UI, assets and package formats must be independently created. This repository is not affiliated with Wallpaper Engine.

## Current reality
This repository is an early scaffold, not a finished wallpaper engine:
- WPF/.NET 10 desktop shell exists.
- Core library scans one-level package folders and validates manifest entry paths.
- WebView2 preview for local HTML wallpaper exists.
- Win32 monitor enumeration exists.
- Actual desktop attachment behind icons, video playback, per-monitor rendering, pause policies, plugin API, installer and robust content isolation do not exist yet.
Never describe a planned feature as implemented.

## Tech stack
- Windows 11 primary; Windows 10 support subject to the official .NET 10 OS matrix (LTSC/Enterprise releases only)
- .NET 10 LTS, C#, WPF
- WebView2 for web wallpapers
- Win32 interop isolated in `OpenWallpaperEngine.Platform.Windows`
- GPL-3.0-only

## Architecture rules
- `Core`: domain types, manifest parsing/validation, renderer contracts, playback policy; no WPF or Win32 references.
- `Platform.Windows`: Win32 APIs, monitor/DPI handling, desktop host integration, foreground/fullscreen detection.
- `App`: WPF UI, application lifecycle, settings and user workflows.
- `WallpaperHost` (future project): renderer lifecycle and per-monitor rendering surfaces.
- `Infrastructure` (future project): settings persistence, import/export, logging and update metadata.
- `tests`: deterministic unit tests for Core and integration tests where practical.

## Safety and reliability requirements
1. Wallpaper bundles are untrusted active content. Do not expose native host objects to web wallpaper JavaScript by default.
2. Validate manifests and canonicalize package paths. Reject rooted paths and traversal. Add tests for malformed manifests and path edge cases.
3. Never silently execute installers, scripts or downloaded files from a wallpaper package.
4. Do not add unrestricted filesystem access or arbitrary external navigation to WebView2.
5. Do not claim WebView2 is a complete security sandbox. Document residual risks and add explicit opt-in for any future network capability.
6. Keep Win32 calls behind interfaces and handle Explorer restarts, monitor topology changes, mixed DPI, virtual desktops and shutdown cleanly.
7. Do not block the WPF dispatcher. Use async APIs for I/O and renderer operations.
8. Dispose native handles, event subscriptions, timers and WebView2 instances deterministically.

## Coding rules
- Enable nullable reference types.
- Prefer small, independently buildable changes.
- Explain new NuGet dependencies and check their licenses/maintenance status.
- Add XML documentation to public APIs.
- Keep logging useful but avoid logging user wallpaper contents or sensitive paths unnecessarily.
- Run `dotnet build .\OpenWallpaperEngine.sln -c Release` and `dotnet test .\OpenWallpaperEngine.sln -c Release` after changes. If the environment cannot run Windows/WPF builds, state that limitation instead of claiming success.
- Update README and `docs/ARCHITECTURE.md` when behavior or architecture changes.

## Suggested implementation order
1. **Finish core tests and diagnostics:** manifest parsing, path validation and package error reporting.
2. **Renderer abstraction:** define `IWallpaperRenderer`, `IRendererFactory`, renderer lifecycle, pause/resume and resize contracts.
3. **Web renderer lifecycle:** create managed WebView2 instances in a dedicated host window; handle shutdown and device/display changes.
4. **Windows desktop host:** research and implement a robust WorkerW/Progman approach isolated in Platform.Windows. Test Windows 10 and Windows 11. Do not assume one fixed HWND or undocumented behavior without fallback. Keep preview mode if desktop hosting fails.
5. **Multi-monitor host:** one rendering surface per selected monitor; handle mixed DPI and hotplug.
6. **Video renderer:** choose a maintained backend only after comparing licensing, codecs, hardware acceleration and redistribution constraints.
7. **Playback policies:** fullscreen/game detection, battery saver, lock/workstation state and user-configurable behavior.
8. **Library UX:** import/export, playlists, tags, favorites, search and settings.
9. **Plugin API and packaging:** versioned extension contracts, installer/portable build, diagnostics and release workflow.

## First task
Inspect the current source and tests. Build a concise implementation plan, then complete milestone 1: add focused unit tests for `WallpaperLibraryService.TryResolveEntryPath` and `Load`, fix any defects they reveal, and add diagnostics for rejected packages without exposing untrusted content. Run build and tests where the environment supports them. Do not start WorkerW integration until the Core tests are in place.
