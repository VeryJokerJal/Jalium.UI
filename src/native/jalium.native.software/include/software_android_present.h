#pragma once

#include <android/native_window.h>
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>

namespace jalium {

// A large partial update can make Surface::lock copy the parts of the old
// front buffer missing from the next window buffer. Our software framebuffer
// already holds the complete image. For at least 2/3 coverage, submitting it
// all instead increases the application's copy size by at most 50%.
// Only presentation changes. The renderer keeps the original damage clip.
inline ARect AndroidPresentRegion(ARect damage, int32_t width, int32_t height) noexcept
{
    if (damage.left < 0 || damage.top < 0 ||
        damage.right > width || damage.bottom > height ||
        damage.right <= damage.left || damage.bottom <= damage.top)
        return damage;

    const int64_t pixels = static_cast<int64_t>(width) * height;
    const int64_t changed = static_cast<int64_t>(damage.right - damage.left) *
                            (damage.bottom - damage.top);
    return changed >= pixels - pixels / 3 ? ARect{0, 0, width, height} : damage;
}

// ANativeWindow_lock may expand damage and return a different buffer layout
// after a surface change. Check the actual format before computing byte offsets.
inline bool CopyAndroidSoftwareDamage(const ANativeWindow_Buffer& dst, const ARect& damage,
    const uint8_t* bgra, size_t bytes, int32_t width, int32_t height)
{
    if (!dst.bits || dst.width <= 0 || dst.height <= 0 || dst.stride < dst.width ||
        !bgra || width <= 0 || height <= 0 ||
        static_cast<uint64_t>(width) * height > bytes / 4) return false;

    const bool rgb565 = dst.format == WINDOW_FORMAT_RGB_565;
    if (!rgb565 && dst.format != WINDOW_FORMAT_RGBA_8888 &&
        dst.format != WINDOW_FORMAT_RGBX_8888) return false;
    const size_t pixelBytes = rgb565 ? 2u : 4u;
    if (static_cast<uint64_t>(dst.stride) * dst.height >
        std::numeric_limits<size_t>::max() / pixelBytes) return false;

    const int32_t copyWidth = std::min(width, dst.width);
    const int32_t copyHeight = std::min(height, dst.height);
    const int32_t left = std::clamp(damage.left, 0, copyWidth);
    const int32_t right = std::clamp(damage.right, left, copyWidth);
    const int32_t top = std::clamp(damage.top, 0, copyHeight);
    const int32_t bottom = std::clamp(damage.bottom, top, copyHeight);

    for (int32_t y = top; y < bottom; ++y) {
        const uint8_t* src = bgra + (static_cast<size_t>(y) * width + left) * 4;
        auto* out = static_cast<uint8_t*>(dst.bits) +
            (static_cast<size_t>(y) * dst.stride + left) * pixelBytes;
        if (rgb565) {
            for (int32_t x = left; x < right; ++x, src += 4, out += 2) {
                const uint16_t value = static_cast<uint16_t>(
                    (src[2] >> 3) << 11 | (src[1] >> 2) << 5 | (src[0] >> 3));
                std::memcpy(out, &value, sizeof(value));
            }
        } else {
            for (int32_t x = left; x < right; ++x, src += 4, out += 4) {
                out[0] = src[2];
                out[1] = src[1];
                out[2] = src[0];
                out[3] = src[3];
            }
        }
    }
    return true;
}

} // namespace jalium
