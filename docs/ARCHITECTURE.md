# Architecture

## Current projects

- **OpenWallpaperEngine.Core** — wallpaper manifest model and library discovery/path validation. It has no WPF or Win32 dependency.
  - `WallpaperLibraryService.Scan/ScanAsync` returns a `LibraryScanResult` with one `PackageLoadResult` per package folder (`PackageErrorCode` + content-free message). `Load` keeps returning only accepted manifests.
  - Check order per package: links anywhere in the package tree (before any file is read) → manifest present → size ≤ 64 KiB → JSON object → required fields (`id`, `title`, `type`, `entry`) → supported type → entry path → duplicate id (first folder by name wins).
  - Entry paths: rooted, drive-relative, UNC/device forms and characters invalid in file names (including `:`, `*`, `?`) are rejected; containment uses `Path.GetRelativePath`, not a string prefix; each segment to the entry is checked for links.
  - Only symbolic links and junctions (entries with a `LinkTarget`) are rejected; other reparse points such as OneDrive placeholders are allowed.
- **OpenWallpaperEngine.Platform.Windows** — Windows-only facilities; currently contains Win32 monitor enumeration and read-only window-handle checks (`Windowing/NativeWindow`) used by the web renderer.
- **OpenWallpaperEngine.WallpaperHost** — the web renderer foundation (M3.1) with security hardening (M3.2), used by the App's preview windows (M3.3). It is the only project that references WebView2 code.
  - `WebRenderer` is a WebView2 renderer on `WallpaperRendererBase`.
  - Each package is served on its own origin (`https://w-<hash>.invalid/`) through `WebResourceRequested`, not virtual host mapping.
  - `WebResourceServer` re-validates every request with `WallpaperLibraryService.ResolveEntryPath` and refuses other origins with 403.
  - Every response it creates, error responses included, carries the Content-Security-Policy and `Referrer-Policy` from `WebContentPolicy` (see [Web renderer security policy](#web-renderer-security-policy)).
  - Request and stream limits, the full-response byte budget, and size limits for whole files and Range chunks are in `WebResourceLimits`. Their measured limits are listed in [KNOWN-ISSUES.md](KNOWN-ISSUES.md).
  - `ShutdownCoordinator` runs the application shutdown phases in order: stop new renderers, dispose renderers, wait for WebView2 creations and the browser process.
  - `WallpaperSessionHost` starts a renderer (factory → register with the coordinator → Initialize → Load) and stops it (Dispose → unregister). A start that fails, is cancelled or meets shutdown disposes its renderer before the exception is rethrown. Stop is safe to call more than once.
- **OpenWallpaperEngine.WallpaperHost.Tests** — unit tests and WebView2 integration tests for the web renderer. The integration tests are skipped when no WebView2 Runtime is installed; stress tests run only with `OPENWALLPAPERENGINE_STRESS_TESTS=1`.
- **OpenWallpaperEngine.App** — WPF shell, library UI and preview windows (see [App integration](#app-integration)). It has no direct WebView2 reference or code.
- **OpenWallpaperEngine.Core.Tests** — unit tests for path validation, discovery and the renderer lifecycle (with a fake renderer).

## Planned projects

- **WallpaperHost (remaining)** — per-monitor surfaces, desktop attachment and coordination.
- **Infrastructure** — configuration, logging, import/export and update metadata.

## Renderer contract

Defined in `OpenWallpaperEngine.Core.Rendering`. The web renderer (`WallpaperHost.Web.WebRenderer`) is the only concrete renderer; the App creates it through `RendererFactory`. No video renderer exists.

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

## App integration

The App composes one `WebViewEnvironmentProvider` (user data folder `%LOCALAPPDATA%\OpenWallpaperEngine\WebView2`, default `WebResourceLimits`), one `ShutdownCoordinator`, a `RendererFactory` with the `WebRendererProvider`, and a `WallpaperSessionHost`. Everything runs on the WPF UI thread.

| Event | What the App does |
|---|---|
| **Preview** | Opens a normal (not topmost, not desktop-attached) window on the display chosen in the picker; on `Loaded` builds a `RendererContext` (monitor bounds, window DPI), lends the window's HWND as the `WebViewSurface` and calls `StartAsync`. Several previews may run at once, on one or more displays. |
| Window resized | Reads the client size in raw pixels (`GetClientRect`) and the window DPI (`GetDpiForWindow`) through `Platform.Windows`, then `ResizeAsync`. Skipped while minimized or not Running/Paused. |
| Minimize / restore | `PauseAsync` / `ResumeAsync`. |
| Renderer `Failed` | Shows a fixed message (no paths or package content), then closes the window. |
| Window closing | Cancels the close, cancels a start still running, waits for it, calls `StopAsync`, then closes. The renderer is always disposed before its HWND is destroyed. Close requests while a stop runs are ignored. |
| Main window closing | Cancels the close and awaits `ShutdownCoordinator.ShutdownAsync()`, then exits. It never exits on a timeout. After `WarningDelay` (10 s) the status bar says shutdown is still waiting and shows **Force exit (unsafe)**; after confirmation it calls `ForceExit()` and exits without waiting. A watchdog thread (`ShutdownWatchdog`) also starts. If the UI thread has not answered for 5 s after `WarningDelay` (WebView2 can block it in synchronous calls), the watchdog shows the same Yes/No question from its own thread and exits with `Environment.Exit(1)` only on Yes. After No it asks again only if the UI thread is still blocked 10 s later. `App.ConfirmForceExit` allows one question at a time, from either thread, and none once exiting. If the dispatcher has shut down, or a ping is aborted while the watchdog waits, the watchdog stops without asking. A Yes that arrives after shutdown reached `ReadyToExit` does not make the exit unsafe: `ForceExit()` leaves that state unchanged, so the app exits normally with code 0. |

The App is System DPI aware (no per-monitor manifest); see [KNOWN-ISSUES.md](KNOWN-ISSUES.md#app-integration).

## Windows desktop hosting

The current application uses a normal preview window. Desktop attachment behind icons is not implemented. WorkerW/Progman integration must be isolated in `Platform.Windows` and must:

- discover the relevant shell host dynamically instead of assuming a fixed HWND;
- handle Explorer restarts, display topology changes and mixed DPI;
- avoid stealing focus and preserve icon interaction;
- clean up windows and hooks during shutdown;
- fall back to preview mode if desktop hosting cannot be initialized;
- be tested on Windows 10 and Windows 11.

### Design decisions from the M4.0–M4.0.2 spikes

The spikes ran on Windows 11 with one monitor only; results and limitations are in [M4-DESKTOP-HOST-SPIKES.md](M4-DESKTOP-HOST-SPIKES.md). None of the following is implemented yet; the type names are planned names for M4.1.

- **Ownership.** `DesktopHostWindow` owns the host HWND. The renderer borrows it, never destroys it, and is disposed before the host HWND is destroyed (the same rule the preview window follows today).
- **Discovery.** `WorkerWDiscovery` finds `Progman` and WorkerW again after every Explorer restart and never reuses an old HWND. A new WorkerW appears only after `0x052C` is sent again.
- **Explorer restart detection.** `ShellLifecycleMonitor` watches the shell HWND and the Explorer process ID as the main mechanism. `TaskbarCreated` is an extra notification only (not confirmed in the spike). Do not rely only on `WM_DESTROY`: in the spike the host survived Explorer's termination with parent 0, so the host must detect this and destroy itself.
- **Input.** Render-only is the default: input did not reach WebView2 in WorkerW.
- **Virtual desktops.** `Progman`, WorkerW and the host kept the same HWNDs on both virtual desktops, so no re-attach is needed when the desktop changes. Do not use `GetWindowDesktopId` on a child HWND to make lifecycle decisions.
- **Testing.** M4.1 should include a soak test of at least 50 cycles.

## Security

Wallpaper bundles are untrusted active content. Validate manifest fields and canonicalized paths. Do not expose WebView2 host objects by default. Restrict top-level navigation and new windows. These controls are defense-in-depth, not a complete sandbox; document residual risks.

### Web renderer security policy

These are the controls of `WebRenderer` (M3.2). The App preview uses them since M3.3. Each layer is covered by an integration test against the real WebView2 Runtime (`WebRendererSecurityTests.cs`).

| Area | Controls |
|---|---|
| Content Security Policy | Sent as a header on every response: `default-src`, `connect-src` and `frame-src` are `'self'`; images, media and fonts also allow `data:` (images and media also `blob:`); `worker-src`, `object-src`, `form-action` and `manifest-src` are `'none'`. Inline script and `eval` are allowed for compatibility, so CSP is not an XSS defence here. The page cannot remove a header policy. `Referrer-Policy: no-referrer`. |
| Network | Only the package origin is served. Other http(s) requests that reach the handler get 403, and CSP stops fetch, XHR, WebSocket (`ws:` and `wss:`), EventSource, beacons, images, scripts, styles, fonts, media, prefetch and form posts before they are sent. No browser arguments are set. **Network egress is not fully prevented:** a blocked navigation or `<link rel=preconnect>` can still open a TCP connection and resolve a host name through DNS (no request data is sent), and WebRTC is not blocked. |
| Workers | Dedicated, shared and service workers are all blocked by `worker-src 'none'`, including `blob:` and `data:` workers. There is no `SharedWorker`/`ServiceWorker` request filter: the SDK says to add one on only one CoreWebView2 per profile, and no worker can start. |
| Navigation and frames | Top-level and frame navigations outside the package origin are cancelled (`about:blank` and `about:srcdoc` frames are allowed). New windows are refused. External URI schemes are cancelled twice: by the navigation handlers and by `LaunchingExternalUriScheme`. Swipe navigation and the built-in error page are off. |
| Downloads | Every download is cancelled. Browser accelerator keys (print, save, reload, DevTools) are off. |
| Permissions and UI | Every permission request is denied. Screen capture (`getDisplayMedia`) is cancelled through `ScreenCaptureStarting`. Script dialogs are suppressed: `alert` returns at once, `confirm` returns false, `prompt` returns null. Autofill, password saving, zoom, pinch zoom, the status bar and context menus are off. |
| Local files | No `file:` URL can be loaded or navigated to, and dropping files on the view is off (`AllowExternalDrop`). |
| Host access | No host objects are added and host object access is off; web messages are off and nothing the page posts reaches the host. `window.chrome.webview` still exists in the page, and with web messages off its `postMessage` returns without error on Runtime 158, although the SDK says it throws. DevTools are off. |
| Process isolation | The Chromium sandbox stays on; renderer processes run at Untrusted integrity (measured). |

Residual risks of the web renderer are listed in [KNOWN-ISSUES.md](KNOWN-ISSUES.md#web-renderer-security-residual-risks).

Known residual risks of package validation: it runs at scan time only (TOCTOU — a link added afterwards is not seen until the next scan, so renderers must enforce containment again on every file request); hard links are not detected. The web renderer re-validates every file request, so a file request cannot leave the package even after a change. Any network access should be explicit and configurable.
