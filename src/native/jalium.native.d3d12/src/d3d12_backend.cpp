#include "d3d12_backend.h"
#include "d3d12_ink_layer.h"
#include "d3d12_render_target.h"
#include "d3d12_resources.h"
#include "jalium_string_util.h"
#include <algorithm>
#include <cstdlib>
#include <cstdio>
#include <cwchar>
#include <vector>

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "dwrite.lib")
#pragma comment(lib, "windowscodecs.lib")

namespace jalium {

namespace {
bool IsWindowsOnArm64()
{
#if defined(_M_ARM64) || defined(_M_ARM64EC)
    return true;
#else
    using QueryMachine = BOOL (WINAPI*)(HANDLE, USHORT*, USHORT*);
    const auto queryMachine = reinterpret_cast<QueryMachine>(
        GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "IsWow64Process2"));
    USHORT processMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    USHORT nativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    return queryMachine &&
        queryMachine(GetCurrentProcess(), &processMachine, &nativeMachine) &&
        nativeMachine == IMAGE_FILE_MACHINE_ARM64;
#endif
}

bool IsWarpForced()
{
    wchar_t* value = nullptr;
    size_t valueLength = 0;
    if (_wdupenv_s(&value, &valueLength, L"JALIUM_D3D12_FORCE_WARP") != 0 || !value || *value == L'\0') {
        if (value) {
            free(value);
        }
        return false;
    }

    bool enabled = _wcsicmp(value, L"1") == 0
        || _wcsicmp(value, L"true") == 0
        || _wcsicmp(value, L"yes") == 0
        || _wcsicmp(value, L"on") == 0;

    free(value);
    return enabled;
}
}

#if defined(_DEBUG)
namespace {
bool IsGpuDebugEnabled() {
    wchar_t* value = nullptr;
    size_t valueLength = 0;
    if (_wdupenv_s(&value, &valueLength, L"JALIUM_ENABLE_GPU_DEBUG") != 0 || !value || *value == L'\0') {
        if (value) {
            free(value);
        }
        return false;
    }

    bool enabled = _wcsicmp(value, L"1") == 0
        || _wcsicmp(value, L"true") == 0
        || _wcsicmp(value, L"yes") == 0
        || _wcsicmp(value, L"on") == 0;

    free(value);
    return enabled;
}

bool IsGpuValidationEnabled()
{
    wchar_t* value = nullptr;
    size_t valueLength = 0;
    if (_wdupenv_s(&value, &valueLength, L"JALIUM_ENABLE_GPU_VALIDATION") != 0 || !value || *value == L'\0') {
        if (value) {
            free(value);
        }
        return false;
    }

    bool enabled = _wcsicmp(value, L"1") == 0
        || _wcsicmp(value, L"true") == 0
        || _wcsicmp(value, L"yes") == 0
        || _wcsicmp(value, L"on") == 0;

    free(value);
    return enabled;
}
}
#endif

namespace {

bool AdapterDrivesMonitor(IDXGIAdapter1* adapter, HMONITOR monitor)
{
    if (!adapter || !monitor) {
        return false;
    }

    for (UINT outputIndex = 0;; ++outputIndex) {
        ComPtr<IDXGIOutput> output;
        if (adapter->EnumOutputs(outputIndex, &output) == DXGI_ERROR_NOT_FOUND) {
            break;
        }

        DXGI_OUTPUT_DESC outputDesc{};
        if (FAILED(output->GetDesc(&outputDesc))) {
            continue;
        }

        if (outputDesc.Monitor == monitor) {
            return true;
        }
    }

    return false;
}

bool IsSoftwareAdapter(const DXGI_ADAPTER_DESC1& desc)
{
    return (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0 ||
        (desc.VendorId == 0x1414 && desc.DedicatedVideoMemory == 0);
}

bool HasHardwareD3D12Adapter()
{
    ComPtr<IDXGIFactory4> factory;
    if (FAILED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)))) {
        return false;
    }

    for (UINT index = 0; ; ++index) {
        ComPtr<IDXGIAdapter1> adapter;
        if (FAILED(factory->EnumAdapters1(index, &adapter))) {
            return false;
        }

        DXGI_ADAPTER_DESC1 description = {};
        if (SUCCEEDED(adapter->GetDesc1(&description)) &&
            !IsSoftwareAdapter(description) &&
            SUCCEEDED(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0,
                __uuidof(ID3D12Device), nullptr))) {
            return true;
        }
    }
}

bool IsGpuSelectionTraceEnabled()
{
    wchar_t* value = nullptr;
    size_t valueLength = 0;
    if (_wdupenv_s(&value, &valueLength, L"JALIUM_GPU_SELECTION_TRACE") != 0 ||
        !value || *value == L'\0') {
        if (value) {
            free(value);
        }
        return false;
    }

    bool enabled = _wcsicmp(value, L"1") == 0
        || _wcsicmp(value, L"true") == 0
        || _wcsicmp(value, L"yes") == 0
        || _wcsicmp(value, L"on") == 0;
    free(value);
    return enabled;
}

} // namespace

D3D12Backend::D3D12Backend() = default;

D3D12Backend::~D3D12Backend() {
    // Graveyard ComPtrs hold the last refs to retired GPU resources. By the
    // time the backend itself is being destroyed the command queue is also
    // about to die, so any GPU work on these is necessarily complete; drop
    // them before tearing down the queue/device.
    {
        std::lock_guard<std::mutex> lock(graveyardMutex_);
        graveyard_.clear();
    }

    // Best-effort retirement of deferred ink batches: completed fences (and
    // lost devices) release their GPU dependencies here instead of holding
    // them until process exit. Batches still in flight keep their ComPtrs —
    // including on the device/queue — so this teardown order stays safe.
    ReclaimDeferredInkBatches();

    // Release in reverse order of creation
    wicFactory_.Reset();
    dwriteFactory_.Reset();
    commandQueue_.Reset();
    device_.Reset();
    dxgiFactory_.Reset();
}

void D3D12Backend::RetireGpuResource(ComPtr<ID3D12Resource>&& resource) {
    if (!resource) return;
    std::lock_guard<std::mutex> lock(graveyardMutex_);
    // Pin to (lastSubmittedFenceValue_ + 1): the value that the NEXT Signal will
    // emit. Any open command list currently being recorded (which may already
    // reference this resource via DrawBitmap / CopyTextureRegion) will Signal
    // a value ≥ lastSubmittedFenceValue_ + 1 when submitted.
    //
    // Using lastSubmittedFenceValue_ directly is INCORRECT and triggers
    // D3D12 ERROR #921 OBJECT_DELETED_WHILE_STILL_IN_USE:
    //   T0: frame N submitted, Signal(V)         → lastSubmitted = V
    //   T1: frame N+1 BeginFrame, Reclaim(V) ✓
    //   T2: frame N+1 starts recording; DrawBitmap(X) records X.texture into open cmd list
    //   T3: worker thread evicts X from LRU → ~D3D12Bitmap → RetireGpuResource(X.tex, fence=V)
    //   T4: frame N+1 submitted, Signal(V+1)
    //   T5: frame N+2 BeginFrame, Reclaim(V+1) → X.tex released (fence V ≤ V+1)
    //   T6: GPU executes frame N+1's commands → references released X.tex → CRASH
    //
    // With (lastSubmitted + 1) we guarantee X.tex stays alive until the next
    // Signal completes, by which time any cmd list that referenced it is done.
    graveyard_.push_back({ std::move(resource), lastSubmittedFenceValue_ + 1 });
}

void D3D12Backend::NoteSubmittedFenceValue(uint64_t fenceValue) {
    std::lock_guard<std::mutex> lock(graveyardMutex_);
    if (fenceValue > lastSubmittedFenceValue_) {
        lastSubmittedFenceValue_ = fenceValue;
    }
}

void D3D12Backend::ReclaimRetiredGpuResources(uint64_t completedFenceValue) {
    std::lock_guard<std::mutex> lock(graveyardMutex_);
    if (graveyard_.empty()) return;
    auto newEnd = std::remove_if(
        graveyard_.begin(), graveyard_.end(),
        [completedFenceValue](const RetiredResource& r) {
            return r.fenceValue <= completedFenceValue;
        });
    graveyard_.erase(newEnd, graveyard_.end());
}

void D3D12Backend::ReleasePartialInit() {
    wicFactory_.Reset();
    dwriteFactory_.Reset();
    commandQueue_.Reset();
    device_.Reset();
    dxgiFactory_.Reset();
}

JaliumResult D3D12Backend::GetAdapterInfo(JaliumAdapterInfo* out) const {
    if (!out) return JALIUM_ERROR_INVALID_ARGUMENT;
    *out = JaliumAdapterInfo{};
    if (!adapterDescValid_) return JALIUM_ERROR_NOT_SUPPORTED;

    // DXGI 提供 wchar_t[128]；公共 ABI 则固定使用两字节 UTF-16。
    WideToFixedUtf16(adapterDesc_.Description, out->name);

    // 类型分类：
    //   - SOFTWARE flag → Software（WARP）
    //   - Microsoft 厂商 + 零 VRAM → Software（Basic Render Driver 无 SOFTWARE flag 时的兜底）
    //   - UMA（统一内存架构）→ Integrated（核显 / APU 与 CPU 共享系统内存）
    //   - 否则 → Discrete
    // 注意：不能用 DedicatedVideoMemory==0 判核显。AMD / Intel APU 的 BIOS 常划一块
    // UMA carveout 当"专用显存"（512MB~2GB），DedicatedVideoMemory 非零，旧逻辑会把它
    // 误判成 Discrete（实测 "AMD Radeon(TM) Graphics" APU 被标成 Discrete）。可靠信号是
    // D3D12 的 D3D12_FEATURE_ARCHITECTURE1.UMA flag。
    bool isSoftware = (adapterDesc_.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0
                    || (adapterDesc_.VendorId == 0x1414 && adapterDesc_.DedicatedVideoMemory == 0);
    if (isSoftware) {
        out->adapterType = JALIUM_GPU_ADAPTER_TYPE_SOFTWARE;
    } else {
        // 先用 UMA flag 判定；CheckFeatureSupport 失败才回退到 DedicatedVideoMemory 启发式。
        bool isIntegrated = (adapterDesc_.DedicatedVideoMemory == 0);
        if (device_) {
            D3D12_FEATURE_DATA_ARCHITECTURE1 arch = {};
            arch.NodeIndex = 0;
            if (SUCCEEDED(device_->CheckFeatureSupport(
                    D3D12_FEATURE_ARCHITECTURE1, &arch, sizeof(arch)))) {
                isIntegrated = (arch.UMA != FALSE);
            }
        }
        out->adapterType = isIntegrated
            ? JALIUM_GPU_ADAPTER_TYPE_INTEGRATED
            : JALIUM_GPU_ADAPTER_TYPE_DISCRETE;
    }

    out->dedicatedVideoMemory = adapterDesc_.DedicatedVideoMemory;
    out->sharedSystemMemory   = adapterDesc_.SharedSystemMemory;
    out->vendorId             = adapterDesc_.VendorId;
    out->deviceId             = adapterDesc_.DeviceId;
    return JALIUM_OK;
}

JaliumResult D3D12Backend::CheckDeviceStatus() {
    if (!device_) return JALIUM_ERROR_DEVICE_LOST;

    HRESULT hr = device_->GetDeviceRemovedReason();
    if (SUCCEEDED(hr)) return JALIUM_OK;

    return JALIUM_ERROR_DEVICE_LOST;
}

JaliumResult D3D12Backend::SetGpuPreference(JaliumGpuPreference gpuPreference)
{
    if (gpuPreference < JALIUM_GPU_PREFERENCE_AUTO ||
        gpuPreference > JALIUM_GPU_PREFERENCE_MINIMUM_POWER) {
        return JALIUM_ERROR_INVALID_ARGUMENT;
    }
    if (initialized_ || device_) {
        return JALIUM_ERROR_INVALID_STATE;
    }

    gpuPreference_ = gpuPreference;
    gpuPreferenceWasSet_ = true;
    return JALIUM_OK;
}

bool D3D12Backend::Initialize(void* preferredWindow) {
    if (initialized_) return true;

    // Native-only hosts can still configure adapter selection through the
    // environment. Managed hosts call SetGpuPreference before device creation,
    // so an API request always wins.
    if (!gpuPreferenceWasSet_) {
        // Prefer a discrete/high-performance adapter for native hosts too.
        // Auto used to follow the monitor's scan-out adapter, which pins hybrid
        // systems to an integrated GPU and recreates a TDR-lost device on that
        // same adapter. JALIUM_GPU_PREFERENCE=auto/default remains an explicit
        // opt-in to the old monitor/OS affinity behavior.
        gpuPreference_ = JALIUM_GPU_PREFERENCE_HIGH_PERFORMANCE;
        wchar_t* val = nullptr;
        size_t len = 0;
        if (_wdupenv_s(&val, &len, L"JALIUM_GPU_PREFERENCE") == 0 && val && *val != L'\0') {
            if (_wcsicmp(val, L"auto") == 0 || _wcsicmp(val, L"default") == 0
                || _wcsicmp(val, L"os") == 0 || _wcsicmp(val, L"system") == 0) {
                gpuPreference_ = JALIUM_GPU_PREFERENCE_AUTO;
            } else if (_wcsicmp(val, L"integrated") == 0 || _wcsicmp(val, L"igpu") == 0
                || _wcsicmp(val, L"low") == 0 || _wcsicmp(val, L"minimum_power") == 0) {
                gpuPreference_ = JALIUM_GPU_PREFERENCE_MINIMUM_POWER;
            } else if (_wcsicmp(val, L"discrete") == 0 || _wcsicmp(val, L"high") == 0
                || _wcsicmp(val, L"high_performance") == 0) {
                gpuPreference_ = JALIUM_GPU_PREFERENCE_HIGH_PERFORMANCE;
            }
        }
        if (val) free(val);
    }

    if (!CreateD3D12Device(preferredWindow)) {
        return false;
    }

    if (!CreateDWriteFactory()) {
        ReleasePartialInit();
        return false;
    }

    if (!CreateWICFactory()) {
        ReleasePartialInit();
        return false;
    }

    initialized_ = true;
    return true;
}

bool D3D12Backend::CreateD3D12Device(void* preferredWindow) {
    UINT dxgiFactoryFlags = 0;

    // DRED (Device Removed Extended Data) for diagnosing device-lost.
    // Only in debug builds: D3D12GetDebugInterface loads d3d12SDKLayers.dll
    // and auto-breadcrumbs add per-command-list overhead.
#if defined(_DEBUG)
    {
        ComPtr<ID3D12DeviceRemovedExtendedDataSettings> dredSettings;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&dredSettings)))) {
            dredSettings->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            dredSettings->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        }
    }
#endif

#if defined(_DEBUG)
    if (IsGpuDebugEnabled()) {
        ComPtr<ID3D12Debug> debugController;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debugController)))) {
            debugController->EnableDebugLayer();
            dxgiFactoryFlags |= DXGI_CREATE_FACTORY_DEBUG;

            ComPtr<ID3D12Debug1> debugController1;
            if (IsGpuValidationEnabled() &&
                SUCCEEDED(debugController.As(&debugController1))) {
                debugController1->SetEnableGPUBasedValidation(TRUE);
                OutputDebugStringA("[D3D12Backend] GPU-based validation enabled.\n");
            }
        }
    }
#endif

    // Create DXGI factory
    HRESULT hr = CreateDXGIFactory2(dxgiFactoryFlags, IID_PPV_ARGS(&dxgiFactory_));
    if (FAILED(hr)) {
        return false;
    }

    auto tryCreateWarpDevice = [this]() -> bool {
        ComPtr<IDXGIAdapter> warpAdapter;
        if (FAILED(dxgiFactory_->EnumWarpAdapter(IID_PPV_ARGS(&warpAdapter)))) {
            return false;
        }

        if (!SUCCEEDED(D3D12CreateDevice(
            warpAdapter.Get(),
            D3D_FEATURE_LEVEL_11_0,
            IID_PPV_ARGS(&device_)))) {
            return false;
        }

        // WARP adapter exposes itself as IDXGIAdapter1 too — capture its desc so
        // GetAdapterInfo can report "Microsoft Basic Render Driver / Software"
        // (helps users notice they fell into WARP because driver / config is broken).
        ComPtr<IDXGIAdapter1> warpAdapter1;
        if (SUCCEEDED(warpAdapter.As(&warpAdapter1))) {
            DXGI_ADAPTER_DESC1 desc{};
            if (SUCCEEDED(warpAdapter1->GetDesc1(&desc))) {
                adapterDesc_ = desc;
                adapterDescValid_ = true;
            }
        }
        return true;
    };

    const wchar_t* selectedStrategy = L"none";
    auto tryCreateDeviceForAdapter =
        [this, &selectedStrategy](
            IDXGIAdapter1* adapter,
            bool requireDedicatedVram,
            const wchar_t* strategy) -> bool {
        if (!adapter) {
            return false;
        }

        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(adapter->GetDesc1(&desc))) {
            return false;
        }

        // Skip software adapters (WARP fallback can be added later if needed).
        // Check both the explicit flag AND the Microsoft vendor + zero VRAM heuristic,
        // because some GPU-switching configurations expose WARP without the SOFTWARE flag.
        if (IsSoftwareAdapter(desc)) {
            return false;
        }

        // Skip virtual / Indirect-Display-Driver adapters (Oray "OrayIddDriver",
        // GameViewer "Virtual Display Adapter", Parsec, sunshine, etc.). These are
        // ROOT-enumerated capture/streaming displays with NO real GPU — they report
        // DedicatedVideoMemory == 0 yet do NOT carry the SOFTWARE flag (their VendorId
        // is not 0x1414), so the checks above miss them. Monitor-associated selection
        // (Strategy 1) otherwise picks one whenever the app window sits on that virtual
        // display, and rendering runs software-slow while the driver pins the GPU on
        // video encode (observed: present stuck ~7 fps, 100% GPU on ANY adapter).
        // A real discrete or integrated GPU reports DedicatedVideoMemory > 0. The
        // requireDedicatedVram gate is relaxed only in a final fallback pass so a
        // genuine 0-VRAM integrated GPU still works when it is the only real GPU.
        if (requireDedicatedVram && desc.DedicatedVideoMemory == 0) {
            return false;
        }

        HRESULT hrCreate = D3D12CreateDevice(
                adapter,
                D3D_FEATURE_LEVEL_11_0,
                IID_PPV_ARGS(&device_));
        if (!SUCCEEDED(hrCreate)) {
            return false;
        }

        // Cache the adapter description for later GetAdapterInfo() queries —
        // users see this in the IDE status bar, and it lets us prove which GPU
        // actually got picked (vs. hoping DXGI HighPerformance preference did
        // the right thing under hybrid graphics).
        adapterDesc_ = desc;
        adapterDescValid_ = true;
        selectedStrategy = strategy;
        return true;
    };

    // Map JaliumGpuPreference to DXGI_GPU_PREFERENCE for adapter enumeration.
    DXGI_GPU_PREFERENCE dxgiPref = DXGI_GPU_PREFERENCE_UNSPECIFIED;
    bool hasExplicitPreference = false;
    switch (gpuPreference_) {
    case JALIUM_GPU_PREFERENCE_HIGH_PERFORMANCE:
        dxgiPref = DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE;
        hasExplicitPreference = true;
        break;
    case JALIUM_GPU_PREFERENCE_MINIMUM_POWER:
        dxgiPref = DXGI_GPU_PREFERENCE_MINIMUM_POWER;
        hasExplicitPreference = true;
        break;
    default:
        dxgiPref = DXGI_GPU_PREFERENCE_UNSPECIFIED;
        break;
    }

    // WARP can fault inside the system driver on Windows on Arm. Let the
    // window fallback ladder select the packaged software renderer there.
    const bool allowWarp = !IsWindowsOnArm64();

    // Strategy 0: Explicit WARP fallback (software D3D12 device).
    if (allowWarp && IsWarpForced() && tryCreateWarpDevice()) {
        selectedStrategy = L"forced-warp";
        OutputDebugStringA("[D3D12Backend] Using forced WARP adapter.\n");
    }

    // Strategy 1: Monitor-associated adapter selection.
    // Auto follows the adapter that owns the target monitor. Explicit
    // HighPerformance / MinimumPower requests bypass monitor affinity.
    bool monitorRouteIsSoftware = false;
    if (!device_ && !hasExplicitPreference) {
        HMONITOR preferredMonitor = nullptr;
        if (preferredWindow != nullptr) {
            preferredMonitor = MonitorFromWindow(static_cast<HWND>(preferredWindow), MONITOR_DEFAULTTONEAREST);
        } else {
            // Text measurement or another off-screen resource can initialize
            // the backend before the first HWND reaches CreateRenderTarget.
            // Use the primary monitor so that early initialization still
            // follows the current hybrid/MUX display mode.
            POINT primaryPoint{ 0, 0 };
            preferredMonitor = MonitorFromPoint(primaryPoint, MONITOR_DEFAULTTOPRIMARY);
        }

        if (preferredMonitor) {
            for (UINT adapterIndex = 0;; ++adapterIndex) {
                ComPtr<IDXGIAdapter1> adapter;
                HRESULT hrEnum = dxgiFactory_->EnumAdapters1(adapterIndex, &adapter);
                if (FAILED(hrEnum)) {
                    break;
                }

                if (!AdapterDrivesMonitor(adapter.Get(), preferredMonitor)) {
                    continue;
                }

                DXGI_ADAPTER_DESC1 desc{};
                if (SUCCEEDED(adapter->GetDesc1(&desc)) && IsSoftwareAdapter(desc)) {
                    // A hybrid/MUX transition can temporarily expose the
                    // physical monitor through Microsoft Basic while the iGPU
                    // remains the only usable hardware renderer.
                    monitorRouteIsSoftware = true;
                    continue;
                }

                if (tryCreateDeviceForAdapter(adapter.Get(), true, L"monitor")) {
                    break;
                }
            }
        }
    }

    // Strategy 2: GPU preference ordering via DXGI 1.6. A Basic display
    // route in Auto mode means the monitor cannot identify a hardware adapter;
    // minimum-power ordering selects the active iGPU after a MUX switch.
    DXGI_GPU_PREFERENCE effectivePreference =
        !hasExplicitPreference && monitorRouteIsSoftware
            ? DXGI_GPU_PREFERENCE_MINIMUM_POWER
            : dxgiPref;
    ComPtr<IDXGIFactory6> factory6;
    if (!device_ && SUCCEEDED(dxgiFactory_.As(&factory6))) {
        for (UINT adapterIndex = 0;; ++adapterIndex) {
            ComPtr<IDXGIAdapter1> adapter;
            HRESULT hrEnum = factory6->EnumAdapterByGpuPreference(
                adapterIndex,
                effectivePreference,
                IID_PPV_ARGS(&adapter));
            if (FAILED(hrEnum)) {
                break;
            }

            if (tryCreateDeviceForAdapter(
                    adapter.Get(),
                    true,
                    monitorRouteIsSoftware
                        ? L"software-display-minimum-power"
                        : L"gpu-preference")) {
                break;
            }
        }
    }

    // Strategy 3: Legacy enumeration fallback.
    if (!device_) {
        for (UINT adapterIndex = 0;; ++adapterIndex) {
            ComPtr<IDXGIAdapter1> adapter;
            HRESULT hrEnum = dxgiFactory_->EnumAdapters1(adapterIndex, &adapter);
            if (FAILED(hrEnum)) {
                break;
            }

            if (tryCreateDeviceForAdapter(adapter.Get(), true, L"legacy")) {
                break;
            }
        }
    }

    // Strategy 3b: no adapter with dedicated VRAM could be used — relax the
    // requireDedicatedVram gate so a genuine zero-VRAM integrated GPU (rare, reports
    // 0 DedicatedVideoMemory) still gets picked. Keep the effective preference
    // so iGPU-only mode cannot be reversed by the last hardware fallback.
    if (!device_ && factory6) {
        for (UINT adapterIndex = 0;; ++adapterIndex) {
            ComPtr<IDXGIAdapter1> adapter;
            HRESULT hrEnum = factory6->EnumAdapterByGpuPreference(
                adapterIndex,
                effectivePreference,
                IID_PPV_ARGS(&adapter));
            if (FAILED(hrEnum)) {
                break;
            }

            if (tryCreateDeviceForAdapter(adapter.Get(), false, L"zero-vram-fallback")) {
                break;
            }
        }
    }

    // Strategy 4: Final WARP fallback when no hardware adapter can be created.
    if (!device_ && allowWarp && tryCreateWarpDevice()) {
        selectedStrategy = L"warp-fallback";
        OutputDebugStringA("[D3D12Backend] Falling back to WARP adapter.\n");
    }

    if (!device_) {
        return false;
    }

    if (IsGpuSelectionTraceEnabled() && adapterDescValid_) {
        fwprintf(
            stderr,
            L"[Jalium.D3D12] adapter=\"%ls\" vendor=0x%04X device=0x%04X "
            L"preference=%d strategy=%ls softwareDisplay=%d\n",
            adapterDesc_.Description,
            adapterDesc_.VendorId,
            adapterDesc_.DeviceId,
            static_cast<int>(gpuPreference_),
            selectedStrategy,
            monitorRouteIsSoftware ? 1 : 0);
        fflush(stderr);
    }

#if defined(_DEBUG)
    if (IsGpuDebugEnabled()) {
        ComPtr<ID3D12InfoQueue> infoQueue;
        if (SUCCEEDED(device_.As(&infoQueue))) {
            infoQueue->SetBreakOnSeverity(D3D12_MESSAGE_SEVERITY_CORRUPTION, TRUE);
            infoQueue->SetBreakOnSeverity(D3D12_MESSAGE_SEVERITY_ERROR, TRUE);
        }
    }
#endif

    // Create command queue
    D3D12_COMMAND_QUEUE_DESC queueDesc = {};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    queueDesc.Flags = D3D12_COMMAND_QUEUE_FLAG_NONE;

    hr = device_->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&commandQueue_));
    if (FAILED(hr)) {
        return false;
    }

    return true;
}

bool D3D12Backend::CreateDWriteFactory() {
    HRESULT hr = DWriteCreateFactory(
        DWRITE_FACTORY_TYPE_SHARED,
        __uuidof(IDWriteFactory5),
        reinterpret_cast<IUnknown**>(dwriteFactory_.GetAddressOf()));

    return SUCCEEDED(hr);
}

bool D3D12Backend::CreateWICFactory() {
    HRESULT hr = CoCreateInstance(
        CLSID_WICImagingFactory,
        nullptr,
        CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&wicFactory_));

    return SUCCEEDED(hr);
}

RenderTarget* D3D12Backend::CreateRenderTarget(void* hwnd, int32_t width, int32_t height) {
    if (!initialized_ && !Initialize(hwnd)) {
        return nullptr;
    }

    auto rt = new D3D12RenderTarget(this, hwnd, width, height, false);
    if (!rt->Initialize()) {
        delete rt;
        return nullptr;
    }
    return rt;
}

RenderTarget* D3D12Backend::CreateRenderTargetForComposition(void* hwnd, int32_t width, int32_t height) {
    if (!initialized_ && !Initialize(hwnd)) {
        return nullptr;
    }

    auto rt = new D3D12RenderTarget(this, hwnd, width, height, true);
    if (!rt->Initialize()) {
        delete rt;
        return nullptr;
    }
    return rt;
}

Brush* D3D12Backend::CreateSolidBrush(float r, float g, float b, float a) {
    return new D3D12SolidBrush(r, g, b, a);
}

Brush* D3D12Backend::CreateLinearGradientBrush(
    float startX, float startY, float endX, float endY,
    const JaliumGradientStop* stops, uint32_t stopCount,
    uint32_t spreadMethod)
{
    auto* b = new D3D12LinearGradientBrush(startX, startY, endX, endY, stops, stopCount);
    b->spreadMethod_ = spreadMethod;
    return b;
}

Brush* D3D12Backend::CreateRadialGradientBrush(
    float centerX, float centerY, float radiusX, float radiusY,
    float originX, float originY,
    const JaliumGradientStop* stops, uint32_t stopCount,
    uint32_t spreadMethod)
{
    auto* b = new D3D12RadialGradientBrush(centerX, centerY, radiusX, radiusY, originX, originY, stops, stopCount);
    b->spreadMethod_ = spreadMethod;
    return b;
}

TextFormat* D3D12Backend::CreateTextFormat(
    const wchar_t* fontFamily, float fontSize,
    int32_t fontWeight, int32_t fontStyle)
{
    if (!initialized_ && !Initialize()) {
        return nullptr;
    }
    return new D3D12TextFormat(dwriteFactory_.Get(), fontFamily, fontSize, fontWeight, fontStyle);
}

Bitmap* D3D12Backend::CreateBitmapFromMemory(const uint8_t* data, uint32_t dataSize) {
    if (!initialized_ && !Initialize()) {
        return nullptr;
    }

    if (!wicFactory_ || !data || dataSize == 0) {
        return nullptr;
    }

    // Create WIC stream from memory
    ComPtr<IWICStream> stream;
    HRESULT hr = wicFactory_->CreateStream(&stream);
    if (FAILED(hr)) return nullptr;

    hr = stream->InitializeFromMemory(const_cast<uint8_t*>(data), dataSize);
    if (FAILED(hr)) return nullptr;

    // Create decoder
    ComPtr<IWICBitmapDecoder> decoder;
    hr = wicFactory_->CreateDecoderFromStream(
        stream.Get(),
        nullptr,
        WICDecodeMetadataCacheOnDemand,
        &decoder);
    if (FAILED(hr)) return nullptr;

    // Get frame
    ComPtr<IWICBitmapFrameDecode> frame;
    hr = decoder->GetFrame(0, &frame);
    if (FAILED(hr)) return nullptr;

    // Convert to BGRA32 format
    ComPtr<IWICFormatConverter> converter;
    hr = wicFactory_->CreateFormatConverter(&converter);
    if (FAILED(hr)) return nullptr;

    hr = converter->Initialize(
        frame.Get(),
        GUID_WICPixelFormat32bppPBGRA,
        WICBitmapDitherTypeNone,
        nullptr,
        0.0f,
        WICBitmapPaletteTypeMedianCut);
    if (FAILED(hr)) return nullptr;

    // Get image dimensions
    UINT width, height;
    hr = converter->GetSize(&width, &height);
    if (FAILED(hr)) return nullptr;

    // Copy pixels
    std::vector<uint8_t> pixels(width * height * 4);
    hr = converter->CopyPixels(
        nullptr,
        width * 4,
        static_cast<UINT>(pixels.size()),
        pixels.data());
    if (FAILED(hr)) return nullptr;

    // Create bitmap object
    auto bitmap = new D3D12Bitmap(this, width, height);
    bitmap->SetBitmapData(pixels.data(), static_cast<uint32_t>(pixels.size()));

    return bitmap;
}

Bitmap* D3D12Backend::CreateBitmapFromPixels(const uint8_t* pixels, uint32_t width, uint32_t height, uint32_t stride) {
    if (!initialized_ && !Initialize()) {
        return nullptr;
    }
    PackedBgraLayout layout{};
    if (!pixels || !TryComputePackedBgraLayout(width, height, stride, layout)) {
        return nullptr;
    }

    // Pack the input pixels (which may have padding beyond width*4) into a tight BGRA8 buffer.
    const size_t rowBytes = layout.rowBytes;
    std::vector<uint8_t> packed(layout.packedBytes);
    if (static_cast<size_t>(stride) == rowBytes) {
        std::memcpy(packed.data(), pixels, packed.size());
    } else {
        for (uint32_t row = 0; row < height; ++row) {
            std::memcpy(packed.data() + row * rowBytes,
                        pixels + static_cast<size_t>(row) * stride,
                        rowBytes);
        }
    }

    // ABI contract: incoming pixels are STRAIGHT alpha. Premultiply the packed
    // copy so the premultiplied-blend bitmap PSO renders anti-aliased /
    // semi-transparent edges correctly (matching the encoded WIC 32bppPBGRA
    // path in CreateBitmapFromMemory). Managed callers no longer premultiply —
    // the whole framework now hands us straight pixels regardless of backend.
    PremultiplyBgraInPlace(packed.data(), layout.packedBytes / 4u);

    auto bitmap = new D3D12Bitmap(this, width, height);
    bitmap->SetBitmapData(packed.data(), static_cast<uint32_t>(packed.size()));
    return bitmap;
}

IRenderBackend* CreateD3D12Backend() {
    // Let context creation fall back before text and image resources request a device.
    if (IsWindowsOnArm64() && !HasHardwareD3D12Adapter()) {
        return nullptr;
    }
    return new D3D12Backend();
}

} // namespace jalium
