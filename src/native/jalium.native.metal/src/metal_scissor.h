#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>

namespace jalium {

struct MetalScissorPixels {
    std::size_t x, y, width, height;

    constexpr bool Empty() const noexcept { return width == 0 || height == 0; }
    constexpr std::size_t Right() const noexcept { return x + width; }
    constexpr std::size_t Bottom() const noexcept { return y + height; }

    constexpr bool Intersects(double left, double top, double right, double bottom) const noexcept
    {
        return width > 0 && height > 0 && left < right && top < bottom &&
            left < static_cast<double>(x) + width && right > static_cast<double>(x) &&
            top < static_cast<double>(y) + height && bottom > static_cast<double>(y);
    }

    constexpr MetalScissorPixels Intersection(MetalScissorPixels other) const noexcept
    {
        const auto left = std::max(x, other.x);
        const auto top = std::max(y, other.y);
        const auto right = std::min(Right(), other.Right());
        const auto bottom = std::min(Bottom(), other.Bottom());
        return left < right && top < bottom
            ? MetalScissorPixels{left, top, right - left, bottom - top} : MetalScissorPixels{};
    }

    constexpr void Include(MetalScissorPixels other) noexcept
    {
        if (other.Empty()) return;
        if (Empty()) {
            *this = other;
            return;
        }
        const auto left = std::min(x, other.x);
        const auto top = std::min(y, other.y);
        *this = {left, top, std::max(Right(), other.Right()) - left,
            std::max(Bottom(), other.Bottom()) - top};
    }

    constexpr std::array<MetalScissorPixels, 4> Excluding(MetalScissorPixels other) const noexcept
    {
        const auto overlap = Intersection(other);
        if (overlap.Empty()) return {*this, {}, {}, {}};
        return {{{x, y, width, overlap.y - y},
            {x, overlap.Bottom(), width, Bottom() - overlap.Bottom()},
            {x, overlap.y, overlap.x - x, overlap.height},
            {overlap.Right(), overlap.y, Right() - overlap.Right(), overlap.height}}};
    }
};

struct MetalScissorBounds {
    float left, top, right, bottom;

    static constexpr MetalScissorBounds Unbounded()
    {
        constexpr float infinity = std::numeric_limits<float>::infinity();
        return {-infinity, -infinity, infinity, infinity};
    }

    static constexpr MetalScissorBounds EmptyUnion()
    {
        constexpr float infinity = std::numeric_limits<float>::infinity();
        return {infinity, infinity, -infinity, -infinity};
    }

    static constexpr MetalScissorBounds FromRect(float x, float y, float width, float height)
    {
        return {x, y, x + width, y + height};
    }

    void Include(MetalScissorBounds bounds)
    {
        left = std::min(left, bounds.left);
        top = std::min(top, bounds.top);
        right = std::max(right, bounds.right);
        bottom = std::max(bottom, bounds.bottom);
    }

    void Intersect(MetalScissorBounds bounds)
    {
        left = std::max(left, bounds.left);
        top = std::max(top, bounds.top);
        right = std::min(right, bounds.right);
        bottom = std::min(bottom, bounds.bottom);
    }

    MetalScissorPixels RoundOut(std::uint32_t viewportWidth, std::uint32_t viewportHeight) const
    {
        const float width = static_cast<float>(viewportWidth);
        const float height = static_cast<float>(viewportHeight);
        const float x0 = std::clamp(left, 0.0f, width);
        const float y0 = std::clamp(top, 0.0f, height);
        const float x1 = std::clamp(right, x0, width);
        const float y1 = std::clamp(bottom, y0, height);
        const auto x = static_cast<std::size_t>(std::floor(x0));
        const auto y = static_cast<std::size_t>(std::floor(y0));
        // Round the two edges separately so fractional origins do not drop a pixel.
        return {x, y,
            x1 > x0 ? static_cast<std::size_t>(std::ceil(x1)) - x : 0,
            y1 > y0 ? static_cast<std::size_t>(std::ceil(y1)) - y : 0};
    }
};

} // namespace jalium
