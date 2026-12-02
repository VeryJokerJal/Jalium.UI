#pragma once

#include "metal_scissor.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <optional>

namespace jalium {

struct TextRasterOrigin {
    double x;
    double y;
};

inline constexpr int kTextRasterVerticalPhases = 8;
inline constexpr std::size_t kMaxTextRasterScratchBytes = 1024u * 1024u;

// ScrollViewer normally changes the draw coordinates without changing the
// transform. Combine them in device space before checking the pixel phase.
inline TextRasterOrigin GetTextRasterOrigin(const float* matrix, double x, double y)
{
    TextRasterOrigin origin{matrix[0] * x + matrix[2] * y + matrix[4],
        matrix[1] * x + matrix[3] * y + matrix[5]};
    // Trackpad scrolling can move every text run to a new subpixel Y each
    // frame. Use the same eight device-pixel phases in the cache
    // key and the rasterizer, bounding vertical displacement to 1/16 pixel.
    // Preserve horizontal positions and rotated, sheared, or mirrored origins.
    if (matrix[1] == 0 && matrix[2] == 0 && matrix[0] > 0 && matrix[3] > 0 &&
        std::abs(origin.y) < 1e7) {
        constexpr double phases = kTextRasterVerticalPhases;
        origin.y = std::floor(origin.y * phases + 0.5) / phases;
    }
    return origin;
}

struct TextRasterPlacement {
    std::array<double, 6> cacheTransform;
    float offsetX = 0;
    float offsetY = 0;
};

struct TextRasterViewportClip {
    bool left = false;
    bool top = false;
    bool right = false;
    bool bottom = false;

    bool AllowsTranslation(float dx, float dy) const
    {
        // A cropped edge can move farther offscreen without exposing missing ink.
        return (!left || dx <= 0) && (!top || dy <= 0) &&
            (!right || dx >= 0) && (!bottom || dy >= 0);
    }
};

inline TextRasterViewportClip GetTextRasterViewportClip(float x, float y,
    uint32_t width, uint32_t height, uint32_t viewportWidth, uint32_t viewportHeight)
{
    // A whole raster may extend beyond the viewport. Cropping lands on
    // the boundary itself, which we conservatively treat as a cut edge.
    return {x == 0, y == 0, double(x) + width == viewportWidth, double(y) + height == viewportHeight};
}

struct TextRasterBounds {
    double left, top, right, bottom;

    double Width() const { return right - left; }
    double Height() const { return bottom - top; }
};

inline std::optional<TextRasterBounds> GetTextRasterBounds(double left, double top,
    double right, double bottom, float clipX, float clipY, float clipWidth, float clipHeight,
    const MetalScissorPixels* visibilityClip)
{
    if (!std::isfinite(left) || !std::isfinite(top) ||
        !std::isfinite(right) || !std::isfinite(bottom))
        return std::nullopt;

    // Keep device-pixel padding for antialiasing, overhang and hinted bounds.
    constexpr double padding = 2;
    constexpr double maxDimension = 32768;
    const TextRasterBounds whole{std::floor(left - padding), std::floor(top - padding),
        std::ceil(right + padding), std::ceil(bottom + padding)};
    const TextRasterBounds clipped{std::max(whole.left, double(clipX)),
        std::max(whole.top, double(clipY)), std::min(whole.right, double(clipX + clipWidth)),
        std::min(whole.bottom, double(clipY + clipHeight))};
    if (!(clipped.Width() > 0) || !(clipped.Height() > 0) ||
        clipped.Width() > maxDimension || clipped.Height() > maxDimension ||
        (visibilityClip && !visibilityClip->Intersects(
            clipped.left, clipped.top, clipped.right, clipped.bottom)))
        return std::nullopt;

    // The renderer clips again when it samples the raster. Keep a whole
    // label when it fits the reusable pixel buffer so it can scroll in and
    // out without repeated Core Text drawing and texture uploads.
    if (visibilityClip && whole.Width() <= std::min(double(clipWidth), maxDimension) &&
        whole.Height() <= std::min(double(clipHeight), maxDimension) &&
        whole.Width() * whole.Height() * 4 <= kMaxTextRasterScratchBytes)
        return whole;
    return clipped;
}

inline TextRasterPlacement GetTextRasterPlacement(const float* matrix, float x, float y)
{
    const auto origin = GetTextRasterOrigin(matrix, x, y);
    TextRasterPlacement placement{{matrix[0], matrix[1], matrix[2], matrix[3], origin.x, origin.y}};
    // Raster coverage is invariant under integral device-pixel translation.
    // Keep the rasterizer's fractional phase and apply only whole pixels when drawing.
    if (std::isfinite(origin.x) && std::isfinite(origin.y) &&
        std::abs(origin.x) < 1e7 && std::abs(origin.y) < 1e7) {
        placement.offsetX = static_cast<float>(std::floor(origin.x));
        placement.offsetY = static_cast<float>(std::floor(origin.y));
        placement.cacheTransform[4] -= placement.offsetX;
        placement.cacheTransform[5] -= placement.offsetY;
    }
    return placement;
}

}
