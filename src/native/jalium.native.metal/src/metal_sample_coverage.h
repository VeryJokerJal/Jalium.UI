#pragma once

#include "metal_scissor.h"

namespace jalium {

// Regions where individual color samples can differ from their resolved pixel.
// Keep separated draws independent so an empty gap can stay single-sampled.
class MetalSampleCoverage {
public:
    bool Empty() const noexcept { return count_ == 0; }

    bool Intersects(MetalScissorPixels region) const noexcept
    {
        for (std::size_t i = 0; i < count_; ++i) {
            if (!regions_[i].Intersection(region).Empty()) return true;
        }
        return false;
    }

    void Include(MetalScissorPixels region) noexcept
    {
        if (region.Empty()) return;
        for (std::size_t i = 0; i < count_;) {
            auto existing = regions_[i];
            if (Contains(existing, region)) return;
            if (Contains(region, existing)) {
                regions_[i] = regions_[--count_];
            } else {
                ++i;
            }
        }
        if (count_ == regions_.size()) {
            // The encoder already restored its color attachment. Conservatively
            // treating additional pixels as tracked here preserves their contents.
            for (const auto& existing : regions_)
                region.Include(existing);
            count_ = 0;
        }
        regions_[count_++] = region;
    }

    bool TryRemove(MetalScissorPixels region) noexcept
    {
        MetalSampleCoverage remaining;
        for (std::size_t i = 0; i < count_; ++i) {
            for (const auto& part : regions_[i].Excluding(region)) {
                if (part.Empty()) continue;
                if (remaining.count_ == remaining.regions_.size()) return false;
                remaining.regions_[remaining.count_++] = part;
            }
        }
        *this = remaining;
        return true;
    }

    template<class Emit>
    void ForEachUncovered(MetalScissorPixels region, Emit&& emit) const
    {
        EmitUncovered(region, 0, emit);
    }

private:
    static bool Contains(MetalScissorPixels outer, MetalScissorPixels inner) noexcept
    {
        return outer.x <= inner.x && outer.y <= inner.y &&
            outer.Right() >= inner.Right() && outer.Bottom() >= inner.Bottom();
    }

    template<class Emit>
    void EmitUncovered(MetalScissorPixels region, std::size_t index, Emit& emit) const
    {
        if (region.Empty()) return;
        while (index < count_ && regions_[index].Intersection(region).Empty())
            ++index;
        if (index == count_) {
            emit(region);
            return;
        }
        for (const auto& part : region.Excluding(regions_[index]))
            EmitUncovered(part, index + 1, emit);
    }

    std::array<MetalScissorPixels, 8> regions_{};
    std::size_t count_ = 0;
};

} // namespace jalium
