# macOS frame pacing probe

Run this from the Jalium.UI checkout in a macOS desktop session with a Metal-capable display. First build the current native Release payload with the repository's normal `eng/apple/build-native.sh macos Release --development` entry point. The managed build checks the payload's export/provenance gate; the probe does not disable that check.

```bash
python3 tests/Jalium.UI.MacOS.HostSmoke/run-frame-pacing.py
python3 tests/Jalium.UI.MacOS.HostSmoke/run-frame-pacing.py --no-build --max-fps 60
```

The first command builds the small test instrumentation dylib and an isolated Release host, then opens one 900×560 window. It measures a five-second animated phase, two seconds idle, two seconds hidden with the animation still subscribed, and five seconds resumed. Warm-up and transition settling time are excluded. Every phase is bounded, the host closes its own window, and the runner terminates its own process group if the probe exceeds its time limit.

The second command applies a **process-local 60 FPS policy cap** to the same binary and scene for comparison. It does not change the monitor mode, system preferences, or other applications. This is a controlled capped/automatic comparison; it is not a measurement of a previous source revision.

Both runs use the same 900×560 Metal/Impeller scene. The runner removes inherited `JALIUM_DISABLE_VSYNC` and `JALIUM_MACOS_ASYNC_PRESENT` overrides only from its child process, so the renderer uses its normal synchronized, asynchronous presentation path. Their inherited values, the selected cap, and the build mode are recorded in `executionConditions`. The bridge records the target layer's actual `displaySyncEnabled` value before each measured phase; missing or disabled synchronization makes the report unsuccessful. Global environment and display settings remain unchanged.

Results and build logs go to `artifacts/high-refresh-validation/`. The app build is isolated under `artifacts/high-refresh-probe-build/`. Use `--build-only` to prepare it without opening a window, and `--output path.json` to choose a different result file. Rebuild after changing production code.

The default build keeps the macOS workload's strict Xcode version validation. If the installed Xcode is newer than the pinned workload, an explicit local experiment can use `--allow-newer-xcode`, following the existing [macOS development workflow](../../docs/macos-development.md). This only passes `ValidateXcodeVersion=false` to this one build and records that choice in `frame-pacing-build-mode.json`. It does not change the SDK, project defaults, or CI, and that experiment is not strict release/toolchain compatibility qualification.

## Measurements

| Field | What it measures |
| --- | --- |
| `animationClock` | Actual `CompositionTarget.Rendering` callbacks on the UI dispatcher |
| `renderRecording` | Actual calls to the moving scene's `OnRender` |
| `DrawableAcquisitions` / `UnavailableDrawables` | Successful or unavailable `nextDrawable` calls for this window's Metal layer |
| `metalPresentation` | Nonzero presentation timestamps reported by `MTLDrawable.addPresentedHandler` and `presentedTime` |
| `submittedFrameCount` | `null`: there is no independent GPU submission counter in this probe |
| `cpuPercentOfOneCore` | Process CPU time divided by wall time; 100 means one fully occupied CPU core |

Each measured stream reports throughput, first-to-last cadence, P50/P95/P99 frame interval, maximum interval, and intervals longer than 1.5 times the target frame budget. Timestamps and counters are collected in bounded memory, with dropped sample counts reported explicitly. There is no per-frame file logging or screenshot readback in the measured path.

The native instrumentation replaces `CAMetalLayer.nextDrawable` **only inside this test process**, filters to the probe window's exact layer, and restores the previous implementation on completion. Handlers are registered continuously for that layer, including prefetched drawables acquired before a measurement phase. Each phase uses a native monotonic start/end window and selects samples by `presentedTime`, with a 200 ms callback drain after closing that window. Pending callback and dropped sample counts are reported; an unusually delayed callback can still outlast this bounded drain. The test dylib remains loaded until process exit so a queued native callback cannot execute unloaded code. No production ABI is changed.

`PendingCallbacks` counts all outstanding drawable callbacks at the snapshot, including prefetched drawables and frames acquired during the drain. It is not a count of dropped or late frames in that measured phase.

[Apple's drawable presentation callback documentation](https://developer.apple.com/documentation/metal/mtldrawable/addpresentedhandler(_:)) describes reading `presentedTime` from the callback to calculate presentation intervals. These are Metal's reported presentations. They do not replace external scan-out, tearing, or physical input-latency measurements.

## Interpretation

Use the hardware's current monitor mode and `detectedRefreshHz`/`targetFrameRate` when interpreting the report. Automatic mode can exceed 60 FPS on a high-refresh display if this scene and device have enough headroom. It cannot make a 60 Hz monitor display 165 distinct frames per second. A slow UI callback rate, slow render recording, and slow presentation are different bottlenecks; compare the three streams before attributing a limit.

Idle and hidden phases should settle without continuous scene recording or presentation. Their process CPU still includes the probe's low-frequency watchdog and AppKit housekeeping. This workload is deliberately simple; its results do not establish the performance of every application screen or guarantee 240/360 Hz on untested hardware. Deterministic managed/native timer tests cover the cadence policies for rates the attached monitor cannot display.
