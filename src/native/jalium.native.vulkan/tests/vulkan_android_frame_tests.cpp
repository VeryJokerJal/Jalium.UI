#ifdef __ANDROID__
#include "jalium_api.h"
#include "vulkan_host_memory.h"
#include "vulkan_impeller_engine.h"
#include "vulkan_vello_engine.h"
#include <android/native_window.h>
#include <media/NdkImageReader.h>
#include <unistd.h>
#include <vector>
#endif
#include "vulkan_android_frame.h"

#include <cstdio>
#include <limits>

using namespace jalium::vulkan_android;

// Keep the checks in NDK Release builds (NDEBUG).
#define CHECK(condition) do { if (!(condition)) { \
    std::fprintf(stderr, "line %d: %s\n", __LINE__, #condition); return 1; \
} } while (false)

#ifdef __ANDROID__
extern "C" void jalium_vulkan_init();
extern "C" JaliumResult jalium_vulkan_set_android_surface(
    JaliumRenderTarget*, const JaliumSurfaceDescriptor*, int32_t, int32_t);

static int CheckHostBufferMapping()
{
    using namespace jalium::vulkan_memory;
    static void* address;
    static VkResult result;
    static int unmaps;
    auto map = [](VkDevice, VkDeviceMemory, VkDeviceSize, VkDeviceSize, VkMemoryMapFlags, void** output) {
        *output = address;
        return result;
    };
    auto unmap = [](VkDevice, VkDeviceMemory) { ++unmaps; };
    auto* const missing = reinterpret_cast<void*>(UINTPTR_MAX);
    const size_t page = static_cast<size_t>(getpagesize());
    auto* region = static_cast<uint8_t*>(mmap(nullptr, 3 * page, PROT_READ | PROT_WRITE,
                                             MAP_PRIVATE | MAP_ANONYMOUS, -1, 0));
    CHECK(region != MAP_FAILED);
    // Newly mapped, untouched pages need not be resident.
    void* mapped = nullptr;
    address = region + 1;
    result = VK_SUCCESS;
    CHECK(MapHostBuffer(map, unmap, {}, {}, page * 3 - 1, &mapped) == VK_SUCCESS);
    CHECK(mapped == address && unmaps == 0);
    CHECK(munmap(region + page, page) == 0);
    CHECK(MapHostBuffer(map, unmap, {}, {}, page, &mapped) == VK_ERROR_MEMORY_MAP_FAILED);
    CHECK(!mapped && unmaps == 1);
    CHECK(!IsMappedRange(region, page * 3));
    CHECK(IsMappedRange(region, page) && IsMappedRange(region + 2 * page, page));
    CHECK(!IsMappedRange(region, 0) && !IsMappedRange(missing, 2));
    address = nullptr;
    CHECK(MapHostBuffer(map, unmap, {}, {}, page, &mapped) == VK_ERROR_MEMORY_MAP_FAILED);
    CHECK(!mapped && unmaps == 2);
    address = region;
    result = VK_ERROR_DEVICE_LOST;
    CHECK(MapHostBuffer(map, unmap, {}, {}, page, &mapped) == VK_ERROR_DEVICE_LOST);
    CHECK(!mapped && unmaps == 2);
    CHECK(munmap(region, page) == 0 && munmap(region + 2 * page, page) == 0);
    std::puts("PASS Android Vulkan host mappings, missing pages and balanced unmap");
    return 0;
}

// A null target is only expected here if the system driver independently
// reproduces the bad mapping. Do not skip arbitrary initialization failures.
static int ConfirmUnmappedDriverAddress(const VkInstanceCreateInfo& info)
{
    VkInstance instance {};
    CHECK(vkCreateInstance(&info, nullptr, &instance) == VK_SUCCESS);
    VkPhysicalDevice gpu {};
    uint32_t count = 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, &gpu) == VK_SUCCESS && count == 1);
    float priority = 1;
    VkDeviceQueueCreateInfo queue {};
    queue.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
    queue.queueCount = 1;
    queue.pQueuePriorities = &priority;
    VkDeviceCreateInfo create {};
    create.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
    create.queueCreateInfoCount = 1;
    create.pQueueCreateInfos = &queue;
    VkDevice device {};
    CHECK(vkCreateDevice(gpu, &create, nullptr, &device) == VK_SUCCESS);
    VkBufferCreateInfo bufferInfo {};
    bufferInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
    bufferInfo.size = 4096;
    bufferInfo.usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT;
    VkBuffer buffer {};
    CHECK(vkCreateBuffer(device, &bufferInfo, nullptr, &buffer) == VK_SUCCESS);
    VkMemoryRequirements requirements {};
    vkGetBufferMemoryRequirements(device, buffer, &requirements);
    VkPhysicalDeviceMemoryProperties properties {};
    vkGetPhysicalDeviceMemoryProperties(gpu, &properties);
    VkMemoryAllocateInfo allocation {};
    allocation.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
    allocation.allocationSize = requirements.size;
    constexpr auto flags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    auto& index = allocation.memoryTypeIndex;
    for (; index < properties.memoryTypeCount; ++index) {
        if ((requirements.memoryTypeBits & (1u << index)) &&
            (properties.memoryTypes[index].propertyFlags & flags) == flags) break;
    }
    CHECK(index < properties.memoryTypeCount);
    VkDeviceMemory memory {};
    CHECK(vkAllocateMemory(device, &allocation, nullptr, &memory) == VK_SUCCESS);
    CHECK(vkBindBufferMemory(device, buffer, memory, 0) == VK_SUCCESS);
    void* ptr = nullptr;
    CHECK(vkMapMemory(device, memory, 0, VK_WHOLE_SIZE, 0, &ptr) == VK_SUCCESS);
    const auto page = static_cast<uintptr_t>(getpagesize());
    const auto address = reinterpret_cast<uintptr_t>(ptr);
    unsigned char residency;
    const bool unmapped = mincore(reinterpret_cast<void*>(address - address % page),
                                    page, &residency) != 0 && errno == ENOMEM;
    vkUnmapMemory(device, memory);
    vkDestroyBuffer(device, buffer, nullptr);
    vkFreeMemory(device, memory, nullptr);
    vkDestroyDevice(device, nullptr);
    vkDestroyInstance(instance, nullptr);
    CHECK(unmapped);
    return 0;
}

template<class Check>
static int EndDrawAndCheckPixels(JaliumRenderTarget* target, AImageReader* reader, int w, int h, Check check)
{
    // The API 33 emulator can expose the reader's CPU plane while the
    // submitted Vulkan work is still pending. Fetching a real copy waits
    // for this frame's fence. Keep this synchronization in the pixel tests
    // and still check the presented image on the original Android surface.
    CHECK(jalium_render_target_request_readback(target) == JALIUM_OK);
    CHECK(jalium_render_target_end_draw(target) == JALIUM_OK);
    int32_t width = 0, height = 0;
    CHECK(jalium_render_target_fetch_readback(target, nullptr, 0, &width, &height) == JALIUM_OK);
    CHECK(width == w && height == h);
    std::vector<uint8_t> bgra(static_cast<size_t>(w) * h * 4);
    CHECK(jalium_render_target_fetch_readback(target, bgra.data(), w * 4, &width, &height) == JALIUM_OK);
    CHECK(width == w && height == h);

    AImage* image = nullptr;
    for (int attempt = 0; !image && attempt < 600; ++attempt) {
        auto status = AImageReader_acquireLatestImage(reader, &image);
        CHECK(status == AMEDIA_OK || status == AMEDIA_IMGREADER_NO_BUFFER_AVAILABLE);
        if (!image) usleep(5000);
    }
    CHECK(image);
    uint8_t* pixels = nullptr;
    int length = 0;
    int32_t stride = 0;
    CHECK(AImage_getPlaneData(image, 0, &pixels, &length) == AMEDIA_OK);
    CHECK(AImage_getPlaneRowStride(image, 0, &stride) == AMEDIA_OK);
    CHECK(stride >= w * 4 && length >= (h - 1) * stride + w * 4);
    int result = check(pixels, stride, w, h);
    AImage_delete(image);
    return result;
}

// An attached target may defer a subsequent frame while a fence is busy.
// Simulate display ticks for at most 160 ms (the pacing cap is 120 ms).
// Keep first-frame and detached-state checks immediate and unconditional.
static JaliumResult BeginFollowingFrame(JaliumRenderTarget* target)
{
    auto result = jalium_render_target_begin_draw(target);
    for (int tick = 0; tick < 10 && result == JALIUM_ERROR_INVALID_STATE; ++tick) {
        usleep(16000);
        result = jalium_render_target_begin_draw(target);
    }
    return result;
}

// The first clear used no effects. Each following frame must be able to
// request another pipeline when the render pass and framebuffers already exist.
static int CheckOptionalPipelines(AImageReader* reader, JaliumRenderTarget* target,
                                  JaliumContext* context, int w, int h)
{
    auto* green = jalium_brush_create_solid(context, 0, 1, 0, 1);
    CHECK(green);
    for (int step = 0; step < 8; ++step) {
        CHECK(BeginFollowingFrame(target) == JALIUM_OK);
        jalium_render_target_clear(target, 0, step == 0 ? 1 : 0, 0, 1);
        switch (step) {
            case 0:
                jalium_punch_transparent_rect(target, 16, 16, 64, 32);
                break;
            case 1:
                jalium_draw_glowing_border_highlight(target, 16, 16, 64, 32,
                    0, 0, 1, 0, 4, 0, 0, w, h);
                break;
            case 2:
                jalium_draw_backdrop_filter(target, 16, 16, 64, 32,
                    "", "", "#00FF00", 1, 6, 0, 0, 0, 0);
                break;
            case 3:
                jalium_draw_liquid_glass(target, 16, 16, 64, 32,
                    0, 2, 0, 0, 0, 1, 0, 1, 0, -1, 0, 0, 2, 0, 0, nullptr);
                break;
            case 4:
                for (int slot : {0, 1}) {
                    jalium_transition_begin_capture(target, slot, 16, 16, 64, 32);
                    jalium_draw_fill_rectangle(target, 16, 16, 64, 32, green);
                    jalium_transition_end_capture(target, slot);
                }
                jalium_draw_transition_shader(target, 16, 16, 64, 32, .5f, 0, 0);
                break;
            case 5:
                jalium_draw_fill_rectangle(target, 16, 16, 32, 32, green);
                jalium_draw_blur_effect(target, 16, 16, 64, 32, 6, 0, 0);
                break;
            case 6:
            case 7:
                // Two non-overlapping panels share a scratch image. The
                // right-hand panel samples a cropped, non-zero-origin scene.
                // Its centre straddles a hard black/green edge. Swap sides to
                // catch stale samples and test both frame slots.
                jalium_draw_fill_rectangle(target, step == 6 ? 0 : 72, 0, step == 6 ? 72 : 24, h, green);
                jalium_draw_liquid_glass(target, 4, 10, 40, 44,
                    4, 14, 5, .5f, 0, 0, 0, 0, -1, -1, 0, 1, 4, 0, 0, nullptr);
                jalium_draw_liquid_glass(target, 56, 16, 32, 32,
                    2, 6, 0, 0, 0, 0, 0, 0, -1, -1, 0, 0, 2, 0, 0, nullptr);
                break;
        }
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [step](uint8_t* pixels, int stride, int w, int h) {
            auto* mid = pixels + h / 2 * stride;
            auto* center = mid + w / 2 * 4;
            // Opaque swapchains may ignore alpha on presentation. Verify the
            // cleared area and its untouched exterior using the color channel.
            if (step == 0) CHECK(center[1] == 0 && pixels[1] == 255);
            else if (step == 1) CHECK(mid[16 * 4 + 1] > 0);
            else if (step == 5) CHECK(center[1] > 0 && center[1] < 255);
            else if (step >= 6) {
                int left = mid[65 * 4 + 1], middle = mid[72 * 4 + 1], right = mid[79 * 4 + 1];
                CHECK(step == 6 ? (left > middle && middle > right) : (left < middle && middle < right));
                CHECK(middle > 20 && middle < 250);
                CHECK(step == 6 ? mid[24 * 4 + 1] > 200 : mid[24 * 4 + 1] < 50);
            }
            else CHECK(center[1] > 100);
            return 0;
        }) == 0);
    }
    // Repaint just the middle of a stationary panel with a moving clip.
    // The clipped capture must include its blur apron and keep texel phase.
    uint8_t baseline[12] {};
    for (int inset : {0, 1, 2, 3}) {
        CHECK(BeginFollowingFrame(target) == JALIUM_OK);
        jalium_render_target_clear(target, 0, 0, 0, 1);
        jalium_draw_fill_rectangle(target, 0, 0, 71, h, green);
        if (inset) jalium_push_clip(target, 60 + inset, 19 + inset, 23, 23);
        jalium_draw_liquid_glass(target, 54, 10, 38, 44,
            2, 8, 0, 0, 0, 0, 0, 0, -1, -1, 0, 0, 2, 0, 0, nullptr);
        if (inset) jalium_pop_clip(target);
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [&](uint8_t* pixels, int stride, int, int) {
            for (int n = 0; n < 12; ++n) {
                int value = pixels[32 * stride + (65 + n) * 4 + 1];
                if (!inset) baseline[n] = static_cast<uint8_t>(value);
                else CHECK(std::abs(value - baseline[n]) <= 2);
            }
            CHECK(baseline[0] > baseline[6] && baseline[6] > baseline[11]);
            return 0;
        }) == 0);
    }
    std::puts("PASS Vulkan glass partial repaints preserve the sampled edge");
    jalium_brush_destroy(green);
    std::puts("PASS first-use Vulkan clear, glow, backdrop, glass, transition and blur");
    return 0;
}

// Exercise a stationary navigation icon on each side of a scrolling region.
// Only the moving content should be replaced on a partial frame.
static int CheckIconRepaints(AImageReader* reader, JaliumRenderTarget* target,
                             JaliumContext* context, JaliumBrush* white, int w, int h)
{
    CHECK(jalium_render_target_set_engine(target, JALIUM_ENGINE_IMPELLER) == JALIUM_OK);
    auto* black = jalium_brush_create_solid(context, 0, 0, 0, 1);
    CHECK(black);
    auto square = [&](float x) {
        float path[] = {0, x + 16, 24, 0, x + 16, 40, 0, x, 40, 5};
        jalium_fill_path(target, x, 24, path, 10, white, 1, -1);
    };
    for (int frame = 0; frame < 8; ++frame) {
        bool full = (frame % 4) == 0;
        if (full) jalium_render_target_set_full_invalidation(target);
        else jalium_render_target_add_dirty_rect(target, 24, 0, 48, h);
        CHECK(BeginFollowingFrame(target) == JALIUM_OK);
        if (full) {
            jalium_render_target_clear(target, 0, 0, 0, 1);
            square(4);
        } else {
            jalium_draw_fill_rectangle(target, 24, 0, 48, h, black);
        }
        square((frame & 1) ? 52 : 28);
        if (full) {
            const float path[] = {0, 92, 24, 0, 92, 40, 0, 76, 40, 5};
            jalium_stroke_path(target, 76, 24, path, 10, white, 4, 1, 0, 4, 0, nullptr, 0, 0, -1);
        }
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [frame](uint8_t* pixels, int stride, int, int) {
            auto ink = [&](int x) { return pixels[32 * stride + x * 4]; };
            CHECK(ink(12) == 255 && ink(76) == 255 && ink(84) == 0);
            CHECK(ink(36) == ((frame & 1) ? 0 : 255));
            CHECK(ink(60) == ((frame & 1) ? 255 : 0));
            return 0;
        }) == 0);
    }
    jalium_brush_destroy(black);
    std::puts("PASS Android Vulkan icon repaint and partial frame preservation");
    return 0;
}

// Force the larger path through stencil/cover. Adjacent clips must survive
// the pipeline switch and repaint independently on a partial frame.
static int CheckStencilRepaints(AImageReader* reader, JaliumRenderTarget* target,
                                JaliumContext* context, JaliumBrush* white, int w, int h)
{
    auto* black = jalium_brush_create_solid(context, 0, 0, 0, 1);
    CHECK(black);
    for (int frame = 0; frame < 8; ++frame) {
        const bool full = (frame % 4) == 0;
        if (full) jalium_render_target_set_full_invalidation(target);
        else jalium_render_target_add_dirty_rect(target, 32, 0, 32, h);
        CHECK(BeginFollowingFrame(target) == JALIUM_OK);
        if (full) jalium_render_target_clear(target, 0, 0, 0, 1);
        else jalium_draw_fill_rectangle(target, 32, 0, 32, h, black);
        for (int column = 0; column < 3; ++column) {
            if (!full && column != 1) continue;
            const float x = column * 32.0f;
            jalium_push_rounded_rect_clip(target, x + 2, 6, 28, 52, 8, 8);
            // Same-winding outer and inner contours. EvenOdd cuts out the center.
            const float path[] = {
                0, 144, 8, 0, 144, 56, 0, -48, 56, 5,
                2, x + 11, 22, 0, x + 21, 22, 0, x + 21, 42, 0, x + 11, 42, 5
            };
            const int rule = (column == 1 ? frame : column / 2) & 1;
            jalium_fill_path(target, -48, 8, path, 23, white, rule, -1);
            jalium_pop_clip(target);
        }
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [frame](uint8_t* pixels, int stride, int, int) {
            auto ink = [&](int x) { return pixels[32 * stride + x * 4]; };
            for (int x : {0, 32, 64}) {
                CHECK(ink(x) == 0 && ink(x + 7) == 255 && ink(x + 25) == 255);
            }
            CHECK(ink(16) == 0 && ink(80) == 255);
            CHECK(ink(48) == ((frame & 1) ? 255 : 0));
            return 0;
        }) == 0);
    }
    jalium_brush_destroy(black);
    std::puts("PASS Android Vulkan stencil fill, cover and partial frame clips");
    return 0;
}


static int CheckSurfaceLifetime()
{
    // Some devices ship a Vulkan loader without a driver. Only skip when
    // the system itself cannot enumerate a physical device.
    VkApplicationInfo app {};
    app.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
    app.pApplicationName = "Jalium.UI.Tests";
    app.apiVersion = VK_API_VERSION_1_0;
    const char* extensions[] = { "VK_KHR_surface", "VK_KHR_android_surface" };
    VkInstanceCreateInfo info {};
    info.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    info.pApplicationInfo = &app;
    info.enabledExtensionCount = 2;
    info.ppEnabledExtensionNames = extensions;
    VkInstance instance = VK_NULL_HANDLE;
    uint32_t count = 0;
    auto create = vkCreateInstance(&info, nullptr, &instance);
    if (create == VK_SUCCESS) {
        auto result = vkEnumeratePhysicalDevices(instance, &count, nullptr);
        vkDestroyInstance(instance, nullptr);
        CHECK(result == VK_SUCCESS);
    } else {
        CHECK(create == VK_ERROR_INCOMPATIBLE_DRIVER);
    }
    if (!count) {
        std::printf("SKIP Android Vulkan surface lifetime (no Vulkan device, vkCreateInstance=%d)\n", create);
        return 0;
    }

    jalium_vulkan_init();
    auto* context = jalium_context_create(JALIUM_BACKEND_VULKAN);
    CHECK(context && jalium_context_get_backend(context) == JALIUM_BACKEND_VULKAN);
    // Keep the same source alive across detach so each replacement surface
    // must be able to upload it again after dropping the resident images.
    const uint8_t white[4] = { 255, 255, 255, 255 };
    auto* bitmap = jalium_bitmap_create_from_pixels(context, white, 1, 1, 4);
    auto* brush = jalium_brush_create_solid(context, 1, 1, 1, 1);
    auto* format = jalium_text_format_create(context, L"sans-serif", 17, 400, 0);
    CHECK(bitmap && brush && format);
    JaliumRenderTarget* target = nullptr;
    for (int i = 0; i < 8; ++i) {
        const int w = (i % 2) ? 64 : 96;
        const int h = (i % 2) ? 96 : 64;
        AImageReader* reader = nullptr;
        ANativeWindow* window = nullptr;
        CHECK(AImageReader_new(w, h, AIMAGE_FORMAT_RGBA_8888, 2, &reader) == AMEDIA_OK);
        CHECK(AImageReader_getWindow(reader, &window) == AMEDIA_OK);
        const JaliumSurfaceDescriptor next { JALIUM_PLATFORM_ANDROID, JALIUM_SURFACE_KIND_NATIVE_WINDOW,
            reinterpret_cast<intptr_t>(window), 0, 0 };
        if (!target) {
            target = jalium_render_target_create_for_surface(context, &next, w, h);
            if (!target && i == 0) {
                CHECK(ConfirmUnmappedDriverAddress(info) == 0);
                AImageReader_delete(reader);
                jalium_text_format_destroy(format);
                jalium_brush_destroy(brush);
                jalium_bitmap_destroy(bitmap);
                jalium_context_destroy(context);
                std::puts("PASS Android Vulkan target rejected unmapped driver memory");
                std::puts("SKIP Android Vulkan surface lifetime (unmapped driver memory)");
                return 0;
            }
            CHECK(target);
        } else {
            CHECK(jalium_vulkan_set_android_surface(target, &next, 0, h) == JALIUM_ERROR_INVALID_ARGUMENT);
            CHECK(jalium_vulkan_set_android_surface(target, &next, w, h) == JALIUM_OK);
        }
        CHECK(jalium_vulkan_set_android_surface(target, &next, w, h) == JALIUM_ERROR_INVALID_STATE);
        CHECK(jalium_render_target_begin_draw(target) == JALIUM_OK);
        CHECK(jalium_vulkan_set_android_surface(target, nullptr, 0, 0) == JALIUM_ERROR_BUSY);
        const bool green = i % 2;
        jalium_render_target_clear(target, !green, green, !green, 1);
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [green](uint8_t* pixels, int stride, int w, int h) {
            for (int y : {0, h / 2, h - 1}) {
                for (int x : {0, w / 2, w - 1}) {
                    auto* p = pixels + y * stride + x * 4;
                    CHECK(p[0] == (green ? 0 : 255) && p[1] == (green ? 255 : 0));
                    CHECK(p[2] == p[0] && p[3] == 255);
                }
            }
            return 0;
        }) == 0);
        // Every landscape reattach must rebuild discarded blur/transition
        // images and descriptor sets against the existing pipelines.
        if (w == 96) CHECK(CheckOptionalPipelines(reader, target, context, w, h) == 0);
        if (i == 0) {
            CHECK(CheckIconRepaints(reader, target, context, brush, w, h) == 0);
            CHECK(CheckStencilRepaints(reader, target, context, brush, w, h) == 0);
        }
        CHECK(BeginFollowingFrame(target) == JALIUM_OK);
        jalium_render_target_clear(target, 0, 0, 0, 1);
        jalium_draw_bitmap(target, bitmap, 4, 4, 16, 16, 1);
        jalium_draw_text(target, L"Ab", 2, format, 4, 25, 54, 35, brush);
        CHECK(EndDrawAndCheckPixels(target, reader, w, h, [](uint8_t* pixels, int stride, int w, int h) {
            auto* center = pixels + 12 * stride + 12 * 4;
            CHECK(center[0] == 255 && center[1] == 255 && center[2] == 255);
            CHECK(pixels[0] == 0);
            int ink = 0;
            for (int y = 25; y < h; ++y)
                for (int x = 0; x < w; ++x)
                    ink += pixels[y * stride + x * 4] > 100;
            CHECK(ink > 8);
            return 0;
        }) == 0);
        CHECK(jalium_vulkan_set_android_surface(target, nullptr, 0, 0) == JALIUM_OK);
        CHECK(jalium_vulkan_set_android_surface(target, nullptr, 0, 0) == JALIUM_ERROR_INVALID_STATE);
        CHECK(jalium_render_target_begin_draw(target) == JALIUM_ERROR_INVALID_STATE);
        // A second producer must be able to connect before the next attach.
        ANativeWindow_Buffer buffer {};
        CHECK(ANativeWindow_lock(window, &buffer, nullptr) == 0);
        CHECK(ANativeWindow_unlockAndPost(window) == 0);
        AImageReader_delete(reader);
    }
    jalium_text_format_destroy(format);
    jalium_brush_destroy(brush);
    jalium_bitmap_destroy(bitmap);
    jalium_render_target_destroy(target);
    jalium_context_destroy(context);
    std::puts("PASS Vulkan surface lifetime, producer disconnect, bitmap/text reload and first-frame pixels (8 surfaces)");
    return 0;
}

// Both CPU encoders can be exercised without allocating a Vulkan device.
// The Gallery search and home icons share a clip but have a background draw
// between them. Merging them across that boundary hid the second icon.
template<class Engine>
static int CheckBatchOrdering(Engine& engine)
{
    auto triangle = [](float y) {
        jalium::VkImpellerDrawBatch batch;
        batch.vertices = {{0, y, 1, 1, 1, 1}, {1, y, 1, 1, 1, 1}, {0, y + 1, 1, 1, 1, 1}};
        batch.indices = {0, 1, 2};
        return batch;
    };
    for (int frame = 0; frame < 2; ++frame) {
        engine.BeginFrame(720, 1360);
        engine.PushBatch(triangle(130));
        engine.PushBatch(triangle(140));
        CHECK(engine.SealBatchesForReplay() == 1);
        CHECK(engine.SealBatchesForReplay() == 1);
        engine.PushBatch(triangle(1160));
        engine.PushBatch(triangle(1170));
        CHECK(engine.SealBatchesForReplay() == 2);
        const auto& batches = engine.GetBatches();
        CHECK(batches[0].vertices.size() == 6 && batches[0].coverageB == 141);
        CHECK(batches[1].vertices.size() == 6 && batches[1].coverageT == 1160);
        CHECK(batches[1].indices.size() == 6 && batches[1].indices.back() == 5);
    }
    engine.ClearBatches();
    CHECK(engine.SealBatchesForReplay() == 0);
    return 0;
}

template<class Engine>
static int CheckIconCoverage(Engine& engine)
{
    // Two same-winding squares. The center is inked only under NonZero.
    const float path[] = {0, 16, 0, 0, 16, 16, 0, 0, 16, 5,
                          2, 4, 4, 0, 12, 4, 0, 12, 12, 0, 4, 12, 5};
    jalium::EngineBrushData brush;
    brush.r = brush.a = 0.5f;
    jalium::EngineTransform transform;
    transform.dx = 0.25f;
    for (auto rule : {jalium::FillRule::EvenOdd, jalium::FillRule::NonZero}) {
        engine.BeginFrame(720, 1360);
        CHECK(engine.EncodeFillPath(0, 0, path, 23, brush, rule, transform));
        CHECK(engine.GetBatches().size() == 1);
        const auto& batch = engine.GetBatches().front();
        CHECK(batch.pipelineType == 0 && batch.stencilContours.empty());
        CHECK(!batch.indices.empty() && batch.indices.size() * 4 == batch.vertices.size() * 6);
        for (auto index : batch.indices) CHECK(index < batch.vertices.size());
        bool fractional = false, center = false;
        for (size_t i = 0; i < batch.vertices.size(); i += 4) {
            const auto& tl = batch.vertices[i];
            const auto& br = batch.vertices[i + 2];
            CHECK(tl.r == tl.a * 0.5f && tl.a <= 0.5f);
            if (tl.a > 0 && tl.a < 0.5f) fractional = true;
            if (tl.x <= 8 && br.x > 8 && tl.y <= 8 && br.y > 8) center = true;
        }
        CHECK(fractional && center == (rule == jalium::FillRule::NonZero));
    }
    // Limit work in device pixels, even on a contour cache hit.
    if (jalium::VkStencilPathEnabled()) {
        transform.m11 = 9;
        engine.BeginFrame(720, 1360);
        CHECK(engine.EncodeFillPath(0, 0, path, 23, brush, jalium::FillRule::NonZero, transform));
        CHECK(engine.GetBatches().size() == 1 && engine.GetBatches()[0].pipelineType == 1);
        std::vector<float> dense{path, path + 10};
        for (int i = 0; i < 130; ++i) dense.insert(dense.end(), path + 10, path + 23);
        engine.BeginFrame(720, 1360);
        CHECK(engine.EncodeFillPath(0, 0, dense.data(), static_cast<uint32_t>(dense.size()),
                                    brush, jalium::FillRule::NonZero, {}));
        CHECK(engine.GetBatches().size() == 1 && engine.GetBatches()[0].pipelineType == 1);
    }
    return 0;
}
#endif

int main()
{
#ifdef __ANDROID__
    jalium::ImpellerVulkanEngine impeller(nullptr, nullptr);
    jalium::VelloVulkanEngine vello(nullptr, nullptr, nullptr, 0);
    CHECK(CheckBatchOrdering(impeller) == 0);
    CHECK(CheckBatchOrdering(vello) == 0);
    std::puts("PASS Impeller and Vello batch ordering across replay commands");
    CHECK(CheckIconCoverage(impeller) == 0);
    CHECK(CheckIconCoverage(vello) == 0);
    std::puts("PASS Impeller and Vello icon coverage, fill rules and geometry limits");
    CHECK(CheckHostBufferMapping() == 0);
    CHECK(CheckSurfaceLifetime() == 0);
#endif
    VkSurfaceCapabilitiesKHR caps {};
    caps.currentExtent = { 720, 1360 };
    caps.minImageExtent = { 1, 1 };
    caps.maxImageExtent = { 4096, 4096 };
    caps.supportedTransforms = VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR;
    caps.currentTransform = VK_SURFACE_TRANSFORM_ROTATE_90_BIT_KHR;
    CHECK(SupportsSurfaceSize(caps, 1360, 720));
    caps.currentExtent = { 1360, 720 };
    CHECK(SupportsSurfaceSize(caps, 720, 1360));
    CHECK(!SupportsSurfaceSize(caps, 0, 1360));
    CHECK(!SupportsSurfaceSize(caps, 720, 4097));
    caps.maxImageExtent = caps.minImageExtent = caps.currentExtent;
    CHECK(!SupportsSurfaceSize(caps, 720, 1360));
    caps.supportedTransforms = VK_SURFACE_TRANSFORM_ROTATE_90_BIT_KHR;
    CHECK(!SupportsSurfaceSize(caps, 1360, 720));
    caps.supportedTransforms = VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR;
    caps.currentExtent = {};
    CHECK(!SupportsSurfaceSize(caps, 1360, 720));

    constexpr uint64_t ms = 1'000'000;
    FencePacing pacing;
    CHECK(!pacing.ShouldDefer(0, 100 * ms));
    pacing.ObserveQuery(VK_NOT_READY, 50 * ms);
    CHECK(!pacing.ShouldDefer(100 * ms, 101 * ms));
    pacing.ObserveQuery(VK_SUCCESS, 1 * ms);
    CHECK(!pacing.ShouldDefer(100 * ms, 101 * ms));
    pacing.ObserveQuery(VK_SUCCESS, 80 * ms);
    CHECK(pacing.ShouldDefer(100 * ms, 116 * ms));
    CHECK(!pacing.ShouldDefer(100 * ms, 170 * ms));
    pacing.ObserveQuery(VK_SUCCESS, 2'000 * ms);
    CHECK(!pacing.ShouldDefer(200 * ms, 320 * ms));
    for (int i = 0; i < 16; ++i) pacing.ObserveQuery(VK_SUCCESS, 0);
    CHECK(!pacing.ShouldDefer(300 * ms, 301 * ms));
    pacing.ObserveQuery(VK_SUCCESS, 50 * ms);
    CHECK(!pacing.ShouldDefer(400 * ms, 710 * ms));
    CHECK(!pacing.ShouldDefer(710 * ms, 711 * ms));

    CHECK(GlassBlurRadius(0) == 0 && GlassBlurRadius(.4f) == 0);
    CHECK(GlassBlurRadius(8) == 8 && GlassBlurRadius(12) == 12);
    CHECK(GlassBlurRadius(14) > 12 && GlassBlurRadius(1000) < 22);
    CHECK(GlassBlurRadius(std::numeric_limits<float>::infinity()) == 0);
    CHECK(!UseHalfSizeGlass(7.9f) && UseHalfSizeGlass(8));
    CHECK(HalfSizeGlassRadius(8) > 3.6f && HalfSizeGlassRadius(8) < 4);
    const VkExtent2D screen { 720, 1360 };
    const VkRect2D whole { {}, screen };
    auto crop = GlassCaptureRect(screen, whole, 220, 500, 280, 144, 0, 0, 8);
    CHECK(crop.offset.x == 178 && crop.offset.y == 458);
    CHECK(crop.extent.width == 364 && crop.extent.height == 228);
    crop = GlassCaptureRect(screen, { { 301, 551 }, { 80, 60 } }, 220, 500, 280, 144, 10, 0, 8);
    CHECK(crop.offset.x == 280 && crop.offset.y == 530);
    CHECK(crop.extent.width == 122 && crop.extent.height == 102);
    crop = GlassCaptureRect(screen, { { 300, 550 }, { 80, 60 } }, 220, 500, 280, 144, 10, 0, 4);
    CHECK(crop.offset.x == 284 && crop.offset.y == 534);
    CHECK(crop.extent.width == 112 && crop.extent.height == 92);
    crop = GlassCaptureRect(screen, whole, 0, 0, 220, 90, 60, .5f, 8);
    CHECK(crop.offset.x == 0 && crop.offset.y == 0);
    CHECK(crop.extent.width >= 220 + 32 + 90 + 8 && crop.extent.width < 720);
    CHECK(!GlassCaptureRect(screen, whole, 50, -170, 100, 100, 60, .5f, 12).extent.width);
    CHECK(!GlassCaptureRect(screen, {}, 40, 200, 150, 120, 60, .5f, 12).extent.height);
    CHECK(GlassCaptureRect(screen, whole, 0, 0, 100, 100,
          std::numeric_limits<float>::infinity(), .5f, 12).extent.height == 1360);
    std::puts("PASS Android glass capture, dispersion margin and bounded blur");

    VkClearRect clear {};
    const VkRect2D viewport { { 0, 0 }, { 720, 1360 } };
    CHECK(TryClearRect(0, 208.25f, 720, 987.25f, viewport, clear));
    CHECK(clear.rect.offset.y == 208 && clear.rect.extent.height == 987);
    CHECK(clear.rect.offset.x == 0 && clear.rect.extent.width == 720);
    CHECK(clear.layerCount == 1 && clear.baseArrayLayer == 0);
    const VkRect2D damage { { 18, 210 }, { 350, 200 } };
    CHECK(TryClearRect(-100, 209, 600, 500, damage, clear));
    CHECK(clear.rect.offset.x == 18 && clear.rect.offset.y == 210);
    CHECK(clear.rect.extent.width == 350 && clear.rect.extent.height == 200);
    CHECK(TryClearRect(18.75f, 210.5f, 200, 100, damage, clear));
    CHECK(clear.rect.offset.x == 19 && clear.rect.offset.y == 210);
    CHECK(clear.rect.extent.width == 200 && clear.rect.extent.height == 100);
    CHECK(!TryClearRect(500, 210, 200, 200, damage, clear));
    CHECK(!TryClearRect(0, 0, 10, 10, viewport, clear));
    CHECK(!TryClearRect(0.49f, 0, 200, 200, viewport, clear));
    CHECK(!TryClearRect(0, 0, -200, 200, viewport, clear));
    CHECK(!TryClearRect(std::numeric_limits<float>::quiet_NaN(), 0, 400, 400, viewport, clear));
    CHECK(!TryClearRect(0, 0, 400, std::numeric_limits<float>::infinity(), viewport, clear));
    std::puts("PASS Android Vulkan surface size, fence pacing and damage-limited opaque clears");
    return 0;
}
