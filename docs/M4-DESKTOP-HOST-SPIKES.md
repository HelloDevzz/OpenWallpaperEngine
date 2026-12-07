# M4 desktop host: research spikes (M4.0 – M4.0.2)

These spikes investigated hosting a wallpaper window behind the desktop icons (WorkerW/Progman) before any implementation. The prototypes were throw-away code outside the repository, so no spike code is part of this repository. **Desktop hosting is still not implemented** (M4.1 has not started).

Test environment for every spike: Windows 11 Pro 25H2 (build 26200), one monitor 1920×1080 at 96 DPI (100 %), WebView2 Runtime 158.0.4370.61, WebView2 SDK 1.0.4370.26. The Wallpaper Engine service was installed and running, but its wallpaper process (`wallpaper32`/`wallpaper64`) was not running during any test. The results apply only to this environment.

## M4.0: WorkerW behavior spike

| Finding | Result |
|---|---|
| WorkerW discovery | Passed. `SendMessageTimeout(Progman, 0x052C, …, SMTO_ABORTIFHUNG, 1000)` returned at once. Afterwards one `WorkerW` existed as a **child of `Progman`** (not a top-level window), owned by Explorer's desktop thread. Sending `0x052C` again did not create a second WorkerW. |
| Plain GDI child vs layered child | Different. With Show desktop (Win+D), a plain GDI child window of WorkerW was not visible on screen (0/25 sample points). The same window with `WS_EX_LAYERED` was visible (25/25). |
| Task View (Win+Tab) | Limitation: the test window was not visible while Task View was open (0/25 sample points; Task View covers the desktop). |
| Explorer restart, virtual desktops | Not tested in this spike (see M4.0.2). |

## M4.0.1: WebView2 compatibility spike

| Finding | Result |
|---|---|
| Rendering in a WorkerW child HWND | Works. A WebView2 controller in a host window that is a child of WorkerW rendered. |
| Host style | A plain host (no `WS_EX_LAYERED`) renders WebView2 content. The layered style is not needed for WebView2. |
| Transparent background | Not supported as required in HWND (windowed) hosting mode. |
| Input | Mouse and keyboard input did not reach the page in WorkerW. The desktop icon layer (`SysListView32`) receives the mouse. |
| GPU acceleration | Works. WebGL2 ran on the hardware GPU; `edge://gpu` reported hardware acceleration. |
| Resize, dispose/recreate | Passed (3 dispose/recreate cycles with a new environment and a new host each time). |
| Handle count | The test process handle count grew slightly over the cycles. This is not enough evidence to call it a leak. |
| Wallpaper Engine compatibility | Not concluded. Its wallpaper process was not running during the test. |

## M4.0.2: lifecycle and virtual desktop spike

| Test | Result |
|---|---|
| T1 WorkerW discovery | Passed |
| T2 Host lifecycle | Passed |
| T3 WebView2 ×5 | Passed |
| T4 Virtual desktop | Passed |
| T5 Explorer restart | **Partial** |
| T6 Input and responsiveness | Passed |
| T7 Cleanup | Passed |

Details:

- **T4 (virtual desktops).** Tested with one monitor (1920×1080, 96 DPI) and two virtual desktops, one created for the test with Win+Ctrl+D. Each desktop was checked twice (four scenarios: original, new, original again, new again). In every scenario the host and WebView2 rendered and the animation ran (25/25 sample points). `Progman`, WorkerW, the desktop icon windows and the host kept the same HWNDs on both desktops, so the host did not need to be recreated or re-attached when the desktop changed. Each check ran 2 seconds after the switch, so **nothing can be concluded about flicker during the transition**.
- **T6 (input).** Input still does not reach WebView2 in WorkerW, so render-only is the default.
- **T5 (Explorer restart).** Explorer was restarted once. Recovery worked: a new `Progman`, a new WorkerW (only after sending `0x052C` again) and a new host with WebView2 were created, and it rendered.
  - After Explorer was terminated, the old host HWND still existed with parent 0; it was not destroyed with Explorer's windows. The app must detect this and destroy it.
  - **`TaskbarCreated` is not confirmed.** The prototype's listener window was destroyed before the broadcast because of a prototype bug.
  - A shell HWND/PID watchdog must therefore be the main detection mechanism, with `TaskbarCreated` only as an extra notification.
  - T5 stays **Partial**, not Passed.

## Known limitations (not tested)

None of the following has been tested. Nothing in this document means they work:

- Windows 10
- Multiple monitors
- Mixed DPI
- More than two virtual desktops
- Flicker during a virtual desktop transition
- Wallpaper Engine running its wallpaper at the same time
- Interactive wallpaper input
- Long-term resource leaks
- Repeated Explorer restarts

## Implications for M4.1

These are design decisions for M4.1, not implemented code. The names are planned names.

1. `WorkerWDiscovery` must find the HWNDs again after every Explorer restart. It must never reuse an old HWND.
2. `DesktopHostWindow` owns the host HWND.
3. The renderer borrows the HWND and must not destroy it.
4. The renderer is disposed before the host HWND is destroyed.
5. `ShellLifecycleMonitor` checks the shell HWND and process ID (`Progman`, Explorer PID).
6. Do not rely only on `WM_DESTROY` from Explorer: the host survived Explorer ending with parent 0.
7. `TaskbarCreated` is an extra notification, not the only source of truth.
8. Render-only is the default (no input to the wallpaper).
9. Do not use `GetWindowDesktopId` on a child HWND to make lifecycle decisions. For the host, WorkerW and `Progman` it returned `TYPE_E_ELEMENTNOTFOUND` (`0x8002802B`).
10. M4.1 should include a soak test of at least 50 cycles.
