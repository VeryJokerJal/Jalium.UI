#pragma once

#include "vulkan_impeller_engine.h"
#include "jalium_scanline_rasterizer.h"
#include <cmath>

namespace jalium {

inline void EmitVkCoverageRects(
    const std::vector<PixelRect>& rects,
    float r, float g, float b, float a,
    VkImpellerDrawBatch& batch)
{
    batch.vertices.reserve(batch.vertices.size() + rects.size() * 4);
    batch.indices.reserve(batch.indices.size() + rects.size() * 6);
    for (const auto& rect : rects) {
        float x0 = (float)rect.x;
        float y0 = (float)rect.y;
        float x1 = (float)(rect.x + rect.w);
        float y1 = (float)(rect.y + rect.h);
        // Apply per-rect analytic coverage to premultiplied brush color.
        float ra = r * rect.alpha;
        float ga = g * rect.alpha;
        float ba = b * rect.alpha;
        float aa = a * rect.alpha;
        uint32_t base = (uint32_t)batch.vertices.size();
        batch.vertices.push_back({ x0, y0, ra, ga, ba, aa });
        batch.vertices.push_back({ x1, y0, ra, ga, ba, aa });
        batch.vertices.push_back({ x1, y1, ra, ga, ba, aa });
        batch.vertices.push_back({ x0, y1, ra, ga, ba, aa });
        batch.indices.push_back(base);
        batch.indices.push_back(base + 1);
        batch.indices.push_back(base + 2);
        batch.indices.push_back(base);
        batch.indices.push_back(base + 2);
        batch.indices.push_back(base + 3);
    }
}

#ifdef __ANDROID__
// On Android, a separate MSAA stencil/cover pass for each small path can
// lose stationary filled icons during scrolling. Use the same mergeable
// coverage quads as analytic strokes. Bound both CPU work and upload size
// in device pixels so large artwork still takes the GPU path.
inline bool CanRasterizeVkIcon(const std::vector<Contour>& contours)
{
    constexpr size_t maxVertices = 512;
    constexpr float maxExtent = 128.0f;
    size_t remaining = maxVertices;
    float left = std::numeric_limits<float>::max(), top = left;
    float right = -left, bottom = -top;
    for (const auto& contour : contours) {
        const auto count = contour.VertexCount();
        if (count > remaining) return false;
        remaining -= count;
        for (uint32_t i = 0; i < count; ++i) {
            const float x = contour.X(i), y = contour.Y(i);
            if (!std::isfinite(x) || !std::isfinite(y)) return false;
            left = std::min(left, x);
            top = std::min(top, y);
            right = std::max(right, x);
            bottom = std::max(bottom, y);
            if (right - left > maxExtent || bottom - top > maxExtent) return false;
        }
    }
    return left < right && top < bottom;
}
#endif

inline bool BuildVkPathBatch(std::vector<Contour>&& contours, FillRule rule,
                             float r, float g, float b, float a,
                             VkImpellerDrawBatch& batch)
{
#ifdef __ANDROID__
    if (CanRasterizeVkIcon(contours)) {
        constexpr size_t maxCoverageRects = 2048;
        std::vector<PixelRect> rects;
        RasterizePathToRects(contours, rule, rects);
        if (!rects.empty() && rects.size() <= maxCoverageRects) {
            EmitVkCoverageRects(rects, r, g, b, a, batch);
            batch.pipelineType = 0;
            return true;
        }
    }
#endif
    return BuildVkStencilBatch(std::move(contours), rule, r, g, b, a, batch);
}

} // namespace jalium
