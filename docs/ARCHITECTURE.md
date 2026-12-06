# Architecture

## Current projects

- **OpenWallpaperEngine.Core** — wallpaper manifest model and library discovery/path validation. It has no WPF or Win32 dependency.
  - `WallpaperLibraryService.Scan/ScanAsync` returns a `LibraryScanResult` with one `PackageLoadResult` per package folder (`PackageErrorCode` + content-free message). `Load` keeps returning only accepted manifests.
  - Check order per package: links anywhere in the package tree (before any file is read) → manifest present → size ≤ 64 KiB → JSON object → required fields (`id`, `title`, `type`, `entry`) → supported type → entry path → duplicate id (first folder by name wins).
  - Entry paths: rooted, drive-relative, UNC/device forms and characters invalid in file names (including `:`, `*`, `?`) are rejected; containment uses `Path.GetRelativePath`, not a string prefix; each segment to the entry is checked for links.
  - Only symbolic links and junctions (entries with a `LinkTarget`) are rejected; other reparse points such as OneDrive placeholders are allowed.
- **OpenWallpaperEngine.Platform.Windows** — Windows-only facilities; currently contains Win32 monitor enumeration.
- **OpenWallpaperEngine.App** — WPF shell, library UI and WebView2 preview.
- **OpenWallpaperEngine.Core.Tests** — unit tests for path validation, discovery and the renderer lifecycle (with a fake renderer).

## Planned projects

- **WallpaperHost** — renderer lifecycle, per-monitor surfaces and coordination.
- **Infrastructure** — configuration, logging, import/export and update metadata.

## Renderer contract

Defined in `OpenWallpaperEngine.Core.Rendering`. Only the contracts and a test fake exist; no concrete renderer (web, video) is implemented yet.

- `IWallpaperRenderer` — one wallpaper on one monitor: `InitializeAsync`, `LoadAsync`, `PauseAsync`, `ResumeAsync`, `ResizeAsync(RenderSize)`, `DisposeAsync`, plus `State`, `LastError` and a `StateChanged` diagnostics event. Every call takes a `CancellationToken`.
- `WallpaperRendererBase` — implements the lifecycle once; concrete renderers override `On…Async` hooks. It keeps the caller's synchronization context, so UI-bound renderers run their hooks on the UI thread.
- `RendererContext` — wallpaper metadata, validated entry path and type (captured at construction), `MonitorInfo` and `RendererOptions` (frame-rate cap, muted).
- `IRendererFactory` / `RendererFactory` — picks an `IRendererProvider` by wallpaper type (case-insensitive). Unsupported types throw `NotSupportedException` without echoing the type. Providers are injected as `IEnumerable<IRendererProvider>`, so any DI container works and a new renderer is one more registration.

State transitions:

| From | Call | To |
|---|---|---|
| Created | Initialize | Initializing → Ready |
| Ready | Load | Loading → Running |
| Running | Pause | Paused (no-op if already Paused) |
| Paused | Resume | Running (no-op if already Running) |
| Ready, Running, Paused | Resize | unchanged |
| any | Dispose | Disposed (idempotent; cancels a running call and waits for it) |
| a call throws or is cancelled while running | — | Failed (only Dispose allowed; create a new renderer to retry) |

Rules: calls are serialized (a second call waits for the first); a call not allowed in the current state throws `InvalidOperationException` and changes nothing; a token cancelled before the call starts changes nothing; any call after disposal throws `ObjectDisposedException`; `OnDisposeAsync` runs exactly once in every state, and its errors are recorded in `LastError` instead of thrown.

The host owns renderer lifetime. A renderer must not independently create desktop-level windows or bypass monitor/layout policy. Multi-monitor support means one renderer per monitor, each with its own `RendererContext`.

## Windows desktop hosting

The current application uses a normal preview window. Desktop attachment behind icons is not implemented. WorkerW/Progman integration must be isolated in `Platform.Windows` and must:

- discover the relevant shell host dynamically instead of assuming a fixed HWND;
- handle Explorer restarts, display topology changes and mixed DPI;
- avoid stealing focus and preserve icon interaction;
- clean up windows and hooks during shutdown;
- fall back to preview mode if desktop hosting cannot be initialized;
- be tested on Windows 10 and Windows 11.

## Security

Wallpaper bundles are untrusted active content. Validate manifest fields and canonicalized paths. Do not expose WebView2 host objects by default. Restrict top-level navigation and new windows. These controls are defense-in-depth, not a complete sandbox; document residual risks.

Known residual risks of package validation: it runs at scan time only (TOCTOU — a link added afterwards is not seen until the next scan, so renderers must enforce containment again on every file request); hard links are not detected; WebView2 preview navigation still uses its own string-prefix check and is scheduled for hardening with the web renderer. Any network access should be explicit and configurable.
