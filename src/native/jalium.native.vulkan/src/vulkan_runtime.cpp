#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <cstring>
#endif

#include "vulkan_runtime.h"
#include "vulkan_capabilities.h"

#if defined(_WIN32)
#include "vulkan_runtime_loader.h"
#endif

namespace jalium {

#if defined(_WIN32)
namespace {

HMODULE LoadSiblingVulkanLibrary() noexcept
{
    // The anchor belongs to this backend DLL, or to the executable under AOT.
    static const unsigned char moduleAnchor = 0;
    HMODULE module = nullptr;
    if (!::GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&moduleAnchor), &module)) {
        return nullptr;
    }

    wchar_t modulePath[32768] = {};
    constexpr size_t pathCapacity = sizeof(modulePath) / sizeof(modulePath[0]);
    const DWORD length = ::GetModuleFileNameW(module, modulePath, static_cast<DWORD>(pathCapacity));
    if (length == 0 || length >= pathCapacity) return nullptr;

    size_t directoryLength = length;
    while (directoryLength > 0 && modulePath[directoryLength - 1] != L'\\' &&
           modulePath[directoryLength - 1] != L'/') {
        --directoryLength;
    }
    constexpr wchar_t libraryName[] = L"vulkan-1.dll";
    constexpr size_t libraryNameLength = sizeof(libraryName) / sizeof(libraryName[0]);
    if (directoryLength == 0 || directoryLength + libraryNameLength > pathCapacity) return nullptr;

    std::memcpy(modulePath + directoryLength, libraryName, sizeof(libraryName));
    return ::LoadLibraryExW(modulePath, nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
}

struct WindowsVulkanLibrary {
    static HMODULE Load() noexcept
    {
        if (const auto sibling = LoadSiblingVulkanLibrary()) return sibling;
        // Includes the application, explicitly registered DLL directories, and
        // System32; the working directory and PATH are not added to the search.
        return ::LoadLibraryExW(L"vulkan-1.dll", nullptr, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    }

    static FARPROC GetProc(HMODULE module, const char* name) noexcept
    {
        return ::GetProcAddress(module, name);
    }

    static void Unload(HMODULE module) noexcept
    {
        ::FreeLibrary(module);
    }
};

} // namespace
#endif

bool IsVulkanRuntimeAvailable()
{
    return vulkan_capabilities::RuntimeAvailable(GetVulkanGetInstanceProcAddr());
}

PFN_vkGetInstanceProcAddr GetVulkanGetInstanceProcAddr()
{
#if defined(_WIN32)
    return vulkan_runtime_detail::GetLoaderState<WindowsVulkanLibrary>().getInstanceProcAddr;
#else
    return &vkGetInstanceProcAddr;
#endif
}

PFN_vkGetDeviceProcAddr GetVulkanGetDeviceProcAddr()
{
#if defined(_WIN32)
    return vulkan_runtime_detail::GetLoaderState<WindowsVulkanLibrary>().getDeviceProcAddr;
#else
    return &vkGetDeviceProcAddr;
#endif
}

} // namespace jalium
