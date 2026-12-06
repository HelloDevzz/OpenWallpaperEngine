# Known issues

Issues and limits that are known and accepted for now. Each entry says where it applies and what would change it.

The web renderer host (`OpenWallpaperEngine.WallpaperHost`) is not yet wired into the app (planned for M3.3). The issues below apply to that project and its tests.

## Web renderer: package file responses

### HTTP 413 is used for a GET response that is too large

**Behavior:** Some requests for a package file have no usable `Range` header. If the file is larger than `WebResourceLimits.MaxFullResponseBytes` (default 32 MiB), the host answers:

- `413 Content Too Large`
- an empty body
- `Accept-Ranges: bytes`

The page can still read the file with Range requests.

**Why this deviates from the standard:** RFC 9110 (section 15.5.14) defines 413 for request content that the server refuses to process. It does not cover a response that the server refuses to send. No standard status code fits the case "this resource exists, but must be requested in ranges".

**Effect:**

- Pages and libraries that treat 413 as an upload error may show a misleading message.
- Generic fetch code that does not read `Accept-Ranges` will not retry with a Range request.
- Media elements (`<video>`, `<audio>`) are not affected. They always send Range requests.

**Why 413 is kept:** the M3.1 remediation chose and approved it. Before changing the code, record any change of status code (for example to 403 or 416) as a decision.

### Range responses may be shorter than requested

The host serves at most `MaxRangeChunkBytes` (default 2 MiB) per 206 response. `Content-Range` states the bytes actually sent. HTTP allows this, and media elements request the rest of the file themselves. JavaScript that assumes it gets every byte it asked for, without reading `Content-Range`, will receive less data.

### Large response bodies are buffered in the host process

**What was measured:** on WebView2 Runtime 158, a body served through `WebResourceRequested` raises the host's private memory by roughly 2.5 times the body size. The host's UI thread also stalls while the body is read. This happens even though the host's own stream does not buffer. The likely cause is buffering inside the WebView2 SDK or Runtime, but this has not been proven.

**Effect on large files:** a single 512 MiB body grew host memory by about 1.2 GB and stalled the UI thread for about 3.7 s. That is why `MaxFullResponseBytes` and `MaxRangeChunkBytes` exist.

**Full-response byte budget:** whole-file (200) bodies over `MaxUnbudgetedFullResponseBytes` (2 MiB) reserve their size before the file is opened. The budget is 32 MiB per renderer and 32 MiB for all renderers together (temporary M3.1 default, chosen from the benchmark below; it was 64 MiB before). Both are checked and taken in one step under one lock. The reservation is returned when the response stream closes. A request that does not fit waits in the request queue without holding an I/O slot. After `QueueTimeout` (5 s) it gets 503.

Measured in five runs of the `ConcurrentFullResponses_*` integration tests (32 MiB bodies, no Range):

| Scenario | Peak growth of host private bytes | Worst UI dispatcher latency | Result |
|---|---|---|---|
| 1 renderer, 12 at once | +84 to +197 MB | 225 to 709 ms | passes 5 of 5 |
| 3 renderers, 6 each (18 at once) | +163 to +183 MB | **710 to 1,403 ms** | **fails 4 of 5** (latency over 1,000 ms); 0 to 1 request per run got 503 after the queue timeout |
| 2 renderers, 6 each, byte budget off, stream limits 2 per renderer and 3 global | +116 to +159 MB | 425 to 1,022 ms | passes 5 of 5 (no latency bound in this test) |

Before the budget, 3 renderers × 6 measured +222 to +508 MB and 3.8 to 6.3 s.

**Global budget benchmark (decided: 32 MiB is the default for M3.1):** `GlobalBudgetBenchmark_ThreeRenderersBySix`.

- Setup: 3 renderers × 6 × 32 MiB, five rounds per value, same Release build and machine.
- At the time of this benchmark the default was 64 MiB, and 48 and 32 MiB were set only inside the test. The normal suite still runs 48 MiB as an experimental configuration. 64 MiB moved to the opt-in stress test `GlobalBudgetStress_ThreeRenderersBySix_Experimental64MiB`, which runs only with `OPENWALLPAPERENGINE_STRESS_TESTS=1` and is skipped otherwise.
- With 32 MiB bodies, 48 MiB admits one body at a time, the same as 32 MiB. It would differ only for mixed body sizes.

| Global budget | Peak growth | Worst UI latency | 503 (all from queue timeout) per round | Rounds passing |
|---|---|---|---|---|
| 64 MiB (old default, now experimental) | +137 to +189 MB | 711 to 1,129 ms | 0 to 2 | 3 of 5 |
| 48 MiB (experimental) | +85 to +100 MB | 329 to 932 ms | 0 to 5 | 5 of 5 |
| 32 MiB (now the default) | +95 to +130 MB | 306 to 479 ms | 0 to 3 | 5 of 5 |

In every round:

- Peak budget use never exceeded the configured value.
- Every counter was zero after dispose.
- Request completion took about 0.4 to 6.3 s.

**Mixed sizes under the default budget:** `MixedSizeBenchmark_DefaultBudget_EveryRequestServedWithinBounds`. Three renderers each fetch these files at once, 30 requests in all, with 336 MiB of budgeted bodies:

- 2 × 32 MiB
- 2 × 16 MiB
- 2 × 8 MiB
- 4 × 2 MiB (exempt)

| Round | Peak growth | Worst UI latency | 200 / 503 / queue timeouts | Slowest request: 32 / 16 / 8 / 2 MiB (ms) |
|---|---|---|---|---|
| 1 | +102.9 MB | 872 ms | 30 / 0 / 0 | 5,415 / 3,760 / 2,921 / 1,204 |
| 2 | +96.8 MB | 434 ms | 30 / 0 / 0 | 3,420 / 2,208 / 1,792 / 627 |
| 3 | +102.7 MB | 537 ms | 30 / 0 / 0 | 4,866 / 2,741 / 2,220 / 720 |
| 4 | +84.7 MB | 662 ms | 30 / 0 / 0 | 3,581 / 2,261 / 1,527 / 682 |
| 5 | +107.8 MB | 414 ms | 30 / 0 / 0 | 3,328 / 2,205 / 2,002 / 596 |

In all five rounds:

- Peak budget use was 32 MiB per renderer and 32 MiB in total.
- Every counter and the byte-waiter list were empty after dispose.

**Open issue:**

- The cause of the UI stall inside WebView2 is not proven.
- With the old 64 MiB global budget, the stall exceeded 1 s in some rounds.
- Under heavy load (18 × 32 MiB at once), some requests still wait out the 5 s queue timeout and get 503. This happened in 0 to 3 of 18 requests per round at 32 MiB.

**Remaining risks:**

- Bodies up to 2 MiB and 206 chunks (up to 2 MiB each) are not in the byte budget. They are bounded only by the stream limits (64 per renderer, 256 in total), so in theory 256 × 2 MiB can be in flight.
- A large waiting request can be overtaken by smaller ones that fit. The queue timeout bounds the wait.
- These are M3.1 regression bounds. They do not guarantee safety from memory exhaustion under every load.
