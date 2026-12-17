#include "jalium_api.h"
#include "jalium_color_interpolation.h"
#include "software_android_present.h"
#include "software_backend.h"
#include "glyph_atlas.h"
#include "font_face.h"
#include "font_provider.h"
#include <media/NdkImageReader.h>
#include <sys/mman.h>
#include <unistd.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

extern "C" void jalium_software_init();

namespace {

// A full resource cache can decline ownership after rasterization. The
// current draw must still see the same pixels, without pinning them or
// counting the rejected allocation against future draws.
bool CheckFullRasterCache() {
    using namespace jalium;
    SoftwareBitmap bitmap(2, 1, {8, 16, 32, 96, 64, 32, 16, 255});
    auto sample = [&] {
        return bitmap.GetOrCreateScaled(
            256, 128, 255.5f, 127.5f, 0.25f, 0.5f, 0.75f, {8, 12, 140, 86});
    };
    const auto reference = sample();
    if (!reference || bitmap.ScaledCacheBytes() == 0) return false;
    bitmap.ClearScaledCache();

    // Twelve 4 MiB rasters exactly fill the shared 48 MiB allowance.
    std::vector<std::unique_ptr<SoftwareBitmap>> owners;
    for (int i = 0; i < 12; ++i) {
        auto owner = std::make_unique<SoftwareBitmap>(
            1, 1, std::vector<uint8_t>{16, 32, 48, 255});
        if (!owner->GetOrCreateScaled(1024, 1024, 1024, 1024, 0, 0, 1, {0, 0, 1024, 1024}) ||
            owner->ScaledCacheBytes() != 4u * 1024u * 1024u) return false;
        owners.push_back(std::move(owner));
    }
    auto transient = sample();
    if (!transient || transient->pixels != reference->pixels ||
        transient->region.x != reference->region.x || transient->region.y != reference->region.y ||
        transient->opaque != reference->opaque || bitmap.ScaledCacheBytes() != 0) return false;
    std::weak_ptr<const SoftwareScaledBitmap> released = transient;
    transient.reset();
    if (!released.expired()) return false;

    const JaliumGradientStop stops[] = {{0, 1, 0, 0, 1}, {1, 0, 0, 1, 1}};
    SoftwareLinearGradientBrush linear(0, 0, 32, 24, stops, 2, 0);
    SoftwareRadialGradientBrush radial(16, 12, 16, 12, 0, 0, stops, 2, 0);
    const float identity[] = {1, 0, 0, 1, 0, 0};
    auto raster = [&](const auto& brush) {
        return brush.GetOrCreateRaster(0, 0, 32, 24, 0.8f, identity);
    };
    const auto first = raster(linear);
    const auto second = raster(radial);
    if (!first || !second || first->pixels.empty() || second->pixels.empty()) return false;

    owners.clear();
    const auto cached = sample();
    const auto a = raster(linear);
    const auto b = raster(radial);
    return cached && cached->pixels == reference->pixels &&
        bitmap.ScaledCacheBytes() == cached->pixels.size() && cached == sample() &&
        a && a != first && a->pixels == first->pixels && a == raster(linear) &&
        b && b != second && b->pixels == second->pixels && b == raster(radial);
}

bool CheckScaledBitmapRecency() {
    using namespace jalium;
    auto exercise = [](uint32_t width, bool shared, bool expectEviction) {
        SoftwareBitmap image(2, 1, {8, 16, 32, 96, 64, 32, 16, 255}, false, 1024u * 1024u, shared);
        auto sample = [&](float phase) {
            return image.GetOrCreateScaled(
                width, 128, width - 0.75f, 128, phase, 0, 1, {0, 0, width, 128});
        };
        // Touch the first entry again, then insert a third phase. Only
        // the least recently used sample should be eligible for eviction.
        const auto first = sample(0);
        const auto second = sample(0.25f);
        if (!first || !second || first == second || first != sample(0)) return false;
        const auto third = sample(0.5f);
        if (!third || first != sample(0) || third != sample(0.5f)) return false;
        const size_t expected = static_cast<size_t>(width) * 128 * 4 * (expectEviction ? 2 : 3);
        if (image.ScaledCacheBytes() != expected) return false;

        // An in-flight draw can keep an evicted raster alive. Recalculation
        // must reproduce its pixels, including the translucent edge.
        const auto again = sample(0.25f);
        if (!again || (again != second) != expectEviction || again->pixels != second->pixels)
            return false;
        image.ClearScaledCache();
        return image.ScaledCacheBytes() == 0;
    };

    return exercise(256, true, true) &&
           exercise(255, true, false) &&
           exercise(256, false, false);
}

bool CheckFontSharing() {
    jalium::FontProviderAndroid provider;
    auto latin = provider.CreateFace(L"sans-serif", 400, 0);
    if (!latin || !latin->HasGlyph(U'A')) return false;

    // Writing and then truncating an app-provided font must not change its
    // live faces or cause SIGBUS. The Android harness runs in a private tmp dir.
    char path[] = "./jalium-font-XXXXXX";
    const int fd = mkstemp(path);
    if (fd < 0) return false;
    FILE* file = fdopen(fd, "wb");
    if (!file) { close(fd); unlink(path); return false; }
    const bool written = std::fwrite(latin->RawData(), 1, latin->RawSize(), file) == latin->RawSize()
        && std::fflush(file) == 0;
    auto copy = written ? provider.CreateFace({path, latin->FaceIndex(), {}}) : nullptr;
    const bool truncated = ftruncate(fd, 0) == 0;
    std::fclose(file);
    unlink(path);
    if (!truncated || !copy || copy->RawSize() != latin->RawSize() ||
        std::memcmp(copy->RawData(), latin->RawData(), latin->RawSize()) != 0 ||
        copy->GetGlyphIndex(U'A') != latin->GetGlyphIndex(U'A')) return false;

    constexpr uint32_t codepoint = U'中';
    for (const auto& match : provider.FindFallbackFonts({codepoint}, L"sans-serif", 400, 0)) {
        auto face = provider.CreateFace(match);
        if (!face || !face->HasGlyph(codepoint)) continue;
        auto clone = face->Clone();
        if (!clone || clone->RawData() != face->RawData()) return false;
        const auto glyph = face->GetGlyphIndex(codepoint);
        jalium::GlyphOutline expected;
        if (!face->GetGlyphContours(glyph, 1.0f, expected) || !expected.hasInk) return false;
        face.reset();

        std::array<bool, 4> passed{};
        std::array<std::thread, 4> workers;
        for (size_t i = 0; i < workers.size(); ++i) {
            workers[i] = std::thread([&, i] {
                for (int repeat = 0; repeat < 16; ++repeat) {
                    auto other = repeat % 2 ? clone->Clone() : provider.CreateFace(match);
                    jalium::GlyphOutline actual;
                    if (!other || other->RawData() != clone->RawData() ||
                        other->GetGlyphIndex(codepoint) != glyph ||
                        !other->GetGlyphContours(glyph, 1.0f, actual) ||
                        actual.contours.size() != expected.contours.size()) return;
                    for (size_t j = 0; j < actual.contours.size(); ++j) {
                        if (actual.contours[j].points != expected.contours[j].points) return;
                    }
                }
                passed[i] = true;
            });
        }
        for (auto& worker : workers) worker.join();
        std::printf("Shared font %s face=%d bytes=%zu, 4 x 16 concurrent outlines\n",
            match.path.c_str(), match.faceIndex, clone->RawSize());
        return std::all_of(passed.begin(), passed.end(), [](bool ok) { return ok; });
    }
    std::puts("SKIP CJK outline sharing: no system font for U+4E2D");
    return true;
}

bool CheckGlyphAtlas() {
    jalium::GlyphAtlas atlas;
    auto* pixels = atlas.GetPixelData();
    const size_t bytes = atlas.GetTotalBytes();
    const long page = sysconf(_SC_PAGESIZE);
    if (page <= 0 || bytes == 0 || bytes % page != 0) return false;
    std::vector<unsigned char> resident(bytes / page);
    auto residentBytes = [&]() -> size_t {
        if (mincore(const_cast<uint8_t*>(pixels), bytes, resident.data()) != 0) return bytes;
        size_t sum = 0;
        for (auto flags : resident) if (flags & 1) sum += page;
        return sum;
    };
    const auto initial = residentBytes();
    jalium::FontProviderAndroid provider;
    auto face = provider.CreateFace(L"sans-serif", 400, 0);
    if (!face || !face->HasGlyph(U'A')) return false;
    jalium::GlyphRasterizer rasterizer;
    size_t peak = 0, cleared = 0;
    for (int i = 0; i < 3; ++i) {
        const auto generation = atlas.GetGeneration();
        const auto entry = atlas.GetOrInsert(rasterizer, face.get(), 1,
            face->GetGlyphIndex(U'A'), 32, 0, jalium::GlyphAntialiasMode::Grayscale);
        if (!entry.valid || !entry.w || !entry.h || !atlas.IsDirty()) return false;
        auto hasInk = [&] {
            for (uint32_t y = entry.y; y < entry.y + entry.h; ++y)
                for (uint32_t x = entry.x; x < entry.x + entry.w; ++x)
                    if (pixels[(y * atlas.GetWidth() + x) * 4 + 3]) return true;
            return false;
        };
        if (!hasInk()) return false;
        peak = std::max(peak, residentBytes());
        atlas.Clear();
        // Take this reading before hasInk() faults the zero-filled pages back in.
        cleared = std::max(cleared, residentBytes());
        if (pixels != atlas.GetPixelData() || atlas.GetGeneration() != generation + 1 ||
            atlas.GetCacheEntryCount() || atlas.IsDirty() || hasInk()) return false;
    }
    std::printf("Glyph atlas resident bytes: initial=%zu glyph=%zu cleared=%zu capacity=%zu\n",
        initial, peak, cleared, bytes);
    return initial < bytes / 4 && peak < bytes / 4 && cleared < bytes / 4;
}

bool CheckPresentRegion() {
    using jalium::AndroidPresentRegion;
    const auto same = [](ARect a, ARect b) {
        return a.left == b.left && a.top == b.top && a.right == b.right && a.bottom == b.bottom;
    };
    constexpr ARect full{0, 0, 1080, 2040};
    constexpr ARect caret{190, 602, 201, 644};
    constexpr ARect band{0, 222, 1080, 1582};
    constexpr ARect below{0, 222, 1080, 1581};
    constexpr ARect invalid{42, 16, 20, 48};
    // Compare against the exact ratio for small buffers with indivisible areas.
    for (int w = 1; w < 26; ++w) {
        for (int h = 1; h < 26; ++h) {
            for (int x = 1; x <= w; ++x) {
                for (int y = 1; y <= h; ++y) {
                    const ARect patch{w - x, h - y, w, h};
                    const ARect expected = 3 * x * y >= 2 * w * h ? ARect{0, 0, w, h} : patch;
                    if (!same(AndroidPresentRegion(patch, w, h), expected)) return false;
                }
            }
        }
    }
    constexpr ARect huge{1, 1, INT32_MAX, INT32_MAX};
    return same(AndroidPresentRegion(caret, 1080, 2040), caret) &&
           same(AndroidPresentRegion(band, 1080, 2040), full) &&
           same(AndroidPresentRegion(below, 1080, 2040), below) &&
           same(AndroidPresentRegion(invalid, 1080, 2040), invalid) &&
           same(AndroidPresentRegion(huge, INT32_MAX, INT32_MAX),
                {0, 0, INT32_MAX, INT32_MAX});
}

bool CheckDamage() {
    using jalium::CopyAndroidSoftwareDamage;
    const uint8_t bgra[] = {
        1, 2, 3, 4, 5, 6, 7, 8,
        9, 10, 11, 12, 0x18, 0x84, 0xf8, 0xff
    };
    std::array<uint8_t, 32> storage, expected;
    ANativeWindow_Buffer dst{};
    dst.bits = storage.data() + 4;
    dst.width = 2;
    dst.height = 2;
    dst.stride = 3;
    const ARect bottomRight{1, 1, 100, 100};
    for (auto format : {WINDOW_FORMAT_RGBA_8888, WINDOW_FORMAT_RGBX_8888, WINDOW_FORMAT_RGB_565}) {
        dst.format = format;
        expected.fill(0x5a);
        storage = expected;
        if (format == WINDOW_FORMAT_RGB_565) {
            expected[12] = 0x23;
            expected[13] = 0xfc;
        } else {
            expected[20] = 0xf8;
            expected[21] = 0x84;
            expected[22] = 0x18;
            expected[23] = 0xff;
        }
        if (!CopyAndroidSoftwareDamage(dst, bottomRight, bgra, sizeof(bgra), 2, 2) ||
            storage != expected) return false;
    }
    const ARect full{-9, -10, 2, 2};
    dst.format = 999;
    if (CopyAndroidSoftwareDamage(dst, full, bgra, sizeof(bgra), 2, 2)) return false;
    dst.format = WINDOW_FORMAT_RGBA_8888;
    dst.stride = 1;
    if (CopyAndroidSoftwareDamage(dst, full, bgra, sizeof(bgra), 2, 2)) return false;
    dst.stride = 3;
    if (CopyAndroidSoftwareDamage(dst, full, bgra, sizeof(bgra) - 1, 2, 2)) return false;
    dst.bits = nullptr;
    return !CopyAndroidSoftwareDamage(dst, full, bgra, sizeof(bgra), 2, 2) && storage == expected;
}

using Corners = std::array<float, 4>;

// Independent 4x4 reference. The center of each quarter circle is one
// radius from the two edges in its quadrant.
bool Inside(float x, float y, float w, float h, const Corners& radii) {
    if (x < 0 || y < 0 || x > w || y > h) return false;
    const bool left = x < w * .5f, top = y < h * .5f;
    const float r = radii[top ? (left ? 0 : 1) : (left ? 3 : 2)];
    if (r <= 0) return true;
    const float dx = std::max(0.f, left ? r - x : x - (w - r)) / r;
    const float dy = std::max(0.f, top ? r - y : y - (h - r)) / r;
    return dx * dx + dy * dy <= 1;
}

constexpr int width = 104, height = 46;
constexpr int cases = 192;

bool CheckBitmapPan(JaliumContext* context, JaliumRenderTarget* rt) {
    // The screen clip stays fixed while an already scaled bitmap moves under
    // it. A composited result must match the source window as well as the clip.
    std::array<uint8_t, 8 * 8 * 4> source{};
    for (int i = 0; i < 64; ++i) {
        source[4 * i] = static_cast<uint8_t>((i % 8) * 32);
        source[4 * i + 1] = static_cast<uint8_t>((i / 8) * 32);
        source[4 * i + 3] = 192;
    }
    auto* bitmap = jalium_bitmap_create_from_pixels(context, source.data(), 8, 8, 32);
    if (!bitmap) return false;
    auto draw = [&](int x, int y, std::vector<uint8_t>& output) {
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return false;
        jalium_render_target_clear(rt, 0, 0, 0, 1);
        jalium_push_clip(rt, 12, 6, 64, 32);
        jalium_draw_bitmap(rt, bitmap, x, y, 104, 64, 1);
        jalium_pop_clip(rt);
        int w = 0, h = 0;
        return jalium_render_target_request_readback(rt) == JALIUM_OK &&
            jalium_render_target_end_draw(rt) == JALIUM_OK &&
            jalium_render_target_fetch_readback(rt, output.data(), width * 4, &w, &h) == JALIUM_OK &&
            w == width && h == height;
    };
    std::vector<uint8_t> origin(width * height * 4), moved(origin.size());
    auto matches = [&](int dx, int dy) {
        if (!draw(-dx, -dy, moved)) return false;
        for (int y = 6; y < 38 - dy; ++y) {
            if (std::memcmp(moved.data() + (width * y + 12) * 4,
                    origin.data() + (width * (y + dy) + 12 + dx) * 4,
                    (64 - dx) * 4) != 0) return false;
        }
        return true;
    };
    bool ok = draw(0, 0, origin) && matches(13, 0) && moved != origin &&
        matches(0, 8) && moved != origin && matches(0, 0) && moved == origin;
    jalium_bitmap_destroy(bitmap);
    return ok;
}

bool CheckBitmapCrop(JaliumContext* context, JaliumRenderTarget* rt) {
    std::array<uint8_t, 16 * 8 * 4> source{};
    for (int i = 0; i < 128; ++i) {
        source[4 * i] = static_cast<uint8_t>(i * 2);
        source[4 * i + 3] = 255;
    }
    auto* bitmap = jalium_bitmap_create_from_pixels(context, source.data(), 16, 8, 64);
    if (!bitmap) return false;
    std::vector<uint8_t> pixels(width * height * 4);
    auto draw = [&](bool paint, bool clipped, float y) -> int64_t {
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return -1;
        jalium_render_target_clear(rt, 0, 0, 0, 1);
        if (clipped) jalium_push_clip(rt, 7, 5, 28, 17);
        if (paint) jalium_draw_bitmap(rt, bitmap, -32.25f, y, 320.5f, 162.75f, 1);
        if (clipped) jalium_pop_clip(rt);
        int w = 0, h = 0;
        JaliumGpuStats stats{};
        if (jalium_render_target_request_readback(rt) != JALIUM_OK ||
            jalium_render_target_end_draw(rt) != JALIUM_OK ||
            jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &w, &h) != JALIUM_OK ||
            w != width || h != height ||
            jalium_render_target_query_gpu_stats(rt, &stats) != JALIUM_OK) return -1;
        return stats.softwareCacheBytes;
    };
    const auto initial = draw(false, false, 0);
    const auto hidden = draw(true, false, -300.5f);
    const auto clipped = draw(true, true, -21.5f);
    const auto portion = pixels;
    const auto expanded = draw(true, false, -21.5f);
    const auto full = pixels;
    const auto repeated = draw(true, true, -21.5f);
    jalium_bitmap_destroy(bitmap);
    if (initial < 0 || hidden != initial || clipped <= initial ||
        clipped - initial > 28 * 17 * 4 || expanded <= clipped ||
        repeated != expanded || pixels != portion) return false;
    // A later wider view needs new samples, while returning to the
    // smaller clip must use the same unshifted source coordinates.
    for (int row = 0; row < height; ++row) {
        for (int col = 0; col < width; ++col) {
            const auto k = (width * row + col) * 4;
            bool inside = row >= 5 && row < 22 && col >= 7 && col < 35;
            if (full[k] == 0 || portion[k] != (inside ? full[k] : 0)) return false;
        }
    }
    return true;
}

bool CheckRoundedGradient(JaliumContext* context, JaliumRenderTarget* rt) {
    std::vector<uint8_t> pixels(width * height * 4);
    auto draw = [&](JaliumBrush* brush, bool rounded) {
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return false;
        jalium_render_target_clear(rt, .3f, .6f, .2f, 1);
        if (rounded)
            jalium_fill_per_corner_rounded_rectangle(rt, 0, 0, width, height, 6, 4, 8, 2, brush);
        else
            jalium_draw_fill_rectangle(rt, 0, 0, width, height, brush);
        int w = 0, h = 0;
        return jalium_render_target_request_readback(rt) == JALIUM_OK &&
            jalium_render_target_end_draw(rt) == JALIUM_OK &&
            jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &w, &h) == JALIUM_OK &&
            w == width && h == height;
    };
    // Rounded spans and the rectangular raster must agree on each interior pixel.
    for (int mode : {0, 1}) for (int spread : {0, 1, 2}) for (float alpha : {1.f, .7f}) {
        const JaliumGradientStop stops[] = {{0, .88f, .53f, .11f, 1}, {1, .15f, .35f, .79f, alpha}};
        auto* brush = jalium_brush_create_linear_gradient(context, 14, 3, 69, 23, stops, 2, spread);
        if (!brush) return false;
        jalium_brush_set_color_interpolation_mode(brush, mode);
        bool ok = draw(brush, false);
        const auto reference = pixels;
        ok = ok && draw(brush, true);
        jalium_brush_destroy(brush);
        if (!ok) return false;
        for (int y = 8; y < height - 8; ++y) {
            const auto offset = y * width * 4;
            if (std::memcmp(reference.data() + offset, pixels.data() + offset, width * 4) != 0)
                return false;
        }
    }
    return true;
}

bool CheckLayerDamage(JaliumContext* context) {
    // Present a real frame first so subsequent damage can be partial.
    AImageReader* reader = nullptr;
    if (AImageReader_new(width, height, AIMAGE_FORMAT_RGBA_8888, 3, &reader) != AMEDIA_OK)
        return false;
    ANativeWindow* window = nullptr;
    if (AImageReader_getWindow(reader, &window) != AMEDIA_OK || !window) {
        AImageReader_delete(reader);
        return false;
    }
    const JaliumSurfaceDescriptor surface { JALIUM_PLATFORM_ANDROID, JALIUM_SURFACE_KIND_NATIVE_WINDOW,
        reinterpret_cast<intptr_t>(window), 0, 0 };
    auto* rt = jalium_render_target_create_for_surface(context, &surface, width, height);
    auto* white = jalium_brush_create_solid(context, 1, 1, 1, 1);
    auto* red = jalium_brush_create_solid(context, 1, 0, 0, 1);
    bool ok = rt && white && red && jalium_render_target_begin_draw(rt) == JALIUM_OK;
    if (ok) {
        jalium_render_target_clear(rt, 0, 0, 0, 1);
        ok = jalium_render_target_end_draw(rt) == JALIUM_OK;
    }
    if (ok && jalium_render_target_begin_draw(rt) == JALIUM_OK) {
        // Only the lower half of the window is dirty. Capture content that
        // straddles the boundary, then expose the entire retained layer.
        jalium_render_target_add_dirty_rect(rt, 0, 23, width, height - 23);
        void* layer = jalium_render_target_realize_layer_begin(rt, nullptr, 4, 4, 72, 36);
        if (layer) {
            jalium_draw_fill_rectangle(rt, 4, 4, 72, 36, white);
            jalium_render_target_realize_layer_end(rt, layer);
        }
        jalium_draw_fill_rectangle(rt, 0, 0, width, height, red);
        jalium_render_target_set_full_invalidation(rt);
        if (layer) jalium_render_target_composite_layer(rt, layer, 4, 4, 72, 36, 1);
        std::vector<uint8_t> pixels(width * height * 4);
        int w = 0, h = 0;
        ok = jalium_render_target_request_readback(rt) == JALIUM_OK &&
            jalium_render_target_end_draw(rt) == JALIUM_OK &&
            jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &w, &h) == JALIUM_OK &&
            layer && w == width && h == height;
        // Both halves of the layer must be white. Outside it, the upper
        // half remains black while the lower half has been painted red.
        auto channel = [&](int x, int y, int c) { return pixels[(width * y + x) * 4 + c]; };
        ok = ok && channel(20, 12, 1) == 255 && channel(20, 32, 1) == 255 &&
            channel(88, 12, 2) == 0 && channel(88, 32, 2) == 255;
        if (layer) jalium_render_target_destroy_retained_layer(rt, layer);
    } else {
        ok = false;
    }
    if (white) jalium_brush_destroy(white);
    if (red) jalium_brush_destroy(red);
    if (rt) jalium_render_target_destroy(rt);
    AImageReader_delete(reader);
    return ok;
}

bool CheckGradient(JaliumContext* context, JaliumRenderTarget* rt) {
    const JaliumGradientStop stops[] = {{0,1,0,0,1}, {1,0,0,1,1}};
    const JaliumGradientStop hard[] = {{0,1,0,0,1}, {.5f,1,0,0,1}, {.5f,0,0,1,1}, {1,0,0,1,1}};
    std::vector<uint8_t> pixels(width * height * 4);
    for (bool vertical : {false, true}) for (bool sharp : {false, true}) {
        auto* brush = jalium_brush_create_linear_gradient(context, 0, 0,
            vertical ? 0 : 64, vertical ? 32 : 0, sharp ? hard : stops, sharp ? 4 : 2, 0);
        if (!brush) return false;
        // Reuse the same brush across mode changes, including a return to the
        // original mode. All sample centers are exactly on table entries.
        for (uint32_t mode : {0u, 1u, 0u}) {
            if (jalium_brush_set_color_interpolation_mode(brush, mode) != JALIUM_OK ||
                jalium_render_target_begin_draw(rt) != JALIUM_OK) return false;
            jalium_render_target_clear(rt, 0, 0, 0, 0);
            jalium_draw_fill_rectangle(rt, 0, 0, 64, 32, brush);
            if (jalium_render_target_request_readback(rt) != JALIUM_OK ||
                jalium_render_target_end_draw(rt) != JALIUM_OK) return false;
            int32_t outW = 0, outH = 0;
            if (jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &outW, &outH)
                != JALIUM_OK || outW != width || outH != height) return false;
            for (int py = 0; py < 32; ++py) for (int px = 0; px < 64; ++px) {
                float t = vertical ? (py + .5f) / 32 : (px + .5f) / 64;
                if (sharp) t = t < .5f ? 0.f : 1.f;
                const auto channel = [&](float from, float to) {
                    return uint8_t(jalium::InterpolateGradientChannel(from, to, t, mode) * 255 + .5f);
                };
                const auto* p = pixels.data() + (py * width + px) * 4;
                if (p[0] != channel(0,1) || p[1] != 0 || p[2] != channel(1,0) || p[3] != 255) {
                    std::fprintf(stderr, "gradient (%d,%d) axis=%d sharp=%d mode=%u\n",
                        px, py, vertical, sharp, mode);
                    return false;
                }
            }
        }
        jalium_brush_destroy(brush);
    }
    return true;
}

bool CheckMultiStopGradient(JaliumContext* context, JaliumRenderTarget* rt) {
    // The diagonal samples include the middle of a sub-texel transition,
    // the second of two coincident stops, and positions past the last stop.
    const JaliumGradientStop stops[] = {
        {0, .04045f, -.1f, .81f, .4f}, {.49996f, .23f, .77f, .1f, .8f},
        {.50004f, .96f, .015f, .68f, .6f}, {.75f, .25f, .36f, .14f, 1},
        {.75f, .94f, .15f, 1.1f, .9f}, {1, .03f, .53f, .44f, .2f}
    };
    std::vector<uint8_t> pixels(width * height * 4);
    for (uint32_t spread : {0u, 1u, 2u}) {
        auto* brush = jalium_brush_create_linear_gradient(context, 0, 0, 32, 32,
            stops, std::size(stops), spread);
        if (!brush) return false;
        for (uint32_t mode : {0u, 1u, 0u}) {
            if (jalium_brush_set_color_interpolation_mode(brush, mode) != JALIUM_OK ||
                jalium_render_target_begin_draw(rt) != JALIUM_OK) return false;
            jalium_render_target_clear(rt, 0, 0, 0, 0);
            jalium_fill_per_corner_rounded_rectangle(rt, 0, 0, 64, 32, 2, 2, 2, 2, brush);
            if (jalium_render_target_request_readback(rt) != JALIUM_OK ||
                jalium_render_target_end_draw(rt) != JALIUM_OK) return false;
            int32_t w = 0, h = 0;
            if (jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &w, &h)
                != JALIUM_OK || w != width || h != height) return false;
            for (int y = 2; y < 30; ++y) for (int x = 0; x < 64; ++x) {
                float t = (x + y + 1) / 64.f;
                if (t >= 1) t = spread == 0 ? 1 : spread == 1 ? t - 1 : 2 - t;
                size_t i = 0;
                while (i + 1 < std::size(stops) && stops[i + 1].position <= t) ++i;
                const auto& l = stops[i];
                const auto& r = stops[std::min(i + 1, std::size(stops) - 1)];
                float u = t == 1 ? 0 : (t - l.position) / (r.position - l.position);
                auto channel = [&](float from, float to) {
                    return uint8_t(jalium::InterpolateGradientChannel(from, to, u, mode) * 255 + .5f);
                };
                const uint8_t alpha = uint8_t((l.a + (r.a - l.a) * u) * 255 + .5f);
                const auto* p = pixels.data() + (y * width + x) * 4;
                if (p[0] != channel(l.b, r.b) || p[1] != channel(l.g, r.g) ||
                    p[2] != channel(l.r, r.r) || p[3] != alpha) {
                    std::fprintf(stderr, "multi-stop gradient (%d,%d) spread=%u mode=%u\n", x, y, spread, mode);
                    return false;
                }
            }
        }
        jalium_brush_destroy(brush);
    }
    return true;
}

bool CheckRasterBounds(JaliumContext* context, JaliumRenderTarget* rt) {
    const JaliumGradientStop stops[] = {{0,1,0,0,1}, {1,0,0,1,1}};
    auto* brush = jalium_brush_create_linear_gradient(context, 0, 0, 12, 12, stops, 2, 0);
    if (!brush) return false;
    auto draw = [&](float left) -> int64_t {
        JaliumGpuStats stats{};
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return -1;
        jalium_draw_fill_rectangle(rt, left, 1, 10, 10, brush);
        if (jalium_render_target_end_draw(rt) != JALIUM_OK ||
            jalium_render_target_query_gpu_stats(rt, &stats) != JALIUM_OK) return -1;
        return stats.softwareCacheBytes;
    };
    // One ULP to the left of 1.0 includes pixel zero. Moving back to 1.0
    // must not reuse the raster with a different integer origin, or the
    // reverse change would let the boundary sampler read before the buffer.
    const auto first = draw(std::nextafter(1.f, 0.f));
    const auto second = draw(1.f);
    const auto repeat = draw(1.f);
    jalium_brush_destroy(brush);
    return first > 0 && second > first && repeat == second;
}

bool CheckGradientCacheGrowth(JaliumContext* context, JaliumRenderTarget* rt) {
    const JaliumGradientStop stops[] = {{0,1,0,0,1}, {1,0,0,1,1}};
    auto* linear = jalium_brush_create_linear_gradient(context, 0, 0, 16, 0, stops, 2, 0);
    auto* radial = jalium_brush_create_radial_gradient(context, 8, 2, 8, 2, 8, 2, stops, 2, 0);
    if (!linear || !radial) return false;
    auto draw = [&](int first, int last) -> int64_t {
        JaliumGpuStats stats{};
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return -1;
        for (int i = first; i < last; ++i) {
            // A scrolling brush encounters many distinct subpixel bounds.
            // All of these have the same integer extent and pixel storage.
            const float x = 2.f + (i + 1) / 8192.f;
            jalium_draw_fill_rectangle(rt, x, 0, 16, 4, linear);
            jalium_draw_fill_rectangle(rt, x, 4, 16, 4, radial);
        }
        if (jalium_render_target_end_draw(rt) != JALIUM_OK ||
            jalium_render_target_query_gpu_stats(rt, &stats) != JALIUM_OK) return -1;
        return stats.softwareCacheBytes;
    };
    const auto initial = draw(0, 0);
    const auto warm = draw(0, 512);
    const auto end = draw(512, 4096);
    jalium_brush_destroy(linear);
    jalium_brush_destroy(radial);
    std::printf("Gradient cache added bytes at 512 and 4096 positions: %lld, %lld\n",
        static_cast<long long>(warm - initial), static_cast<long long>(end - initial));
    return initial >= 0 && warm > initial && end == warm;
}

bool CheckCoverage(JaliumRenderTarget* rt, JaliumBrush* solid, JaliumBrush* gradient) {
    std::vector<uint8_t> pixels(width * height * 4);
    for (int i = 0; i < cases; ++i) {
        const float x = (i % 7 == 0 ? -4.f : 2.f) + (i % 8) * .125f;
        const float y = 1.f + (i / 8 % 8) * .125f;
        const float w = i % 5 == 0 ? 6.5f : 93.f + (i % 6) * .125f;
        const float h = i % 3 == 0 ? 3.25f : 39.f + (i % 5) * .125f;
        const float r = std::min(w, h) * .5f;
        const float stroke = i < 64 ? 0.f : (i < 128 ? .625f : 3.25f);
        const Corners outer{r, i % 3 ? r * .5f : 0.f, 1.25f, r * .25f};
        Corners inner = outer;
        for (auto& v : inner) v = std::max(0.f, v - stroke);
        const bool clipped = (i % 3) != 0;
        auto* paint = i % 3 == 2 ? gradient : solid;
        if (jalium_render_target_begin_draw(rt) != JALIUM_OK) return false;
        jalium_render_target_clear(rt, 0, 0, 0, 0);
        if (clipped) jalium_push_rounded_rect_clip(rt, 2, 1, 88, 38, 6, 6);
        if (stroke == 0) {
            jalium_fill_per_corner_rounded_rectangle(rt, x, y, w, h,
                outer[0], outer[1], outer[2], outer[3], paint);
        } else {
            jalium_draw_per_corner_rounded_rectangle(rt, x, y, w, h,
                outer[0], outer[1], outer[2], outer[3], paint, stroke);
        }
        if (clipped) jalium_pop_clip(rt);
        if (jalium_render_target_request_readback(rt) != JALIUM_OK ||
            jalium_render_target_end_draw(rt) != JALIUM_OK) return false;
        int32_t outW = 0, outH = 0;
        if (jalium_render_target_fetch_readback(rt, pixels.data(), width * 4, &outW, &outH)
            != JALIUM_OK || outW != width || outH != height) return false;

        for (int py = 0; py < height; ++py) for (int px = 0; px < width; ++px) {
            int hits = 0;
            if (!clipped || Inside(px + .5f - 2, py + .5f - 1, 88, 38, {6,6,6,6})) {
                for (int sy = 0; sy < 4; ++sy) for (int sx = 0; sx < 4; ++sx) {
                    const float lx = px + (sx + .5f) / 4 - x;
                    const float ly = py + (sy + .5f) / 4 - y;
                    if (Inside(lx, ly, w, h, outer) && !(stroke > 0 && w > 2*stroke &&
                        h > 2*stroke && Inside(lx-stroke, ly-stroke, w-2*stroke, h-2*stroke, inner))) ++hits;
                }
            }
            int actual = pixels[(py * width + px) * 4 + 3];
            int expected = (hits * 255 + 8) / 16;
            if (actual != expected) {
                std::fprintf(stderr, "case %d (%d,%d) alpha %d expected %d\n", i, px, py, actual, expected);
                return false;
            }
        }
    }
    return true;
}
}

int main() {
    if (!CheckFontSharing()) {
        std::fputs("FAIL Android font sharing and writable-file isolation\n", stderr);
        return 1;
    }
    if (!CheckGlyphAtlas()) {
        std::fputs("FAIL Android glyph atlas allocation and reset\n", stderr);
        return 1;
    }
    jalium_software_init();
    auto* context = jalium_context_create(JALIUM_BACKEND_SOFTWARE);
    if (!context) return 1;
    JaliumSurfaceDescriptor surface{};
    surface.kind = JALIUM_SURFACE_KIND_NATIVE_WINDOW;
    surface.handle0 = 1;
    auto* rt = jalium_render_target_create_for_surface(context, &surface, width, height);
    auto* solid = jalium_brush_create_solid(context, 0, 1, 0, 1);
    const JaliumGradientStop stops[] = {{0, 1, 0, 0, 1}, {1, 0, 0, 1, 1}};
    auto* gradient = jalium_brush_create_linear_gradient(context, 0, 0, width, 0, stops, 2, 0);
    if (!rt || !solid || !gradient) return 1;
    bool fullCache = CheckFullRasterCache();
    std::printf("Android software full raster cache=%s\n", fullCache ? "PASS" : "FAIL");
    bool recency = CheckScaledBitmapRecency();
    std::printf("Android software scaled bitmap recency=%s\n", recency ? "PASS" : "FAIL");
    bool presentRegion = CheckPresentRegion();
    bool pan = CheckBitmapPan(context, rt);
    bool crop = CheckBitmapCrop(context, rt);
    bool roundedGradient = CheckRoundedGradient(context, rt);
    bool layerCapture = CheckLayerDamage(context);
    bool damage = CheckDamage(), coverage = CheckCoverage(rt, solid, gradient);
    bool colors = CheckGradient(context, rt) && CheckMultiStopGradient(context, rt);
    bool bounds = CheckRasterBounds(context, rt);
    bool growth = CheckGradientCacheGrowth(context, rt);
    jalium_brush_destroy(gradient);
    jalium_brush_destroy(solid);
    jalium_render_target_destroy(rt);
    jalium_context_destroy(context);
    std::printf("Android software presentation region=%s\n", presentRegion ? "PASS" : "FAIL");
    std::printf("Android software damage=%s rounded mask (%d cases)=%s\n",
        damage ? "PASS" : "FAIL", cases, coverage ? "PASS" : "FAIL");
    std::printf("Android software gradient modes and hard stops=%s\n", colors ? "PASS" : "FAIL");
    std::printf("Android software gradient raster bounds=%s\n", bounds ? "PASS" : "FAIL");
    std::printf("Android software scrolling gradient cache=%s\n", growth ? "PASS" : "FAIL");
    std::printf("Android software bitmap pan=%s cropped scale=%s\n", pan ? "PASS" : "FAIL", crop ? "PASS" : "FAIL");
    std::printf("Android software rounded gradient=%s layer damage=%s\n",
        roundedGradient ? "PASS" : "FAIL", layerCapture ? "PASS" : "FAIL");
    return fullCache && recency && presentRegion && damage && coverage && colors && bounds && growth &&
        pan && crop && roundedGradient && layerCapture ? 0 : 1;
}
