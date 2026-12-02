#pragma once

#include "d3d12_backend.h"
#include <dwrite_3.h>
#include <unordered_map>
#include <vector>
#include <list>
#include <cstdint>

namespace jalium {

// ============================================================================
// Glyph instance for text shader (64 bytes)
// ============================================================================

struct GlyphQuadInstance {
    float posX, posY;       // screen position
    float sizeX, sizeY;     // basis diagonal: X-axis.x, Y-axis.y
    float skewX, skewY;     // basis off-diagonal: Y-axis.x, X-axis.y
    float uvMinX, uvMinY;   // atlas UV top-left
    float uvMaxX, uvMaxY;   // atlas UV bottom-right
    float padX, padY;       // align float4 color to SPIR-V/std430 offset 48
    float colorR, colorG, colorB, colorA; // premultiplied RGBA
};
static_assert(sizeof(GlyphQuadInstance) == 64, "GlyphQuadInstance must be 64 bytes");

// ============================================================================
// Glyph Atlas entry — cached position in the atlas texture
// ============================================================================

struct GlyphEntry {
    uint16_t x, y;      // position in atlas (pixels)
    uint16_t w, h;      // glyph size (pixels)
    int16_t  bearingX;   // horizontal offset from pen position
    int16_t  bearingY;   // vertical offset from baseline
    bool valid;
    // Color emoji glyphs (COLR/CPAL fonts like Segoe UI Emoji) are rasterized
    // with their authored colours baked into the atlas RGBA. The text shader
    // detects this flag via a negative-R sentinel on the emitted instance
    // and routes them through a SrcOver alpha path instead of the per-channel
    // ClearType dual-source blend, so the emoji renders in its own colours
    // rather than being tinted by the text Foreground.
    bool isColor = false;
    // Upscale GenerateGlyphs applies to w/h/bearings at quad emission. 1.0 for
    // normal glyphs; > 1.0 when RasterizeGlyph had to shrink the em because the
    // ink box exceeded kMaxGlyphBitmapDim (huge-ink fonts, capped-ppem emoji) —
    // the glyph renders slightly soft instead of vanishing.
    float scale = 1.0f;
};

// ============================================================================
// Key for glyph cache lookup
// ============================================================================

// Quantization granularity for the per-axis transform scale baked into GlyphKey
// (scaleXQ/scaleYQ = round(scale * kGlyphScaleQuant); the value kGlyphScaleQuant
// itself == 1.0x == identity). Finer = smoother thin strokes during an animated
// deform: the bitmap is rasterized at the bucket scale but DISPLAYED at the
// actual (continuous) scale, so the in-bucket residual (±0.5/bucket) point-scales
// the stem and makes it shimmer thicker/thinner as the drag drifts within a
// bucket. 1/16 halves that residual vs 1/8. Cost: more cached deformation buckets.
// uint8 cap => max scale kGlyphScaleQuant-relative is 255/16 ≈ 15.9x (ample).
static constexpr int kGlyphScaleQuant = 16;

// Quantization granularity for the ROTATED / SKEWED 2x2 glyph transform baked
// into GlyphKey (xf**Q = round(m * kGlyphXformQuant)). At 1/256 a unit-scale
// rotation buckets every ~0.22 degrees: fine enough that a static rotation is
// visually exact, coarse enough that a slow rotate animation reuses a bucket
// for several frames instead of rasterizing a fresh strike every frame.
static constexpr int kGlyphXformQuant = 256;

// Upper bound on the FINAL vertical ppem a glyph is rasterized at. Deep-zoomed
// or print-preview text above this renders from a strike rasterized AT the cap
// and upscaled at quad emission — bounded atlas pressure instead of glyphs
// silently vanishing past the old hard 512px ink rejection. Every ppem above
// the cap shares ONE strike per glyph, so continuous zoom stops flooding the
// atlas with per-step size buckets.
static constexpr uint16_t kMaxGlyphRasterPpem = 512;

// Largest ink box RasterizeGlyph accepts into the atlas. Ink beyond it (fonts
// whose ink overshoots the em box, extreme aspect deforms) re-rasterizes at a
// proportionally smaller em, with GlyphEntry::scale carrying the upscale.
static constexpr int kMaxGlyphBitmapDim = 640;

// Above this ppem, sub-pixel phases are pinned to 0: the ≤1/8-px placement
// residual is an invisible fraction of such a glyph's advance, while caching
// up to 8 phase variants of big strikes multiplies atlas load by 8× — a
// zoomed CJK paragraph's variants alone can exceed the 4096² maximum, which
// degenerates into a reset-every-frame loop with per-frame missing glyphs.
static constexpr uint16_t kMaxSubpixelPhasePpem = 96;

// Colour-emoji scratch canvas stays capped at 512px, with the baseline parked
// at 75% from the top. Cap the emoji em low enough that Fluent overshoot ink
// (≈1.1–1.2 em above baseline) still fits: 0.75·512 / 1.2 ≈ 320.
static constexpr uint16_t kMaxColorGlyphPpem = 320;

struct GlyphKey {
    IDWriteFontFace* fontFace;
    uint16_t glyphIndex;
    uint16_t fontSize;      // FINAL vertical ppem (DPI and scaleY already folded in)
    uint8_t  subpixelX;     // sub-pixel X offset quantized to 1/8 pixel (0..7)
    // Quantized per-axis transform buckets. scaleY is folded into fontSize so
    // DirectWrite grid-fits at the final vertical ppem; RasterizeGlyph uses
    // scaleXQ/scaleYQ only as the remaining horizontal aspect ratio.
    uint8_t  scaleXQ = (uint8_t)kGlyphScaleQuant;
    uint8_t  scaleYQ = (uint8_t)kGlyphScaleQuant;
    // Per-glyph rendering mode resolved from the source TextFormat's
    // TextRenderingMode / TextHintingMode. Cached separately for each combo
    // because the rasterized bitmap differs:
    //   - aaMode picks 1- vs 3-bytes-per-pixel coverage and which DWrite
    //     antialias mode runs (Aliased / Grayscale / ClearType — 0 stays
    //     reserved for "fall back to SyncAntialiasMode" only at the caller).
    //   - hintingMode toggles DWRITE_GRID_FIT_MODE_ENABLED/DISABLED so the
    //     same glyph rasterizes differently when WPF's TextOptions.TextHintingMode
    //     is Animated (no grid fit, smoother sub-pixel animation) vs Fixed.
    // Without these fields the cache would hand back the wrong bitmap on the
    // very next glyph after a per-format mode switch.
    uint8_t  aaMode;
    uint8_t  hintingMode;
    // Quantized 2x2 glyph transform for a ROTATED / SKEWED run, expressed
    // relative to the vertical scale that is already folded into fontSize (so
    // an unrotated uniform scale would come out as the identity here). All four
    // stay 0 on an axis-aligned run — that path keeps using the scaleXQ:scaleYQ
    // aspect matrix — which makes every pre-existing key byte-identical to what
    // it was before this field existed.
    int16_t  xf11Q = 0;
    int16_t  xf12Q = 0;
    int16_t  xf21Q = 0;
    int16_t  xf22Q = 0;

    /// True when this key carries a real rotation / skew. RasterizeGlyph keeps
    /// the strike upright; GenerateGlyphs uses this 2x2 for the oriented basis.
    bool HasGlyphRotation() const {
        return (xf11Q | xf12Q | xf21Q | xf22Q) != 0;
    }

    bool operator==(const GlyphKey& other) const {
        return fontFace == other.fontFace &&
               glyphIndex == other.glyphIndex &&
               fontSize == other.fontSize &&
               subpixelX == other.subpixelX &&
               aaMode == other.aaMode &&
               hintingMode == other.hintingMode &&
               scaleXQ == other.scaleXQ &&
               scaleYQ == other.scaleYQ &&
               xf11Q == other.xf11Q &&
               xf12Q == other.xf12Q &&
               xf21Q == other.xf21Q &&
               xf22Q == other.xf22Q;
    }
};

struct GlyphKeyHash {
    size_t operator()(const GlyphKey& k) const {
        size_t h = std::hash<void*>{}(k.fontFace);
        // Pack every per-glyph field into a 40-bit slot in one uint64 so each
        // tuple gets a distinct hash input. Layout (LSB → MSB):
        //   [ 0.. 2] subpixelX  (3 bits — 8 sub-pixel buckets, 1/8 px each)
        //   [ 3.. 5] aaMode     (3 bits — 0..3 today)
        //   [ 6.. 8] hintingMode(3 bits — 0..2 today)
        //   [ 9..24] fontSize   (16 bits — full uint16 range)
        //   [25..40] glyphIndex (16 bits — full uint16 range)
        // No fields overlap, so two different keys hash through different
        // packed words (the secondary collision risk is the std::hash
        // distribution itself, which is independent of our packing).
        uint64_t packed = ((uint64_t)(k.subpixelX & 0x7))
                        | ((uint64_t)(k.aaMode    & 0x7) << 3)
                        | ((uint64_t)(k.hintingMode & 0x7) << 6)
                        | ((uint64_t)k.fontSize   << 9)
                        | ((uint64_t)k.glyphIndex << 25)
                        | ((uint64_t)k.scaleXQ    << 41)   // per-axis transform scale
                        | ((uint64_t)k.scaleYQ    << 49);
        h ^= std::hash<uint64_t>{}(packed) + 0x9e3779b9 + (h << 6) + (h >> 2);
        // Rotated / skewed runs pack their quantized 2x2 into a second word.
        // It is all-zero on the axis-aligned path, so this leaves those hashes
        // exactly where they were (h ^= hash(0) + ... is still a fixed shuffle
        // of the same input, applied uniformly, so bucket spread is unchanged).
        if (k.HasGlyphRotation()) {
            const uint64_t xf = ((uint64_t)(uint16_t)k.xf11Q)
                              | ((uint64_t)(uint16_t)k.xf12Q << 16)
                              | ((uint64_t)(uint16_t)k.xf21Q << 32)
                              | ((uint64_t)(uint16_t)k.xf22Q << 48);
            h ^= std::hash<uint64_t>{}(xf) + 0x9e3779b9 + (h << 6) + (h >> 2);
        }
        return h;
    }
};

/// Cache value: glyph atlas entry + ref-counted font face.
/// Holding a ComPtr keeps the IDWriteFontFace alive so that the raw pointer
/// in GlyphKey remains valid and cannot be recycled for a different font.
struct GlyphCacheValue {
    GlyphEntry entry;
    ComPtr<IDWriteFontFace> fontFaceRef;  // prevents dangling GlyphKey::fontFace
    // Frame counter of the last GenerateGlyphs that referenced this strike.
    // CompactAtlas keeps only recently-used entries, so the stale size buckets
    // a zoom gesture leaves behind get reclaimed WITHOUT wiping the glyphs the
    // current frame is drawing — which is exactly what a full Reset does, and
    // why zooming used to make text flicker line by line.
    uint32_t lastUsedFrame = 0;
};

// ============================================================================
// D3D12 Glyph Atlas
//
// Manages a 4096x4096 R8G8B8A8 texture atlas for ClearType sub-pixel text rendering.
// Uses DirectWrite for text layout and glyph rasterization (CPU),
// and D3D12 dual-source blending for per-channel alpha compositing (GPU).
// ============================================================================

class D3D12GlyphAtlas {
public:
    explicit D3D12GlyphAtlas(ID3D12Device* device, IDWriteFactory* dwriteFactory, D3D12Backend* backend = nullptr);
    ~D3D12GlyphAtlas();

    bool Initialize();

    /// Text decoration (underline / strikethrough) — rendered as SDF rects
    struct TextDecorationRect {
        float x, y, width, thickness;
        float colorR, colorG, colorB, colorA;
    };

    /// Generates glyph instances for a text layout.
    /// Returns the number of glyph instances added to `outInstances`.
    /// Optionally outputs text decoration rects (underline/strikethrough).
    /// `layoutKey` (0 = uncacheable) is a stable content hash of the source
    /// text + format + constraints (from D3D12TextFormat::CreateLayout). When
    /// non-zero the resolved glyph quads + decorations are memoized per
    /// (layoutKey, dpiScale, aaMode, hintingMode) so repeat frames skip
    /// layout->Draw + the per-glyph atlas walk — the dominant DrawText cost
    /// once the layout itself is cached. Entries are tagged with the atlas
    /// generation and ignored when their atlas pixels cannot be retained.
    ///
    /// `aaMode` (JALIUM_TEXT_AA_*) and `hintingMode` (0=Auto, 1=Fixed,
    /// 2=Animated) come from the source TextFormat's per-element TextOptions
    /// values, already resolved against the process-wide override by
    /// TextFormat::ResolveEffectiveTextRenderingMode. Pass 0 / 0 to take
    /// the historical "process-wide only" behaviour, which still re-resolves
    /// against the global setting on every call (since aaMode=0 / Auto is the
    /// signal that nobody asked for an explicit override).
    ///
    /// `scaleX`/`scaleY` is the per-axis magnification the caller's transform
    /// applies to this text. The final vertical ppem is used as DirectWrite's
    /// em size, while only scaleX/scaleY remains in its glyph transform. This
    /// keeps hinting tied to the final pixel grid and avoids magnifying
    /// per-glyph ink-box differences. Emitted geometry is divided back to
    /// base-DIP space before the caller reapplies the actual transform.
    uint32_t GenerateGlyphs(
        IDWriteTextLayout* layout,
        float originX, float originY,
        float colorR, float colorG, float colorB, float colorA,
        std::vector<GlyphQuadInstance>& outInstances,
        std::vector<TextDecorationRect>* outDecorations = nullptr,
        uint64_t layoutKey = 0,
        int32_t aaMode = 0,
        int32_t hintingMode = 0,
        float scaleX = 1.0f,
        float scaleY = 1.0f,
        // Axis-aligned scale (no rotation/skew) requests the CRISP path: the pen
        // is floored to the integer pixel grid (baking the sub-pixel phase into
        // the bitmap the same way identity text does) so the caller can integer-
        // snap the post-scaled quad and sample it with the POINT PSO for pixel-
        // exact stems. Rotated/skewed text leaves this false and keeps the
        // continuous pen + bilinear PSO so it animates without per-glyph jitter.
        bool crispAxisAligned = false,
        // Ideal grayscale text retains layout-relative coverage and moves the
        // cached run continuously. The other rendering modes retain their
        // per-glyph 1/8-pixel phases, keyed by the screen origin's phase.
        bool subpixelPositioning = false,
        // Full 2x2 linear part of the caller's transform, row-major
        // (m11, m12, m21, m22). Pass nullptr — or an axis-aligned matrix — to
        // keep the historical behaviour exactly: the run is placed with
        // scaleX/scaleY alone and the glyphs are rasterized upright.
        //
        // When it carries a real rotation / skew the run switches to the
        // ROTATED path: atlas strikes remain upright, while the pen and both
        // glyph-quad basis vectors are mapped through the matrix. The resulting
        // oriented quads are already in final screen DIPs — the caller must NOT
        // re-apply scaleX/scaleY (see D3D12DirectRenderer::AddText).
        const float* linear2x2 = nullptr,
        // Optional {x, y} origin for the emitted TextDecorationRects. Glyph
        // quads carry their oriented basis, so they need the POST-transform
        // origin; decorations are drawn as plain rects that run through the
        // ambient transform again, so they need the PRE-transform one — which
        // is also what makes an underline rotate along with its text. Pass
        // nullptr to keep the historical behaviour of sharing the glyph origin.
        const float* decorationOrigin = nullptr,
        // Set when at least one symbol-font run was rasterized above its final
        // display resolution. The caller must use the smooth sampler for that
        // batch so the higher-resolution coverage is resolved instead of
        // point-sampled back into the same small-size aliasing.
        bool* outRequiresSmoothSampling = nullptr);

    /// Uploads any pending glyph data to the GPU atlas texture.
    /// Must be called before rendering text in a frame. Returns true only when
    /// a CopyTextureRegion was recorded, allowing the renderer to distinguish
    /// read-only atlas sampling from an actual GPU mutation.
    /// The caller may supply a reusable upload buffer for the first copy of a
    /// frame after waiting for the fence that protects that buffer.
    bool FlushToGpu(ID3D12GraphicsCommandList* cmdList,
                    ComPtr<ID3D12Resource>* frameUpload = nullptr);

    /// Moves upload allocations referenced by the currently open command list
    /// into the caller's frame-fence keepalive collection. FlushToGpu keeps the
    /// resources locally until this drain occurs, so legacy callers that do not
    /// provide a fence owner remain leak-safe rather than releasing too early.
    void DrainRetiredUploadBuffers(std::vector<ComPtr<ID3D12Resource>>& destination);

    /// Gets the atlas SRV resource for binding.
    ID3D12Resource* GetAtlasResource() const { return atlasTexture_.Get(); }

    /// Gets atlas dimensions.  These reflect the CURRENT atlas size, which
    /// starts at kInitialAtlasDim and grows ×2 as glyphs spill over the bottom.
    uint32_t GetWidth() const { return atlasW_; }
    uint32_t GetHeight() const { return atlasH_; }

    /// Sets the DPI scale factor for glyph rasterization.
    /// Default is 1.0 (96 DPI). Set to dpi/96.0 for high-DPI displays.
    void SetDpiScale(float dpiScale) { dpiScale_ = dpiScale > 0 ? dpiScale : 1.0f; }
    float GetDpiScale() const { return dpiScale_; }

    /// Resets the atlas cache (e.g., when DPI changes or atlas is full).
    void Reset();

    /// Returns true if the atlas overflowed and needs a reset at frame boundary.
    bool NeedsReset() const { return needsReset_; }
    void ClearResetFlag() { needsReset_ = false; }

    /// Marks the atlas to be reset on the next BeginFrame, before any glyph
    /// SRV is bound to the new frame's command list. Used by the idle-resource
    /// reclaimer when the application has been quiet long enough that the
    /// cache should be dropped to release GPU memory. Safe to call from any
    /// thread that doesn't hold the render-target's command list, including
    /// mid-frame — the actual GPU work happens later, inside
    /// ApplyPendingGrowthOrReset on the next BeginFrame.
    ///
    /// This is a HARD reset request: the caller wants the memory back (or the
    /// cached pixels are in the wrong format after an antialias-mode switch),
    /// so it is never downgraded to a compaction the way an atlas-full
    /// condition is.
    void RequestResetAtFrameBoundary() { needsHardReset_ = true; }

    /// Returns true if AllocateAtlasRect ran out of space *and* the atlas can
    /// still grow before hitting kMaxAtlasDim.  Caller (D3D12DirectRenderer
    /// BeginFrame) should call ApplyPendingGrowthOrReset at the frame
    /// boundary, which performs the actual GPU resource recreation.
    bool NeedsGrow() const { return needsGrow_; }

    /// Frame-boundary entry point: if the previous frame requested growth, do it
    /// now (preserving cached glyph pixels); if the previous frame requested a
    /// reset because growth wasn't possible, compact (preferred) or reset.  Also
    /// compacts pre-emptively while the atlas still has headroom, so a mid-frame
    /// allocation never has to fail.  Safe to call before any glyph SRV is bound
    /// onto the new frame's command list.
    void ApplyPendingGrowthOrReset();

    // ── Diagnostics accessors (used by DevTools Perf tab via RenderTarget::QueryGpuStats) ──

    /// Number of glyph entries currently resident in the cache.
    int32_t GetCacheEntryCount() const {
        return static_cast<int32_t>(cache_.size());
    }

    /// Approximate slot capacity at average glyph size (16×16). Purely display-
    /// side — the packer itself has no slot grid.
    int32_t GetEstimatedCapacity() const {
        return (atlasW_ * atlasH_) / (16 * 16);
    }

    /// Bytes of atlas texture memory currently packed (approximate: rows packed
    /// + current row partial column).
    int64_t GetPackedBytes() const {
        int64_t wholeRows = static_cast<int64_t>(packer_.y) * atlasW_;
        int64_t currentRowPartial = static_cast<int64_t>(packer_.x) * packer_.height;
        return (wholeRows + currentRowPartial) * 4;  // RGBA8
    }

    /// Total GPU bytes reserved for the atlas texture at its CURRENT size.
    int64_t GetTotalBytes() const {
        return static_cast<int64_t>(atlasW_) * atlasH_ * 4;
    }

private:
    /// Rasterization policy the font's `gasp` table asks for at a given ppem,
    /// as reported by IDWriteFontFace3::GetRecommendedRenderingMode.
    struct GaspPolicy {
        DWRITE_RENDERING_MODE1 mode = DWRITE_RENDERING_MODE1_NATURAL_SYMMETRIC;
        DWRITE_GRID_FIT_MODE   gridFit = DWRITE_GRID_FIT_MODE_DEFAULT;
        /// The recommendation is one CreateGlyphRunAnalysis cannot serve
        /// (OUTLINE / ALIASED / DEFAULT) — use the GDI bitmap render target.
        bool useGdiFallback = false;
        /// True when the mode grid-fits outlines onto the pixel grid, i.e. the
        /// font asked for hinting at this size. Those sizes render a visibly
        /// different bitmap per sub-pixel phase, so GenerateGlyphs pins phase 0
        /// there and trades sub-pixel positioning for shape consistency.
        bool gridAligned = false;
    };

    /// Memoised GetRecommendedRenderingMode. Both the per-run path
    /// (GenerateGlyphs) and the per-cache-miss path (RasterizeGlyph) resolve
    /// through here so they can never disagree about how a glyph is rasterized.
    GaspPolicy ResolveGaspPolicy(IDWriteFontFace* fontFace,
                                 uint16_t ppem,
                                 const DWRITE_MATRIX* transform,
                                 uint8_t hintingMode);

    /// Keyed by (face, ppem, aspect bucket, hinting mode). Entries are pure
    /// functions of the font file, so they survive atlas resets; Reset() clears
    /// them anyway since a face pointer may be recycled by then.
    std::unordered_map<uint64_t, GaspPolicy> gaspPolicyCache_;

    bool RasterizeGlyph(const GlyphKey& key, GlyphEntry& entry);
    bool AllocateAtlasRect(uint16_t w, uint16_t h, uint16_t& outX, uint16_t& outY);
    void ResetPacking();
    bool EnsureUploadBuffer(UINT64 bytes, ComPtr<ID3D12Resource>& buffer);
    void QueueUploadBufferKeepaliveAfterCopy();
    // Grow to fit the requested extent, up to kMaxAtlasDim on each
    // axis. Preserves packed glyph pixels and runs only at a frame boundary.
    bool GrowAtlas(uint32_t reqW, uint32_t reqH);

    // Re-packs individual strikes at a frame boundary. Whole-run masks
    // return to the atlas on their next draw.
    bool CompactAtlas(bool preserveAllStrikes = false);

    // Sums the packed area of strikes used within kCompactKeepFrames (live) and
    // of everything older (dead).
    void MeasurePackedArea(uint64_t& liveArea, uint64_t& deadArea) const;

    // Frames whose strikes survive a compaction. 2 keeps the previous frame's
    // set as well, so a run that alternates between two states (hover, caret
    // blink) doesn't re-rasterize on every frame.
    static constexpr uint32_t kCompactKeepFrames = 2;

    // Incremented once per frame boundary (ApplyPendingGrowthOrReset), stamped
    // into GlyphCacheValue::lastUsedFrame on every cache touch.
    uint32_t frameCounter_ = 0;

    ID3D12Device* device_;
    IDWriteFactory* dwriteFactory_;
    D3D12Backend* backend_;  // optional: when set, GrowAtlas retires old atlas/upload buffers through the backend's fence-tracked graveyard instead of dropping them via ComPtr operator= (which triggers D3D12 ERROR #921).

    // Each texture dimension can double from kInitialAtlasDim to kMaxAtlasDim
    // as glyphs are packed.
    static constexpr uint32_t kInitialAtlasDim = 256;
    static constexpr uint32_t kMaxAtlasDim = 4096;
    uint32_t atlasW_ = kInitialAtlasDim;
    uint32_t atlasH_ = kInitialAtlasDim;
    ComPtr<ID3D12Resource> atlasTexture_;
    // One-shot staging resource for the next atlas copy.  It is never reused
    // after CopyTextureRegion has referenced it: FlushToGpu moves it to the
    // pending keepalive list, and DirectRenderer drains it into the current
    // frame slot before a later dirty flush allocates a fresh buffer. A single
    // persistent upload buffer is not safe here because
    // the atlas is shared by all swap-chain slots while BeginFrame waits only
    // the current slot's fence; the CPU could otherwise Map/overwrite bytes that
    // another in-flight slot's GPU copy was still reading.
    ComPtr<ID3D12Resource> uploadBuffer_;
    // One-shot upload allocations already referenced by an OPEN command list.
    // They must not enter D3D12Backend's lastSubmitted+1 graveyard yet: a
    // mid-frame auxiliary queue Signal can overtake that list and reclaim them
    // before Close/Execute. DirectRenderer drains these into its current frame
    // slot, whose actual submission fence owns their lifetime.
    std::vector<ComPtr<ID3D12Resource>> pendingRetiredUploadBuffers_;

    // CPU-side atlas bitmap (RGBA — R,G,B = sub-pixel coverage, A = max coverage)
    std::vector<uint8_t> atlasBitmap_;

    // Glyph cache (GlyphCacheValue holds a ComPtr to prevent dangling fontFace pointers)
    std::unordered_map<GlyphKey, GlyphCacheValue, GlyphKeyHash> cache_;

    // Atlas mutations advance the generation. Only memos whose UVs have been
    // updated to reference preserved pixels can move to the new generation.
    uint32_t atlasGeneration_ = 0;

    // Resolved-glyph memo: colour-neutral, origin-relative quads + decorations
    // for a shaped run keyed by layoutKey alone (no origin, no colour). emit
    // applies the caller's premultiplied colour AND translates each quad by
    // the screen-space origin, so the same shaped run hits across every
    // origin it appears at (scrolling, drag, animation) and across every
    // foreground colour.
    struct AtlasTile {
        uint16_t x, y, w, h;
        uint64_t PaddedArea() const { return static_cast<uint64_t>(w + 2) * (h + 2); }
    };
    struct WholeRunMask {
        AtlasTile tile;
        std::vector<uint8_t> coverage;
    };
    struct CachedGlyphRun {
        std::vector<GlyphQuadInstance> instances;  // posX/posY = layout-local; colour unset
        std::vector<TextDecorationRect> decos;     // x/y = layout-local; colour unset
        // One mask per quad for fully covered layouts. Retaining the grayscale
        // bytes lets these quads regain slots without another DirectWrite call.
        std::vector<WholeRunMask> masks;
        size_t maskBytes = 0;
        uint32_t uvWidth = 0, uvHeight = 0;
        bool requiresSmoothSampling = false;
        uint32_t gen = 0;
    };
    void WriteWholeRunMask(const AtlasTile& tile, const uint8_t* coverage);
    bool RestoreWholeRunMasks(CachedGlyphRun& run);

    struct InstNode { uint64_t key; CachedGlyphRun run; };
    void EraseCachedRun(std::list<InstNode>::iterator node);
    std::list<InstNode> instLru_;
    std::unordered_map<uint64_t, std::list<InstNode>::iterator> instMap_;
    size_t instMaskBytes_ = 0;
    static constexpr size_t kInstCacheCap = 4096;
    static constexpr size_t kInstMaskByteCap = static_cast<size_t>(kMaxAtlasDim) * kMaxAtlasDim;

    static uint64_t HashInstanceKey(uint64_t layoutKey,
                                    float dpiScale,
                                    int32_t aaMode,
                                    int32_t hintingMode,
                                    float scaleX, float scaleY,
                                    bool crispAxisAligned,
                                    uint8_t originPhaseX = 0,
                                    bool subpixelPositioning = false,
                                    // Four quantized 2x2 components (GlyphKey
                                    // xf11Q..xf22Q) for a rotated run, or
                                    // nullptr on the axis-aligned path — which
                                    // leaves the hash exactly as it was.
                                    const int16_t* xformQ = nullptr) noexcept;

    struct AtlasPacker {
        uint16_t x = 0, y = 0, height = 0;
        uint32_t UsedRows() const { return y + height; }
        bool Allocate(uint32_t atlasW, uint32_t atlasH, AtlasTile& tile);
    };
    AtlasPacker packer_;
    // Physical area occupied by whole-run masks, including masks whose memo
    // was evicted or whose layout was incomplete.
    uint64_t wholeRunArea_ = 0;

    // Dirty tracking for upload
    bool dirty_ = false;
    uint16_t dirtyMinY_ = UINT16_MAX;
    uint16_t dirtyMaxY_ = 0;
    uint16_t preservedWidth_ = 0;
    uint16_t preservedRows_ = 0;

    // Current resource state for barrier tracking
    D3D12_RESOURCE_STATES atlasState_ = D3D12_RESOURCE_STATE_COMMON;

    // DirectWrite rasterization
    ComPtr<IDWriteFactory3> dwriteFactory3_;  // cached QI for CreateGlyphRunAnalysis
    ComPtr<IDWriteFactory4> dwriteFactory4_;  // cached QI for TranslateColorGlyphRun (color emoji)
    ComPtr<IDWriteBitmapRenderTarget> bitmapRenderTarget_;  // fallback rasterizer
    ComPtr<IDWriteRenderingParams> renderingParams_;

    // Rasterizes a single colour-emoji glyph (COLR / CPAL font) by walking
    // every layer that TranslateColorGlyphRun reports for the run, taking the
    // grayscale alpha mask of each layer and accumulating
    // <c>colour × coverage</c> (pre-multiplied) into the atlas RGBA cell.
    // Returns true when the entry was filled, false to fall back to the
    // mono-coverage path. Sets <c>entry.isColor = true</c> on success.
    bool RasterizeColorGlyph(const GlyphKey& key, GlyphEntry& entry);

    bool initialized_ = false;
    bool needsReset_ = false;  // Atlas overflowed — grow, compact or reset next frame
    // Unconditional wipe requested: the idle reclaimer wants the memory back, or
    // an antialias-mode switch made every cached strike the wrong format. Never
    // downgraded to a compaction, which would keep those pixels.
    bool needsHardReset_ = false;
    bool needsGrow_ = false;   // Atlas can still grow — recreate resources next frame
    uint32_t pendingGrowW_ = 0;  // largest reqW seen this frame (px)
    uint32_t pendingGrowH_ = 0;  // largest reqH seen this frame (px)
    float dpiScale_ = 1.0f;

    // Text antialias mode (cached snapshot of jalium_text_get_global_antialias_mode).
    // Bumped to mark the cached glyph bitmaps invalid when the application
    // switches between ClearType and Grayscale at runtime — we re-rasterize on
    // demand rather than rasterizing both up front.
    uint64_t lastAntialiasGen_ = 0;
    int32_t  currentAntialiasMode_ = 3;  // resolved (Auto → CT on Windows)

    // Reads jalium_text_get_global_antialias_mode and resets the cache if the
    // mode changed since the previous call. Returns the resolved (concrete)
    // mode to use for this rasterization pass.
    int32_t SyncAntialiasMode();
};

} // namespace jalium
