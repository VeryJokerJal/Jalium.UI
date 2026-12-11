# Measuring and reducing first-window latency

## Prepare the selected device alongside application construction

An application that already knows it will use GPU rendering can prepare its selected device while it builds services, themes, and initial window content:

```csharp
var context = RenderContext.GetOrCreateCurrent(RenderBackend.Auto);
context.DefaultRenderingEngine = RenderingEngine.Vello;
_ = context.PrewarmDeviceAsync();

// Build and run the application's host and initial window here.
```

Configure the context before starting preparation. `PrewarmDeviceAsync` returns `Task<bool>`: `true` means the device and command queue are prepared; `false` leaves ordinary target creation and its fallback available. Concurrent calls on one context share the active task, successful preparation is cached, and a failed attempt can be retried.

Preparation currently supports Windows D3D12 with an effective HighPerformance or MinimumPower preference. An explicit Auto/monitor-affinity preference waits until the first window has a monitor. The operation holds a backend lifetime lease on the original context through completion, including disposal or replacement, and does not publish a new `RenderContext.Current`. A dedicated background task keeps the startup thread pool available for image decoding. Fonts, image factories, window surfaces, and the first frame retain their normal creation paths.

This is an application opt-in. The normal `Application` constructor continues to leave backend demand to the application and its windows. Safe resource libraries can also opt into [deferred JALXAML resources](deferred-xaml-resources.md).

## Compare equivalent executable payloads

Build and retain separate before/after payload directories with identical Release settings, runtime, rendering backend, engine, and image quality. Finish builds and GPU tests before timing. For example, from the framework repository on Windows:

```powershell
./tools/measure-window-startup.ps1 `
    -ExePath <published-executable> `
    -OutputDirectory <new-results-directory> `
    -Runs 6
```

The script starts the executable directly and measures the first visible ownerless top-level HWND and the first successful `WM_NULL` response. It closes only the process it started. `environment.json`, per-run JSON, `runs.csv`, and `summary.json` retain payload hashes, settings, outcomes, and timing definitions. Successful runs 2 through 6 form the warm summary; the first launch is recorded separately.

This measures process launch rather than Explorer's double-click handling. File caches are not purged, and hashing can warm them, so the first launch is not a controlled cold-start result. HWND visibility alone does not prove physical DWM presentation; inspect the displayed first frame and exercise the relevant content as separate correctness checks. Compare JIT with JIT and NativeAOT with NativeAOT.

## Inspect the blocking stage separately

Run one diagnostic launch outside the formal timing series:

```powershell
./tools/measure-window-startup.ps1 `
    -ExePath <published-executable> `
    -OutputDirectory <new-diagnostic-directory> `
    -TraceStartup
```

The child receives `JALIUM_STARTUP_TRACE_FILE`. Managed events include application construction, first layout/render, composition-queue preparation, native target creation, and target setup. Device preparation reports `RenderContext.PrewarmDevice` on its background thread.

The D3D12 backend writes JSON lines to the same path with `.native.log` appended. These events split device and queue creation, display queries, swap-chain/compositor creation, common pipeline creation, and glyph-atlas initialization. Each record includes the process/thread, QPC start/frequency, and `duration_us`. Nested stage durations must not be summed; QPC timestamps allow overlapping preparation and UI work to be identified. Native tracing defaults to disabled and performs no timing or file I/O in that state.
