#include "jalium_api.h"
#include "../src/metal_text_raster_origin.h"
#import <AppKit/AppKit.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace {
constexpr int W = 384, H = 160;
constexpr char16_t Text[] = u"Scroll A\u0301 \u4e2d\u6587 \U0001f642";
constexpr uint32_t Length = sizeof(Text) / sizeof(char16_t) - 1;
void Check(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

void TestRasterBoundsForViewportEdges() {
    using jalium::GetTextRasterBounds;
    using jalium::GetTextRasterViewportClip;
    const jalium::MetalScissorPixels visible{0, 0, 1920, 1080};
    const auto label = GetTextRasterBounds(-15, -3, 105, 20, 0, 0, 1920, 1080, &visible);
    Check(label && label->left == -17 && label->top == -5 &&
        label->Width() == 124 && label->Height() == 27, "Keep enough ink for the complete label");
    Check(GetTextRasterViewportClip(-17, -5, 124, 27, 1920, 1080).AllowsTranslation(50, 36),
        "Whole label can move back into the viewport");

    const auto cropped = GetTextRasterBounds(-80, -20, 1600, 360, 0, 0, 1920, 1080, &visible);
    Check(cropped && cropped->left == 0 && cropped->top == 0 &&
        cropped->Width() == 1602 && cropped->Height() == 362, "Keep large rasters within the viewport");
    const auto nearEdges = GetTextRasterViewportClip(0, 0, 1602, 362, 1920, 1080);
    Check(nearEdges.AllowsTranslation(-10, -20) && !nearEdges.AllowsTranslation(-10, 2) &&
        !nearEdges.AllowsTranslation(1, -20), "Reuse cropped top and left edges only outward");
    const auto farEdges = GetTextRasterViewportClip(318, 718, 1602, 362, 1920, 1080);
    Check(farEdges.AllowsTranslation(10, 20) && !farEdges.AllowsTranslation(10, -2) &&
        !farEdges.AllowsTranslation(-1, 20), "Reuse cropped bottom and right edges only outward");

    const auto bitmap = GetTextRasterBounds(-15, -3, 105, 20, 0, 0, 1920, 1080, nullptr);
    Check(bitmap && bitmap->left == 0 && bitmap->top == 0, "Direct bitmap rasterization honors its clip");
    const jalium::MetalScissorPixels disjoint{1800, 1010, 50, 50};
    Check(!GetTextRasterBounds(-15, -3, 105, 20, 0, 0, 1920, 1080, &disjoint),
        "Fully clipped text skips rasterization");
    Check(!GetTextRasterBounds(12, -60, 90, -10, 0, 0, 1920, 1080, &visible),
        "Offscreen text skips rasterization");
}

struct Surface {
    JaliumContext* context = jalium_context_create(JALIUM_BACKEND_METAL);
    NSView* view = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, W, H)];
    JaliumRenderTarget* target = nullptr;
    JaliumTextFormat* font = nullptr;
    JaliumBrush* brush = nullptr;
    JaliumTextParagraph* paragraph = nullptr;
    int scale;
    bool moveDrawOrigin;

    Surface(int dpi, JaliumRenderingEngine engine, bool offsetDrawOrigin)
        : scale(dpi), moveDrawOrigin(offsetDrawOrigin) {
        Check(context != nullptr, "Metal context");
        JaliumSurfaceDescriptor descriptor{};
        descriptor.platform = JALIUM_PLATFORM_MACOS;
        descriptor.kind = JALIUM_SURFACE_KIND_COMPOSITION_TARGET;
        descriptor.handle0 = reinterpret_cast<intptr_t>((__bridge void*)view);
        target = jalium_render_target_create_for_composition_surface(context, &descriptor, W * scale, H * scale);
        Check(target != nullptr, "Text scroll surface");
        jalium_render_target_set_dpi(target, 96 * scale, 96 * scale);
        Check(jalium_render_target_set_engine(target, engine) == JALIUM_OK, "Text scroll engine");
        font = jalium_text_format_create(context, reinterpret_cast<const wchar_t*>(u"Georgia"), 22, 400, 0);
        brush = jalium_brush_create_solid(context, .15f, .35f, .8f, .8f);
        Check(font && brush, "Text resources");
        RecreateParagraph();
    }
    ~Surface() {
        jalium_text_paragraph_destroy(paragraph);
        jalium_brush_destroy(brush);
        jalium_text_format_destroy(font);
        jalium_render_target_destroy(target);
        jalium_context_destroy(context);
    }
    void RecreateParagraph() {
        JaliumTextSpan span{font, 0, Length, .15f, .35f, .8f, .8f};
        auto* replacement = jalium_text_paragraph_create(font, reinterpret_cast<const uint16_t*>(Text), Length,
            &span, 1, 310, 0, 0, 0);
        Check(replacement != nullptr, "Text paragraph");
        if (paragraph) jalium_text_paragraph_destroy(paragraph);
        paragraph = replacement;
    }
    void SetTextColor(float r, float g, float b, float a) {
        auto* replacement = jalium_brush_create_solid(context, r, g, b, a);
        Check(replacement != nullptr, "Create replacement text color");
        jalium_brush_destroy(brush);
        brush = replacement;
    }
    JaliumGpuStats CacheStats() {
        JaliumGpuStats stats{};
        Check(jalium_render_target_query_gpu_stats(target, &stats) == JALIUM_OK, "Text cache stats");
        return stats;
    }
    int CacheEntries() { return CacheStats().glyphSlotsUsed; }
    std::vector<uint8_t> Capture(float x, float y, bool retained, bool cold = false,
        float m11 = 1, float m12 = 0, float m21 = 0, float m22 = 1,
        const std::array<float, 4>* clip = nullptr) {
        if (cold) Check(jalium_render_target_reclaim_idle_resources(target) == JALIUM_OK, "Drop reference cache");
        Check(jalium_render_target_request_readback(target) == JALIUM_OK, "Request text readback");
        Check(jalium_render_target_begin_draw(target) == JALIUM_OK, "Begin text frame");
        jalium_render_target_clear(target, 0, 0, 0, 0);
        if (clip) jalium_push_clip(target, (*clip)[0], (*clip)[1], (*clip)[2], (*clip)[3]);
        const float matrix[]{m11, m12, m21, m22, moveDrawOrigin ? 0.0f : x, moveDrawOrigin ? 0.0f : y};
        jalium_push_transform(target, matrix);
        const float drawX = moveDrawOrigin ? 12 + x : 12.0f;
        const float drawY = moveDrawOrigin ? 18 + y : 18.0f;
        // Paragraph rendering requires an active encoder, established by Clear.
        if (retained) Check(jalium_render_target_draw_paragraph_line(target, paragraph, 0, drawX, drawY, .7f)
            == JALIUM_OK, "Draw paragraph");
        else jalium_draw_text(target, reinterpret_cast<const wchar_t*>(Text), Length, font, drawX, drawY, 310, 60, brush);
        jalium_pop_transform(target);
        if (clip) jalium_pop_clip(target);
        Check(jalium_render_target_end_draw(target) == JALIUM_OK, "End text frame");
        int32_t width = 0, height = 0;
        std::vector<uint8_t> pixels(W * H * scale * scale * 4);
        Check(jalium_render_target_fetch_readback(target, pixels.data(), W * scale * 4, &width, &height)
            == JALIUM_OK && width == W * scale && height == H * scale, "Text readback");
        return pixels;
    }
    double DrawScrollFrame(int frame, bool fractional) {
        static const auto labels = [] {
            std::array<std::u16string, 16> result;
            for (std::size_t i = 0; i < result.size(); ++i) {
                result[i] = u"Resource ";
                const auto digits = std::to_string(101 + i);
                result[i].append(digits.begin(), digits.end());
                result[i] += u" \u4e2d\u6587";
            }
            return result;
        }();
        auto acquired = jalium_render_target_begin_draw(target);
        for (int retry = 0; acquired == JALIUM_ERROR_INVALID_STATE && retry < 500; ++retry) {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
            acquired = jalium_render_target_begin_draw(target);
        }
        Check(acquired == JALIUM_OK, "Acquire benchmark frame");
        const auto start = std::chrono::steady_clock::now();
        jalium_render_target_clear(target, 0, 0, 0, 0);
        if (fractional) {
            constexpr float rowHeight = 20;
            const float delta = std::fmod(frame * 0.370031f, rowHeight);
            jalium_push_clip(target, 6, 8, W - 12, H - 16);
            for (std::size_t i = 0; i < labels.size(); ++i) {
                const auto& label = labels[i];
                const float x = 12.213f + (i / 8) * 188;
                const float y = 8.213f + (i % 8) * rowHeight - delta;
                jalium_draw_text(target, reinterpret_cast<const wchar_t*>(label.data()),
                    static_cast<uint32_t>(label.size()), font, x, y, 178, 32, brush);
            }
            jalium_pop_clip(target);
        } else {
            for (int label = 0; label < 16; ++label) {
                const float x = 12.375f + frame % 19;
                const float y = 18.625f + label * 5 + frame / 19;
                jalium_draw_text(target, reinterpret_cast<const wchar_t*>(Text), Length, font, x, y, 310, 60, brush);
            }
        }
        Check(jalium_render_target_end_draw(target) == JALIUM_OK, "End benchmark frame");
        return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
    }
};

void EqualPixels(const std::vector<uint8_t>& actual, const std::vector<uint8_t>& expected) {
    Check(actual.size() == expected.size(), "Text comparison size");
    int maximum = 0;
    for (size_t i = 0; i < actual.size(); ++i)
        maximum = std::max(maximum, std::abs(int(actual[i]) - expected[i]));
    if (maximum > 1) std::fprintf(stderr, "Scrolled text pixel delta: %d\n", maximum);
    Check(maximum <= 1, "Scrolled text differs from cold rasterization");
}

void TestScroll(int dpi, JaliumRenderingEngine engine, bool retained, bool moveDrawOrigin) {
    Surface cached(dpi, engine, moveDrawOrigin), reference(dpi, engine, moveDrawOrigin);
    cached.Capture(.375f, .625f, retained);
    const int initial = cached.CacheEntries();
    const auto completeBytes = cached.CacheStats().glyphBytes;
    Check(initial == 1, "Initial text cache entry");
    for (int i = 1; i <= 20; ++i) {
        const float x = .375f + float(i) / dpi, y = .625f + float(i * 2) / dpi;
        EqualPixels(cached.Capture(x, y, retained), reference.Capture(x, y, retained, true));
    }
    std::printf("text_scroll engine=%d dpi=%d paragraph=%d draw_origin=%d integer_entries=%d\n",
        engine, dpi, retained, moveDrawOrigin, cached.CacheEntries());
    Check(cached.CacheEntries() == initial, "Integer scrolling must reuse the text raster");
    EqualPixels(cached.Capture(5.625f, 8.375f, retained), reference.Capture(5.625f, 8.375f, retained, true));
    Check(cached.CacheEntries() == initial + 1, "A different pixel phase needs a separate raster");
    // Reusing a whole raster outside the viewport must preserve exact clipping.
    for (auto position : {std::array<float, 2>{-41.625f, -24.375f}, {280.375f, 124.625f}, {3.375f, 7.625f}})
        EqualPixels(cached.Capture(position[0], position[1], retained),
            reference.Capture(position[0], position[1], retained, true));

    // The first draw at a window edge should cache the same glyphs as
    // a draw wholly within the viewport.
    Surface clipped(dpi, engine, moveDrawOrigin);
    EqualPixels(clipped.Capture(-41.625f, -24.375f, retained),
        reference.Capture(-41.625f, -24.375f, retained, true));
    Check(clipped.CacheStats().glyphBytes == completeBytes, "A small label needs a whole raster at an edge");
    EqualPixels(clipped.Capture(.375f, .625f, retained), reference.Capture(.375f, .625f, retained, true));
    EqualPixels(clipped.Capture(9.375f, 11.625f, retained), reference.Capture(9.375f, 11.625f, retained, true));
    Check(clipped.CacheEntries() == 1 && clipped.CacheStats().glyphBytes == completeBytes,
        "Scrolling a small label inwards must preserve one whole raster");

    // A label first visible at one edge can scroll on both axes.
    clipped.Capture(-41.625f, .625f, retained, true);
    Check(clipped.CacheEntries() == 1, "Cache the left-clipped raster");
    EqualPixels(clipped.Capture(-41.625f, 12.625f, retained),
        reference.Capture(-41.625f, 12.625f, retained, true));
    EqualPixels(clipped.Capture(.375f, 12.625f, retained),
        reference.Capture(.375f, 12.625f, retained, true));

    clipped.Capture(.375f, -24.375f, retained, true);
    Check(clipped.CacheEntries() == 1, "Cache the top-clipped raster");
    EqualPixels(clipped.Capture(12.375f, -24.375f, retained),
        reference.Capture(12.375f, -24.375f, retained, true));
    EqualPixels(clipped.Capture(12.375f, .625f, retained),
        reference.Capture(12.375f, .625f, retained, true));

    // Rotation/shear and their fractional device origin remain part of the key.
    EqualPixels(cached.Capture(30.375f, 6.625f, retained, false, .94f, .12f, -.08f, 1.02f),
        reference.Capture(30.375f, 6.625f, retained, true, .94f, .12f, -.08f, 1.02f));
    EqualPixels(cached.Capture(43.375f, 14.625f, retained, false, .94f, .12f, -.08f, 1.02f),
        reference.Capture(43.375f, 14.625f, retained, true, .94f, .12f, -.08f, 1.02f));
}

void TestFractionalLayoutReuse(int dpi, bool moveDrawOrigin) {
    Surface cached(dpi, JALIUM_ENGINE_IMPELLER, moveDrawOrigin);
    Surface reference(dpi, JALIUM_ENGINE_IMPELLER, moveDrawOrigin);
    for (int i = 0; i < 8; ++i) {
        const float x = .125f + i * .137f;
        const float y = .25f + i * .213f;
        // Bump the format revision so the reference also redoes Core Text
        // layout when it rasterizes this pixel phase.
        jalium_text_format_set_alignment(reference.font, 0);
        EqualPixels(cached.Capture(x, y, false), reference.Capture(x, y, false, true));
    }

    const auto before = cached.Capture(.625f, .375f, false);
    cached.SetTextColor(.85f, .2f, .1f, .65f);
    reference.SetTextColor(.85f, .2f, .1f, .65f);
    const auto recolored = cached.Capture(.625f, .375f, false);
    Check(recolored != before, "Changed text color must reach the raster");
    EqualPixels(recolored, reference.Capture(.625f, .375f, false, true));

    jalium_text_format_set_alignment(cached.font, 2);
    jalium_text_format_set_alignment(reference.font, 2);
    const auto centered = cached.Capture(.625f, .375f, false);
    Check(centered != recolored, "Format revision must invalidate the layout");
    EqualPixels(centered, reference.Capture(.625f, .375f, false, true));
}

void TestFractionalVerticalPhases(int dpi, bool retained, bool moveDrawOrigin) {
    Surface cached(dpi, JALIUM_ENGINE_IMPELLER, moveDrawOrigin);
    Surface reference(dpi, JALIUM_ENGINE_IMPELLER, moveDrawOrigin);
    // Both sides of a phase center should produce the same pixels and reuse
    // the same raster. Vary the whole-pixel offset as the line scrolls.
    for (int phase = 0; phase < 8; ++phase) {
        const float y = 7 + (phase * 3.0f + phase / 8.0f) / dpi;
        const auto expected = reference.Capture(.375f, y, retained, true);
        for (float delta : {-1.0f / 32, 1.0f / 32})
            EqualPixels(cached.Capture(.375f, y + delta / dpi, retained), expected);
    }
    Check(cached.CacheEntries() == 8, "Fractional vertical scrolling must reuse eight raster phases");
}

void TestFractionalMixedRasterReuse(int dpi) {
    Surface cached(dpi, JALIUM_ENGINE_IMPELLER, true);
    Surface reference(dpi, JALIUM_ENGINE_IMPELLER, true);
    for (int i = 0; i < 8; ++i) {
        const float x = .125f + i * .137f;
        const float y = .25f - i * .213f;
        const float paragraphX = (i % 2 == 0 ? -32.0f : 9.0f) + x;
        EqualPixels(cached.Capture(x, y, false, i == 4),
            reference.Capture(x, y, false, true));
        // Recompute the reference line bounds for each phase. The clipped
        // and unclipped draws also exercise different staging buffer sizes.
        reference.RecreateParagraph();
        EqualPixels(cached.Capture(paragraphX, y, true),
            reference.Capture(paragraphX, y, true, true));
    }
}

void TestScissorCullsTextBeforeRasterizing(int dpi, JaliumRenderingEngine engine, bool retained) {
    Surface cached(dpi, engine, true), reference(dpi, engine, true);
    const std::array<float, 4> disjoint{W - 12, H - 12, 8, 8};
    const std::array<float, 4> partial{12, 18, 36, 60};
    const auto invisible = cached.Capture(.375f, .625f, retained, true, 1, 0, 0, 1, &disjoint);
    Check(std::all_of(invisible.begin(), invisible.end(), [](uint8_t v) { return v == 0; }),
        "Disjoint text should paint nothing");
    Check(cached.CacheEntries() == 0, "Disjoint text should not create a raster");

    const auto visible = cached.Capture(.375f, .625f, retained, false, 1, 0, 0, 1, &partial);
    Check(std::any_of(visible.begin(), visible.end(), [](uint8_t v) { return v != 0; }),
        "A partially visible label should paint");
    Check(cached.CacheEntries() == 1, "A partially visible label should cache its raster");
    EqualPixels(cached.Capture(.375f, .625f, retained),
        reference.Capture(.375f, .625f, retained, true));
    EqualPixels(cached.Capture(.375f, .625f, retained, false, 1, 0, 0, 1, &disjoint), invisible);
}
}

int main(int argc, char** argv) { @autoreleasepool {
    [NSApplication sharedApplication];
    try {
        const std::string_view option = argc == 2 ? argv[1] : "";
        if (option == "--benchmark" || option == "--fractional-benchmark") {
            const bool fractional = option == "--fractional-benchmark";
            Surface surface(fractional ? 2 : 1, JALIUM_ENGINE_IMPELLER, true);
            std::vector<double> times;
            const int frames = fractional ? 245 : 105;
            for (int frame = 0; frame < frames; ++frame) {
                const double time = surface.DrawScrollFrame(frame, fractional);
                if (frame >= 5) times.push_back(time);
            }
            std::sort(times.begin(), times.end());
            std::printf("%s frames=%zu labels_per_frame=16 p50_ms=%.3f p95_ms=%.3f max_ms=%.3f entries=%d\n",
                fractional ? "fractional_text_scroll_benchmark" : "text_scroll_benchmark",
                times.size(), times[times.size()/2], times[size_t(std::ceil(times.size()*.95))-1], times.back(), surface.CacheEntries());
            return 0;
        }
        TestRasterBoundsForViewportEdges();
        for (auto engine : {JALIUM_ENGINE_IMPELLER, JALIUM_ENGINE_VELLO})
            for (int dpi : {1, 2}) for (bool paragraph : {false, true})
            {
                for (bool moveDrawOrigin : {false, true}) TestScroll(dpi, engine, paragraph, moveDrawOrigin);
                TestScissorCullsTextBeforeRasterizing(dpi, engine, paragraph);
            }
        for (int dpi : {1, 2})
            for (bool moveDrawOrigin : {false, true}) TestFractionalLayoutReuse(dpi, moveDrawOrigin);
        for (bool retained : {false, true})
            for (bool moveDrawOrigin : {false, true}) TestFractionalVerticalPhases(2, retained, moveDrawOrigin);
        for (int dpi : {1, 2}) TestFractionalMixedRasterReuse(dpi);
        std::puts("PASS: scroll cache reuse and cold-raster pixel parity");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "FAIL: %s\n", error.what());
        return 1;
    }
} }
