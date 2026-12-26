#pragma once

#include "jalium_rendering_engine.h"
#include "jalium_impeller_shapes.h"
#include "jalium_impeller_stroke.h"
#include "jalium_gradient_sample.h"
#include "jalium_triangulate.h"
#include "jalium_vello_encode.h"      // VelloSceneEncoder / VelloScene — the GPU compute path
#include "vulkan_impeller_engine.h"   // for VkImpellerVertex / VkImpellerDrawBatch — Vello shares the same on-wire type
#include "vulkan_minimal.h"
#include <vector>
#include <cstdint>
#include <limits>
#include <list>
#include <unordered_map>
#include <memory>

namespace jalium {

// VelloVulkanEngine and ImpellerVulkanEngine emit binary-identical batches
// today — same vertex layout (pos+color, 24 bytes), same per-batch metadata.
// Aliasing the Vello types to the Impeller types lets vulkan_render_target.cpp
// consume both engines through one RenderEngineBatches function. When real
// Vello compute shaders ship the alias can be replaced with a distinct struct
// without touching either engine class's encoder side.
using VkVelloVertex = VkImpellerVertex;
using VkVelloDrawBatch = VkImpellerDrawBatch;

// ============================================================================
// VelloVulkanEngine — Vulkan Vello-engine adapter.
//
// **Status (2026-08-30):** dual-path. When the device supports
// VK_EXT_scalar_block_layout the render target constructs the real Vello
// 0.10.0 GPU compute pipeline (VelloComputePipeline, 19 stages) and calls
// SetComputeMode(true); every Encode* then feeds the shared
// VelloSceneEncoder (jalium_vello_encode.h). The pending encodes are cut
// into sub-scenes at every non-path replay command (CutPendingToSubScene,
// driven by MaybeEmitEngineSpan) and each sub-scene runs Record() + the
// fullscreen composite at ITS VelloSceneSpan position in the stream —
// painter-order correct, exactly like D3D12's FlushVelloIfNeeded. Without
// compute mode this engine falls back to the same CPU-tessellation +
// scanline-AA / stencil pipeline as ImpellerVulkanEngine, so Vello
// hot-switch still produces visually correct frames on older devices
// (algorithmically
// identical to Impeller, just labelled VELLO so RenderingEngine.GetType()
// and the user-facing toggle work).
//
// The engine is intentionally a copy of the Impeller engine's structure
// (rather than a `using` alias) so the two paths can diverge without
// touching every Encode caller.
// ============================================================================

// VkVelloVertex / VkVelloDrawBatch are aliases above; struct definitions
// removed to avoid type duplication.

class VelloVulkanEngine : public IRenderingEngine {
public:
    /// `computeQueue` and `computeQueueFamily` are accepted to keep the
    /// constructor signature stable for the day a real GPU compute pipeline
    /// returns; today they are unused (the engine runs entirely on the CPU
    /// tessellation + scanline-AA path).
    VelloVulkanEngine(VkDevice device, VkPhysicalDevice physicalDevice,
                      VkQueue computeQueue, uint32_t computeQueueFamily);
    ~VelloVulkanEngine() override;

    JaliumRenderingEngine GetType() const override { return JALIUM_ENGINE_VELLO; }
    bool Initialize() override;

    void BeginFrame(uint32_t viewportWidth, uint32_t viewportHeight) override;
    void SetScissorRect(float left, float top, float right, float bottom) override;
    void ClearScissorRect() override;

    // Per-batch rounded-clip mirror — identical contract to
    // ImpellerVulkanEngine::SetRoundedClip (already-resolved physical px;
    // snapshotted into each batch by PushBatch). Only the CPU-tessellation
    // batch path consumes it; compute mode feeds sceneEncoder_ instead.
    void SetRoundedClip(const float rect[4], const float radii[4]) {
        hasRoundedClip_ = true;
        for (int i = 0; i < 4; ++i) {
            roundedClipRect_[i] = rect[i];
            roundedClipRadii_[i] = radii[i];
        }
    }
    void ClearRoundedClip() { hasRoundedClip_ = false; }
    void SetEllipticalClips(EllipticalClipSnapshot clips) { ellipticalClips_ = std::move(clips); }

    // E4: path-MSAA analytic-only mode (Vulkan analogue of D3D12
    // pathAnalyticOnly_). Parallels ImpellerVulkanEngine::SetPathAnalyticOnly —
    // when on, the CPU-tessellation batch path routes solid fills/strokes to the
    // scanline analytic-AA rasterizer instead of GPU stencil-then-cover. The
    // render target downcasts and calls this; not part of IRenderingEngine.
    void SetPathAnalyticOnly(bool analyticOnly) { pathAnalyticOnly_ = analyticOnly; }

    bool EncodeFillPath(
        float startX, float startY,
        const float* commands, uint32_t commandLength,
        const EngineBrushData& brush,
        FillRule fillRule,
        const EngineTransform& transform,
        int32_t edgeMode = -1) override;

    bool EncodeStrokePath(
        float startX, float startY,
        const float* commands, uint32_t commandLength,
        const EngineBrushData& brush,
        float strokeWidth, bool closed,
        int32_t lineJoin, float miterLimit,
        int32_t lineCap,
        const float* dashPattern, uint32_t dashCount, float dashOffset,
        const EngineTransform& transform,
        int32_t edgeMode = -1) override;

    bool EncodeFillPolygon(
        const float* points, uint32_t pointCount,
        const EngineBrushData& brush,
        FillRule fillRule,
        const EngineTransform& transform) override;

    bool EncodeFillEllipse(
        float cx, float cy, float rx, float ry,
        const EngineBrushData& brush,
        const EngineTransform& transform) override;

    /// IRenderingEngine::Execute — no-op. Same contract as ImpellerVulkanEngine:
    /// vulkan_render_target.cpp consumes batches via GetBatches() once the
    /// consumer side is wired up.
    bool Execute(void* commandList, void* renderTarget, uint32_t width, uint32_t height) override;
    bool HasPendingWork() const override;
    uint32_t GetEncodedPathCount() const override;

    const std::vector<VkVelloDrawBatch>& GetBatches() const { return batches_; }
    void ClearBatches() { batches_.clear(); subScenes_.clear(); sealedBatchCount_ = 0; }

    // CPU batches obey the same painter-order boundary as Impeller.
    size_t SealBatchesForReplay() noexcept { return sealedBatchCount_ = batches_.size(); }

    // ── Real Vello GPU compute path ────────────────────────────────────────
    // When the render target's VelloComputePipeline is live (the device exposes
    // scalarBlockLayout), it calls SetComputeMode(true): Encode* then feed the
    // backend-agnostic VelloSceneEncoder (producing the GPU scene buffers) INSTEAD
    // of the CPU-tessellation batch path, and the render target consumes
    // GetScene() through the compute graph + composite. When compute is
    // unavailable the engine keeps the batch path (the Impeller-equivalent
    // fallback) so Vello still renders on devices without scalar block layout.
    void SetComputeMode(bool on) { computeMode_ = on; }
    bool IsComputeMode() const { return computeMode_; }
    // Closes any open scissor-clip and computes the draw monoids. Call once per
    // frame before reading GetScene().
    void FinalizeScene() { sceneEncoder_.Finalize(); }
    const VelloScene& GetScene() const { return sceneEncoder_.scene(); }
    // Mutable access for VelloComputePipeline::Record (packs the scene and
    // derives the per-dispatch config on demand).
    VelloSceneEncoder& SceneEncoder() { return sceneEncoder_; }

    // ── Mid-frame sub-scenes (painter-order interleaving, compute mode) ────
    // The render target cuts the encoder's pending work into a self-contained
    // sub-scene right before a non-path replay command records (the compute
    // analogue of the CPU-batch EngineBatchSpan / D3D12 FlushVelloIfNeeded).
    // Each sub-scene gets its own dispatch graph + composite at ITS position
    // in the replay stream, which is what keeps the painter's algorithm
    // correct — the old frame-end single-scene consume painted every path on
    // top of everything drawn after it (z-order inversion).
    // Returns the queued index on success, or -1 when nothing was pending.
    // Re-applies the engine's sticky scissor mirror to the re-opened encoder
    // (CutSubScene closes the scissor clip layer as part of finalize).
    int32_t CutPendingToSubScene() {
        if (!computeMode_ || !sceneEncoder_.HasWork()) return -1;
        VelloSubScene sub;
        if (!sceneEncoder_.CutSubScene(sub)) return -1;
        subScenes_.push_back(std::move(sub));
        if (hasScissor_) {
            sceneEncoder_.SetScissor(scissorLeft_, scissorTop_,
                                     scissorRight_, scissorBottom_);
        }
        return static_cast<int32_t>(subScenes_.size() - 1);
    }
    size_t SubSceneCount() const { return subScenes_.size(); }
    const VelloSubScene& SubScene(size_t i) const { return subScenes_[i]; }
    const std::vector<VelloSubScene>& SubScenes() const { return subScenes_; }
    void ClearSubScenes() { subScenes_.clear(); }

    /// Push a batch and snapshot scissor + coverage, then COALESCE it into the
    /// previous batch when both are solid-fill (pipelineType==0, no stencil
    /// contours) under the same scissor — identical to
    /// ImpellerVulkanEngine::PushBatch (folds the consecutive-batch merge of
    /// ImpellerD3D12Engine::PushBatchWithCoverage in). Gated by
    /// JALIUM_VK_BATCH_MERGE (default ON). NEVER merges stencil-then-cover
    /// (pipelineType==1) or differing-scissor batches; draw order preserved, so
    /// output is byte-identical to the unmerged sequence. Only the
    /// CPU-tessellation batch path uses this (computeMode_ feeds sceneEncoder_).
    void PushBatch(VkVelloDrawBatch&& batch) {
        batch.hasScissor = hasScissor_;
        if (hasScissor_) {
            batch.scissorL = scissorLeft_;
            batch.scissorT = scissorTop_;
            batch.scissorR = scissorRight_;
            batch.scissorB = scissorBottom_;
        }
        batch.hasRoundedClip = hasRoundedClip_;
        batch.ellipticalClips = ellipticalClips_;
        if (hasRoundedClip_) {
            for (int i = 0; i < 4; ++i) {
                batch.roundedClipRect[i] = roundedClipRect_[i];
                batch.roundedClipCornerRadii[i] = roundedClipRadii_[i];
            }
        }
        ComputeBatchCoverage(batch);

        if (VkBatchMergeEnabled()
            && batch.pipelineType == 0 && batch.stencilContours.empty()
            && batches_.size() > sealedBatchCount_)
        {
            auto& last = batches_.back();
            const bool scissorEq = (last.hasScissor == batch.hasScissor) &&
                (!batch.hasScissor ||
                 (last.scissorL == batch.scissorL &&
                  last.scissorT == batch.scissorT &&
                  last.scissorR == batch.scissorR &&
                  last.scissorB == batch.scissorB));
            // Never merge across differing rounded clips — the clip rides in
            // per-draw push constants (see ImpellerVulkanEngine::PushBatch).
            const bool roundedClipEq = (last.ellipticalClips == batch.ellipticalClips) && (last.hasRoundedClip == batch.hasRoundedClip) &&
                (!batch.hasRoundedClip ||
                 (last.roundedClipRect[0] == batch.roundedClipRect[0] &&
                  last.roundedClipRect[1] == batch.roundedClipRect[1] &&
                  last.roundedClipRect[2] == batch.roundedClipRect[2] &&
                  last.roundedClipRect[3] == batch.roundedClipRect[3] &&
                  last.roundedClipCornerRadii[0] == batch.roundedClipCornerRadii[0] &&
                  last.roundedClipCornerRadii[1] == batch.roundedClipCornerRadii[1] &&
                  last.roundedClipCornerRadii[2] == batch.roundedClipCornerRadii[2] &&
                  last.roundedClipCornerRadii[3] == batch.roundedClipCornerRadii[3]));
            if (last.pipelineType == 0 && last.stencilContours.empty() && scissorEq && roundedClipEq) {
                const uint32_t baseVertex = (uint32_t)last.vertices.size();
                const size_t oldIndexCount = last.indices.size();

                last.vertices.insert(last.vertices.end(),
                    batch.vertices.begin(), batch.vertices.end());

                last.indices.resize(oldIndexCount + batch.indices.size());
                uint32_t* dst = last.indices.data() + oldIndexCount;
                const uint32_t* src = batch.indices.data();
                const size_t n = batch.indices.size();
                for (size_t i = 0; i < n; ++i) dst[i] = src[i] + baseVertex;

                if (batch.hasCoverage) {
                    if (last.hasCoverage) {
                        if (batch.coverageL < last.coverageL) last.coverageL = batch.coverageL;
                        if (batch.coverageT < last.coverageT) last.coverageT = batch.coverageT;
                        if (batch.coverageR > last.coverageR) last.coverageR = batch.coverageR;
                        if (batch.coverageB > last.coverageB) last.coverageB = batch.coverageB;
                    } else {
                        last.coverageL = batch.coverageL;
                        last.coverageT = batch.coverageT;
                        last.coverageR = batch.coverageR;
                        last.coverageB = batch.coverageB;
                        last.hasCoverage = true;
                    }
                }
                return;
            }
        }

        batches_.push_back(std::move(batch));
    }

    static void ComputeBatchCoverage(VkVelloDrawBatch& batch) {
        float minX =  std::numeric_limits<float>::infinity();
        float minY =  std::numeric_limits<float>::infinity();
        float maxX = -std::numeric_limits<float>::infinity();
        float maxY = -std::numeric_limits<float>::infinity();
        bool any = false;

        for (const auto& v : batch.vertices) {
            if (v.x < minX) minX = v.x;
            if (v.y < minY) minY = v.y;
            if (v.x > maxX) maxX = v.x;
            if (v.y > maxY) maxY = v.y;
            any = true;
        }
        // Stencil batches carry their geometry in stencilContours (vertices is
        // empty until the consumer fan-triangulates), so fold those in too —
        // mirrors ImpellerVulkanEngine::ComputeBatchCoverage.
        if (batch.pipelineType == 1) {
            for (const auto& c : batch.stencilContours) {
                uint32_t n = c.VertexCount();
                for (uint32_t i = 0; i < n; ++i) {
                    float px = c.X(i);
                    float py = c.Y(i);
                    if (px < minX) minX = px;
                    if (py < minY) minY = py;
                    if (px > maxX) maxX = px;
                    if (py > maxY) maxY = py;
                    any = true;
                }
            }
        }
        if (!any || !(maxX >= minX) || !(maxY >= minY)) {
            batch.hasCoverage = false;
            return;
        }
        batch.hasCoverage = true;
        batch.coverageL = minX;
        batch.coverageT = minY;
        batch.coverageR = maxX;
        batch.coverageB = maxY;
    }

private:
    void TransformPoint(float& x, float& y, const EngineTransform& t) const {
        float tx = t.m11 * x + t.m21 * y + t.dx;
        float ty = t.m12 * x + t.m22 * y + t.dy;
        x = tx;
        y = ty;
    }

    bool ExpandStroke(const EngineBrushData& brush,
                      float strokeWidth,
                      ImpellerJoin join, float miterLimit,
                      ImpellerCap cap, bool closed,
                      std::vector<Contour>* collectContours = nullptr);

    VkDevice device_;
    VkPhysicalDevice physicalDevice_;
    VkQueue computeQueue_;            // accepted for ABI; unused today.
    uint32_t computeQueueFamily_;     // accepted for ABI; unused today.
    bool initialized_ = false;

    uint32_t viewportW_ = 0, viewportH_ = 0;

    float scissorLeft_ = 0, scissorTop_ = 0, scissorRight_ = 0, scissorBottom_ = 0;
    bool hasScissor_ = false;

    // Live rounded-clip mirror (SetRoundedClip / ClearRoundedClip), snapshotted
    // into each batch by PushBatch — parallel to the scissor fields above.
    bool hasRoundedClip_ = false;
    EllipticalClipSnapshot ellipticalClips_;
    float roundedClipRect_[4] = { 0, 0, 0, 0 };
    float roundedClipRadii_[4] = { 0, 0, 0, 0 };

    std::vector<float> flatPoints_;

    std::vector<VkVelloDrawBatch> batches_;
    size_t sealedBatchCount_ = 0;
    uint32_t encodedPathCount_ = 0;

    // ── Transform-independent local-space stroke MESH cache ──────────────────
    // Mirrors ImpellerVulkanEngine's stroke cache (solid-only here — the Vello
    // batch path has no gradient stroke branch). Source-space mesh keyed on
    // geometry + stroke params + scaleBucket (transform EXCLUDED); per frame
    // EncodeStrokePath only transforms + recolors the cached vertices. Active
    // only on the CPU-tessellation fallback (NOT computeMode_). CPU-only data,
    // safe to persist across frames / device-lost. LRU-bounded.
    struct CachedStrokeRects {
        std::vector<float>    positions;   // 2 floats/vertex, source space
        std::vector<uint8_t>  coverage;    // 0..255 per-vertex feather coverage
        std::vector<uint32_t> indices;
        float bboxL = 0, bboxT = 0, bboxR = 0, bboxB = 0;
    };
    struct StrokeRectsNode {
        uint64_t key;
        std::shared_ptr<const CachedStrokeRects> entry;
    };
    std::list<StrokeRectsNode> strokeCacheList_;
    std::unordered_map<uint64_t, std::list<StrokeRectsNode>::iterator> strokeCacheMap_;
    static constexpr size_t kStrokeCacheCapacity = 512;
    std::shared_ptr<const CachedStrokeRects> StrokeCacheFind(uint64_t key);
    void StrokeCacheInsert(uint64_t key, std::shared_ptr<const CachedStrokeRects> entry);

    float flattenTolerance_ = 0.25f;

    // E4: analytic-only override (see SetPathAnalyticOnly). UseStencilPath()
    // gates the CPU-tessellation stencil-vs-scanline branches on both the
    // process-wide flag and this per-target override.
    bool pathAnalyticOnly_ = false;
    bool UseStencilPath() const { return VkStencilPathEnabled() && !pathAnalyticOnly_; }

    TrigCache trigCache_;

    // The real Vello GPU-compute scene encoder (active when computeMode_).
    VelloSceneEncoder sceneEncoder_;
    bool computeMode_ = false;
    // Sub-scenes cut this frame, indexed by the VelloSceneSpan replay
    // commands. Cleared with the batches at frame end (ClearBatches).
    std::vector<VelloSubScene> subScenes_;
};

} // namespace jalium
