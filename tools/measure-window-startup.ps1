<#
.SYNOPSIS
Measures process launch to a visible, responsive window without in-process tracing.
.DESCRIPTION
Run against a frozen Release/published payload. The first launch is a first-run
proxy, not a controlled cold start. Later launches are summarized separately.
Use -TraceStartup for one diagnostic run; never mix that result into the formal
comparison. No processes other than those started by this script are closed.
Use -SampleEarlyResponsiveness to record WM_NULL replies through the first
1000 ms of the existing hold. This is a message-response proxy, not an input
latency or DWM-presentation measurement; shorter holds reduce sample coverage.
.EXAMPLE
.\tools\measure-window-startup.ps1 -ExePath .\artifacts\app\App.exe -OutputDirectory .\artifacts\startup-before
.EXAMPLE
.\tools\measure-window-startup.ps1 -ExePath .\artifacts\app\App.exe -OutputDirectory .\artifacts\startup-trace -TraceStartup
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,

    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,

    [ValidateRange(1, 100)]
    [int]$Runs = 6,

    [ValidateRange(0, 10000)]
    [int]$IntervalMilliseconds = 1000,

    [ValidateRange(1, 300)]
    [int]$StartupTimeoutSeconds = 30,

    [ValidateRange(0, 30000)]
    [int]$HoldMilliseconds = 1000,

    # A Windows command line, passed directly to ProcessStartInfo.Arguments.
    [string]$Arguments = '',

    [switch]$TraceStartup,

    [switch]$SampleEarlyResponsiveness
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'This measurement requires Windows.'
}
if ($TraceStartup) {
    if ($PSBoundParameters.ContainsKey('Runs') -and $Runs -ne 1) {
        throw 'TraceStartup is a single diagnostic run. Omit Runs or set it to 1.'
    }
    $Runs = 1
    $HoldMilliseconds = [Math]::Max(1000, $HoldMilliseconds)
}
if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
    throw "Executable was not found: '$ExePath'."
}
$ExePath = (Resolve-Path -LiteralPath $ExePath).Path
$payloadDirectory = Split-Path -Parent $ExePath
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) {
    throw "Choose a new output directory so earlier results are preserved: '$OutputDirectory'."
}
[void](New-Item -ItemType Directory -Path $OutputDirectory)

# A new namespace avoids reusing an older Add-Type definition in the same shell.
if (-not ([System.Management.Automation.PSTypeName]'JaliumStartupMeasurementV2.WindowSampler').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace JaliumStartupMeasurementV2
{
    public sealed class ResponseProbe
    {
        public string Phase { get; set; }
        public string WindowHandle { get; set; }
        public long StartedTimestamp { get; set; }
        public long CompletedTimestamp { get; set; }
        public double StartedMs { get; set; }
        public double CompletedMs { get; set; }
        public double DurationMs { get; set; }
        public bool MessageSent { get; set; }
        public bool Succeeded { get; set; }
        public bool TimedOut { get; set; }
        public int Win32Error { get; set; }
    }

    public sealed class LaunchResult
    {
        public int ProcessId { get; set; }
        public string StartedUtc { get; set; }
        public double? VisibleMs { get; set; }
        public double? ResponsiveMs { get; set; }
        public string WindowHandle { get; set; }
        public int? ExitCode { get; set; }
        public bool ForcedTermination { get; set; }
        public string Failure { get; set; }
        public string CleanupFailure { get; set; }
        public long EarlyResponseOriginTimestamp { get; set; }
        public ResponseProbe[] EarlyResponseSamples { get; set; }
    }

    public static class WindowSampler
    {
        private const uint GW_OWNER = 4;
        private const uint WM_NULL = 0;
        private const uint WM_CLOSE = 0x0010;
        private const uint SMTO_BLOCK = 0x0001;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint SMTO_ERRORONEXIT = 0x0020;
        private const int ERROR_TIMEOUT = 1460;
        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr window, uint message, UIntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out UIntPtr result);
        [DllImport("kernel32.dll", EntryPoint = "SetLastError")]
        private static extern void ClearLastError(uint error);
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

        private static bool IsOwnedRoot(IntPtr window, int processId)
        {
            uint ownerProcessId;
            GetWindowThreadProcessId(window, out ownerProcessId);
            return ownerProcessId == (uint)processId &&
                GetWindow(window, GW_OWNER) == IntPtr.Zero;
        }

        private static IntPtr FindVisibleRoot(int processId)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                if (IsWindowVisible(window) && IsOwnedRoot(window, processId))
                {
                    found = window;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static bool IsResponsive(IntPtr window)
        {
            UIntPtr result;
            return SendMessageTimeout(window, WM_NULL, UIntPtr.Zero, IntPtr.Zero,
                SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 25, out result) != IntPtr.Zero;
        }

        private static ResponseProbe ProbeResponse(IntPtr window, long origin, string phase)
        {
            var probe = new ResponseProbe();
            probe.Phase = phase;
            probe.WindowHandle = "0x" + window.ToInt64().ToString("X", CultureInfo.InvariantCulture);
            probe.MessageSent = window != IntPtr.Zero;
            // SendMessageTimeout may fail without setting an error. Clear stale
            // state, and keep error-zero failures distinct from ERROR_TIMEOUT.
            ClearLastError(0);
            probe.StartedTimestamp = Stopwatch.GetTimestamp();
            if (probe.MessageSent)
            {
                UIntPtr ignored;
                probe.Succeeded = SendMessageTimeout(window, WM_NULL, UIntPtr.Zero, IntPtr.Zero,
                    SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 25, out ignored) != IntPtr.Zero;
                probe.Win32Error = probe.Succeeded ? 0 : Marshal.GetLastWin32Error();
            }
            probe.CompletedTimestamp = Stopwatch.GetTimestamp();
            probe.StartedMs = (probe.StartedTimestamp - origin) * 1000.0 / Stopwatch.Frequency;
            probe.CompletedMs = (probe.CompletedTimestamp - origin) * 1000.0 / Stopwatch.Frequency;
            probe.DurationMs = (probe.CompletedTimestamp - probe.StartedTimestamp) * 1000.0 / Stopwatch.Frequency;
            probe.TimedOut = !probe.Succeeded && probe.Win32Error == ERROR_TIMEOUT;
            return probe;
        }

        private static bool SampleDuringHold(Process process, IntPtr window, long origin,
            int holdMs, List<ResponseProbe> probes)
        {
            long holdOrigin = Stopwatch.GetTimestamp();
            int samplingMs = Math.Min(holdMs, 1000);
            // Healthy windows are probed about every 20 ms. Slow calls add up
            // to their 25 ms timeout; there are no catch-up bursts or extra hold.
            while (ElapsedMs(holdOrigin) + 20 + 25 <= samplingMs)
            {
                if (process.WaitForExit(20)) return true;
                if (ElapsedMs(holdOrigin) + 25 > samplingMs) break;
                if (window == IntPtr.Zero || !IsWindowVisible(window) || !IsOwnedRoot(window, process.Id))
                    window = FindVisibleRoot(process.Id);
                probes.Add(ProbeResponse(window, origin, "Hold"));
            }
            int remainingMs = (int)Math.Max(0, Math.Ceiling(holdMs - ElapsedMs(holdOrigin)));
            return process.WaitForExit(remainingMs);
        }

        private static void RequestClose(int processId)
        {
            EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                if (IsOwnedRoot(window, processId))
                    PostMessage(window, WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        // JIT the sampler and load user32 before starting any measured process.
        public static void Prepare(bool sampleEarlyResponsiveness)
        {
            FindVisibleRoot(-1);
            IsResponsive(IntPtr.Zero);
            ElapsedMs(Stopwatch.GetTimestamp());
            Thread.Sleep(0);
            if (sampleEarlyResponsiveness)
                ProbeResponse(IntPtr.Zero, Stopwatch.GetTimestamp(), "Preparation");
        }

        private static double ElapsedMs(long origin)
        {
            return (Stopwatch.GetTimestamp() - origin) * 1000.0 / Stopwatch.Frequency;
        }

        private static string AppendFailure(string existing, string message)
        {
            return String.IsNullOrEmpty(existing) ? message : existing + " " + message;
        }

        public static LaunchResult Measure(ProcessStartInfo startInfo, int timeoutMs, int holdMs,
            bool sampleEarlyResponsiveness)
        {
            var result = new LaunchResult();
            var probes = sampleEarlyResponsiveness ? new List<ResponseProbe>(64) : null;
            var process = new Process();
            process.StartInfo = startInfo;
            bool started = false;
            try
            {
                result.StartedUtc = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                long origin = Stopwatch.GetTimestamp();
                if (!process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");
                started = true;
                if (sampleEarlyResponsiveness) result.EarlyResponseOriginTimestamp = origin;
                result.ProcessId = process.Id;
                IntPtr window = IntPtr.Zero;
                while (ElapsedMs(origin) < timeoutMs)
                {
                    if (process.HasExited)
                    {
                        result.Failure = "Process exited before a visible, responsive window was observed.";
                        break;
                    }
                    if (window == IntPtr.Zero || !IsWindowVisible(window) ||
                        !IsOwnedRoot(window, result.ProcessId))
                        window = FindVisibleRoot(result.ProcessId);
                    if (window != IntPtr.Zero)
                    {
                        if (!result.VisibleMs.HasValue)
                        {
                            result.VisibleMs = ElapsedMs(origin);
                            result.WindowHandle = "0x" + window.ToInt64().ToString("X", CultureInfo.InvariantCulture);
                        }
                        if (sampleEarlyResponsiveness)
                        {
                            var probe = ProbeResponse(window, origin, "Startup");
                            probes.Add(probe);
                            if (probe.Succeeded) result.ResponsiveMs = probe.CompletedMs;
                        }
                        else if (IsResponsive(window))
                        {
                            result.ResponsiveMs = ElapsedMs(origin);
                        }
                        if (result.ResponsiveMs.HasValue) break;
                    }
                    Thread.Sleep(2);
                }
                if (!result.ResponsiveMs.HasValue && String.IsNullOrEmpty(result.Failure))
                    result.Failure = "Startup timed out before a visible, responsive window was observed.";
                if (result.ResponsiveMs.HasValue)
                {
                    bool exited = sampleEarlyResponsiveness
                        ? SampleDuringHold(process, window, origin, holdMs, probes)
                        : process.WaitForExit(holdMs);
                    if (exited) result.Failure = "Process exited during the post-measurement hold.";
                }
            }
            catch (Exception exception)
            {
                result.Failure = AppendFailure(result.Failure, exception.ToString());
            }
            finally
            {
                if (started)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            RequestClose(result.ProcessId);
                            if (!process.WaitForExit(5000))
                            {
                                result.ForcedTermination = true;
                                result.Failure = AppendFailure(result.Failure,
                                    "Owned process did not exit within 5 seconds of WM_CLOSE; termination was required.");
                                process.Kill();
                                if (!process.WaitForExit(5000))
                                    result.CleanupFailure = "Owned process remained alive after termination.";
                            }
                        }
                        if (process.HasExited)
                        {
                            result.ExitCode = process.ExitCode;
                            if (result.ExitCode != 0)
                                result.Failure = AppendFailure(result.Failure, "Exit code was " + result.ExitCode + ".");
                        }
                    }
                    catch (Exception exception)
                    {
                        result.CleanupFailure = exception.ToString();
                        // Keep ownership through this Process handle. Never reopen a
                        // process by name or a possibly recycled PID for termination.
                        try
                        {
                            if (!process.HasExited)
                            {
                                result.ForcedTermination = true;
                                process.Kill();
                                if (!process.WaitForExit(5000))
                                    result.CleanupFailure += " Owned process remained alive after termination.";
                            }
                            if (process.HasExited)
                                result.ExitCode = process.ExitCode;
                        }
                        catch (Exception cleanupException)
                        {
                            result.CleanupFailure += " " + cleanupException;
                        }
                    }
                }
                process.Dispose();
            }
            if (probes != null) result.EarlyResponseSamples = probes.ToArray();
            return result;
        }
    }
}
'@
}
[JaliumStartupMeasurementV2.WindowSampler]::Prepare([bool]$SampleEarlyResponsiveness)

function Get-PayloadIdentity {
    # Hash before and after the series, never during startup measurement. Include
    # managed assemblies and native payloads because an apphost alone is not the app.
    $files = @(
        Get-Item -LiteralPath $ExePath
        Get-ChildItem -LiteralPath $payloadDirectory -File | Where-Object {
            $_.Name -like 'Jalium*.dll' -or $_.Name -like 'jalium.native.*.dll' -or
            $_.Name -like '*.runtimeconfig.json' -or $_.Name -like '*.deps.json'
        }
        if (Test-Path -LiteralPath (Join-Path $payloadDirectory 'runtimes')) {
            Get-ChildItem -LiteralPath (Join-Path $payloadDirectory 'runtimes') -Filter 'jalium.native.*.dll' -File -Recurse
        }
    ) | Sort-Object FullName -Unique
    @($files | ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName
            Length = $_.Length
            LastWriteUtc = $_.LastWriteTimeUtc.ToString('o')
            Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    })
}

function Get-TimingSummary {
    param([object[]]$Rows, [string]$Property)
    $values = @($Rows | Where-Object { $null -ne $_.$Property } |
        ForEach-Object { [double]$_.$Property } | Sort-Object)
    if ($values.Count -eq 0) { return $null }
    $middle = [int][Math]::Floor($values.Count / 2)
    $median = if ($values.Count % 2 -eq 0) {
        ($values[$middle - 1] + $values[$middle]) / 2
    } else { $values[$middle] }
    [pscustomobject]@{
        Count = $values.Count
        MedianMs = [Math]::Round($median, 3)
        MinimumMs = [Math]::Round($values[0], 3)
        MaximumMs = [Math]::Round($values[-1], 3)
    }
}

function Get-EarlyResponseSummary {
    param([object[]]$Samples)
    $successes = 0
    $failures = 0
    $timeouts = 0
    $unknownFailures = 0
    $maxCall = $null
    $maxGap = $null
    $start = $null
    $end = $null
    if ($Samples.Count -gt 0) {
        $start = [double]$Samples[0].StartedMs
        $end = [double]$Samples[-1].CompletedMs
        $lastResponse = $start
        $maxCall = 0.0
        $maxGap = 0.0
        foreach ($sample in $Samples) {
            $maxCall = [Math]::Max($maxCall, [double]$sample.DurationMs)
            if ($sample.Succeeded) {
                $successes++
                $maxGap = [Math]::Max($maxGap, [double]$sample.CompletedMs - $lastResponse)
                $lastResponse = [double]$sample.CompletedMs
            } else {
                $failures++
                if ($sample.TimedOut) { $timeouts++ }
                if ($sample.MessageSent -and $sample.Win32Error -eq 0) { $unknownFailures++ }
            }
        }
        # Keep a trailing interval with no reply instead of dropping it from the maximum.
        $maxGap = [Math]::Max($maxGap, $end - $lastResponse)
    }
    [pscustomobject]@{
        EarlyResponseSampleCount = $Samples.Count
        EarlyResponseSuccessCount = $successes
        EarlyResponseFailureCount = $failures
        EarlyResponseTimeoutCount = $timeouts
        EarlyResponseUnknownFailureCount = $unknownFailures
        EarlyResponseMaxCallMs = if ($null -ne $maxCall) { [Math]::Round($maxCall, 3) } else { $null }
        EarlyResponseMaxGapMs = if ($null -ne $maxGap) { [Math]::Round($maxGap, 3) } else { $null }
        EarlyResponseStartMs = $start
        EarlyResponseEndMs = $end
    }
}

$identityBefore = @(Get-PayloadIdentity)
$environmentNames = @(
    'JALIUM_RENDER_BACKEND', 'JALIUM_RENDERING_ENGINE', 'JALIUM_GPU_PREFERENCE',
    'JALIUM_D3D12_FORCE_WARP', 'JALIUM_DISABLE_VSYNC', 'JALIUM_WORKING_SET_TRIM',
    'JALIUM_RENDER_THREAD', 'DOTNET_ReadyToRun', 'COMPlus_ReadyToRun',
    'DOTNET_TieredCompilation', 'COMPlus_TieredCompilation'
)
$inheritedEnvironment = [ordered]@{}
foreach ($name in $environmentNames) {
    $inheritedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$metadata = [ordered]@{
    CapturedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    MachineName = [Environment]::MachineName
    OsVersion = [Environment]::OSVersion.VersionString
    LogicalProcessorCount = [Environment]::ProcessorCount
    Is64BitOperatingSystem = [Environment]::Is64BitOperatingSystem
    PowerShellVersion = $PSVersionTable.PSVersion.ToString()
    StopwatchFrequency = [Diagnostics.Stopwatch]::Frequency
    ExePath = $ExePath
    Arguments = $Arguments
    WorkingDirectory = $payloadDirectory
    Runs = $Runs
    IntervalMilliseconds = $IntervalMilliseconds
    StartupTimeoutSeconds = $StartupTimeoutSeconds
    HoldMilliseconds = $HoldMilliseconds
    DiagnosticTracing = [bool]$TraceStartup
    InheritedSettings = $inheritedEnvironment
    PayloadBefore = $identityBefore
    Definitions = [ordered]@{
        Origin = 'Stopwatch timestamp immediately before Process.Start; excludes Explorer/double-click handling.'
        Visible = 'First poll observing a visible, ownerless top-level HWND belonging to the launched process.'
        Responsive = 'First successful SendMessageTimeout(WM_NULL), 25 ms timeout, on a visible root HWND.'
        Polling = '2 ms requested sleep between probes; OS scheduling can increase actual detection delay.'
        FirstLaunch = 'First-run proxy only; no restart or cache purge. Payload hashing may warm file caches.'
        WarmSummary = 'Successful runs 2..N only; the first launch and diagnostic runs are excluded.'
        Limits = 'Visibility does not prove DWM presentation. WM_NULL proves momentary message-pump response, not complete feature loading. Splash windows and multi-process launchers need a dedicated readiness probe.'
    }
}
if ($SampleEarlyResponsiveness) {
    $metadata.SampleEarlyResponsiveness = $true
    $metadata.Definitions.EarlyResponseSampling = 'Existing startup probes are retained, then 20 ms requested waits between WM_NULL probes during at most the first 1000 ms of the existing hold; each call uses a 25 ms timeout. Holds are not extended. Raw timestamps and actual coverage are recorded; scheduling and slow calls lengthen cadence.'
    $metadata.Definitions.EarlyResponseMaxCall = 'Maximum observed duration of one probe, including failures; raw QPC start/end and launch-relative milliseconds are retained.'
    $metadata.Definitions.EarlyResponseMaxGap = 'Maximum interval between successful reply completions, also including first probe start to first reply and the trailing interval through the last probe completion. Includes sampling cadence; a boundary interval is censored. This is not actual input latency or DWM presentation.'
    $metadata.Definitions.EarlyResponseTimeout = 'Only failed SendMessageTimeout calls reporting Win32 ERROR_TIMEOUT (1460). Error-zero failures are counted separately as unknown; missing windows are recorded with MessageSent=false. Failures do not change the original launch/cleanup Passed criteria.'
}
$metadata | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'environment.json') -Encoding UTF8
$results = New-Object 'System.Collections.Generic.List[object]'

for ($run = 1; $run -le $Runs; $run++) {
    $tracePath = if ($TraceStartup) { Join-Path $OutputDirectory ('run-{0:d2}.startup.log' -f $run) } else { $null }
    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $ExePath
    $startInfo.Arguments = $Arguments
    $startInfo.WorkingDirectory = $payloadDirectory
    $startInfo.UseShellExecute = $false
    # Change only the child's startup-diagnostics settings, never the caller's.
    $startInfo.EnvironmentVariables.Remove('JALIUM_STARTUP_TRACE')
    $startInfo.EnvironmentVariables.Remove('JALIUM_STARTUP_TRACE_FILE')
    if ($TraceStartup) {
        $startInfo.EnvironmentVariables['JALIUM_STARTUP_TRACE_FILE'] = $tracePath
    }

    $capture = [JaliumStartupMeasurementV2.WindowSampler]::Measure(
        $startInfo, $StartupTimeoutSeconds * 1000, $HoldMilliseconds, [bool]$SampleEarlyResponsiveness)
    $row = [pscustomobject]@{
        Run = $run
        Kind = if ($TraceStartup) { 'Diagnostic' } elseif ($run -eq 1) { 'FirstLaunchProxy' } else { 'Warm' }
        ProcessId = $capture.ProcessId
        StartedUtc = $capture.StartedUtc
        VisibleMs = if ($null -ne $capture.VisibleMs) { [Math]::Round($capture.VisibleMs, 3) } else { $null }
        ResponsiveMs = if ($null -ne $capture.ResponsiveMs) { [Math]::Round($capture.ResponsiveMs, 3) } else { $null }
        VisibleToResponsiveMs = if ($null -ne $capture.VisibleMs -and $null -ne $capture.ResponsiveMs) {
            [Math]::Round($capture.ResponsiveMs - $capture.VisibleMs, 3)
        } else { $null }
        WindowHandle = $capture.WindowHandle
        ExitCode = $capture.ExitCode
        ForcedTermination = $capture.ForcedTermination
        Failure = $capture.Failure
        CleanupFailure = $capture.CleanupFailure
        TracePath = $tracePath
        Passed = $null -ne $capture.ResponsiveMs -and $capture.ExitCode -eq 0 -and
            -not $capture.ForcedTermination -and [string]::IsNullOrEmpty($capture.Failure) -and
            [string]::IsNullOrEmpty($capture.CleanupFailure)
    }
    if ($SampleEarlyResponsiveness) {
        $samples = @($capture.EarlyResponseSamples)
        $earlySummary = Get-EarlyResponseSummary -Samples $samples
        foreach ($property in $earlySummary.PSObject.Properties) {
            $row | Add-Member -NotePropertyName $property.Name -NotePropertyValue $property.Value
        }
        $row | Add-Member -NotePropertyName EarlyResponseOriginTimestamp -NotePropertyValue $capture.EarlyResponseOriginTimestamp
        $row | Add-Member -NotePropertyName EarlyResponseSamples -NotePropertyValue $samples
    }
    [void]$results.Add($row)
    $row | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutputDirectory ('run-{0:d2}.json' -f $run)) -Encoding UTF8
    # Preserve partial results if a later run is interrupted.
    $results | Select-Object * -ExcludeProperty EarlyResponseSamples |
        Export-Csv -LiteralPath (Join-Path $OutputDirectory 'runs.csv') -NoTypeInformation -Encoding UTF8
    Write-Output ('Run {0}: visible={1} ms responsive={2} ms passed={3}' -f $run, $row.VisibleMs, $row.ResponsiveMs, $row.Passed)
    if (-not [string]::IsNullOrEmpty($row.CleanupFailure)) {
        break
    }
    if ($run -lt $Runs -and $IntervalMilliseconds -gt 0) {
        Start-Sleep -Milliseconds $IntervalMilliseconds
    }
}

$identityAfter = @(Get-PayloadIdentity)
$payloadUnchanged = ($identityBefore | ConvertTo-Json -Depth 4 -Compress) -eq
    ($identityAfter | ConvertTo-Json -Depth 4 -Compress)
$warmRows = @($results | Where-Object { $_.Kind -eq 'Warm' -and $_.Passed })
$allPassed = $results.Count -eq $Runs -and @($results | Where-Object { -not $_.Passed }).Count -eq 0
$summary = [pscustomobject]@{
    Valid = $allPassed -and $payloadUnchanged
    DiagnosticTracing = [bool]$TraceStartup
    RequestedRuns = $Runs
    CompletedRuns = $results.Count
    SuccessfulRuns = @($results | Where-Object Passed).Count
    PayloadUnchanged = $payloadUnchanged
    FirstLaunchProxy = if (-not $TraceStartup) { $results[0] } else { $null }
    WarmVisible = Get-TimingSummary -Rows $warmRows -Property 'VisibleMs'
    WarmResponsive = Get-TimingSummary -Rows $warmRows -Property 'ResponsiveMs'
    WarmVisibleToResponsive = Get-TimingSummary -Rows $warmRows -Property 'VisibleToResponsiveMs'
    PayloadAfter = $identityAfter
    Runs = @($results.ToArray())
}
if ($SampleEarlyResponsiveness) {
    $summary | Add-Member -NotePropertyName SampleEarlyResponsiveness -NotePropertyValue $true
    $summary | Add-Member -NotePropertyName WarmEarlyResponseMaxCall -NotePropertyValue (Get-TimingSummary -Rows $warmRows -Property 'EarlyResponseMaxCallMs')
    $summary | Add-Member -NotePropertyName WarmEarlyResponseMaxGap -NotePropertyValue (Get-TimingSummary -Rows $warmRows -Property 'EarlyResponseMaxGapMs')
    $summary | Add-Member -NotePropertyName EarlyResponseTimeoutCount -NotePropertyValue (($results | Measure-Object EarlyResponseTimeoutCount -Sum).Sum)
    $summary | Add-Member -NotePropertyName EarlyResponseFailureCount -NotePropertyValue (($results | Measure-Object EarlyResponseFailureCount -Sum).Sum)
}
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'summary.json') -Encoding UTF8
$results | Format-Table Run, Kind, VisibleMs, ResponsiveMs, VisibleToResponsiveMs, Passed -AutoSize
if ($warmRows.Count -gt 0) {
    Write-Output ('Warm medians: visible={0} ms; responsive={1} ms' -f $summary.WarmVisible.MedianMs, $summary.WarmResponsive.MedianMs)
}
Write-Output "Results: $OutputDirectory"
if (-not $payloadUnchanged) {
    throw 'The payload changed during the series. This comparison is invalid; see environment.json and summary.json.'
}
if (-not $allPassed) {
    throw 'At least one launch or cleanup failed. See runs.csv and the per-run JSON files.'
}
