#pragma once

#include <vulkan/vulkan_core.h>
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace jalium::vulkan_android {

// Android WSI permits imageExtent to differ from currentExtent (the preferred
// compositor size). During a rotation that preference can still be the previous
// orientation. Use the latest SurfaceHolder dimensions for our upright viewport
// when supported, without overriding a zero extent or a driver's size limits.
inline bool SupportsSurfaceSize(const VkSurfaceCapabilitiesKHR& caps,
                                int32_t width, int32_t height) noexcept
{
    if (width <= 0 || height <= 0 || !caps.currentExtent.width || !caps.currentExtent.height ||
        !(caps.supportedTransforms & VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR)) return false;
    const auto w = static_cast<uint32_t>(width);
    const auto h = static_cast<uint32_t>(height);
    return w >= caps.minImageExtent.width && w <= caps.maxImageExtent.width &&
           h >= caps.minImageExtent.height && h <= caps.maxImageExtent.height;
}

// Some Android drivers serialize even vkGetFenceStatus with queued GPU work.
// Only learn a delay from actual blocking in that call. A driver that returns
// VK_NOT_READY immediately continues to be checked on every display tick.
class FencePacing {
public:
    bool ShouldDefer(uint64_t lastSubmitNs, uint64_t nowNs) noexcept
    {
        if (lastSubmitNs == 0 || nowNs < lastSubmitNs || nowNs - lastSubmitNs >= 250'000'000) {
            // A new interaction should never inherit a delay from an old burst.
            delayNs_ = 0;
        }
        return delayNs_ && nowNs - lastSubmitNs < delayNs_;
    }

    void ObserveQuery(VkResult status, uint64_t costNs) noexcept
    {
        if (status == VK_SUCCESS && costNs >= 4'000'000) {
            // Leave headroom for frame recording. Bound the delay even on a
            // driver stall, then decay it quickly as soon as queries are cheap.
            constexpr uint64_t maxDelayNs = 120'000'000;
            delayNs_ = std::min(maxDelayNs, delayNs_ + std::min(costNs, maxDelayNs * 2) * 7 / 8);
        } else {
            delayNs_ = delayNs_ > 6'000'000 ? delayNs_ * 3 / 4 : 0;
        }
    }

private:
    uint64_t delayNs_ = 0;
};

// The original glass shader uses sigma = radius/3 but truncates its 2D
// kernel to 12 texels. For larger radii match that truncated kernel's
// variance when using the existing separable Gaussian pipeline.
inline float GlassBlurRadius(float radius) noexcept
{
    if (!(radius > 0.5f) || !std::isfinite(radius)) return 0;
    if (radius <= 12) return radius;
    const float scale = -4.5f / (radius * radius);
    float sum = 1.0f, moment = 0;
    for (int i = 1; i <= 12; ++i) {
        const float weight = 2 * std::exp(scale * i * i);
        sum += weight;
        moment += i * i * weight;
    }
    return std::max(12.0f, 3 * std::sqrt(moment / sum));
}

inline bool UseHalfSizeGlass(float radius) noexcept { return radius >= 8; }

inline float HalfSizeGlassRadius(float radius) noexcept
{
    // The 2:1 box filter and bilinear reconstruction already contribute
    // about one source pixel of variance. The blur shader uses sigma = R/3.
    return 0.5f * std::sqrt(std::max(0.0f, radius * radius - 9.0f));
}

// Select a capture of the visible quad. The shader expands it
// by 32 px for its shadow, then displaces taps for refraction and dispersion.
// Include the Gaussian apron plus one bilinear texel on both axes.
inline VkRect2D GlassCaptureRect(VkExtent2D extent, VkRect2D scissor,
                                 float x, float y, float width, float height,
                                 float refraction, float dispersion, float radius) noexcept
{
    const VkRect2D full { {}, extent };
    if (!scissor.extent.width || !scissor.extent.height) return {};
    if (!(width > 0 && height > 0) || !std::isfinite(x + width) || !std::isfinite(y + height) ||
        !std::isfinite(radius) || radius < 0) return full;
    constexpr float ring = 32.0f;
    const float sx = static_cast<float>(scissor.offset.x);
    const float sy = static_cast<float>(scissor.offset.y);
    const float left = std::max(sx, x - ring);
    const float top = std::max(sy, y - ring);
    const float right = std::min(sx + scissor.extent.width, x + width + ring);
    const float bottom = std::min(sy + scissor.extent.height, y + height + ring);
    if (right <= left || bottom <= top) return {};

    // dispersionIntensity scales with (x * y) / (halfWidth * halfHeight).
    const float maxFactor = (1 + 2 * ring / width) * (1 + 2 * ring / height);
    const float pad = std::ceil(std::abs(refraction) * (1 + std::abs(dispersion) * maxFactor))
                    + std::ceil(radius) + 2;
    if (!std::isfinite(pad)) return full;
    auto edge = [](float pos, uint32_t limit) {
        return static_cast<int32_t>(std::clamp(pos, 0.0f, static_cast<float>(limit)));
    };
    // The clip can move independently of the panel. Keep downsampled texel
    // centres on the same grid across frames and partial repaints.
    const float grid = UseHalfSizeGlass(radius) ? 2.0f : 1.0f;
    const int32_t x0 = edge(grid * std::floor((left - pad) / grid), extent.width);
    const int32_t y0 = edge(grid * std::floor((top - pad) / grid), extent.height);
    const int32_t x1 = edge(grid * std::ceil((right + pad) / grid), extent.width);
    const int32_t y1 = edge(grid * std::ceil((bottom + pad) / grid), extent.height);
    return { { x0, y0 }, { static_cast<uint32_t>(x1 - x0), static_cast<uint32_t>(y1 - y0) } };
}

// Only used for a plain opaque, axis-aligned quad on a single-sample target.
// ClearAttachments ignores the dynamic scissor. Bound the clear explicitly to
// the intersection of the command, the damaged region and the render area.
inline bool TryClearRect(float x, float y, float w, float h, const VkRect2D& clip,
                         VkClearRect& clear) noexcept
{
    if (!(w > 0 && h > 0) || !std::isfinite(x) || !std::isfinite(y) ||
        !std::isfinite(x + w) || !std::isfinite(y + h)) return false;

    // Rasterization includes centers on the top/left edges only. Leave
    // ambiguous subpixel edges near a sample center on the shader path.
    auto edge = [](float value, int32_t offset, uint32_t extent) -> int32_t {
        const float bounded = std::clamp(value, static_cast<float>(offset),
                                         static_cast<float>(offset + extent));
        const float distance = std::abs((bounded - std::floor(bounded)) - 0.5f);
        if (distance > 0 && distance < 0.04f) return -1;
        return static_cast<int32_t>(std::ceil(bounded - 0.5f));
    };
    const int32_t left = edge(x, clip.offset.x, clip.extent.width);
    const int32_t top = edge(y, clip.offset.y, clip.extent.height);
    const int32_t right = edge(x + w, clip.offset.x, clip.extent.width);
    const int32_t bottom = edge(y + h, clip.offset.y, clip.extent.height);
    if (left < 0 || top < 0 || right <= left || bottom <= top) return false;
    const uint32_t width = static_cast<uint32_t>(right - left);
    const uint32_t height = static_cast<uint32_t>(bottom - top);
    // Small primitives already fit the normal pipeline well.
    if (static_cast<uint64_t>(width) * height < 8192) return false;
    clear = { { { left, top }, { width, height } }, 0, 1 };
    return true;
}

} // namespace jalium::vulkan_android
