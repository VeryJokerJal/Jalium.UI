#pragma once

#include "vulkan_runtime.h"

namespace jalium::vulkan_runtime_detail {

struct LoaderState {
    // No destructor releases this reference: render targets cache entry points
    // from the loader, so a successful module must remain loaded until exit.
    void* module = nullptr;
    PFN_vkGetInstanceProcAddr getInstanceProcAddr = nullptr;
    PFN_vkGetDeviceProcAddr getDeviceProcAddr = nullptr;
};

// Library supplies the platform loader operations. Keeping resolution here
// permits isolated failure/concurrency tests without replacing system DLLs.
template <typename Library>
LoaderState ResolveLoader() noexcept
{
    const auto module = Library::Load();
    if (!module) return {};

    const auto getInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>(
        Library::GetProc(module, "vkGetInstanceProcAddr"));
    const auto getDeviceProcAddr = reinterpret_cast<PFN_vkGetDeviceProcAddr>(
        Library::GetProc(module, "vkGetDeviceProcAddr"));
    if (!getInstanceProcAddr || !getDeviceProcAddr) {
        Library::Unload(module);
        return {};
    }

    return {module, getInstanceProcAddr, getDeviceProcAddr};
}

template <typename Library>
const LoaderState& GetLoaderState() noexcept
{
    // Function-local initialization publishes the complete pair exactly once,
    // including an empty cached result when the runtime cannot be loaded.
    static const LoaderState state = ResolveLoader<Library>();
    return state;
}

} // namespace jalium::vulkan_runtime_detail
