#pragma once

#include <cstddef>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace jalium {

namespace font { class CffFontProgram; }

// Every table span is backed by this owner. The aliasing shared_ptr keeps
// vector storage alive without copying it, or owns a read-only file mapping.
struct FontFileBytes {
    explicit FontFileBytes(const std::shared_ptr<const std::vector<uint8_t>>& bytes)
        : data(bytes, bytes->data()), size(bytes->size()) {}

    FontFileBytes(std::shared_ptr<const uint8_t> ptr, size_t length)
        : data(std::move(ptr)), size(length) {}

#if defined(__ANDROID__)
    static std::shared_ptr<const FontFileBytes> MapSystemFont(const std::string& canonicalPath);

    // One bounded slot per file. The provider can keep the bytes pinned
    // without retaining parsed outlines after the last face is released.
    mutable std::mutex cffMutex;
    mutable std::weak_ptr<const font::CffFontProgram> lastCff;
#endif

    const std::shared_ptr<const uint8_t> data;
    const size_t size;
};

} // namespace jalium
