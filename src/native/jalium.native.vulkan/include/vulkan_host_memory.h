#pragma once

#include <vulkan/vulkan_core.h>

#ifdef __ANDROID__
#include <cerrno>
#include <cstdint>
#include <sys/mman.h>
#include <unistd.h>
#endif

namespace jalium::vulkan_memory {

#ifdef __ANDROID__
// Some Android Vulkan drivers return VK_SUCCESS and a non-null offset even
// when the underlying host mmap failed. Ask the kernel about the range before
// publishing it. A non-resident page is fine, an unmapped page is not.
inline bool IsMappedRange(const void* pointer, VkDeviceSize bytes) noexcept
{
    const auto address = reinterpret_cast<uintptr_t>(pointer);
    if (!address || !bytes || bytes - 1 > UINTPTR_MAX - address) return false;

    static const auto pageSize = static_cast<uintptr_t>(getpagesize());
    uintptr_t page = address - address % pageSize;
    const uintptr_t last = address + static_cast<uintptr_t>(bytes - 1);
    unsigned char residency[512];
    for (;;) {
        const auto pages = (last - page) / pageSize + 1;
        const auto count = pages < sizeof(residency) ? pages : sizeof(residency);
        while (mincore(reinterpret_cast<void*>(page), count * pageSize, residency) != 0) {
            if (errno != EINTR) return false;
        }
        if (count == pages) return true;
        page += count * pageSize;
    }
}
#endif

// All host buffers here start at offset zero. Pass the actual allocation
// length (or a smaller mapped prefix), so validation never spans another
// allocation. This runs once per mapping, outside the frame's draw loop.
inline VkResult MapHostBuffer(PFN_vkMapMemory map, PFN_vkUnmapMemory unmap,
    VkDevice device, VkDeviceMemory memory, VkDeviceSize bytes, void** mapped) noexcept
{
#ifdef __ANDROID__
    *mapped = nullptr;
    void* candidate = nullptr;
    const auto result = map(device, memory, 0, bytes, 0, &candidate);
    if (result != VK_SUCCESS) return result;
    if (!IsMappedRange(candidate, bytes)) {
        // Vulkan considers a successful map active even if the host address
        // is unusable. Balance it here, leaving callers nothing to unmap.
        unmap(device, memory);
        return VK_ERROR_MEMORY_MAP_FAILED;
    }
    *mapped = candidate;
    return VK_SUCCESS;
#else
    (void)unmap;
    return map(device, memory, 0, bytes, 0, mapped);
#endif
}

} // namespace jalium::vulkan_memory
