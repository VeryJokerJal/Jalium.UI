#pragma once

#include <cstdint>
#include <vector>

namespace jalium {

struct D3D12StrokeMesh {
    std::vector<float> positions;   // x, y pairs relative to the mesh origin
    std::vector<uint8_t> coverage;  // vertex feather coverage, 0–255
    std::vector<uint32_t> indices;
    float bboxL = 0, bboxT = 0, bboxR = 0, bboxB = 0;
};

struct D3D12StrokeMeshVertex {
    float x, y, coverage;
};
static_assert(sizeof(D3D12StrokeMeshVertex) == 12);

struct D3D12StrokeMeshInstance {
    float x, y;        // translation in physical pixels
    float r, g, b, a;  // premultiplied color
    float positionScale = 1.0f;
};
static_assert(sizeof(D3D12StrokeMeshInstance) == 28);

} // namespace jalium
