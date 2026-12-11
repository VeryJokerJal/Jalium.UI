#include "d3d12_backend.h"
#include "jalium_api.h"
#include "jalium_internal.h"
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>

namespace {

void Require(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}

bool HasNoComApartment()
{
    APTTYPE apartment{};
    APTTYPEQUALIFIER qualifier{};
    return CoGetApartmentType(&apartment, &qualifier) == CO_E_NOTINITIALIZED;
}

struct ComApartment
{
    ComApartment()
    {
        Require(SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED)),
            "STA initialization failed");
    }
    ~ComApartment() { CoUninitialize(); }
};

using ContextPtr = std::unique_ptr<JaliumContext, decltype(&jalium_context_destroy)>;
using TextPtr = std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)>;

ContextPtr CreateContext(JaliumGpuPreference preference)
{
    ContextPtr context(jalium_context_create(JALIUM_BACKEND_D3D12), jalium_context_destroy);
    Require(context != nullptr, "D3D12 context creation failed");
    Require(jalium_context_get_backend(context.get()) == JALIUM_BACKEND_D3D12,
        "context did not use D3D12");
    Require(jalium_context_set_gpu_preference(context.get(), preference) == JALIUM_OK,
        "GPU preference could not be set before preparation");
    return context;
}

jalium::D3D12Backend* GetBackend(JaliumContext* context)
{
    auto* backend = dynamic_cast<jalium::D3D12Backend*>(jalium::GetBackendFromContext(context));
    Require(backend != nullptr, "D3D12 backend cast failed");
    return backend;
}

void RequireNoPublishedResources(JaliumContext* context)
{
    auto* backend = GetBackend(context);
    Require(backend->GetDevice() == nullptr && backend->GetCommandQueue() == nullptr,
        "device-only preparation published raw GPU resources");
    Require(backend->GetDXGIFactory() == nullptr && backend->GetDWriteFactory() == nullptr &&
        backend->GetWICFactory() == nullptr,
        "device-only preparation published factories");
    auto* rendering = static_cast<jalium::IRenderBackend*>(backend);
    Require(rendering->CreateInkLayerBitmap(8, 8) == nullptr,
        "ink resources became available before full initialization");
    Require(rendering->CreateBrushShader("prewarm-gate",
        "float4 BrushMain(float2 p) { return StrokeColor; }", 0) == nullptr,
        "brush resources became available before full initialization");
}

void PrepareOnThreadWithoutCom(JaliumContext* context)
{
    JaliumResult result = JALIUM_ERROR_UNKNOWN;
    bool noApartmentBefore = false;
    bool noApartmentAfter = false;
    std::thread worker([&] {
        noApartmentBefore = HasNoComApartment();
        result = jalium_context_prewarm_device(context);
        noApartmentAfter = HasNoComApartment();
    });
    worker.join();
    Require(result == JALIUM_OK, "device preparation without COM failed");
    Require(noApartmentBefore && noApartmentAfter, "preparation changed the worker COM apartment");
}

void AutoDeferred()
{
    _wputenv_s(L"JALIUM_D3D12_FORCE_WARP", L"");
    auto context = CreateContext(JALIUM_GPU_PREFERENCE_AUTO);
    Require(jalium_context_prewarm_device(context.get()) == JALIUM_ERROR_NOT_SUPPORTED,
        "Auto selected an adapter before a window was available");
    RequireNoPublishedResources(context.get());
    JaliumAdapterInfo adapter{};
    Require(jalium_context_get_adapter_info(context.get(), &adapter) == JALIUM_ERROR_NOT_SUPPORTED,
        "deferred Auto cached an adapter");
    Require(jalium_context_set_gpu_preference(context.get(), JALIUM_GPU_PREFERENCE_HIGH_PERFORMANCE) == JALIUM_OK,
        "deferred Auto prevented subsequent adapter selection");
}

void PreparedResources()
{
    // Explicit WARP remains usable even when Auto otherwise waits for a window.
    auto context = CreateContext(JALIUM_GPU_PREFERENCE_AUTO);
    PrepareOnThreadWithoutCom(context.get());
    RequireNoPublishedResources(context.get());
    JaliumAdapterInfo adapter{};
    Require(jalium_context_get_adapter_info(context.get(), &adapter) == JALIUM_OK &&
        adapter.adapterType == JALIUM_GPU_ADAPTER_TYPE_SOFTWARE,
        "preparation did not preserve forced WARP selection");
    Require(jalium_context_check_device_status(context.get()) == JALIUM_OK,
        "prepared device status was unavailable");
    Require(jalium_context_set_gpu_preference(context.get(), JALIUM_GPU_PREFERENCE_MINIMUM_POWER) ==
        JALIUM_ERROR_INVALID_STATE, "prepared adapter preference changed");
    Require(jalium_context_prewarm_device(context.get()) == JALIUM_OK,
        "repeated preparation failed");
    RequireNoPublishedResources(context.get());
}

void FailedInitializeRetry()
{
    auto context = CreateContext(JALIUM_GPU_PREFERENCE_HIGH_PERFORMANCE);
    PrepareOnThreadWithoutCom(context.get());
    Require(HasNoComApartment(), "failure test unexpectedly started with COM initialized");
    TextPtr failed(jalium_text_format_create(context.get(), L"Segoe UI", 14, 400, 0),
        jalium_text_format_destroy);
    Require(failed == nullptr, "WIC initialization unexpectedly succeeded without COM");
    RequireNoPublishedResources(context.get());
    Require(jalium_context_check_device_status(context.get()) == JALIUM_ERROR_DEVICE_LOST,
        "failed full initialization retained a partial device");
    JaliumAdapterInfo adapter{};
    Require(jalium_context_get_adapter_info(context.get(), &adapter) == JALIUM_ERROR_NOT_SUPPORTED,
        "failed full initialization retained stale adapter metadata");
    Require(jalium_context_set_gpu_preference(context.get(), JALIUM_GPU_PREFERENCE_MINIMUM_POWER) == JALIUM_OK,
        "failed initialization prevented retry configuration");

    ComApartment apartment;
    TextPtr text(jalium_text_format_create(context.get(), L"Segoe UI", 14, 400, 0),
        jalium_text_format_destroy);
    Require(text != nullptr, "synchronous first use did not recover after initialization failed");
    auto* backend = GetBackend(context.get());
    auto* device = backend->GetDevice();
    auto* queue = backend->GetCommandQueue();
    Require(device && queue && backend->GetDWriteFactory() && backend->GetWICFactory(),
        "complete initialization did not publish resources");
    Require(jalium_context_prewarm_device(context.get()) == JALIUM_OK &&
        backend->GetDevice() == device && backend->GetCommandQueue() == queue,
        "preparation replaced the initialized device or queue");
    text.reset();
    context.reset();
}

} // namespace

int main(int argc, char** argv)
{
    try {
        Require(argc == 2, "expected one test case");
        _wputenv_s(L"JALIUM_RENDER_BACKEND", L"d3d12");
        _wputenv_s(L"JALIUM_D3D12_FORCE_WARP", L"1");
        Require(jalium_context_prewarm_device(nullptr) == JALIUM_ERROR_INVALID_ARGUMENT,
            "null context was accepted");
        const std::string test = argv[1];
        if (test == "auto-deferred") AutoDeferred();
        else if (test == "prepared-resources") PreparedResources();
        else if (test == "failed-initialize-retry") FailedInitializeRetry();
        else throw std::runtime_error("unknown test case");
        std::printf("PASS %s\n", argv[1]);
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "FAIL: %s\n", error.what());
        return 1;
    }
}
