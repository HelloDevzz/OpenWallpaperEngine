# Architecture

## Current projects

- **OpenWallpaperEngine.Core** — wallpaper manifest model and library discovery/path validation. It has no WPF or Win32 dependency.
- **OpenWallpaperEngine.Platform.Windows** — Windows-only facilities; currently contains Win32 monitor enumeration.
- **OpenWallpaperEngine.App** — WPF shell, library UI and WebView2 preview.
- **OpenWallpaperEngine.Core.Tests** — unit tests for path validation and discovery.

## Planned projects

- **WallpaperHost** — renderer lifecycle, per-monitor surfaces and coordination.
- **Infrastructure** — configuration, logging, import/export and update metadata.

## Renderer contract (planned)

A renderer should expose asynchronous initialize/load/pause/resume/resize/dispose operations. The host owns renderer lifetime. A renderer must not independently create desktop-level windows or bypass monitor/layout policy.

## Windows desktop hosting

The current application uses a normal preview window. Desktop attachment behind icons is not implemented. WorkerW/Progman integration must be isolated in `Platform.Windows` and must:

- discover the relevant shell host dynamically instead of assuming a fixed HWND;
- handle Explorer restarts, display topology changes and mixed DPI;
- avoid stealing focus and preserve icon interaction;
- clean up windows and hooks during shutdown;
- fall back to preview mode if desktop hosting cannot be initialized;
- be tested on Windows 10 and Windows 11.

## Security

Wallpaper bundles are untrusted active content. Validate manifest fields and canonicalized paths. Do not expose WebView2 host objects by default. Restrict top-level navigation and new windows. These controls are defense-in-depth, not a complete sandbox; document residual risks. Any network access should be explicit and configurable.
