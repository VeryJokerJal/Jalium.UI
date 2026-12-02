#include "jalium_alpha_mask.h"
#include "metal_backend.h"
#include "metal_text_paragraph.h"
#include "metal_text_raster_origin.h"
#include "metal_internal.h"
#include "metal_present_gate.h"
#include "metal_presentation.h"
#include "metal_scissor.h"
#include "metal_sample_coverage.h"
#include "metal_shaders.h"
#include "metal_shader_compiler.h"
#include "metal_vello.h"
#include "jalium_impeller_stroke.h"
#include "jalium_rendering_engine.h"
#include "jalium_triangulate.h"
#include "jalium_flatten.h"
#include "jalium_path_cache.h"
#include "jalium_scanline_rasterizer.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstdio>
#include <cstring>
#include <functional>
#include <limits>
#include <list>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#import <TargetConditionals.h>
#import <Metal/Metal.h>
#import <QuartzCore/QuartzCore.h>
#if TARGET_OS_OSX
#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#else
#import <UIKit/UIKit.h>
#endif

namespace jalium {

namespace {

constexpr uint32_t kFrameCount = 3;
constexpr size_t kInitialVertexBytes = 4u * 1024u * 1024u;
constexpr size_t kMaxTextCacheEntries = 2048;
constexpr size_t kMaxTextCacheBytes = 64u * 1024u * 1024u;
constexpr float kPi = 3.14159265358979323846f;
// Effects use [180, 507]. Keep clips disjoint even at maximum stack depth.
constexpr size_t kClipCountParam = 508;
constexpr size_t kClipBaseParam = 512;
constexpr size_t kClipParamStride = 20;
constexpr size_t kMaxShaderClips = 18;
static_assert((kClipBaseParam + kMaxShaderClips * kClipParamStride) * sizeof(float) < 4096);

size_t FragmentParamByteCount(const MetalShaderParams& params)
{
    // Built-in fragments read a fixed header, followed by the clips counted in
    // that header. Custom shader arguments use their reflected size separately.
    const auto clips = static_cast<size_t>(params[kClipCountParam]);
    return (kClipBaseParam + clips * kClipParamStride) * sizeof(float);
}

bool EncodePresentation(id<MTLCommandBuffer> command, id<CAMetalDrawable> drawable,
    id<MTLTexture> scene, id<MTLRenderPipelineState> pipeline)
{
    if (!EncodePresentationCopy(command, drawable.texture, scene, pipeline)) return false;
    [command presentDrawable:drawable];
    return true;
}

struct Matrix3x2 {
    float m11 = 1, m12 = 0, m21 = 0, m22 = 1, dx = 0, dy = 0;
};

Matrix3x2 Multiply(const Matrix3x2& a, const Matrix3x2& b)
{
    Matrix3x2 r;
    r.m11 = a.m11 * b.m11 + a.m21 * b.m12;
    r.m12 = a.m12 * b.m11 + a.m22 * b.m12;
    r.m21 = a.m11 * b.m21 + a.m21 * b.m22;
    r.m22 = a.m12 * b.m21 + a.m22 * b.m22;
    r.dx = a.m11 * b.dx + a.m21 * b.dy + a.dx;
    r.dy = a.m12 * b.dx + a.m22 * b.dy + a.dy;
    return r;
}

bool Invert(const Matrix3x2& value, Matrix3x2& result)
{
    float det = value.m11 * value.m22 - value.m12 * value.m21;
    if (std::abs(det) < 1e-8f || !std::isfinite(det)) return false;
    float inv = 1.0f / det;
    result.m11 = value.m22 * inv;
    result.m12 = -value.m12 * inv;
    result.m21 = -value.m21 * inv;
    result.m22 = value.m11 * inv;
    result.dx = -(result.m11 * value.dx + result.m21 * value.dy);
    result.dy = -(result.m12 * value.dx + result.m22 * value.dy);
    return true;
}

void Transform(const Matrix3x2& m, float x, float y, float& outX, float& outY)
{
    outX = m.m11 * x + m.m21 * y + m.dx;
    outY = m.m12 * x + m.m22 * y + m.dy;
}

struct RectF {
    float x = 0, y = 0, width = 0, height = 0;
};

using MetalQuad = std::array<MetalVertex, 6>;

bool IsPixelAlignedQuad(const MetalQuad& quad)
{
    const auto& first = quad[0];
    const auto& opposite = quad[2];
    const auto& second = quad[1];
    const auto& fourth = quad[5];
    const bool horizontalEdge = first.x == fourth.x && first.y == second.y &&
        opposite.x == second.x && opposite.y == fourth.y;
    const bool verticalEdge = first.x == second.x && first.y == fourth.y &&
        opposite.x == fourth.x && opposite.y == second.y;
    return std::isfinite(first.x) && std::isfinite(first.y) &&
        std::isfinite(opposite.x) && std::isfinite(opposite.y) &&
        (horizontalEdge || verticalEdge) &&
        first.x == std::floor(first.x) && first.y == std::floor(first.y) &&
        opposite.x == std::floor(opposite.x) && opposite.y == std::floor(opposite.y);
}

RectF TransformBounds(const Matrix3x2& m, float x, float y, float w, float h)
{
    float xs[4], ys[4];
    Transform(m, x, y, xs[0], ys[0]);
    Transform(m, x + w, y, xs[1], ys[1]);
    Transform(m, x + w, y + h, xs[2], ys[2]);
    Transform(m, x, y + h, xs[3], ys[3]);
    auto [minX, maxX] = std::minmax_element(xs, xs + 4);
    auto [minY, maxY] = std::minmax_element(ys, ys + 4);
    return {*minX, *minY, *maxX - *minX, *maxY - *minY};
}

bool IsAlignedAliasedScissor(const Matrix3x2& transform, const RectF& rect)
{
    if (transform.m12 != 0 || transform.m21 != 0 || transform.dx != 0 || transform.dy != 0)
        return false;

    auto isAlignedAxis = [](float origin, float length, float scale) {
        if (scale != 1 && scale != 2) return false;
        const float start = origin * scale;
        const float span = length * scale;
        // At 1x and 2x the device edges and the inverse-mapped pixel centers
        // are exact for a viewport of this size.
        return span > 0 && std::abs(start) + span < 0x1p20f &&
            start == std::floor(start) && span == std::floor(span);
    };
    return isAlignedAxis(rect.x, rect.width, transform.m11) &&
        isAlignedAxis(rect.y, rect.height, transform.m22);
}

uint32_t NextPowerOfTwo(uint32_t value)
{
    if (value <= 1) return 1;
    --value;
    value |= value >> 1; value |= value >> 2; value |= value >> 4;
    value |= value >> 8; value |= value >> 16;
    return value + 1;
}

uint64_t NowNs()
{
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count());
}

uint64_t Fnv1a64(const void* bytes, size_t size, uint64_t seed = 1469598103934665603ull)
{
    const auto* data = static_cast<const uint8_t*>(bytes);
    uint64_t value = seed;
    for (size_t i = 0; i < size; ++i) { value ^= data[i]; value *= 1099511628211ull; }
    return value;
}

struct StrokeVertex {
    float x, y;
    float r, g, b, a;
};

std::vector<Contour> BuildStrokeContours(const std::vector<Contour>& contours,
    float strokeWidth, bool closed, int32_t lineJoin, float miterLimit, int32_t lineCap,
    const float* dashPattern, uint32_t dashCount, float dashOffset, float scale)
{
    return RadialStrokeContours(contours,strokeWidth,closed,lineJoin,miterLimit,lineCap,
        dashPattern,dashCount,dashOffset,scale);
}

struct PathClipMask {
    PixelRect bounds{};
    std::vector<uint8_t> coverage;
    id<MTLTexture> texture = nil;
};

struct ClipState {
    RectF localRect;
    RectF deviceRect;
    MetalScissorBounds scissorBounds{};
    Matrix3x2 deviceToLocal;
    float radii[4] = {};
    float radiiY[4] = {-1,-1,-1,-1};
    uint32_t edges = 15;
    bool rounded = false;
    bool exclude = false;
    bool aliased = false;
    bool scissorOnly = false;
    std::shared_ptr<const PathClipMask> pathMask;
    // Borrowed from this clip or a clip below it in the same stack.
    const PathClipMask* activePathMask = nullptr;

    void WriteShaderParams(float* p) const
    {
        const auto& m = deviceToLocal;
        const auto& r = localRect;
        p[0] = m.m11; p[1] = m.m12; p[2] = m.m21; p[3] = m.m22;
        p[4] = m.dx; p[5] = m.dy;
        p[6] = r.x; p[7] = r.y; p[8] = r.width; p[9] = r.height;
        for (size_t i = 0; i < 4; ++i) {
            p[10 + i] = radii[i];
            p[15 + i] = radiiY[i] >= 0 ? radiiY[i] : radii[i];
        }
        const bool plainRectangle = !rounded && edges == 15;
        p[14] = static_cast<float>(1u | (exclude ? 2u : 0u) | (aliased ? 4u : 0u) |
            (plainRectangle ? 8u : 0u));
        p[19] = static_cast<float>(edges);
    }
};

struct CapturedTexture {
    id<MTLTexture> texture = nil;
    RectF bounds;
};

struct CaptureStyle {
    std::vector<ClipState> clips;
    float opacity;
};

JaliumEllipticalRectClip RoundedContour(float x,float y,float w,float h,
    float tl=0,float tr=0,float br=0,float bl=0)
{
    JaliumEllipticalRectClip c{};c.structSize=sizeof(c);c.edges=15;
    c.x=x;c.y=y;c.width=w;c.height=h;
    const float radii[]={tl,tr,br,bl};
    for(size_t i=0;i<4;++i)c.radiusX[i]=c.radiusY[i]=std::max(radii[i],0.0f);
    return c;
}

JaliumEllipticalRectClip InsetContour(JaliumEllipticalRectClip c,float spread)
{
    float ix=std::min(spread,c.width*0.5f),iy=std::min(spread,c.height*0.5f);
    c.x+=ix;c.y+=iy;c.width=std::max(0.0f,c.width-2*ix);c.height=std::max(0.0f,c.height-2*iy);
    auto radius=[spread](float r){
        if(spread>=0)return std::max(r-spread,0.0f);
        float expansion=-spread,ratio=r/expansion;
        float t=ratio-1;return r+expansion*(r<expansion?1+t*t*t:1);
    };
    for(size_t i=0;i<4;++i){c.radiusX[i]=radius(c.radiusX[i]);c.radiusY[i]=radius(c.radiusY[i]);}
    return c;
}

struct MetalRetainedLayer {
    id<MTLTexture> texture = nil;
    id<MTLHeap> heap = nil;
    RectF source;
    double normalizedOffsetX = 0, normalizedOffsetY = 0;
    double normalizedWidth = 1, normalizedHeight = 1;
    bool mirrorX = false, mirrorY = false;
};

id<MTLTexture> CreateTexture(id<MTLDevice> device, uint32_t width,
    uint32_t height, MTLPixelFormat format = MTLPixelFormatBGRA8Unorm,
    MTLStorageMode storage = MTLStorageModePrivate)
{
    if (!device || width == 0 || height == 0) return nil;
    MTLTextureDescriptor* descriptor = [MTLTextureDescriptor
        texture2DDescriptorWithPixelFormat:format width:width height:height
        mipmapped:NO];
    descriptor.storageMode = storage;
    descriptor.usage = MTLTextureUsageRenderTarget | MTLTextureUsageShaderRead |
        MTLTextureUsageShaderWrite;
    return [device newTextureWithDescriptor:descriptor];
}

void ConfigurePremultipliedBlend(MTLRenderPipelineColorAttachmentDescriptor* color)
{
    color.blendingEnabled = YES;
    color.rgbBlendOperation = MTLBlendOperationAdd;
    color.alphaBlendOperation = MTLBlendOperationAdd;
    color.sourceRGBBlendFactor = MTLBlendFactorOne;
    color.sourceAlphaBlendFactor = MTLBlendFactorOne;
    color.destinationRGBBlendFactor = MTLBlendFactorOneMinusSourceAlpha;
    color.destinationAlphaBlendFactor = MTLBlendFactorOneMinusSourceAlpha;
}

NSString* FindMetallib(NSString* name)
{
    NSString* bundled = [NSBundle.mainBundle pathForResource:name ofType:@"metallib"];
    if (bundled.length != 0) return bundled;
    const char* overrideDirectory = std::getenv("JALIUM_METALLIB_DIR");
    if (overrideDirectory && *overrideDirectory) {
        NSString* directory = [NSString stringWithUTF8String:overrideDirectory];
        NSString* candidate = [directory stringByAppendingPathComponent:
            [name stringByAppendingPathExtension:@"metallib"]];
        if ([NSFileManager.defaultManager fileExistsAtPath:candidate]) return candidate;
    }
    NSString* executableDirectory = NSBundle.mainBundle.executablePath.stringByDeletingLastPathComponent;
    NSString* sibling = [executableDirectory stringByAppendingPathComponent:
        [name stringByAppendingPathExtension:@"metallib"]];
    return [NSFileManager.defaultManager fileExistsAtPath:sibling] ? sibling : nil;
}

} // namespace

struct MetalRenderTarget::Impl {
    MetalBackend* backend = nullptr;
    id<MTLDevice> device = nil;
    id<MTLCommandQueue> queue = nil;
    CAMetalLayer* layer = nil;
    id hostView = nil;
    bool composition = false;
    bool drawing = false;
    bool externalPacing = false;
    bool fullInvalidation = true;
    bool simulatedDeviceLost = false;
    uint32_t frameIndex = 0;
    uint32_t pixelWidth = 0;
    uint32_t pixelHeight = 0;
    float dpiX = 96.0f;
    float dpiY = 96.0f;
    uint32_t pathMsaa = 4;
    uint32_t pendingPathMsaa = 4;
    int shapeType = 0;
    float shapeExponent = 4.0f;
    float opacity = 1.0f;
    JaliumRenderingEngine activeEngine = JALIUM_ENGINE_IMPELLER;
    std::unique_ptr<MetalVelloPipeline> vello;
    VelloSceneEncoder velloEncoder;
    bool flushingVello = false;
    PathGeometryCache pathCache{256};

    struct FrameResources {
        id<MTLBuffer> vertices = nil;
        size_t capacity = 0;
        size_t offset = 0;
        NSMutableArray<id<MTLBuffer>>* retiredBuffers = nil;
        NSMutableArray* transientHeaps = nil;
        NSMutableArray* transientResources = nil;
        NSMutableArray* gpuRetainedObjects = nil;
        id<MTLTexture> pathMask = nil;
        id<MTLTexture> pathMaskMsaa = nil;
        id<MTLTexture> pathStencil = nil;
    } frames[kFrameCount];
    dispatch_semaphore_t inFlight = nullptr;
    bool commandDiagnostics = [] {
        const char* setting = std::getenv("JALIUM_METAL_DIAGNOSTICS");
        return setting && std::strcmp(setting, "1") == 0;
    }();

    id<MTLLibrary> library = nil;
    id<MTLRenderPipelineState> shapePipeline = nil;
    id<MTLRenderPipelineState> shapeReplacePipeline = nil;
    id<MTLRenderPipelineState> texturePipeline = nil;
    id<MTLRenderPipelineState> singleSampleShapePipeline = nil;
    id<MTLRenderPipelineState> singleSampleShapeReplacePipeline = nil;
    id<MTLRenderPipelineState> singleSampleTexturePipeline = nil;
    id<MTLRenderPipelineState> singleSampleTextureReplacePipeline = nil;
    id<MTLRenderPipelineState> singleSamplePathMaskPipeline = nil;
    id<MTLRenderPipelineState> blendPipeline = nil;
    id<MTLRenderPipelineState> textureReplacePipeline = nil;
    id<MTLRenderPipelineState> presentPipeline = nil;
    id<MTLRenderPipelineState> yuvPipeline = nil;
    id<MTLRenderPipelineState> effectPipeline = nil;
    id<MTLRenderPipelineState> contourMaskPipeline = nil;
    id<MTLRenderPipelineState> highlightPipeline = nil;
    id<MTLRenderPipelineState> transitionPipeline = nil;
    id<MTLRenderPipelineState> clipPipeline = nil;
    id<MTLRenderPipelineState> pathMaskPipeline = nil;
    id<MTLComputePipelineState> blurPipeline = nil;
    id<MTLDepthStencilState> defaultDepthStencilState = nil;
    id<MTLDepthStencilState> contentStencilState = nil;
    id<MTLDepthStencilState> clipStencilState = nil;
    id<MTLDepthStencilState> pathParityState = nil;
    id<MTLDepthStencilState> pathWindingState = nil;
    id<MTLDepthStencilState> pathCoverState = nil;
    NSMutableDictionary<NSNumber*, id<MTLRenderPipelineState>>* customPipelines = nil;
    NSMutableDictionary<NSNumber*, NSNumber*>* customConstantBytes = nil;
    NSMutableDictionary<NSNumber*, NSNumber*>* failedCustomPipelines = nil;
    JaliumResult lastShaderResult = JALIUM_OK;
    id<MTLSamplerState> linearSampler = nil;
    id<MTLSamplerState> nearestSampler = nil;
    id<MTLSamplerState> highQualitySampler = nil;
    id<MTLTexture> whiteClipTexture = nil;
    id<MTLBuffer> emptyGradientStops = nil;
    struct GradientEntry {
        std::vector<JaliumGradientStop> source;
        id<MTLBuffer> buffer = nil;
        uint64_t lastUse = 0;
    };
    mutable std::unordered_map<uint64_t, GradientEntry> gradientCache;
    mutable size_t gradientCacheBytes = 0;
    mutable uint64_t gradientClock = 0;

    id<MTLTexture> sceneTexture = nil;
    id<MTLTexture> msaaTexture = nil;
    id<MTLTexture> msaaBaselineTexture = nil;
    // Private macOS MSAA storage survives encoder and frame boundaries.
    // A target switch still needs to seed it from that target's resolved image.
    id<MTLTexture> msaaContentsTarget = nil;
    // Pixels whose samples can differ, and pixels written directly to the
    // resolve texture since the last multisample pass.
    MetalSampleCoverage msaaSamples;
    MetalScissorPixels msaaStaleBounds{};
    id<MTLTexture> stencilTexture = nil;
    id<MTLTexture> currentTarget = nil;
    id<MTLCommandBuffer> commandBuffer = nil;
    id<MTLRenderCommandEncoder> encoder = nil;
    id<MTLRenderPipelineState> encoderPipeline = nil;
    id<MTLSamplerState> encoderSampler = nil;
    id<MTLBuffer> encoderGradientStops = nil;
    id<MTLTexture> encoderPathClipTexture = nil;
    MTLScissorRect encoderScissor{};
    bool encoderUsesStencil = false;
    bool encoderUsesMsaa = false;
    FrameResources* frame = nullptr;

    std::vector<Matrix3x2> transforms{Matrix3x2{}};
    struct InverseTransform {
        Matrix3x2 matrix;
        bool invertible;
    };
    mutable std::optional<Matrix3x2> deviceTransform;
    mutable std::optional<InverseTransform> deviceToLocalTransform;
    std::vector<float> opacities;
    std::vector<ClipState> clips;
    std::optional<MetalScissorBounds> damageBounds;
    std::vector<std::pair<id<MTLTexture>, CapturedTexture>> captureStack;
    std::vector<std::vector<ClipState>> retainedClipStack;
    std::vector<id<MTLTexture>> retainedCaptureTargets;
    std::vector<CapturedTexture> activeEffectCaptures;
    std::vector<CaptureStyle> effectCaptureStyles;
    std::vector<bool> effectCaptureAttempts;
    std::vector<CaptureStyle> transitionCaptureStyles;
    std::vector<int> activeTransitionSlots;
    CapturedTexture effectCapture;
    CapturedTexture transitionSlots[2];
    CapturedTexture desktopCapture;
    bool inEffectCapture = false;

    bool readbackRequested = false;
    id<MTLBuffer> readbackBuffer = nil;
    id<MTLCommandBuffer> readbackCommand = nil;
    uint32_t readbackWidth = 0;
    uint32_t readbackHeight = 0;
    uint32_t readbackRowBytes = 0;
    std::mutex readbackMutex;

    std::atomic<int64_t> lastGpuNs{0};
    std::atomic<int64_t> lastCpuNs{0};
    std::atomic<int64_t> lastDrawableWaitNs{0};
#if TARGET_OS_OSX
    struct PresentScene {
        id<MTLTexture> texture;
        id<MTLRenderPipelineState> pipeline;
        uint32_t width;
        uint32_t height;
    };
    using PresentGate = MetalPresentGate<PresentScene, id<CAMetalDrawable>>;
    std::shared_ptr<PresentGate> presentGate;

    static bool MatchesDrawable(id<CAMetalDrawable> drawable, uint32_t width, uint32_t height)
    {
        if (!drawable) return false;
        id<MTLTexture> texture = drawable.texture;
        return texture.width == width && texture.height == height;
    }

    void QueuePresentWorker()
    {
        auto gate = presentGate;
        CAMetalLayer* presentLayer = layer;
        id<MTLCommandQueue> presentQueue = queue;
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INTERACTIVE, 0), ^{
            while (auto request = gate->TakeRequest()) {
                @autoreleasepool {
                    if (!gate->IsCurrent(request->generation)) continue;
                    request->drawable = [presentLayer nextDrawable];
                    if (!request->drawable) {
                        gate->RetryPresentation(*request);
                        continue;
                    }
                    if (!gate->PreparePresentation(*request)) continue;
                    const auto& scene = *request->scene;
                    if (!MatchesDrawable(request->drawable, scene.width, scene.height)) {
                        gate->RetryPresentation(*request);
                        continue;
                    }

                    id<MTLCommandBuffer> command = [presentQueue commandBuffer];
                    if (!command || !EncodePresentation(command, request->drawable, scene.texture,
                            scene.pipeline)) {
                        gate->RetryPresentation(*request);
                        continue;
                    }

                    [command addCompletedHandler:^(id<MTLCommandBuffer> completed) {
                        if (completed.status == MTLCommandBufferStatusError)
                            gate->RecordError(static_cast<int64_t>(completed.error.code));
                    }];
                    gate->TryPresent(request->generation, [&] { [command commit]; });
                }
            }
        });
    }

    void CommitAndPresentScene()
    {
        const PresentScene scene{sceneTexture, presentPipeline, pixelWidth, pixelHeight};
        auto commit = [this] { [commandBuffer commit]; };
        auto submission = presentGate->SubmitScene(scene, commit);
        if (submission.drawable) {
            if (MatchesDrawable(submission.drawable, scene.width, scene.height) &&
                EncodePresentation(commandBuffer, submission.drawable, scene.texture, scene.pipeline)) {
                commit();
                return;
            }

            submission.drawable = nil;
            submission = presentGate->SubmitScene(scene, commit);
        }
        if (submission.startWorker) QueuePresentWorker();
    }
#endif

    uint64_t beginCpuNs = 0;
    std::atomic<uint64_t> framesSubmitted{0};
    std::atomic<uint64_t> retainedOrphaned{0};
    std::atomic<uint64_t> retainedGraveyard{0};
    NSMutableArray* persistentHeaps = nil;
    std::vector<std::pair<MetalRetainedLayer*,bool>> pendingRetainedLayers;

    // Called only after an explicit GPU barrier. Normal rendering retires the
    // whole batch in EndDraw's completion callback, before returning its credit.
    void ReleasePendingRetainedLayers(bool failed=false)
    {
        uint64_t orphaned=0,graveyard=0;
        for(const auto& [layer,deviceLost]:pendingRetainedLayers){
            if(failed||deviceLost)++orphaned;else ++graveyard;
            delete layer;
        }
        pendingRetainedLayers.clear();
        retainedOrphaned.fetch_add(orphaned,std::memory_order_relaxed);
        retainedGraveyard.fetch_add(graveyard,std::memory_order_relaxed);
    }

    struct TextCacheEntry {
        id<MTLTexture> texture=nil;
        float x=0,y=0,width=0,height=0;
        size_t bytes=0;
        float translationX=0,translationY=0;
        TextRasterViewportClip viewportClip;
    };
    using TextCacheList = std::list<std::pair<uint64_t, TextCacheEntry>>;
    TextCacheList textCacheLru;
    std::unordered_map<uint64_t, TextCacheList::iterator> textCache;
    size_t textCacheBytes=0;
    std::vector<uint8_t> textRasterPixels;

    id<MTLTexture> UploadTextRaster(bool rasterized, uint32_t width, uint32_t height)
    {
        id<MTLTexture> texture = nil;
        if (rasterized) {
            MTLTextureDescriptor* descriptor = [MTLTextureDescriptor
                texture2DDescriptorWithPixelFormat:MTLPixelFormatBGRA8Unorm
                width:width height:height mipmapped:NO];
            descriptor.storageMode = MTLStorageModeShared;
            descriptor.usage = MTLTextureUsageShaderRead;
            texture = [device newTextureWithDescriptor:descriptor];
            if (texture) {
                // Metal copies these bytes before returning, so the next draw can reuse them.
                [texture replaceRegion:MTLRegionMake2D(0, 0, width, height) mipmapLevel:0
                    withBytes:textRasterPixels.data() bytesPerRow:width * 4];
            }
        }
        if (textRasterPixels.capacity() > kMaxTextRasterScratchBytes)
            std::vector<uint8_t>().swap(textRasterPixels);
        return texture;
    }

    const TextCacheEntry* FindTextRaster(uint64_t key,float offsetX,float offsetY)
    {
        auto found=textCache.find(key);
        if(found==textCache.end())return nullptr;
        auto& entry=found->second->second;
        // Reject translations that would expose ink cropped from the raster.
        if (!entry.viewportClip.AllowsTranslation(
            offsetX - entry.translationX, offsetY - entry.translationY)) return nullptr;
        textCacheLru.splice(textCacheLru.begin(), textCacheLru, found->second);
        return &entry;
    }

    void CacheTextRaster(uint64_t key,id<MTLTexture> texture,float x,float y,
        uint32_t width,uint32_t height,float offsetX,float offsetY)
    {
        const size_t bytes = size_t(width) * height * 4;
        // An oversized raster can still be drawn this frame without evicting
        // all other entries from the cache.
        if (bytes > kMaxTextCacheBytes) return;
        TextCacheEntry entry{texture,x-offsetX,y-offsetY,float(width),float(height),
            bytes,offsetX,offsetY,
            GetTextRasterViewportClip(x, y, width, height, pixelWidth, pixelHeight)};
        if (auto previous = textCache.find(key); previous != textCache.end()) {
            auto cached = previous->second;
            textCacheBytes -= cached->second.bytes;
            cached->second = std::move(entry);
            textCacheLru.splice(textCacheLru.begin(), textCacheLru, cached);
        } else {
            textCacheLru.emplace_front(key, std::move(entry));
            textCache.emplace(key, textCacheLru.begin());
        }
        textCacheBytes += bytes;
        TrimTextCache();
    }

    void TrimTextCache()
    {
        while (textCache.size() > kMaxTextCacheEntries || textCacheBytes > kMaxTextCacheBytes) {
            const auto& [key, entry] = textCacheLru.back();
            textCacheBytes -= entry.bytes;
            textCache.erase(key);
            textCacheLru.pop_back();
        }
    }
    std::vector<uint32_t> glyphRanges;
    int32_t glyphVisibility = 0;

    // A geometric shadow mask depends on its contour, device transform and blur,
    // never on the changing content inside the card or the backdrop behind it.
    // Keep exact GPU results instead of running every separable blur on every frame.
    using ShadowMaskKey = std::array<uint32_t, 27>;
    struct ShadowMaskHash {
        size_t operator()(const ShadowMaskKey& key) const {
            return static_cast<size_t>(Fnv1a64(key.data(), sizeof(key)));
        }
    };
    struct ShadowMaskEntry {
        id<MTLTexture> texture=nil;
        int originX=0,originY=0;
        uint64_t lastUse=0;
        size_t bytes=0;
    };
    std::unordered_map<ShadowMaskKey,ShadowMaskEntry,ShadowMaskHash> shadowMaskCache;
    size_t shadowMaskCacheBytes=0;
    uint64_t shadowMaskCacheClock=0;
    uint64_t shadowHits=0,shadowMisses=0,alphaShadows=0,blurCalls=0;

    void TrimShadowMaskCache(size_t incomingBytes)
    {
        constexpr size_t maxEntries=64,maxBytes=32u*1024u*1024u;
        while(!shadowMaskCache.empty() &&
            (shadowMaskCache.size()>=maxEntries || shadowMaskCacheBytes+incomingBytes>maxBytes)){
            auto oldest=std::min_element(shadowMaskCache.begin(),shadowMaskCache.end(),
                [](const auto& a,const auto& b){return a.second.lastUse<b.second.lastUse;});
            shadowMaskCacheBytes-=oldest->second.bytes;
            shadowMaskCache.erase(oldest);
        }
    }

    struct FillCoverageEntry {
        std::vector<MetalVertex> vertices;
        size_t bytes = 0;
    };
    using FillCoverageList = std::list<std::pair<uint64_t, FillCoverageEntry>>;
    FillCoverageList fillCoverageLru;
    std::unordered_map<uint64_t, FillCoverageList::iterator> fillCoverageCache;
    size_t fillCoverageBytes = 0;

    void CacheFillCoverage(uint64_t key, std::vector<MetalVertex> vertices)
    {
        constexpr size_t maxEntries = 512;
        constexpr size_t maxBytes = 16u * 1024u * 1024u;
        const size_t bytes = vertices.capacity() * sizeof(MetalVertex);
        if (bytes > maxBytes / 4) return;
        while (!fillCoverageLru.empty() &&
            (fillCoverageLru.size() >= maxEntries || fillCoverageBytes + bytes > maxBytes)) {
            auto victim = std::prev(fillCoverageLru.end());
            fillCoverageBytes -= victim->second.bytes;
            fillCoverageCache.erase(victim->first);
            fillCoverageLru.erase(victim);
        }
        fillCoverageLru.emplace_front(key, FillCoverageEntry{std::move(vertices), bytes});
        fillCoverageCache.emplace(key, fillCoverageLru.begin());
        fillCoverageBytes += bytes;
    }

    id<MTLTexture> NewHeapTexture(NSMutableArray* heaps,
        NSMutableArray* resources, uint32_t width, uint32_t height,
        MTLPixelFormat format = MTLPixelFormatBGRA8Unorm)
    {
        if (!device || !heaps || width == 0 || height == 0) return nil;
        MTLTextureDescriptor* descriptor = [MTLTextureDescriptor
            texture2DDescriptorWithPixelFormat:format width:width height:height
            mipmapped:NO];
        descriptor.storageMode = MTLStorageModePrivate;
        descriptor.usage = MTLTextureUsageRenderTarget | MTLTextureUsageShaderRead |
            MTLTextureUsageShaderWrite;
        for (id value in heaps) {
            id<MTLHeap> heap = (id<MTLHeap>)value;
            id<MTLTexture> texture = [heap newTextureWithDescriptor:descriptor];
            if (texture) {
                if (resources) [resources addObject:texture];
                return texture;
            }
        }
        MTLSizeAndAlign requirement = [device heapTextureSizeAndAlignWithDescriptor:descriptor];
        NSUInteger alignment = std::max<NSUInteger>(requirement.align, 1);
        NSUInteger requested = (requirement.size + alignment - 1) & ~(alignment - 1);
        NSUInteger heapSize = std::max<NSUInteger>(requested * 4,
            16u * 1024u * 1024u);
        MTLHeapDescriptor* heapDescriptor = [MTLHeapDescriptor new];
        heapDescriptor.size = heapSize;
        heapDescriptor.storageMode = MTLStorageModePrivate;
        heapDescriptor.hazardTrackingMode = MTLHazardTrackingModeTracked;
        heapDescriptor.type = MTLHeapTypeAutomatic;
        id<MTLHeap> heap = [device newHeapWithDescriptor:heapDescriptor];
        if (!heap) return nil;
        [heaps addObject:heap];
        id<MTLTexture> texture = [heap newTextureWithDescriptor:descriptor];
        if (texture && resources) [resources addObject:texture];
        return texture;
    }

    id<MTLTexture> NewTransientTexture(uint32_t width, uint32_t height,
        MTLPixelFormat format = MTLPixelFormatBGRA8Unorm)
    {
        if (!frame) return CreateTexture(device, width, height, format);
        return NewHeapTexture(frame->transientHeaps, frame->transientResources,
            width, height, format);
    }

    id<MTLTexture> NewPersistentTexture(uint32_t width, uint32_t height,
        id<MTLHeap> __strong* heapOut)
    {
        if (!persistentHeaps) persistentHeaps = [NSMutableArray array];
        id<MTLTexture> texture = NewHeapTexture(persistentHeaps, nil, width, height);
        if (heapOut) *heapOut = texture ? texture.heap : nil;
        return texture;
    }

    bool InitializePipelines()
    {
        NSError* error = nil;
        NSString* corePath = FindMetallib(@"jalium_core");
        if (corePath) {
            library = [device newLibraryWithURL:[NSURL fileURLWithPath:corePath]
                error:&error];
            if (library && ![library newFunctionWithName:@"jalium_core_abi_v8"]) library = nil;
        }
        // Source trees and debugger-hosted native tests remain self-contained.
        // Formal packages always carry jalium_core.metallib and therefore do
        // not pay this runtime compilation cost.
        if (!library) {
            library = [device newLibraryWithSource:
                [NSString stringWithUTF8String:kMetalCoreShaderSource]
                options:nil error:&error];
        }
        if (!library) return false;
        const float emptyStop[5]{};
        emptyGradientStops = [device newBufferWithBytes:emptyStop length:sizeof(emptyStop)
            options:MTLResourceStorageModeShared];
        whiteClipTexture = CreateTexture(device, 1, 1, MTLPixelFormatR8Unorm, MTLStorageModeShared);
        const uint8_t white = 255;
        [whiteClipTexture replaceRegion:MTLRegionMake2D(0,0,1,1) mipmapLevel:0
            withBytes:&white bytesPerRow:1];
        id<MTLFunction> vertex = [library newFunctionWithName:@"jalium_vertex"];
        id<MTLFunction> shape = [library newFunctionWithName:@"jalium_shape_fragment"];
        id<MTLFunction> texture = [library newFunctionWithName:@"jalium_texture_fragment"];
        id<MTLFunction> blend = [library newFunctionWithName:@"jalium_blend_fragment"];
        id<MTLFunction> yuv = [library newFunctionWithName:@"jalium_yuv_fragment"];
        id<MTLFunction> effect = [library newFunctionWithName:@"jalium_effect_fragment"];
        id<MTLFunction> mask = [library newFunctionWithName:@"jalium_contour_mask_fragment"];
        id<MTLFunction> highlight = [library newFunctionWithName:@"jalium_highlight_fragment"];
        id<MTLFunction> transition=[library newFunctionWithName:@"jalium_transition_fragment"];
        id<MTLFunction> clip = [library newFunctionWithName:@"jalium_clip_stencil_fragment"];
        id<MTLFunction> pathMask = [library newFunctionWithName:@"jalium_path_mask_fragment"];
        id<MTLFunction> blur = [library newFunctionWithName:@"jalium_blur"];
        if (!vertex || !shape || !texture || !yuv || !effect || !mask || !highlight || !transition || !clip || !blur || !pathMask) return false;

        auto createRenderPipeline = [&](id<MTLFunction> fragment, bool blending,
                                        bool usesStencil = true) {
            MTLRenderPipelineDescriptor* descriptor = [MTLRenderPipelineDescriptor new];
            descriptor.vertexFunction = vertex;
            descriptor.fragmentFunction = fragment;
            descriptor.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm;
            descriptor.rasterSampleCount = usesStencil ? pathMsaa : 1;
            if (usesStencil)
                descriptor.stencilAttachmentPixelFormat = MTLPixelFormatStencil8;
            if (blending) ConfigurePremultipliedBlend(descriptor.colorAttachments[0]);
            return [device newRenderPipelineStateWithDescriptor:descriptor error:&error];
        };
        shapePipeline = createRenderPipeline(shape, true);
        shapeReplacePipeline = createRenderPipeline(shape, false);
        pathMaskPipeline = createRenderPipeline(pathMask, true);
        texturePipeline = createRenderPipeline(texture, true);
        if (blend) blendPipeline = createRenderPipeline(blend, false);
        textureReplacePipeline = createRenderPipeline(texture, false);
        presentPipeline = CreatePresentationPipeline(device, library, &error);
#if TARGET_OS_OSX
        singleSampleShapePipeline = pathMsaa > 1 ? createRenderPipeline(shape, true, false) : nil;
        singleSampleShapeReplacePipeline = pathMsaa > 1 ? createRenderPipeline(shape, false, false) : nil;
        singleSampleTexturePipeline = pathMsaa > 1 ? createRenderPipeline(texture, true, false) : nil;
        singleSampleTextureReplacePipeline = pathMsaa > 1 ? createRenderPipeline(texture, false, false) : nil;
        singleSamplePathMaskPipeline = pathMsaa > 1 ? createRenderPipeline(pathMask, true, false) : nil;
#endif
        yuvPipeline = createRenderPipeline(yuv, true);
        effectPipeline = createRenderPipeline(effect, true);
        transitionPipeline=createRenderPipeline(transition,true);
        contourMaskPipeline=createRenderPipeline(mask,false);
        highlightPipeline=createRenderPipeline(highlight,true);
        {
            MTLRenderPipelineDescriptor* descriptor = [MTLRenderPipelineDescriptor new];
            descriptor.vertexFunction = vertex;
            descriptor.fragmentFunction = clip;
            descriptor.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm;
            descriptor.colorAttachments[0].writeMask = MTLColorWriteMaskNone;
            descriptor.stencilAttachmentPixelFormat = MTLPixelFormatStencil8;
            descriptor.rasterSampleCount = pathMsaa;
            clipPipeline = [device newRenderPipelineStateWithDescriptor:descriptor error:&error];
        }
        blurPipeline = [device newComputePipelineStateWithFunction:blur error:&error];

        // Metal defines nil as the descriptor defaults. Use an explicit state:
        // resetting to nil can hang even a clear-only pass on paravirtual GPUs.
        defaultDepthStencilState = [device newDepthStencilStateWithDescriptor:
            [MTLDepthStencilDescriptor new]];
        MTLStencilDescriptor* contentStencil = [MTLStencilDescriptor new];
        contentStencil.stencilCompareFunction = MTLCompareFunctionEqual;
        contentStencil.stencilFailureOperation = MTLStencilOperationKeep;
        contentStencil.depthFailureOperation = MTLStencilOperationKeep;
        contentStencil.depthStencilPassOperation = MTLStencilOperationKeep;
        MTLDepthStencilDescriptor* contentDepth = [MTLDepthStencilDescriptor new];
        contentDepth.frontFaceStencil = contentStencil;
        contentDepth.backFaceStencil = contentStencil;
        contentStencilState = [device newDepthStencilStateWithDescriptor:contentDepth];

        MTLStencilDescriptor* clipStencil = [MTLStencilDescriptor new];
        clipStencil.stencilCompareFunction = MTLCompareFunctionEqual;
        clipStencil.stencilFailureOperation = MTLStencilOperationKeep;
        clipStencil.depthFailureOperation = MTLStencilOperationKeep;
        clipStencil.depthStencilPassOperation = MTLStencilOperationIncrementClamp;
        MTLDepthStencilDescriptor* clipDepth = [MTLDepthStencilDescriptor new];
        clipDepth.frontFaceStencil = clipStencil;
        clipDepth.backFaceStencil = clipStencil;
        clipStencilState = [device newDepthStencilStateWithDescriptor:clipDepth];
        auto pathState = [&](MTLCompareFunction compare, MTLStencilOperation frontOp,
                             MTLStencilOperation backOp) {
            MTLDepthStencilDescriptor* descriptor = [MTLDepthStencilDescriptor new];
            MTLStencilDescriptor* front = [MTLStencilDescriptor new];
            front.stencilCompareFunction = compare;
            front.depthStencilPassOperation = frontOp;
            MTLStencilDescriptor* back = [front copy];
            back.depthStencilPassOperation = backOp;
            descriptor.frontFaceStencil = front; descriptor.backFaceStencil = back;
            return [device newDepthStencilStateWithDescriptor:descriptor];
        };
        pathParityState = pathState(MTLCompareFunctionAlways, MTLStencilOperationInvert, MTLStencilOperationInvert);
        pathWindingState = pathState(MTLCompareFunctionAlways, MTLStencilOperationIncrementWrap, MTLStencilOperationDecrementWrap);
        pathCoverState = pathState(MTLCompareFunctionNotEqual, MTLStencilOperationKeep, MTLStencilOperationKeep);

        MTLSamplerDescriptor* sampler = [MTLSamplerDescriptor new];
        sampler.minFilter = MTLSamplerMinMagFilterLinear;
        sampler.magFilter = MTLSamplerMinMagFilterLinear;
        sampler.mipFilter = MTLSamplerMipFilterNotMipmapped;
        sampler.sAddressMode = sampler.tAddressMode = MTLSamplerAddressModeClampToEdge;
        linearSampler = [device newSamplerStateWithDescriptor:sampler];
        sampler.minFilter = MTLSamplerMinMagFilterNearest;
        sampler.magFilter = MTLSamplerMinMagFilterNearest;
        nearestSampler = [device newSamplerStateWithDescriptor:sampler];
        sampler.minFilter = MTLSamplerMinMagFilterLinear;
        sampler.magFilter = MTLSamplerMinMagFilterLinear;
        sampler.mipFilter = MTLSamplerMipFilterLinear;
        sampler.maxAnisotropy = 8;
        highQualitySampler = [device newSamplerStateWithDescriptor:sampler];
        customPipelines = [NSMutableDictionary dictionary];
        customConstantBytes = [NSMutableDictionary dictionary];
        failedCustomPipelines = [NSMutableDictionary dictionary];
        if(!persistentHeaps)persistentHeaps = [NSMutableArray array];
        return shapePipeline && shapeReplacePipeline && texturePipeline &&
            textureReplacePipeline && presentPipeline && yuvPipeline && effectPipeline && contourMaskPipeline && highlightPipeline && transitionPipeline &&
            clipPipeline && blurPipeline && defaultDepthStencilState && contentStencilState && clipStencilState && pathMaskPipeline &&
            pathParityState && pathWindingState && pathCoverState &&
            linearSampler && nearestSampler && highQualitySampler;
    }

    id<MTLRenderPipelineState> CustomPipeline(const char* hlsl,uint32_t& requiredBytes)
    {
        requiredBytes=0;lastShaderResult=JALIUM_OK;
        if(!hlsl||!*hlsl){lastShaderResult=JALIUM_ERROR_INVALID_ARGUMENT;return nil;}
        uint64_t hash=Fnv1a64(hlsl,std::strlen(hlsl));
#ifdef JALIUM_METAL_SHADER_CACHE_ABI
        constexpr const char* cacheAbi=JALIUM_METAL_SHADER_CACHE_ABI;
#else
        constexpr const char* cacheAbi="source-only-msl30000-v1";
#endif
        hash=Fnv1a64(cacheAbi,std::strlen(cacheAbi),hash);
        uint64_t registryId=device.registryID;hash=Fnv1a64(&registryId,sizeof(registryId),hash);
        const char* deviceName=device.name.UTF8String;if(deviceName)
            hash=Fnv1a64(deviceName,std::strlen(deviceName),hash);
        NSNumber* key=@(hash);
        id<MTLRenderPipelineState> cached=customPipelines[key];
        if(cached){requiredBytes=customConstantBytes[key].unsignedIntValue;return cached;}
        if(failedCustomPipelines[key]){lastShaderResult=static_cast<JaliumResult>(
            failedCustomPipelines[key].unsignedIntValue);return nil;}
        std::string msl,entry,errorText;
        auto failed=[&](){
            lastShaderResult=errorText.find("not linked")!=std::string::npos?
                JALIUM_ERROR_NOT_SUPPORTED:JALIUM_ERROR_INVALID_ARGUMENT;
            failedCustomPipelines[key]=@(lastShaderResult);
            NSLog(@"Jalium Metal pixel shader: %s",errorText.c_str());
            return static_cast<id<MTLRenderPipelineState>>(nil);
        };
        NSString* cacheDirectory=nil;NSArray<NSString*>* roots=NSSearchPathForDirectoriesInDomains(
            NSCachesDirectory,NSUserDomainMask,YES);
        if(roots.count){cacheDirectory=[roots[0] stringByAppendingPathComponent:
            @"Jalium/MetalShaders"];
            [NSFileManager.defaultManager createDirectoryAtPath:cacheDirectory
                withIntermediateDirectories:YES attributes:nil error:nil];}
        NSString* cachePath=cacheDirectory?[cacheDirectory stringByAppendingPathComponent:
            [NSString stringWithFormat:@"%016llx.metal",(unsigned long long)hash]]:nil;
        bool loadedFromDisk=false;
        if(cachePath){NSString* cachedSource=[NSString stringWithContentsOfFile:cachePath
                encoding:NSUTF8StringEncoding error:nil];
            if(cachedSource.length){msl=cachedSource.UTF8String;entry="jalium_custom_fragment";
                loadedFromDisk=std::sscanf(msl.c_str(),"// JaliumConstantBytes=%u",&requiredBytes)==1;
                if(!loadedFromDisk)msl.clear();}}
        if(msl.empty()&&!CompileMetalPixelShader(hlsl,msl,entry,errorText,&requiredBytes))return failed();
        NSError* error=nil;
        auto makeLibrary=[&](){return [device newLibraryWithSource:
            [NSString stringWithUTF8String:msl.c_str()] options:nil error:&error];};
        id<MTLLibrary> custom=makeLibrary();
        if(!custom&&loadedFromDisk){[NSFileManager.defaultManager removeItemAtPath:cachePath error:nil];
            msl.clear();entry.clear();errorText.clear();
            if(!CompileMetalPixelShader(hlsl,msl,entry,errorText,&requiredBytes))return failed();
            error=nil;custom=makeLibrary();loadedFromDisk=false;}
        if(!custom){errorText=error.localizedDescription.UTF8String?:"MSL compilation failed";return failed();}
        std::string cacheSource="// JaliumConstantBytes="+std::to_string(requiredBytes)+"\n"+msl;
        if(cachePath&&!loadedFromDisk&&!msl.empty())[[NSString stringWithUTF8String:cacheSource.c_str()]
            writeToFile:cachePath atomically:YES encoding:NSUTF8StringEncoding error:nil];
        id<MTLFunction> fragment=[custom newFunctionWithName:
            [NSString stringWithUTF8String:entry.c_str()]];
        id<MTLFunction> vertex=[library newFunctionWithName:@"jalium_vertex"];
        if(!fragment||!vertex){errorText="shader entry point missing";return failed();}
        MTLRenderPipelineDescriptor* descriptor=[MTLRenderPipelineDescriptor new];
        descriptor.vertexFunction=vertex;descriptor.fragmentFunction=fragment;
        descriptor.colorAttachments[0].pixelFormat=MTLPixelFormatBGRA8Unorm;
        descriptor.stencilAttachmentPixelFormat=MTLPixelFormatStencil8;
        descriptor.rasterSampleCount=pathMsaa;
        ConfigurePremultipliedBlend(descriptor.colorAttachments[0]);
        id<MTLRenderPipelineState> pipeline=[device newRenderPipelineStateWithDescriptor:descriptor error:&error];
        if(!pipeline){errorText=error.localizedDescription.UTF8String?:"pixel shader pipeline creation failed";return failed();}
        customPipelines[key]=pipeline;customConstantBytes[key]=@(requiredBytes);return pipeline;
    }

    void InvalidateDeviceTransform()
    {
        deviceTransform.reset();
        deviceToLocalTransform.reset();
    }

    Matrix3x2 DeviceTransform() const
    {
        if (!deviceTransform) {
            Matrix3x2 dpi;
            dpi.m11 = dpiX / 96.0f;
            dpi.m22 = dpiY / 96.0f;
            deviceTransform = Multiply(dpi, transforms.back());
        }
        return *deviceTransform;
    }

    const InverseTransform& DeviceToLocalTransform() const
    {
        if (!deviceToLocalTransform) {
            Matrix3x2 inverse;
            const bool invertible = Invert(DeviceTransform(), inverse);
            deviceToLocalTransform = InverseTransform{inverse, invertible};
        }
        return *deviceToLocalTransform;
    }

    bool EnsureSceneTexture()
    {
        if (sceneTexture && sceneTexture.width == pixelWidth &&
            sceneTexture.height == pixelHeight && stencilTexture &&
            stencilTexture.width == pixelWidth && stencilTexture.height == pixelHeight &&
            stencilTexture.sampleCount == pathMsaa &&
            (pathMsaa == 1 || (msaaTexture && msaaTexture.width == pixelWidth &&
                msaaTexture.height == pixelHeight && msaaTexture.sampleCount == pathMsaa &&
                msaaBaselineTexture && msaaBaselineTexture.width == pixelWidth &&
                msaaBaselineTexture.height == pixelHeight)))
            return true;
#if TARGET_OS_OSX
        if (sceneTexture && presentGate) presentGate->Invalidate();
#endif
        ResetMsaaContents();
        sceneTexture = CreateTexture(device, pixelWidth, pixelHeight);
        if(pathMsaa>1){MTLTextureDescriptor* multisample=[MTLTextureDescriptor new];
            multisample.textureType=MTLTextureType2DMultisample;
            multisample.pixelFormat=MTLPixelFormatBGRA8Unorm;
            multisample.width=pixelWidth;multisample.height=pixelHeight;
            multisample.sampleCount=pathMsaa;multisample.usage=MTLTextureUsageRenderTarget;
#if TARGET_OS_OSX
            multisample.storageMode=MTLStorageModePrivate;
#else
            multisample.storageMode=MTLStorageModeMemoryless;
#endif
            msaaTexture=[device newTextureWithDescriptor:multisample];
            msaaBaselineTexture=CreateTexture(device,pixelWidth,pixelHeight);
        }else{msaaTexture=nil;msaaBaselineTexture=nil;}
        MTLTextureDescriptor* stencil = [MTLTextureDescriptor new];
        stencil.textureType=pathMsaa>1?MTLTextureType2DMultisample:MTLTextureType2D;
        stencil.pixelFormat=MTLPixelFormatStencil8;stencil.width=pixelWidth;
        stencil.height=pixelHeight;stencil.sampleCount=pathMsaa;
        stencil.usage = MTLTextureUsageRenderTarget;
#if TARGET_OS_OSX
        stencil.storageMode = MTLStorageModePrivate;
#else
        // The complete clip stack is rebuilt whenever a render encoder starts,
        // so tile-local stencil never needs to leave on-chip memory.
        stencil.storageMode = MTLStorageModeMemoryless;
#endif
        stencilTexture = [device newTextureWithDescriptor:stencil];
        fullInvalidation = true;
        return sceneTexture != nil && stencilTexture != nil &&
            (pathMsaa==1||(msaaTexture!=nil&&msaaBaselineTexture!=nil));
    }

    void EndEncoder()
    {
        if (encoder) { [encoder endEncoding]; encoder = nil; }
        encoderPipeline = nil;
        encoderSampler = nil;
        encoderGradientStops = nil;
        encoderPathClipTexture = nil;
        encoderScissor = {};
        encoderUsesStencil = false;
        encoderUsesMsaa = false;
    }

    void SetEncoderPipeline(id<MTLRenderPipelineState> pipeline)
    {
        if (encoderPipeline == pipeline) return;
        [encoder setRenderPipelineState:pipeline];
        encoderPipeline = pipeline;
    }

    void SetEncoderSampler(id<MTLSamplerState> sampler)
    {
        if (encoderSampler == sampler) return;
        [encoder setFragmentSamplerState:sampler atIndex:0];
        encoderSampler = sampler;
    }

    void SetEncoderScissor(const MTLScissorRect& scissor)
    {
        if (!scissor.width || !scissor.height ||
            (encoderScissor.x == scissor.x && encoderScissor.y == scissor.y &&
             encoderScissor.width == scissor.width && encoderScissor.height == scissor.height))
            return;
        [encoder setScissorRect:scissor];
        encoderScissor = scissor;
    }

    void RestoreRetainedCapture()
    {
        currentTarget = captureStack.back().first;
        captureStack.pop_back();
        clips = std::move(retainedClipStack.back());
        retainedClipStack.pop_back();
        UpdateClipScissor();
    }

    void WillChangeClip()
    {
        FlushVello();
        // Built-in fragments evaluate the complete small clip stack directly.
        // Keep their encoder open; deep stacks and custom shaders use stencil.
        if (encoderUsesStencil || clips.size() >= kMaxShaderClips) EndEncoder();
    }

    void UpdateClipScissor()
    {
        MTLScissorRect scissor = CurrentScissor();
        velloEncoder.SetScissor(static_cast<float>(scissor.x), static_cast<float>(scissor.y),
            static_cast<float>(scissor.x + scissor.width),
            static_cast<float>(scissor.y + scissor.height));
        if (encoder) {
            SetEncoderScissor(scissor);
            BindPathClip();
        }
    }

    void RefreshTopClip()
    {
        auto& clip = clips.back();
        clip.scissorBounds = clips.size() > 1
            ? clips[clips.size() - 2].scissorBounds : MetalScissorBounds::Unbounded();
        if (!clip.exclude) {
            const auto& bounds = clip.deviceRect;
            clip.scissorBounds.Intersect(MetalScissorBounds::FromRect(
                bounds.x, bounds.y, bounds.width, bounds.height));
        }
        UpdateClipScissor();
    }

    void AppendClip(ClipState clip)
    {
        clip.activePathMask = clip.pathMask ? clip.pathMask.get() : CurrentPathClip();
        clips.push_back(std::move(clip));
        RefreshTopClip();
    }

    void PushBoxClip(float x, float y, float w, float h, bool aliased)
    {
        WillChangeClip();
        ClipState clip;
        auto transform = DeviceTransform();
        clip.localRect = {x, y, w, h};
        clip.deviceRect = TransformBounds(transform, x, y, w, h);
        clip.deviceToLocal = DeviceToLocalTransform().matrix;
        clip.aliased = aliased;
        clip.scissorOnly = aliased && IsAlignedAliasedScissor(transform, clip.localRect);
        AppendClip(std::move(clip));
    }

    void PushEllipticalClip(const JaliumEllipticalRectClip& c, bool exclude)
    {
        WillChangeClip();
        ClipState clip;
        auto transform = DeviceTransform();
        clip.localRect = {c.x, c.y, c.width, c.height};
        clip.deviceRect = c.edges == 15
            ? TransformBounds(transform, c.x, c.y, c.width, c.height)
            : RectF{0, 0, static_cast<float>(pixelWidth), static_cast<float>(pixelHeight)};
        const auto& inverse = DeviceToLocalTransform();
        clip.deviceToLocal = inverse.matrix;
        if (!inverse.invertible) {
            clip.localRect.width = clip.localRect.height = 0;
            clip.deviceRect = {};
        }
        for (size_t i = 0; i < 4; ++i) {
            clip.radii[i] = c.radiusX[i];
            clip.radiiY[i] = c.radiusY[i];
        }
        clip.edges = c.edges;
        clip.rounded = true;
        clip.exclude = exclude;
        AppendClip(std::move(clip));
    }

    void PushRoundedClip(float x, float y, float w, float h, float rx, float ry, bool exclude)
    {
        auto contour = RoundedContour(x, y, w, h, rx, rx, rx, rx);
        for (float& radius : contour.radiusY)
            radius = std::max(ry, 0.0f);
        PushEllipticalClip(contour, exclude);
    }

    void ApplyContentStencil(id<MTLRenderCommandEncoder> targetEncoder)
    {
        [targetEncoder setDepthStencilState:encoderUsesStencil ? contentStencilState : defaultDepthStencilState];
        if (encoderUsesStencil) [targetEncoder setStencilReferenceValue:static_cast<uint32_t>(
            std::min<size_t>(clips.size(), 255))];
    }

    void EncodeStencilStack()
    {
        if (clips.empty() || !clipPipeline || !clipStencilState)
            return;
        for (size_t i = 0; i < clips.size() && i < 255; ++i) {
            const ClipState& clip = clips[i];
            MetalShaderParams p{};
            p[0] = static_cast<float>(pixelWidth);
            p[1] = static_cast<float>(pixelHeight);
            p[kClipCountParam] = 1.0f;
            clip.WriteShaderParams(p.data() + kClipBaseParam);

            MetalQuad vertices;
            if (clip.exclude) {
                vertices = DeviceQuad(0, 0, static_cast<float>(pixelWidth),
                    static_cast<float>(pixelHeight));
            } else {
                constexpr float edge = 2.0f;
                vertices = DeviceQuad(clip.deviceRect.x - edge,
                    clip.deviceRect.y - edge, clip.deviceRect.width + edge * 2,
                    clip.deviceRect.height + edge * 2);
            }
            NSUInteger offset = 0;
            if (!UploadVertices(vertices.data(), vertices.size(), offset)) return;
            SetEncoderPipeline(clipPipeline);
            if (clip.pathMask) {
                p[30] = 1; p[31] = clip.pathMask->bounds.x; p[32] = clip.pathMask->bounds.y;
                p[33] = clip.pathMask->bounds.w; p[34] = clip.pathMask->bounds.h;
            }
            SetEncoderPathTexture(clip.pathMask && clip.pathMask->texture
                ? clip.pathMask->texture : whiteClipTexture);
            [encoder setDepthStencilState:clipStencilState];
            [encoder setStencilReferenceValue:static_cast<uint32_t>(i)];
            [encoder setVertexBuffer:frame->vertices offset:offset atIndex:0];
            [encoder setFragmentBytes:p.data() length:FragmentParamByteCount(p) atIndex:0];
            [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0
                vertexCount:static_cast<NSUInteger>(vertices.size())];
        }
    }

    MTLScissorRect CurrentScissor() const
    {
        auto bounds = currentTarget == sceneTexture && !fullInvalidation && damageBounds
            ? *damageBounds : MetalScissorBounds::Unbounded();
        if (!clips.empty())
            bounds.Intersect(clips.back().scissorBounds);
        const auto scissor = bounds.RoundOut(pixelWidth, pixelHeight);
        return {scissor.x, scissor.y, scissor.width, scissor.height};
    }

    void ResetMsaaContents()
    {
        msaaContentsTarget = nil;
        msaaSamples = {};
        msaaStaleBounds = {};
    }

    id<MTLRenderCommandEncoder> EnsureEncoder(bool clear = false,
        MTLClearColor color = MTLClearColorMake(0, 0, 0, 0), bool sampleIndependent = false,
        const MetalScissorBounds* drawBounds = nullptr, const MTLScissorRect* knownScissor = nullptr)
    {
        if (!flushingVello && vello && vello->IsReady() &&
            velloEncoder.HasWork()) {
            FlushVello();
            knownScissor = nullptr;
        }
        const auto scissor = knownScissor ? *knownScissor : CurrentScissor();
        MetalScissorPixels affected{scissor.x, scissor.y, scissor.width, scissor.height};
        if (!clear && affected.Empty()) return nil;
        const bool needsStencil = clips.size() > kMaxShaderClips;
        const bool sameMsaaTarget = TARGET_OS_OSX && pathMsaa > 1 && currentTarget &&
            msaaContentsTarget == currentTarget;
        const bool drawNeedsMsaa = pathMsaa > 1 && (!TARGET_OS_OSX || needsStencil || !sampleIndependent);
        if (TARGET_OS_OSX && pathMsaa > 1 && (drawNeedsMsaa || sameMsaaTarget) && drawBounds &&
            std::isfinite(drawBounds->left) && std::isfinite(drawBounds->top) &&
            std::isfinite(drawBounds->right) && std::isfinite(drawBounds->bottom)) {
            affected = affected.Intersection(drawBounds->RoundOut(pixelWidth, pixelHeight));
        }
        // Draw directly into the resolve texture where all historical samples
        // agree. Record those writes so a later MSAA pass can restore them.
        const bool preserveSamples = sameMsaaTarget && (clear
            ? !msaaSamples.Empty() : msaaSamples.Intersects(affected));
        const bool useMsaa = drawNeedsMsaa || preserveSamples;
        auto recordWrite = [&] {
            if (!TARGET_OS_OSX || msaaContentsTarget != currentTarget) return;
            if (encoderUsesMsaa) {
                // Custom draws can also request an encoder that clears before drawing.
                if (drawNeedsMsaa && (!clear || !sampleIndependent)) msaaSamples.Include(affected);
            } else if (!clear) {
                msaaStaleBounds.Include(affected);
            }
        };
        if (encoder && !clear && (!needsStencil || encoderUsesStencil) &&
            (!useMsaa || encoderUsesMsaa)) {
            recordWrite();
            return encoder;
        }
        EndEncoder();
        if (!commandBuffer || !currentTarget) return nil;
        const bool preserveMsaa = useMsaa && !clear && sameMsaaTarget;
        const MetalScissorPixels baseline = useMsaa && !clear
            ? (preserveMsaa ? msaaStaleBounds : MetalScissorPixels{0, 0, pixelWidth, pixelHeight})
            : MetalScissorPixels{};
        NSUInteger baselineOffset = 0;
        if (!baseline.Empty()) {
            const auto quad = DeviceQuad(0, 0, static_cast<float>(pixelWidth),
                static_cast<float>(pixelHeight));
            if (!UploadVertices(quad.data(), quad.size(), baselineOffset)) return nil;
            id<MTLBlitCommandEncoder> baselineBlit = [commandBuffer blitCommandEncoder];
            if (!baselineBlit) return nil;
            const auto origin = MTLOriginMake(baseline.x, baseline.y, 0);
            [baselineBlit copyFromTexture:currentTarget sourceSlice:0 sourceLevel:0
                sourceOrigin:origin sourceSize:MTLSizeMake(baseline.width, baseline.height, 1)
                toTexture:msaaBaselineTexture destinationSlice:0 destinationLevel:0
                destinationOrigin:origin];
            [baselineBlit endEncoding];
        }
        MTLRenderPassDescriptor* pass = [MTLRenderPassDescriptor renderPassDescriptor];
        pass.colorAttachments[0].texture = useMsaa ? msaaTexture : currentTarget;
        pass.colorAttachments[0].resolveTexture = useMsaa ? currentTarget : nil;
        pass.colorAttachments[0].loadAction = useMsaa ?
            (preserveMsaa ? MTLLoadActionLoad : MTLLoadActionClear):
            (clear ? MTLLoadActionClear : MTLLoadActionLoad);
#if TARGET_OS_OSX
        pass.colorAttachments[0].storeAction = useMsaa ?
            MTLStoreActionStoreAndMultisampleResolve:MTLStoreActionStore;
#else
        pass.colorAttachments[0].storeAction = useMsaa ?
            MTLStoreActionMultisampleResolve:MTLStoreActionStore;
#endif
        pass.colorAttachments[0].clearColor = color;
        if (useMsaa || pathMsaa == 1) {
            pass.stencilAttachment.texture = stencilTexture;
            pass.stencilAttachment.loadAction = MTLLoadActionClear;
            pass.stencilAttachment.storeAction = MTLStoreActionDontCare;
            pass.stencilAttachment.clearStencil = 0;
        }
        encoder = [commandBuffer renderCommandEncoderWithDescriptor:pass];
        if (encoder) {
            // Every draw in this encoder uses the same screen-space vertex extent.
            const float targetSize[] = {static_cast<float>(pixelWidth), static_cast<float>(pixelHeight)};
            [encoder setVertexBytes:targetSize length:sizeof(targetSize) atIndex:1];
            SetEncoderPathTexture(whiteClipTexture);
            encoder.label = useMsaa ? @"Jalium multisampled color pass" : @"Jalium color pass";
            encoderUsesStencil = needsStencil;
            encoderUsesMsaa = useMsaa;
            if (useMsaa) {
                msaaContentsTarget = currentTarget;
                if (!preserveMsaa) msaaSamples = {};
                msaaStaleBounds = {};
            } else if (clear && sameMsaaTarget) {
                ResetMsaaContents();
            }
            if (!baseline.Empty()) {
                MetalShaderParams params{};
                params[0] = static_cast<float>(pixelWidth);
                params[1] = static_cast<float>(pixelHeight);
                params[17] = 1;
                SetEncoderPipeline(textureReplacePipeline);
                [encoder setVertexBuffer:frame->vertices offset:baselineOffset atIndex:0];
                [encoder setFragmentBytes:params.data() length:FragmentParamByteCount(params) atIndex:0];
                [encoder setFragmentTexture:msaaBaselineTexture atIndex:0];
                SetEncoderSampler(nearestSampler);
                if (frame->gpuRetainedObjects)
                    [frame->gpuRetainedObjects addObject:msaaBaselineTexture];
                // Restore resolved pixels only where no individual samples
                // need to survive. A direct write can be between sampled draws.
                msaaSamples.ForEachUncovered(baseline, [&](const MetalScissorPixels& region) {
                    const MTLScissorRect restore{region.x, region.y, region.width, region.height};
                    SetEncoderScissor(restore);
                    [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:6];
                });
            }
            SetEncoderScissor(scissor);
            // Stencil clip changes end this encoder. Regular clip changes update
            // only the scissor and the bound path texture in UpdateClipScissor.
            if (encoderUsesStencil) EncodeStencilStack();
            ApplyContentStencil(encoder);
            BindPathClip();
            recordWrite();
        }
        return encoder;
    }

    bool UploadVertices(const MetalVertex* vertices, size_t count,
        NSUInteger& offsetOut)
    {
        if (!frame || !vertices || count == 0) return false;
        const size_t bytes = count * sizeof(MetalVertex);
        const size_t aligned = (frame->offset + 15u) & ~size_t(15u);
        if (!frame->vertices || aligned + bytes > frame->capacity) {
            size_t required = std::max(kInitialVertexBytes, aligned + bytes);
            required = NextPowerOfTwo(static_cast<uint32_t>(
                std::min<size_t>(required, std::numeric_limits<uint32_t>::max())));
            if (frame->vertices) [frame->retiredBuffers addObject:frame->vertices];
            frame->vertices = [device newBufferWithLength:required
                options:MTLResourceStorageModeShared];
            frame->capacity = frame->vertices ? required : 0;
            frame->offset = 0;
        }
        if (!frame->vertices || bytes > frame->capacity) return false;
        offsetOut = static_cast<NSUInteger>(frame->offset);
        std::memcpy(static_cast<uint8_t*>(frame->vertices.contents) + frame->offset,
            vertices, bytes);
        frame->offset += bytes;
        return true;
    }

    id<MTLBuffer> GradientStops(const std::vector<JaliumGradientStop>& stops) const
    {
        if (stops.empty()) return emptyGradientStops;
        const size_t bytes = stops.size() * sizeof(JaliumGradientStop);
        const uint64_t key = Fnv1a64(stops.data(), bytes);
        auto found = gradientCache.find(key);
        if (found != gradientCache.end() && found->second.source.size() == stops.size() &&
            std::memcmp(found->second.source.data(), stops.data(), bytes) == 0) {
            found->second.lastUse = ++gradientClock;
            return found->second.buffer;
        }
        auto sorted = stops;
        std::stable_sort(sorted.begin(), sorted.end(), [](const auto& a, const auto& b) {
            return a.position < b.position;
        });
        std::vector<float> values;
        values.reserve(stops.size() * 5);
        for (const auto& stop : sorted)
            values.insert(values.end(), {stop.position,stop.r,stop.g,stop.b,stop.a});
        id<MTLBuffer> buffer = [device newBufferWithBytes:values.data()
            length:values.size()*sizeof(float) options:MTLResourceStorageModeShared];
        if (!buffer || bytes > 64u*1024u) return buffer;
        if (found != gradientCache.end()) {
            gradientCacheBytes -= found->second.source.size()*sizeof(JaliumGradientStop);
            gradientCache.erase(found);
        }
        gradientCache.emplace(key, GradientEntry{stops,buffer,++gradientClock});
        gradientCacheBytes += bytes;
        while (gradientCache.size() > 128 || gradientCacheBytes > 4u*1024u*1024u) {
            auto victim = gradientCache.begin();
            for (auto it = gradientCache.begin(); it != gradientCache.end(); ++it)
                if (it->second.lastUse < victim->second.lastUse) victim = it;
            gradientCacheBytes -= victim->second.source.size()*sizeof(JaliumGradientStop);
            gradientCache.erase(victim);
        }
        return buffer;
    }

    void PopulateBrush(MetalShaderParams& p, Brush* brush) const
    {
        p[3] = 0;
        p[4] = p[5] = p[6] = 0; p[7] = 1;
        if (auto* solid = dynamic_cast<MetalSolidBrush*>(brush)) {
            p[4] = solid->r; p[5] = solid->g; p[6] = solid->b; p[7] = solid->a;
            return;
        }
        const std::vector<JaliumGradientStop>* stops = nullptr;
        uint32_t spread = 0;
        uint32_t interpolation = 1;
        if (auto* linear = dynamic_cast<MetalLinearGradientBrush*>(brush)) {
            p[3] = 1; p[36] = linear->startX; p[37] = linear->startY;
            p[38] = linear->endX; p[39] = linear->endY;
            stops = &linear->stops; spread = linear->spreadMethod; interpolation = linear->colorInterpolationMode;
        } else if (auto* radial = dynamic_cast<MetalRadialGradientBrush*>(brush)) {
            p[3] = 2; p[36] = radial->centerX; p[37] = radial->centerY;
            p[38] = radial->radiusX; p[39] = radial->radiusY;
            p[40] = radial->originX; p[41] = radial->originY;
            p[53] = static_cast<float>(radial->radialFlags); p[54] = radial->focalRadius;
            if ((radial->radialFlags&2) && radial->spreadMethod!=0)
                AverageGradientStops(radial->stops.data(), static_cast<uint32_t>(radial->stops.size()),
                radial->colorInterpolationMode, p[55], p[56], p[57], p[58]);
            stops = &radial->stops; spread = radial->spreadMethod; interpolation = radial->colorInterpolationMode;
        }
        if (!stops) return;
        const auto* coordinates = dynamic_cast<const GradientPaintTransformState*>(brush);
        const JaliumMatrix inverse = coordinates ? coordinates->userToGradient : JaliumMatrix{1,0,0,1,0,0};
        p[47]=inverse.m11;p[48]=inverse.m12;p[49]=inverse.m21;
        p[50]=inverse.m22;p[51]=inverse.m31;p[52]=inverse.m32;
        p[44] = static_cast<float>(spread);
        p[46] = static_cast<float>(interpolation);
        p.gradientStops = GradientStops(*stops);
        p[45] = p.gradientStops ? static_cast<float>(stops->size()) : 0;
    }

    MetalShaderParams Params(Brush* brush, uint32_t primitive) const
    {
        MetalShaderParams p{};
        p[0] = static_cast<float>(pixelWidth); p[1] = static_cast<float>(pixelHeight);
        p[2] = static_cast<float>(primitive); p[17] = opacity;
        const auto& inverse = DeviceToLocalTransform().matrix;
        p[20] = inverse.m11; p[21] = inverse.m12; p[22] = inverse.m21;
        p[23] = inverse.m22; p[24] = inverse.dx; p[25] = inverse.dy;
        if (auto mask = CurrentPathClip()) {
            p[30] = 1; p[31] = mask->bounds.x; p[32] = mask->bounds.y;
            p[33] = mask->bounds.w; p[34] = mask->bounds.h;
        }
        // Keep the innermost clips when an adversarial tree exceeds the shader
        // fast-path depth. The stencil fallback handles the complete stack;
        // these constants supply the antialiased edge coverage.
        const size_t first = clips.size() - std::min(clips.size(), kMaxShaderClips);
        size_t clipCount = 0;
        for (size_t i = first; i < clips.size(); ++i) {
            const ClipState& clip = clips[i];
            // The hardware scissor already enforces this exact hard boundary.
            if (!clip.scissorOnly)
                clip.WriteShaderParams(p.data() + kClipBaseParam + clipCount++ * kClipParamStride);
        }
        p[kClipCountParam] = static_cast<float>(clipCount);
        PopulateBrush(p, brush);
        return p;
    }

    const PathClipMask* CurrentPathClip() const
    {
        return clips.empty() ? nullptr : clips.back().activePathMask;
    }

    void SetEncoderPathTexture(id<MTLTexture> texture)
    {
        if (encoderPathClipTexture == texture) return;
        [encoder setFragmentTexture:texture atIndex:30];
        encoderPathClipTexture = texture;
        if (frame && texture && texture != whiteClipTexture)
            [frame->gpuRetainedObjects addObject:texture];
    }

    void BindPathClip()
    {
        auto mask = CurrentPathClip();
        SetEncoderPathTexture(mask && mask->texture ? mask->texture : whiteClipTexture);
    }

    bool Draw(std::span<const MetalVertex> vertices,
        id<MTLRenderPipelineState> pipeline, MetalShaderParams& params,
        id<MTLTexture> texture = nil, id<MTLSamplerState> sampler = nil,
        id<MTLTexture> backdrop = nil, id<MTLRenderPipelineState> singleSamplePipeline = nil)
    {
        if (vertices.empty() || !pipeline) return false;
        const MTLScissorRect scissor = CurrentScissor();
        if (scissor.width == 0 || scissor.height == 0) return false;
        float left = vertices.front().x, right = left;
        float top = vertices.front().y, bottom = top;
        for (const MetalVertex& vertex : vertices) {
            left = std::min(left, vertex.x); right = std::max(right, vertex.x);
            top = std::min(top, vertex.y); bottom = std::max(bottom, vertex.y);
        }
        if (right <= scissor.x || bottom <= scissor.y ||
            left >= scissor.x + scissor.width || top >= scissor.y + scissor.height)
            return false;
        const MetalScissorBounds drawBounds{left, top, right, bottom};
        id<MTLRenderCommandEncoder> e = EnsureEncoder(false, {}, singleSamplePipeline != nil, &drawBounds, &scissor);
        if (!e) return false;
        NSUInteger offset = 0;
        if (!UploadVertices(vertices.data(), vertices.size(), offset)) return false;
        SetEncoderPipeline(!encoderUsesMsaa && singleSamplePipeline ? singleSamplePipeline : pipeline);
        [e setVertexBuffer:frame->vertices offset:offset atIndex:0];
        [e setFragmentBytes:params.data() length:FragmentParamByteCount(params) atIndex:0];
        id<MTLBuffer> stops = params.gradientStops ?: emptyGradientStops;
        if (encoderGradientStops != stops) {
            [e setFragmentBuffer:stops offset:0 atIndex:1];
            encoderGradientStops = stops;
            if (frame && stops) [frame->gpuRetainedObjects addObject:stops];
        }
        if (texture) {
            [e setFragmentTexture:texture atIndex:0];
            if(frame&&frame->gpuRetainedObjects)[frame->gpuRetainedObjects addObject:texture];
        }
        if (sampler) SetEncoderSampler(sampler);
        if (backdrop) {
            [e setFragmentTexture:backdrop atIndex:1];
            if (frame) [frame->gpuRetainedObjects addObject:backdrop];
        }
        [e drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0
            vertexCount:static_cast<NSUInteger>(vertices.size())];
        return true;
    }

    MetalQuad Quad(float x, float y, float w, float h,
        float u0 = 0, float v0 = 0, float u1 = 1, float v1 = 1) const
    {
        Matrix3x2 transform = DeviceTransform();
        float x0, y0, x1, y1, x2, y2, x3, y3;
        Transform(transform, x, y, x0, y0);
        Transform(transform, x + w, y, x1, y1);
        Transform(transform, x + w, y + h, x2, y2);
        Transform(transform, x, y + h, x3, y3);
        return {{{x0,y0,u0,v0},{x1,y1,u1,v0},{x2,y2,u1,v1},
                 {x0,y0,u0,v0},{x2,y2,u1,v1},{x3,y3,u0,v1}}};
    }

    static MetalQuad DeviceQuad(float x, float y, float w, float h,
        float u0 = 0, float v0 = 0, float u1 = 1, float v1 = 1)
    {
        return {{{x,y,u0,v0},{x+w,y,u1,v0},{x+w,y+h,u1,v1},
                 {x,y,u0,v0},{x+w,y+h,u1,v1},{x,y+h,u0,v1}}};
    }

    std::shared_ptr<const CachedPathGeometry> PathContours(float startX, float startY,
        const float* commands, uint32_t length)
    {
        if (!std::isfinite(startX) || !std::isfinite(startY)) return {};
        for (uint32_t i = 0; i < length;) {
            const float tag = commands[i];
            uint32_t size = tag == 0 || tag == 2 ? 3 : tag == 1 ? 7 :
                tag == 3 ? 5 : tag == 4 ? 8 : tag == 5 ? 1 : tag == 6 || tag == 8 ? 2 : tag == 7 ? 4 : 0;
            if (!size || size > length - i) return {};
            for (uint32_t j = 1; j < size; ++j)
                if (!std::isfinite(commands[i + j])) return {};
            if (tag == 6 || tag == 7 || tag == 8)
                for (uint32_t j = 1; j < size; ++j)
                    if (commands[i + j] < 0 || commands[i + j] > 3 ||
                        commands[i + j] != std::floor(commands[i + j])) return {};
            i += size;
        }
        const auto t = DeviceTransform();
        const float scale = MaxScaleFromMatrix(t.m11, t.m12, t.m21, t.m22);
        if (!(scale > 0) || !std::isfinite(scale)) return {};
        const uint32_t bucket = ScaleBucketFromMaxScale(scale);
        const uint64_t key = HashPathInput(startX, startY, commands, length, 0, bucket);
        if (auto cached = pathCache.FindAndTouch(key)) return cached->entry;
        // Use the upper edge of the scale bucket, so a cache hit never loosens
        // the promised device-pixel curve error under animation or rotation.
        const float upperScale = std::exp2((static_cast<int32_t>(bucket) + 0.5f) * 0.25f);
        auto geometry = std::make_shared<CachedPathGeometry>();
        geometry->contours = FlattenPathToContours(startX, startY, commands, length,
            std::max(1e-6f, 0.125f / upperScale));
        size_t coordinates = 0;
        for (const auto& c : geometry->contours) coordinates += c.points.size();
        // Bound entry count and payloads (64 MiB of coordinates plus metadata).
        if (coordinates <= 65536) pathCache.Insert(key, geometry);
        return geometry;
    }

    static bool StencilWindingFits(const std::vector<Contour>& contours)
    {
        // Stencil8 winding wraps at 256. Bound the possible final winding by
        // the number of upward edges active at any y; overflow takes the exact
        // integer scanline route instead. Downward counts equal upward counts
        // after implicit closure, including self-intersecting contours.
        std::vector<std::pair<float, int>> events;
        for (const auto& contour : contours) {
            const uint32_t n = contour.VertexCount();
            if (n < 3) continue;
            for (uint32_t i = 0; i < n; ++i) {
                float a = contour.Y(i), b = contour.Y((i + 1) % n);
                if (a < b) { events.emplace_back(a, 1); events.emplace_back(b, -1); }
            }
        }
        std::sort(events.begin(), events.end()); // removals precede additions
        int count = 0;
        for (const auto& event : events) {
            count += event.second;
            if (count >= 256) return false;
        }
        return true;
    }

    bool FillStencilContours(const std::vector<Contour>& contours, Brush* brush,
        FillRule rule, const PixelRect& bounds)
    {
        if (!frame || !commandBuffer || !pathMaskPipeline || !bounds.w || !bounds.h) return false;
        const uint32_t w = (static_cast<uint32_t>(bounds.w) + 31) & ~31u;
        const uint32_t h = (static_cast<uint32_t>(bounds.h) + 31) & ~31u;
        if (!frame->pathMask || frame->pathMask.width < w || frame->pathMask.height < h ||
            frame->pathStencil.sampleCount != pathMsaa) {
            frame->pathMask = CreateTexture(device, w, h);
            auto create = [&](MTLPixelFormat format) {
                MTLTextureDescriptor* descriptor = [MTLTextureDescriptor
                    texture2DDescriptorWithPixelFormat:format width:w height:h mipmapped:NO];
                descriptor.textureType = MTLTextureType2DMultisample;
                descriptor.sampleCount = pathMsaa;
                descriptor.storageMode = MTLStorageModePrivate;
                descriptor.usage = MTLTextureUsageRenderTarget;
                return [device newTextureWithDescriptor:descriptor];
            };
            frame->pathMaskMsaa = create(MTLPixelFormatBGRA8Unorm);
            frame->pathStencil = create(MTLPixelFormatStencil8);
        }
        if (!frame->pathMask || !frame->pathMaskMsaa || !frame->pathStencil) return false;
        EndEncoder();
        MTLRenderPassDescriptor* pass = [MTLRenderPassDescriptor renderPassDescriptor];
        pass.colorAttachments[0].texture = frame->pathMaskMsaa;
        pass.colorAttachments[0].resolveTexture = frame->pathMask;
        pass.colorAttachments[0].loadAction = MTLLoadActionClear;
        pass.colorAttachments[0].storeAction = MTLStoreActionMultisampleResolve;
        pass.colorAttachments[0].clearColor = MTLClearColorMake(0, 0, 0, 0);
        pass.stencilAttachment.texture = frame->pathStencil;
        pass.stencilAttachment.loadAction = MTLLoadActionClear;
        pass.stencilAttachment.storeAction = MTLStoreActionDontCare;
        pass.stencilAttachment.clearStencil = 0;
        id<MTLRenderCommandEncoder> maskEncoder = [commandBuffer renderCommandEncoderWithDescriptor:pass];
        if (!maskEncoder) return false;
        [maskEncoder setFragmentTexture:whiteClipTexture atIndex:30];
        [maskEncoder setFragmentBuffer:emptyGradientStops offset:0 atIndex:1];
        MetalShaderParams params{};
        params[0] = frame->pathMask.width; params[1] = frame->pathMask.height;
        params[4] = params[5] = params[6] = params[7] = params[17] = 1;
        params[20] = params[23] = 1;
        std::vector<MetalVertex> fans;
        // One signed fan per contour. A single anchor for every edge works for
        // holes, intersecting siblings and self-intersections without ear cuts.
        for (const auto& contour : contours) {
            const auto n = contour.VertexCount();
            if (n < 3) continue;
            MetalVertex anchor{contour.X(0) - bounds.x, contour.Y(0) - bounds.y, 0, 0};
            for (uint32_t i = 1; i + 1 < n; ++i) {
                fans.push_back(anchor);
                fans.push_back({contour.X(i) - bounds.x, contour.Y(i) - bounds.y, 0, 0});
                fans.push_back({contour.X(i + 1) - bounds.x, contour.Y(i + 1) - bounds.y, 0, 0});
            }
        }
        auto encode = [&](std::span<const MetalVertex> vertices,
                          id<MTLRenderPipelineState> pipeline, id<MTLDepthStencilState> state) {
            NSUInteger offset = 0;
            if (!UploadVertices(vertices.data(), vertices.size(), offset)) return;
            [maskEncoder setRenderPipelineState:pipeline];
            [maskEncoder setDepthStencilState:state];
            [maskEncoder setStencilReferenceValue:0];
            [maskEncoder setVertexBuffer:frame->vertices offset:offset atIndex:0];
            [maskEncoder setVertexBytes:params.data() length:2 * sizeof(float) atIndex:1];
            [maskEncoder setFragmentBytes:params.data() length:FragmentParamByteCount(params) atIndex:0];
            [maskEncoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:vertices.size()];
        };
        encode(fans, clipPipeline, rule == FillRule::EvenOdd ? pathParityState : pathWindingState);
        encode(DeviceQuad(0, 0, bounds.w, bounds.h), shapeReplacePipeline, pathCoverState);
        [maskEncoder endEncoding];
        // The independent mask pass never changes the target's clip stencil.
        // EnsureEncoder restores deep clips, dirty scissoring and capture state.
        auto quad = DeviceQuad(bounds.x, bounds.y, bounds.w, bounds.h, 0, 0,
            float(bounds.w) / frame->pathMask.width, float(bounds.h) / frame->pathMask.height);
        auto colorParams = Params(brush, 0);
        return Draw(quad, pathMaskPipeline, colorParams, frame->pathMask, nearestSampler,
            nil, singleSamplePathMaskPipeline);
    }

    void FillContours(const std::vector<Contour>& source, Brush* brush,
        FillRule rule, int32_t edgeMode = -1)
    {
        if (!drawing || !brush || source.empty()) return;
        FlushVello();
        const MTLScissorRect scissor = CurrentScissor();
        if (!scissor.width || !scissor.height) return;
        auto transform = DeviceTransform();
        // Analytic icon coverage is expensive to rebuild on every redraw. Keep
        // its exact fractional pixel phase, but factor out integral translation
        // so scrolling can reuse it. Color, opacity and clipping remain dynamic
        // GPU state, and must never be baked into these coverage vertices.
        float offsetX = 0, offsetY = 0;
        const bool cacheableTransform = std::isfinite(transform.dx) && std::isfinite(transform.dy) &&
            std::abs(transform.dx) < 1e7f && std::abs(transform.dy) < 1e7f;
        if (cacheableTransform) {
            offsetX = std::floor(transform.dx); offsetY = std::floor(transform.dy);
            transform.dx -= offsetX; transform.dy -= offsetY;
        }
        uint64_t coverageKey = Fnv1a64(&rule, sizeof(rule));
        const bool aliased = edgeMode == 1;
        coverageKey = Fnv1a64(&aliased, sizeof(aliased), coverageKey);
        coverageKey = Fnv1a64(&pathMsaa, sizeof(pathMsaa), coverageKey);
        coverageKey = Fnv1a64(&transform, sizeof(transform), coverageKey);
        for (const auto& contour : source) {
            const size_t count = contour.points.size();
            coverageKey = Fnv1a64(&count, sizeof(count), coverageKey);
            coverageKey = Fnv1a64(contour.points.data(), count * sizeof(float), coverageKey);
        }
        auto drawCoverage = [&](const std::vector<MetalVertex>& cached) {
            auto vertices = cached;
            for (auto& vertex : vertices) { vertex.x += offsetX; vertex.y += offsetY; }
            auto params = Params(brush, 0);
            params[26] = 1;
            Draw(vertices, shapePipeline, params, nil, nil, nil, singleSampleShapePipeline);
        };
        if (cacheableTransform) {
            auto found = fillCoverageCache.find(coverageKey);
            if (found != fillCoverageCache.end()) {
                fillCoverageLru.splice(fillCoverageLru.begin(), fillCoverageLru, found->second);
                drawCoverage(found->second->second.vertices);
                return;
            }
        }
        std::vector<Contour> contours = source;
        float minX = INFINITY, minY = INFINITY, maxX = -INFINITY, maxY = -INFINITY;
        for (auto& contour : contours) {
            for (size_t i = 0; i + 1 < contour.points.size(); i += 2) {
                float x, y;
                Transform(transform, contour.points[i], contour.points[i + 1], x, y);
                if (!std::isfinite(x) || !std::isfinite(y)) return;
                contour.points[i] = x; contour.points[i + 1] = y;
                minX = std::min(minX, x); minY = std::min(minY, y);
                maxX = std::max(maxX, x); maxY = std::max(maxY, y);
            }
        }
        PixelRect bounds{static_cast<int>(scissor.x - offsetX), static_cast<int>(scissor.y - offsetY),
            static_cast<int>(scissor.width), static_cast<int>(scissor.height), 1};
        // Bound the cache to UI-sized paths. Large artwork retains the clipped
        // stencil/scanline route and cannot allocate a giant offscreen payload.
        const bool cacheCoverage = cacheableTransform && minX < maxX && minY < maxY &&
            maxX - minX <= 2048 && maxY - minY <= 2048 &&
            std::abs(minX) < 1e7f && std::abs(minY) < 1e7f &&
            std::abs(maxX) < 1e7f && std::abs(maxY) < 1e7f;
        if (cacheCoverage) {
            const int left = static_cast<int>(std::floor(minX));
            const int top = static_cast<int>(std::floor(minY));
            bounds = {left, top, int(std::ceil(maxX)) - left, int(std::ceil(maxY)) - top, 1};
        }
        minX = std::max(minX, float(bounds.x)); minY = std::max(minY, float(bounds.y));
        maxX = std::min(maxX, float(bounds.x + bounds.w)); maxY = std::min(maxY, float(bounds.y + bounds.h));
        if (!(minX < maxX) || !(minY < maxY)) return;
        if (edgeMode != 1 && edgeMode != 2 && pathMsaa > 1 &&
            !PreferAnalyticFill(maxX - minX, maxY - minY) &&
            (rule == FillRule::EvenOdd || StencilWindingFits(contours))) {
            // Stencil rendering consumes absolute device coordinates.
            for (auto& contour : contours) for (size_t i = 0; i + 1 < contour.points.size(); i += 2) {
                contour.points[i] += offsetX; contour.points[i + 1] += offsetY;
            }
            minX += offsetX; maxX += offsetX; minY += offsetY; maxY += offsetY;
            const int left = static_cast<int>(std::floor(minX));
            const int top = static_cast<int>(std::floor(minY));
            PixelRect maskBounds{left, top, int(std::ceil(maxX)) - left, int(std::ceil(maxY)) - top, 1};
            if (FillStencilContours(contours, brush, rule, maskBounds)) return;
            for (auto& contour : contours) for (size_t i = 0; i + 1 < contour.points.size(); i += 2) {
                contour.points[i] -= offsetX; contour.points[i + 1] -= offsetY;
            }
        }
        std::vector<PixelRect> coverage;
        RasterizePathToRects(contours, rule, coverage, &bounds, edgeMode == 1);
        std::vector<MetalVertex> vertices;
        vertices.reserve(coverage.size() * 6);
        for (const auto& rect : coverage) {
            const float x = rect.x, y = rect.y, right = x + rect.w, bottom = y + rect.h;
            vertices.push_back({x, y, rect.alpha, 0});
            vertices.push_back({right, y, rect.alpha, 0});
            vertices.push_back({right, bottom, rect.alpha, 0});
            vertices.push_back({x, y, rect.alpha, 0});
            vertices.push_back({right, bottom, rect.alpha, 0});
            vertices.push_back({x, bottom, rect.alpha, 0});
        }
        drawCoverage(vertices);
        if (cacheCoverage) CacheFillCoverage(coverageKey, std::move(vertices));
    }

    JaliumResult PushContourClip(const std::vector<Contour>& source, FillRule rule, int32_t edgeMode)
    {
    auto contours = source;
    const auto transform = DeviceTransform();
    float left = float(pixelWidth), top = float(pixelHeight), right = 0, bottom = 0;
    for (auto& contour : contours) for (size_t i = 0; i + 1 < contour.points.size(); i += 2) {
        float x, y; Transform(transform, contour.points[i], contour.points[i + 1], x, y);
        if (!std::isfinite(x) || !std::isfinite(y)) return JALIUM_ERROR_INVALID_ARGUMENT;
        contour.points[i] = x; contour.points[i + 1] = y;
        left = std::min(left, x); top = std::min(top, y);
        right = std::max(right, x); bottom = std::max(bottom, y);
    }
    auto previous = CurrentPathClip();
    left = std::max(left, 0.0f); top = std::max(top, 0.0f);
    right = std::min(right, float(pixelWidth)); bottom = std::min(bottom, float(pixelHeight));
    if (previous) {
        left = std::max(left, float(previous->bounds.x)); top = std::max(top, float(previous->bounds.y));
        right = std::min(right, float(previous->bounds.x + previous->bounds.w));
        bottom = std::min(bottom, float(previous->bounds.y + previous->bounds.h));
    }
    auto mask = std::make_shared<PathClipMask>();
    if (left < right && top < bottom) {
        mask->bounds = {int(std::floor(left)), int(std::floor(top)),
            int(std::ceil(right)) - int(std::floor(left)), int(std::ceil(bottom)) - int(std::floor(top)), 1};
        std::vector<PixelRect> rects;
        RasterizePathToRects(contours, rule, rects, &mask->bounds, edgeMode == 1);
        mask->coverage.resize(size_t(mask->bounds.w) * mask->bounds.h);
        for (const auto& rect : rects) {
            const uint8_t alpha = uint8_t(std::clamp(std::lround(rect.alpha * 255), 0l, 255l));
            for (int y = rect.y; y < rect.y + rect.h; ++y)
                std::fill_n(mask->coverage.data() + size_t(y - mask->bounds.y) * mask->bounds.w + rect.x - mask->bounds.x,
                    rect.w, alpha);
        }
        if (previous) for (int y = 0; y < mask->bounds.h; ++y) for (int x = 0; x < mask->bounds.w; ++x) {
            const int px = x + mask->bounds.x - previous->bounds.x;
            const int py = y + mask->bounds.y - previous->bounds.y;
            auto& alpha = mask->coverage[size_t(y) * mask->bounds.w + x];
            alpha = uint8_t((uint32_t(alpha) * previous->coverage[size_t(py) * previous->bounds.w + px] + 127) / 255);
        }
        MTLStorageMode storage = MTLStorageModeShared;
#if TARGET_OS_OSX
        if (!device.hasUnifiedMemory) storage = MTLStorageModeManaged;
#endif
        mask->texture = CreateTexture(device, mask->bounds.w, mask->bounds.h, MTLPixelFormatR8Unorm, storage);
        if (!mask->texture) return JALIUM_ERROR_OUT_OF_MEMORY;
        [mask->texture replaceRegion:MTLRegionMake2D(0, 0, mask->bounds.w, mask->bounds.h) mipmapLevel:0
            withBytes:mask->coverage.data() bytesPerRow:mask->bounds.w];
    }
    WillChangeClip();
    ClipState clip;
    clip.localRect = clip.deviceRect = {float(mask->bounds.x), float(mask->bounds.y),
        float(mask->bounds.w), float(mask->bounds.h)};
    clip.aliased = true; clip.pathMask = mask;
    AppendClip(std::move(clip));
    return JALIUM_OK;
    }

    void DrawShape(float x, float y, float w, float h, const float radii[4],
        float stroke, Brush* brush, uint32_t primitive, bool replace = false)
    {
        if (!drawing || !brush || w <= 0 || h <= 0) return;
        MetalShaderParams p = Params(brush, primitive);
        p[8] = x; p[9] = y; p[10] = w; p[11] = h;
        p[12] = radii[0]; p[13] = radii[1];
        p[14] = radii[2]; p[15] = radii[3];
        p[16] = std::max(stroke, 0.0f); p[18] = shapeExponent;
        const auto quad = Quad(x - 1, y - 1, w + 2, h + 2);
        auto singleSample = replace ? singleSampleShapeReplacePipeline : singleSampleShapePipeline;
        if (singleSample && !IsPixelAlignedQuad(quad)) {
            // Premultiplied blending leaves pixels outside the shader AA
            // ramp unchanged. At 2x the remaining padding covers all samples
            // of a pixel whose center is within 0.75 DIPs of the shape.
            const auto m = DeviceTransform();
            if (replace || primitive != 1 || m.m12 != 0 || m.m21 != 0 ||
                !(std::abs(m.m11) >= 2) || !(std::abs(m.m22) >= 2)) singleSample = nil;
        }
        Draw(quad, replace ? shapeReplacePipeline : shapePipeline, p, nil, nil, nil, singleSample);
    }

    void DrawTexture(id<MTLTexture> texture, float x, float y, float w,
        float h, float opacityValue, int scalingMode, RectF source,
        bool replace = false, bool tint = false, const float* tintColor = nullptr,
        bool mirrorX = false, bool mirrorY = false)
    {
        if (!texture || w <= 0 || h <= 0) return;
        if (frame && frame->gpuRetainedObjects)
            [frame->gpuRetainedObjects addObject:texture];
        float u0 = source.width > 0 ? source.x / texture.width : 0;
        float v0 = source.height > 0 ? source.y / texture.height : 0;
        float u1 = source.width > 0 ? (source.x + source.width) / texture.width : 1;
        float v1 = source.height > 0 ? (source.y + source.height) / texture.height : 1;
        if (mirrorX) std::swap(u0, u1);
        if (mirrorY) std::swap(v0, v1);
        MetalShaderParams p = Params(nullptr, 0);
        p[17] = opacity * opacityValue;
        if (tint && tintColor) {
            p[4] = tintColor[0]; p[5] = tintColor[1]; p[6] = tintColor[2];
            p[7] = tintColor[3]; p[179] = 1;
        }
        id<MTLSamplerState> sampler = scalingMode == 3 ? nearestSampler :
            ((scalingMode == 0 || scalingMode == 2) ? highQualitySampler : linearSampler);
        const auto quad = Quad(x, y, w, h, u0, v0, u1, v1);
        auto singleSample = singleSampleTexturePipeline && IsPixelAlignedQuad(quad)
            ? (replace ? singleSampleTextureReplacePipeline : singleSampleTexturePipeline) : nil;
        Draw(quad, replace ? textureReplacePipeline : texturePipeline, p, texture, sampler,
            nil, singleSample);
    }

    EngineBrushData EngineBrush(Brush* brush) const
    {
        EngineBrushData result{};
        if(auto* solid=dynamic_cast<MetalSolidBrush*>(brush)){
            result.type=0;result.r=solid->r;result.g=solid->g;result.b=solid->b;result.a=solid->a;
        }else if(auto* linear=dynamic_cast<MetalLinearGradientBrush*>(brush)){
            result.type=1;result.startX=linear->startX;result.startY=linear->startY;
            result.endX=linear->endX;result.endY=linear->endY;result.spreadMethod=linear->spreadMethod;result.colorInterpolationMode=linear->colorInterpolationMode;
            result.stops=reinterpret_cast<const EngineBrushData::GradientStop*>(linear->stops.data());
            result.stopCount=static_cast<uint32_t>(linear->stops.size());
        }else if(auto* radial=dynamic_cast<MetalRadialGradientBrush*>(brush)){
            result.type=2;result.centerX=radial->centerX;result.centerY=radial->centerY;
            result.radiusX=radial->radiusX;result.radiusY=radial->radiusY;
            result.originX=radial->originX;result.originY=radial->originY;
            result.spreadMethod=radial->spreadMethod;result.colorInterpolationMode=radial->colorInterpolationMode;
            result.stops=reinterpret_cast<const EngineBrushData::GradientStop*>(radial->stops.data());
            result.stopCount=static_cast<uint32_t>(radial->stops.size());
        }
        if (const auto* coordinates=dynamic_cast<const GradientPaintTransformState*>(brush))
            coordinates->CopyPaintTransform(result);
        if (const auto* radial=dynamic_cast<const RadialGradientGeometryState*>(brush))
            radial->CopyRadialGeometry(result);
        return result;
    }

    EngineTransform VelloTransform() const
    {
        Matrix3x2 m=DeviceTransform();
        return {m.m11,m.m12,m.m21,m.m22,m.dx,m.dy};
    }

    void DrawDeviceTexture(id<MTLTexture> texture,const VelloRenderRegion& r)
    {
        if(!texture||r.Empty())return;
        MetalShaderParams p=Params(nullptr,0);p[17]=1;
        float x=(float)r.originX,y=(float)r.originY,w=(float)r.width,h=(float)r.height;
        float u=(float)r.width/texture.width,v=(float)r.height/texture.height;
        Draw(DeviceQuad(x, y, w, h, 0, 0, u, v), texturePipeline, p, texture, nearestSampler,
            nil, singleSampleTexturePipeline);
    }

    void FlushVello()
    {
        if(flushingVello||!vello||!vello->IsReady()||!velloEncoder.HasWork()||!commandBuffer)return;
        flushingVello=true;EndEncoder();VelloSubScene sub;
        if(velloEncoder.CutSubScene(sub)&&vello->Record(commandBuffer,sub,
            (frameIndex-1)%kFrameCount))DrawDeviceTexture(vello->OutputTexture(),vello->OutputRegion());
        MTLScissorRect scissor=CurrentScissor();
        if(!clips.empty())velloEncoder.SetScissor((float)scissor.x,(float)scissor.y,
            (float)(scissor.x+scissor.width),(float)(scissor.y+scissor.height));
        flushingVello=false;
    }

    void DrawTextRaster(id<MTLTexture> texture, float x, float y, float w,
        float h, const MetalScissorPixels& scissor, Brush* maskBrush)
    {
        if (!texture || !scissor.Intersects(x, y, double(x) + w, double(y) + h)) return;
        MetalShaderParams p = Params(maskBrush, 0);
        p[17] = opacity;
        // Rasterize() already applied the complete device transform.  Keep this
        // quad in device space and sample it 1:1; running it through Quad() would
        // apply the rotation twice, while linear filtering would blur it again.
        Draw(DeviceQuad(x, y, w, h), maskBrush ? pathMaskPipeline : texturePipeline,
            p, texture, nearestSampler, nil,
            maskBrush ? singleSamplePathMaskPipeline : singleSampleTexturePipeline);
    }

    static RectF Inflate(RectF bounds,float amount)
    {
        return {bounds.x-amount,bounds.y-amount,
            bounds.width+2*amount,bounds.height+2*amount};
    }

    static uint32_t BlurPasses(float radius)
    {
        return static_cast<uint32_t>(std::clamp(std::ceil(
            (radius/32.0f)*(radius/32.0f)),1.0f,16.0f));
    }

    static float BlurSupport(float radius)
    {
        if(radius<=0.01f)return 0;
        uint32_t passes=BlurPasses(radius);
        return passes*static_cast<int>(std::min(radius/std::sqrt(float(passes)),32.0f));
    }

    struct BlurredTexture {
        id<MTLTexture> texture;
        int originX=0,originY=0;
    };

    BlurredTexture Blur(id<MTLTexture> source, float radius,
        float requestedSigma = 0.0f, uint32_t blurType = JALIUM_BACKDROP_BLUR_GAUSSIAN,
        bool transparentBorder = false,const RectF* sampledBounds = nullptr)
    {
        if (!source || radius <= 0.01f || !commandBuffer) return {source};
        ++blurCalls;
        EndEncoder();
        float sigma = requestedSigma > 0.0f ? requestedSigma :
            (blurType == JALIUM_BACKDROP_BLUR_BOX
                ? radius / std::sqrt(3.0f) : radius / 3.0f);
        uint32_t passes=BlurPasses(radius);
        float passRadius=std::min(radius/std::sqrt(static_cast<float>(passes)),32.0f);
        float params[151] = {passRadius, 1.0f,
            std::max(sigma/std::sqrt(static_cast<float>(passes)), 0.5f),
            blurType == JALIUM_BACKDROP_BLUR_FROSTED ? 1.0f : 0.0f,
            static_cast<float>(blurType),transparentBorder?1.0f:0.0f,0,0};
        int kernelRadius=static_cast<int>(passRadius);
        float kernelSigma=std::max(params[2],std::max(kernelRadius/3.0f,0.5f));
        float weightSum=0;
        for(int i=-kernelRadius;i<=kernelRadius;++i){
            float weight=blurType==JALIUM_BACKDROP_BLUR_BOX?1.0f:
                std::exp(-float(i*i)/(2*kernelSigma*kernelSigma));
            params[52+i]=weight;weightSum+=weight;
        }
        params[10]=1/std::max(weightSum,1e-6f);
        int pairs=0;
        for(int i=-kernelRadius;i<=kernelRadius;i+=2){
            float left=params[52+i],right=i<kernelRadius?params[53+i]:0;
            float weight=left+right;
            params[85+pairs]=i+right/std::max(weight,1e-6f);
            params[118+pairs]=weight;++pairs;
        }
        params[17]=pairs;

        struct Region {int left,top,right,bottom;};
        const int width=static_cast<int>(source.width),height=static_cast<int>(source.height);
        params[13]=width;params[14]=height;
        std::vector<Region> regions(passes*2,{0,0,width,height});
        if(sampledBounds){
            // Linear sampling also reads the adjacent texel. Work backwards
            // through every separable pass so each intermediate includes the
            // exact halo consumed by the next pass, including frosted jitter.
            Region region{
                static_cast<int>(std::clamp(std::floor(sampledBounds->x)-1,0.0f,float(width-1))),
                static_cast<int>(std::clamp(std::floor(sampledBounds->y)-1,0.0f,float(height-1))),
                static_cast<int>(std::clamp(std::ceil(sampledBounds->x+sampledBounds->width)+1,1.0f,float(width))),
                static_cast<int>(std::clamp(std::ceil(sampledBounds->y+sampledBounds->height)+1,1.0f,float(height)))};
            region.right=std::max(region.right,region.left+1);
            region.bottom=std::max(region.bottom,region.top+1);
            const int jitter=blurType==JALIUM_BACKDROP_BLUR_FROSTED?1:0;
            for(int step=static_cast<int>(regions.size())-1;step>=0;--step){
                regions[step]=region;
                int hx=step%2==0?kernelRadius:jitter;
                int hy=step%2==0?jitter:kernelRadius;
                region={std::max(0,region.left-hx),std::max(0,region.top-hy),
                    std::min(width,region.right+hx),std::min(height,region.bottom+hy)};
            }
        }
        const Region storage=regions.front();
        const uint32_t storageWidth=storage.right-storage.left,storageHeight=storage.bottom-storage.top;
        auto temp=NewTransientTexture(storageWidth,storageHeight);
        auto output=NewTransientTexture(storageWidth,storageHeight);
        if(!temp||!output)return {source};
        params[15]=storage.left;params[16]=storage.top;
        if(sampledBounds){
            // Shadow compositing can sample outside the computed region.
            // Clear untouched texels once, not before every compute pass.
            MTLRenderPassDescriptor* clear=[MTLRenderPassDescriptor renderPassDescriptor];
            clear.colorAttachments[0].texture=output;
            clear.colorAttachments[0].loadAction=MTLLoadActionClear;
            clear.colorAttachments[0].storeAction=MTLStoreActionStore;
            clear.colorAttachments[0].clearColor=MTLClearColorMake(0,0,0,0);
            auto clearEncoder=[commandBuffer renderCommandEncoderWithDescriptor:clear];
            [clearEncoder endEncoding];
        }
        auto dispatch = [&](id<MTLTexture> input, id<MTLTexture> destination,uint32_t step) {
            const auto& region=regions[step];
            params[6]=region.left;params[7]=region.top;
            params[8]=region.right-region.left;params[9]=region.bottom-region.top;
            params[11]=step==0?0:storage.left;params[12]=step==0?0:storage.top;
            id<MTLComputeCommandEncoder> compute = [commandBuffer computeCommandEncoder];
            [compute setComputePipelineState:blurPipeline];
            [compute setTexture:input atIndex:0]; [compute setTexture:destination atIndex:1];
            [compute setBytes:params length:sizeof(params) atIndex:0];
            MTLSize threads = MTLSizeMake(32, 8, 1);
            MTLSize groups = MTLSizeMake((static_cast<uint32_t>(params[8]) + 31) / 32,
                (static_cast<uint32_t>(params[9]) + 7) / 8, 1);
            [compute dispatchThreadgroups:groups threadsPerThreadgroup:threads];
            [compute endEncoding];
        };
        id<MTLTexture> input=source;
        for(uint32_t pass=0;pass<passes;++pass){params[1]=1;dispatch(input,temp,pass*2);
            params[1]=0;dispatch(temp,output,pass*2+1);input=output;}
        return {output,storage.left,storage.top};
    }

    CapturedTexture Snapshot(RectF bounds)
    {
        CapturedTexture result;
        if (!currentTarget || !commandBuffer) return result;
        FlushVello();
        EndEncoder();
        result.texture = NewTransientTexture(pixelWidth, pixelHeight);
        result.bounds = bounds;
        if (!result.texture) return {};
        id<MTLBlitCommandEncoder> blit = [commandBuffer blitCommandEncoder];
        [blit copyFromTexture:currentTarget sourceSlice:0 sourceLevel:0
            sourceOrigin:MTLOriginMake(0, 0, 0)
            sourceSize:MTLSizeMake(pixelWidth, pixelHeight, 1)
            toTexture:result.texture destinationSlice:0 destinationLevel:0
            destinationOrigin:MTLOriginMake(0, 0, 0)];
        [blit endEncoding];
        return result;
    }

    BlurredTexture BlurBackdrop(RectF bounds, float radius, float sigma = 0.0f,
        uint32_t blurType = JALIUM_BACKDROP_BLUR_GAUSSIAN)
    {
        if (radius > 0.01f) {
            // Blur ends the render pass before sampling the scene and writes
            // to a separate texture. Flush any queued paths into the scene first.
            FlushVello();
            auto blurred = Blur(currentTarget, radius, sigma, blurType, false, &bounds);
            if (blurred.texture && blurred.texture != currentTarget)
                return blurred;
        }

        // Keep an independent source for unblurred compositing, including
        // when Blur falls back to its input after an allocation failure.
        return {Snapshot(bounds).texture};
    }

    RectF EffectSource(float x,float y,float w,float h,float uvOffsetX,
        float uvOffsetY) const
    {
        RectF output=TransformBounds(DeviceTransform(),x,y,w,h);
        return {effectCapture.bounds.x+uvOffsetX*dpiX/96.0f,
            effectCapture.bounds.y+uvOffsetY*dpiY/96.0f,
            output.width,output.height};
    }

    float EffectScale() const
    {
        auto m=DeviceTransform();
        return 0.5f*(std::hypot(m.m11,m.m12)+std::hypot(m.m21,m.m22));
    }

    static void SetContour(MetalShaderParams& p,const JaliumEllipticalRectClip& c,
        size_t base=420)
    {
        p[base]=c.x;p[base+1]=c.y;p[base+2]=c.width;p[base+3]=c.height;
        for(size_t i=0;i<4;++i){p[base+4+i]=c.radiusX[i];p[base+8+i]=c.radiusY[i];}
        p[base+12]=static_cast<float>(c.edges);
    }

    // Captures retain screen-space pixels. Derive UVs from each transformed
    // vertex so a rotated element is not rotated a second time when sampled.
    MetalQuad EffectQuad(float x,float y,float w,float h,
        id<MTLTexture> texture,RectF source,float originX=0,float originY=0) const
    {
        auto vertices=Quad(x,y,w,h);
        RectF destination=TransformBounds(DeviceTransform(),x,y,w,h);
        for(auto& v:vertices){
            v.u=(source.x-originX+(v.x-destination.x)*source.width/std::max(destination.width,1e-6f))/texture.width;
            v.v=(source.y-originY+(v.y-destination.y)*source.height/std::max(destination.height,1e-6f))/texture.height;
        }
        return vertices;
    }

    void CompositeEffectSource(float x,float y,float w,float h,float uvX=0,float uvY=0)
    {
        if(!effectCapture.texture)return;
        auto p=Params(nullptr,0);
        Draw(EffectQuad(x,y,w,h,effectCapture.texture,EffectSource(x,y,w,h,uvX,uvY)),
            texturePipeline,p,effectCapture.texture,linearSampler);
    }

    id<MTLTexture> EffectPass(id<MTLTexture> source,MetalShaderParams p,
        id<MTLRenderPipelineState> pipeline,std::span<const MetalVertex> vertices)
    {
        FlushVello();EndEncoder();
        id<MTLTexture> result=NewTransientTexture(pixelWidth,pixelHeight);
        if(!result)return nil;
        auto previous=currentTarget;auto savedClips=std::move(clips);clips.clear();
        currentTarget=result;p[17]=1;p[kClipCountParam]=0;p[30]=0;
        EnsureEncoder(true,MTLClearColorMake(0,0,0,0));
        bool ok=Draw(vertices,pipeline,p,source,linearSampler);
        EndEncoder();currentTarget=previous;clips=std::move(savedClips);UpdateClipScissor();
        return ok?result:nil;
    }

    id<MTLTexture> ContourMask(const JaliumEllipticalRectClip& contour,bool inverted)
    {
        auto p=Params(nullptr,0);SetContour(p,contour);p[180]=inverted?1:0;
        return EffectPass(nil,p,contourMaskPipeline,
            DeviceQuad(0,0,static_cast<float>(pixelWidth),static_cast<float>(pixelHeight)));
    }

    id<MTLTexture> CropEffectInput()
    {
        if(!effectCapture.texture)return nil;
        EndEncoder();RectF bounds=effectCapture.bounds;
        int left=static_cast<int>(std::floor(bounds.x)),top=static_cast<int>(std::floor(bounds.y));
        int width=static_cast<int>(std::ceil(bounds.x+bounds.width))-left;
        int height=static_cast<int>(std::ceil(bounds.y+bounds.height))-top;
        if(width<=0||height<=0||width>16384||height>16384)return nil;
        auto input=NewTransientTexture(width,height);if(!input)return nil;
        MTLRenderPassDescriptor* clear=[MTLRenderPassDescriptor renderPassDescriptor];
        clear.colorAttachments[0].texture=input;clear.colorAttachments[0].loadAction=MTLLoadActionClear;
        clear.colorAttachments[0].storeAction=MTLStoreActionStore;
        clear.colorAttachments[0].clearColor=MTLClearColorMake(0,0,0,0);
        auto clearEncoder=[commandBuffer renderCommandEncoderWithDescriptor:clear];[clearEncoder endEncoding];
        int sx=std::max(left,0),sy=std::max(top,0);
        int sw=std::min(left+width,static_cast<int>(pixelWidth))-sx;
        int sh=std::min(top+height,static_cast<int>(pixelHeight))-sy;
        if(sw>0&&sh>0){auto blit=[commandBuffer blitCommandEncoder];
            [blit copyFromTexture:effectCapture.texture sourceSlice:0 sourceLevel:0
                sourceOrigin:MTLOriginMake(sx,sy,0) sourceSize:MTLSizeMake(sw,sh,1)
                toTexture:input destinationSlice:0 destinationLevel:0
                destinationOrigin:MTLOriginMake(sx-left,sy-top,0)];[blit endEncoding];}
        return input;
    }

    bool PaintShadow(const JaliumEllipticalRectClip& contour,float blur,
        float ox,float oy,float r,float g,float b,float a,
        const JaliumEllipticalRectClip* constraint=nullptr,bool inner=false)
    {
        if(a<=0||(!inner&&(contour.width<=0||contour.height<=0)))return true;
        auto shifted=contour;shifted.x+=ox;shifted.y+=oy;
        float radius=blur*EffectScale();
        RectF sampled=inner&&constraint?
            TransformBounds(DeviceTransform(),constraint->x,constraint->y,constraint->width,constraint->height):
            Inflate(TransformBounds(DeviceTransform(),shifted.x,shifted.y,shifted.width,shifted.height),
                BlurSupport(radius)+2);
        ShadowMaskKey key{};size_t index=0;
        auto append=[&](float value){std::memcpy(&key[index++],&value,sizeof(value));};
        append(shifted.x);append(shifted.y);append(shifted.width);append(shifted.height);
        for(float value:shifted.radiusX)append(value);
        for(float value:shifted.radiusY)append(value);
        key[index++]=shifted.edges;
        auto m=DeviceTransform();
        append(m.m11);append(m.m12);append(m.m21);append(m.m22);append(m.dx);append(m.dy);
        append(sampled.x);append(sampled.y);append(sampled.width);append(sampled.height);
        append(radius);key[index++]=pixelWidth;key[index++]=pixelHeight;key[index++]=inner?1u:0u;
        BlurredTexture blurred{};
        if(auto found=shadowMaskCache.find(key);found!=shadowMaskCache.end()){
            ++shadowHits;
            found->second.lastUse=++shadowMaskCacheClock;
            blurred={found->second.texture,found->second.originX,found->second.originY};
        }else{
            ++shadowMisses;
            id<MTLTexture> source=ContourMask(shifted,inner);
            if(!source)return false;
            blurred=Blur(source,radius,0,JALIUM_BACKDROP_BLUR_GAUSSIAN,!inner,&sampled);
            // Never pin a transient heap in this cache: copy into an independently
            // owned texture so the byte limit also bounds retained GPU storage.
            const size_t bytes=blurred.texture.width*blurred.texture.height*4u;
            if(bytes<=16u*1024u*1024u && (radius<=0.01f || blurred.texture!=source)){
                auto retained=CreateTexture(device,blurred.texture.width,blurred.texture.height);
                if(retained){
                    EndEncoder();auto blit=[commandBuffer blitCommandEncoder];
                    [blit copyFromTexture:blurred.texture sourceSlice:0 sourceLevel:0
                        sourceOrigin:MTLOriginMake(0,0,0)
                        sourceSize:MTLSizeMake(blurred.texture.width,blurred.texture.height,1)
                        toTexture:retained destinationSlice:0 destinationLevel:0
                        destinationOrigin:MTLOriginMake(0,0,0)];[blit endEncoding];
                    const size_t allocated=retained.allocatedSize;
                    if(allocated<=16u*1024u*1024u){
                        TrimShadowMaskCache(allocated);
                        shadowMaskCache.emplace(key,ShadowMaskEntry{retained,blurred.originX,
                            blurred.originY,++shadowMaskCacheClock,allocated});
                        shadowMaskCacheBytes+=allocated;
                        blurred.texture=retained;
                    }
                }
            }
        }
        id<MTLTexture> mask=blurred.texture;
        // Cache eviction and resize may happen before an earlier frame completes.
        // Each submitted frame independently retains the texture it sampled.
        if(frame&&frame->gpuRetainedObjects)[frame->gpuRetainedObjects addObject:mask];
        auto p=Params(nullptr,0);p[180]=5;p[181]=r;p[182]=g;p[183]=b;p[184]=a;
        if(constraint){SetContour(p,*constraint);p[185]=inner?1:2;}
        return Draw(DeviceQuad(0,0,static_cast<float>(pixelWidth),static_cast<float>(pixelHeight),
            -float(blurred.originX)/mask.width,-float(blurred.originY)/mask.height,
            float(pixelWidth-blurred.originX)/mask.width,float(pixelHeight-blurred.originY)/mask.height),
            effectPipeline,p,mask,linearSampler);
    }

    bool PaintAlphaShadow(float blur,float ox,float oy,float r,float g,float b,float a)
    {
        ++alphaShadows;
        if(!effectCapture.texture)return false;
        if(a<=0)return true;
        float radius=blur*EffectScale();
        RectF sampled=Inflate(effectCapture.bounds,BlurSupport(radius)+2);
        auto blurred=Blur(effectCapture.texture,radius,0,JALIUM_BACKDROP_BLUR_GAUSSIAN,true,&sampled);
        auto mask=blurred.texture;
        auto m=DeviceTransform();float dx=m.m11*ox+m.m21*oy,dy=m.m12*ox+m.m22*oy;
        auto p=Params(nullptr,0);p[180]=5;p[181]=r;p[182]=g;p[183]=b;p[184]=a;
        return Draw(DeviceQuad(0,0,static_cast<float>(pixelWidth),static_cast<float>(pixelHeight),
            (-dx-blurred.originX)/mask.width,(-dy-blurred.originY)/mask.height,
            (pixelWidth-dx-blurred.originX)/mask.width,(pixelHeight-dy-blurred.originY)/mask.height),
            effectPipeline,p,mask,linearSampler);
    }
};

MetalRenderTarget::MetalRenderTarget(MetalBackend* backend, int32_t width,
    int32_t height, bool composition) : impl_(std::make_unique<Impl>())
{
    width_ = width; height_ = height;
    impl_->backend = backend; impl_->composition = composition;
    impl_->activeEngine = JALIUM_ENGINE_IMPELLER;
    activeEngine_ = pendingEngine_ = JALIUM_ENGINE_IMPELLER;
}

MetalRenderTarget::~MetalRenderTarget()
{
    if (!impl_) return;
#if TARGET_OS_OSX
    if (impl_->presentGate) impl_->presentGate->Invalidate();
#endif
    impl_->EndEncoder();
    if (impl_->commandBuffer) {
        [impl_->commandBuffer commit];
        [impl_->commandBuffer waitUntilCompleted];
        // An unfinished BeginDraw consumed a slot without installing EndDraw's
        // completion handler. Return it before waiting for submitted frames.
        if (impl_->drawing && impl_->inFlight)
            dispatch_semaphore_signal(impl_->inFlight);
    }
    for (uint32_t i = 0; i < kFrameCount; ++i) {
        if (impl_->inFlight)
            dispatch_semaphore_wait(impl_->inFlight, DISPATCH_TIME_FOREVER);
    }
    impl_->ReleasePendingRetainedLayers(impl_->simulatedDeviceLost);
    // libdispatch requires the original semaphore count at destruction.
    for (uint32_t i = 0; impl_->inFlight && i < kFrameCount; ++i)
        dispatch_semaphore_signal(impl_->inFlight);
}

bool MetalRenderTarget::Initialize(void* nativeHandle)
{
    if (!nativeHandle) return false;
    JaliumSurfaceDescriptor surface{};
#if TARGET_OS_OSX
    surface.platform = JALIUM_PLATFORM_MACOS;
#elif TARGET_OS_TV
    surface.platform = JALIUM_PLATFORM_TVOS;
#elif TARGET_OS_VISION
    surface.platform = JALIUM_PLATFORM_VISIONOS;
#else
    surface.platform = JALIUM_PLATFORM_IOS;
#endif
    surface.kind = impl_->composition ? JALIUM_SURFACE_KIND_COMPOSITION_TARGET
                                      : JALIUM_SURFACE_KIND_NATIVE_WINDOW;
    surface.handle0 = reinterpret_cast<uintptr_t>(nativeHandle);
    return Initialize(&surface);
}

bool MetalRenderTarget::Initialize(const JaliumSurfaceDescriptor* surface)
{
    if (!surface || surface->handle0 == 0 || !impl_->backend) return false;
    impl_->device = (__bridge id<MTLDevice>)impl_->backend->DeviceHandle();
    impl_->queue = (__bridge id<MTLCommandQueue>)impl_->backend->CommandQueueHandle();
    if (!impl_->device || !impl_->queue) return false;

    id object = (__bridge id)reinterpret_cast<void*>(surface->handle0);
#if TARGET_OS_OSX
    NSView* view = nil;
    if ([object isKindOfClass:[NSWindow class]]) view = [(NSWindow*)object contentView];
    else if ([object isKindOfClass:[NSView class]]) view = (NSView*)object;
    if (!view) return false;
    view.wantsLayer = YES;
    // Keep the last presented frame at its original size until layout and the
    // GPU produce the new viewport. AppKit otherwise stretches it on each drag
    // sample, including while the render thread is busy. Set the view policy
    // too so a later AppKit geometry update cannot restore resize gravity.
    view.layerContentsPlacement = NSViewLayerContentsPlacementTopLeft;
    CAMetalLayer* metalLayer = [view.layer isKindOfClass:[CAMetalLayer class]]
        ? (CAMetalLayer*)view.layer : [CAMetalLayer layer];
    if (view.layer != metalLayer) view.layer = metalLayer;
    // AppKit flips the backing layer's geometry for a flipped NSView. Gravity
    // names follow that geometry, so its visual top is Core Animation's bottom.
    metalLayer.contentsGravity = view.isFlipped ? kCAGravityBottomLeft : kCAGravityTopLeft;
    impl_->hostView = view;
#else
    UIView* view = [object isKindOfClass:[UIView class]] ? (UIView*)object : nil;
    if (!view) return false;
    CAMetalLayer* metalLayer = [view.layer isKindOfClass:[CAMetalLayer class]]
        ? (CAMetalLayer*)view.layer : [CAMetalLayer layer];
    if (metalLayer != view.layer) [view.layer addSublayer:metalLayer];
    metalLayer.frame = view.bounds;
    metalLayer.contentsScale = view.contentScaleFactor;
    impl_->hostView = view;
#endif
    impl_->layer = metalLayer;
    impl_->layer.device = impl_->device;
    impl_->layer.pixelFormat = MTLPixelFormatBGRA8Unorm;
    impl_->layer.framebufferOnly = YES;
    impl_->layer.opaque = !impl_->composition;
    impl_->layer.maximumDrawableCount = kFrameCount;
    impl_->layer.allowsNextDrawableTimeout = YES;
    impl_->layer.presentsWithTransaction = NO;
    CGColorSpaceRef srgb=CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    impl_->layer.colorspace=srgb;if(srgb)CGColorSpaceRelease(srgb);
#if TARGET_OS_OSX
    impl_->layer.displaySyncEnabled = YES;
    // Drawable acquisition can block while WindowServer uses all its surfaces.
    // Keep that wait off the thread that dispatches input and lays out the view.
    const char* asyncPresent = std::getenv("JALIUM_MACOS_ASYNC_PRESENT");
    if (!asyncPresent || std::strcmp(asyncPresent, "1") == 0)
        impl_->presentGate = std::make_shared<Impl::PresentGate>();
#endif
    impl_->inFlight = dispatch_semaphore_create(kFrameCount);
    for (auto& frame : impl_->frames) {
        frame.vertices = [impl_->device newBufferWithLength:kInitialVertexBytes
            options:MTLResourceStorageModeShared];
        frame.capacity = frame.vertices ? kInitialVertexBytes : 0;
        frame.retiredBuffers = [NSMutableArray array];
        frame.transientHeaps = [NSMutableArray array];
        frame.transientResources = [NSMutableArray array];
        frame.gpuRetainedObjects = [NSMutableArray array];
        if (!frame.vertices) return false;
    }
    while(impl_->pathMsaa>1&&![impl_->device supportsTextureSampleCount:impl_->pathMsaa])
        impl_->pathMsaa/=2;
    impl_->pendingPathMsaa=impl_->pathMsaa;
    if (!impl_->InitializePipelines()) return false;
    return Resize(width_, height_) == JALIUM_OK;
}

JaliumResult MetalRenderTarget::Resize(int32_t width, int32_t height)
{
    if (width <= 0 || height <= 0) return JALIUM_ERROR_INVALID_ARGUMENT;
    if (impl_->drawing) return JALIUM_ERROR_INVALID_STATE;
#if TARGET_OS_OSX
    if (impl_->presentGate) impl_->presentGate->Invalidate();
#endif
    impl_->shadowMaskCache.clear();impl_->shadowMaskCacheBytes=0;
    width_ = width; height_ = height;
    // The render-target ABI takes physical pixels. DPI scales drawing
    // coordinates in DeviceTransform, never the swap-chain dimensions.
    const auto pixelWidth = static_cast<uint32_t>(width);
    const auto pixelHeight = static_cast<uint32_t>(height);
    if (impl_->pixelWidth != pixelWidth || impl_->pixelHeight != pixelHeight)
        impl_->retainedCaptureTargets.clear();
    impl_->pixelWidth = pixelWidth;
    impl_->pixelHeight = pixelHeight;
    impl_->layer.drawableSize = CGSizeMake(impl_->pixelWidth, impl_->pixelHeight);
#if !TARGET_OS_OSX
    impl_->layer.frame = ((UIView*)impl_->hostView).bounds;
#endif
    impl_->sceneTexture = nil;
    impl_->msaaTexture = nil;
    impl_->msaaBaselineTexture = nil;
    impl_->stencilTexture = nil;
    impl_->currentTarget = nil;
    impl_->fullInvalidation = true;
    return impl_->EnsureSceneTexture() ? JALIUM_OK : JALIUM_ERROR_RESOURCE_CREATION_FAILED;
}

JaliumResult MetalRenderTarget::BeginDraw()
{
    if (impl_->drawing) return JALIUM_ERROR_INVALID_STATE;
#if TARGET_OS_OSX
    if (impl_->presentGate) {
        if (auto error = impl_->presentGate->TakeError())
            impl_->backend->NoteDeviceError(error);
    }
#endif
    if (impl_->simulatedDeviceLost || impl_->backend->CheckDeviceStatus() != JALIUM_OK)
        return JALIUM_ERROR_DEVICE_LOST;
    if(impl_->commandDiagnostics && impl_->framesSubmitted.load()%30==0)
        std::fprintf(stderr,"[Metal effects] hits=%llu misses=%llu alpha=%llu blur=%llu entries=%zu bytes=%zu\n",
            (unsigned long long)impl_->shadowHits,(unsigned long long)impl_->shadowMisses,
            (unsigned long long)impl_->alphaShadows,(unsigned long long)impl_->blurCalls,
            impl_->shadowMaskCache.size(),impl_->shadowMaskCacheBytes);
    uint32_t supportedMsaa=impl_->pendingPathMsaa;
    while(supportedMsaa>1&&![impl_->device supportsTextureSampleCount:supportedMsaa])
        supportedMsaa/=2;
    if (impl_->pathMsaa != supportedMsaa) {
#if TARGET_OS_OSX
        if (impl_->presentGate) impl_->presentGate->Invalidate();
#endif
        impl_->pathMsaa=supportedMsaa;
        impl_->sceneTexture=nil;impl_->msaaTexture=nil;impl_->msaaBaselineTexture=nil;
        impl_->stencilTexture=nil;
        if(!impl_->InitializePipelines())return JALIUM_ERROR_RESOURCE_CREATION_FAILED;
    }
    if (!impl_->EnsureSceneTexture()) return JALIUM_ERROR_RESOURCE_CREATION_FAILED;
    // Match the try-style acquisition contract used by the managed frame
    // scheduler. Waiting here blocks wheel/key dispatch behind GPU progress.
    // A skipped acquisition consumes no credit and changes no frame state.
    if (dispatch_semaphore_wait(impl_->inFlight, DISPATCH_TIME_NOW) != 0)
        return JALIUM_ERROR_INVALID_STATE;
    impl_->frame = &impl_->frames[impl_->frameIndex++ % kFrameCount];
    impl_->frame->offset = 0;
    [impl_->frame->retiredBuffers removeAllObjects];
    [impl_->frame->transientResources removeAllObjects];
    [impl_->frame->gpuRetainedObjects removeAllObjects];
    if (impl_->commandDiagnostics) {
        MTLCommandBufferDescriptor* descriptor = [MTLCommandBufferDescriptor new];
        descriptor.errorOptions = MTLCommandBufferErrorOptionEncoderExecutionStatus;
        impl_->commandBuffer = [impl_->queue commandBufferWithDescriptor:descriptor];
    } else {
        impl_->commandBuffer = [impl_->queue commandBuffer];
    }
    if (!impl_->commandBuffer) {
        dispatch_semaphore_signal(impl_->inFlight);
        return JALIUM_ERROR_DEVICE_LOST;
    }
    impl_->currentTarget = impl_->sceneTexture;
    impl_->drawing = true;
    activeEngine_=pendingEngine_;
    impl_->activeEngine=activeEngine_;
    impl_->beginCpuNs = NowNs();
    impl_->transforms.assign(1, Matrix3x2{});
    impl_->InvalidateDeviceTransform();
    impl_->clips.clear(); impl_->opacities.clear(); impl_->opacity = 1.0f;
    impl_->velloEncoder.BeginFrame(impl_->pixelWidth,impl_->pixelHeight);
    if(impl_->vello)impl_->vello->PrepareFrame((impl_->frameIndex-1)%kFrameCount);
#if TARGET_OS_OSX
    if (impl_->presentGate && ((NSView*)impl_->hostView).window != nil &&
        impl_->presentGate->PrefetchDrawable())
        impl_->QueuePresentWorker();
#endif
    return JALIUM_OK;
}

JaliumResult MetalRenderTarget::EndDraw()
{
    if (!impl_->drawing || !impl_->commandBuffer) return JALIUM_ERROR_INVALID_STATE;

    // Drain the frame's temporary presentation objects after committing it.
    // The outer run loop can retain autoreleased drawables across frame callbacks.
    @autoreleasepool {
        impl_->FlushVello();
        impl_->EndEncoder();

        {
            std::scoped_lock lock(impl_->readbackMutex);
            if (impl_->readbackRequested) {
                impl_->readbackRowBytes = (impl_->pixelWidth * 4u + 255u) & ~255u;
                impl_->readbackBuffer = [impl_->device newBufferWithLength:
                    static_cast<NSUInteger>(impl_->readbackRowBytes) * impl_->pixelHeight
                    options:MTLResourceStorageModeShared];
                if (impl_->readbackBuffer) {
                    id<MTLBlitCommandEncoder> blit = [impl_->commandBuffer blitCommandEncoder];
                    blit.label = @"Jalium readback copy";
                    [blit copyFromTexture:impl_->sceneTexture sourceSlice:0 sourceLevel:0
                        sourceOrigin:MTLOriginMake(0, 0, 0)
                        sourceSize:MTLSizeMake(impl_->pixelWidth, impl_->pixelHeight, 1)
                        toBuffer:impl_->readbackBuffer destinationOffset:0
                        destinationBytesPerRow:impl_->readbackRowBytes
                        destinationBytesPerImage:impl_->readbackRowBytes * impl_->pixelHeight];
                    [blit endEncoding];
                    impl_->readbackWidth = impl_->pixelWidth;
                    impl_->readbackHeight = impl_->pixelHeight;
                    impl_->readbackCommand = impl_->commandBuffer;
                }
                impl_->readbackRequested = false;
            }
        }

        bool shouldPresent = true;
#if TARGET_OS_OSX
        // Offscreen/readback targets can use a view which has no window. Such a
        // layer has no display destination; keep scene rendering and GPU retirement
        // independent of WindowServer drawable acquisition. Recheck each frame so
        // attaching or detaching the same view changes presentation immediately.
        shouldPresent = ((NSView*)impl_->hostView).window != nil;
        bool deferPresent = shouldPresent && impl_->presentGate;
#else
        constexpr bool deferPresent = false;
#endif
        int64_t drawableWaitNs = 0;
        if (shouldPresent && !deferPresent) {
            const auto start = NowNs();
            id<CAMetalDrawable> drawable = [impl_->layer nextDrawable];
            drawableWaitNs = static_cast<int64_t>(NowNs() - start);
            if (drawable)
                EncodePresentation(impl_->commandBuffer, drawable, impl_->sceneTexture, impl_->presentPipeline);
        }
        impl_->lastDrawableWaitNs.store(drawableWaitNs, std::memory_order_release);
        MetalBackend* backend = impl_->backend;
        dispatch_semaphore_t semaphore = impl_->inFlight;
        std::atomic<int64_t>* gpuNs = &impl_->lastGpuNs;
        auto retiredLayers=std::move(impl_->pendingRetainedLayers);
        std::atomic<uint64_t>* orphaned=&impl_->retainedOrphaned;
        std::atomic<uint64_t>* graveyard=&impl_->retainedGraveyard;
        [impl_->commandBuffer addCompletedHandler:^(id<MTLCommandBuffer> completed) {
            if (completed.status == MTLCommandBufferStatusError) {
                backend->NoteDeviceError(static_cast<int64_t>(completed.error.code));
                NSLog(@"Jalium Metal command failed: domain=%@ code=%ld description=%@",
                    completed.error.domain, static_cast<long>(completed.error.code),
                    completed.error.localizedDescription);
                for (id<MTLCommandBufferEncoderInfo> info in
                     completed.error.userInfo[MTLCommandBufferEncoderInfoErrorKey]) {
                    NSLog(@"Jalium Metal encoder: label=%@ state=%ld signposts=%@",
                        info.label, static_cast<long>(info.errorState), info.debugSignposts);
                }
            }
            if (completed.GPUEndTime >= completed.GPUStartTime)
                gpuNs->store(static_cast<int64_t>((completed.GPUEndTime - completed.GPUStartTime) * 1e9),
                    std::memory_order_release);
            uint64_t orphanedCount=0,graveyardCount=0;
            for(const auto& [layer,deviceLost]:retiredLayers){
                if(deviceLost||completed.status==MTLCommandBufferStatusError)++orphanedCount;
                else ++graveyardCount;
                delete layer;
            }
            orphaned->fetch_add(orphanedCount,std::memory_order_relaxed);
            graveyard->fetch_add(graveyardCount,std::memory_order_relaxed);
            dispatch_semaphore_signal(semaphore);
        }];
#if TARGET_OS_OSX
        if (deferPresent)
            impl_->CommitAndPresentScene();
        else {
            if (!shouldPresent && impl_->presentGate) impl_->presentGate->Invalidate();
            [impl_->commandBuffer commit];
        }
#else
        [impl_->commandBuffer commit];
#endif
        impl_->lastCpuNs.store(static_cast<int64_t>(NowNs() - impl_->beginCpuNs),
            std::memory_order_release);
        impl_->framesSubmitted.fetch_add(1, std::memory_order_relaxed);
        impl_->commandBuffer = nil; impl_->drawing = false;
        impl_->currentTarget = nil; impl_->fullInvalidation = false;
        impl_->damageBounds.reset();
        return impl_->simulatedDeviceLost ? JALIUM_ERROR_DEVICE_LOST : JALIUM_OK;
    }
}

void MetalRenderTarget::Clear(float r, float g, float b, float a)
{
    if (!impl_->drawing) return;
    if (impl_->fullInvalidation || impl_->currentTarget != impl_->sceneTexture ||
        !impl_->damageBounds) {
        impl_->EnsureEncoder(true, MTLClearColorMake(r * a, g * a, b * a, a), true);
        return;
    }

    // A loadAction clear is attachment-wide and ignores the damage scissor.
    // On a partial frame it would erase the persistent scene outside the dirty
    // region. Clear damage with a replace-blended GPU quad instead.
    MetalSolidBrush clearBrush(r, g, b, a);
    MetalShaderParams p = impl_->Params(&clearBrush, 0);
    // Drawing replays the bounding damage scissor. Replace every pixel in that
    // same region, including gaps and fractional edge samples, before replay;
    // otherwise translucent effects accumulate at MSAA edges or between rects.
    const MTLScissorRect damage = impl_->CurrentScissor();
    p[17] = 1.0f;
    p[kClipCountParam] = 0.0f;
    p[30] = 0;
    const MetalScissorPixels cleared{damage.x, damage.y, damage.width, damage.height};
    if (cleared.Empty()) return;

    const bool drawn = impl_->Draw(Impl::DeviceQuad(static_cast<float>(damage.x),
        static_cast<float>(damage.y), static_cast<float>(damage.width),
        static_cast<float>(damage.height)), impl_->shapeReplacePipeline, p, nil, nil, nil,
        impl_->singleSampleShapeReplacePipeline);
    // Reuse the color pass for this frame. If it replaced every sample in
    // the clip, later frames need only keep samples outside that rectangle.
    if (TARGET_OS_OSX && drawn && impl_->currentTarget == impl_->msaaContentsTarget &&
        !impl_->encoderUsesStencil && impl_->msaaSamples.Intersects(cleared)) {
        impl_->msaaSamples.TryRemove(cleared);
    }
}

void MetalRenderTarget::FillRectangle(float x, float y, float w, float h,
    Brush* brush)
{
    const float radii[4] = {0,0,0,0};
    uint32_t primitive = impl_->shapeType == 1 ? 3u : 1u;
    impl_->DrawShape(x, y, w, h, radii, 0, brush, primitive);
}

void MetalRenderTarget::DrawRectangle(float x, float y, float w, float h,
    Brush* brush, float strokeWidth)
{
    const float radii[4] = {0,0,0,0};
    uint32_t primitive = impl_->shapeType == 1 ? 3u : 1u;
    impl_->DrawShape(x, y, w, h, radii, strokeWidth, brush, primitive);
}

void MetalRenderTarget::FillRoundedRectangle(float x, float y, float w,
    float h, float rx, float ry, Brush* brush)
{
    float radius = std::max(0.0f, std::min({rx, ry, w * 0.5f, h * 0.5f}));
    const float radii[4] = {radius,radius,radius,radius};
    impl_->DrawShape(x, y, w, h, radii, 0, brush,
        impl_->shapeType == 1 ? 3u : 1u);
}

void MetalRenderTarget::DrawRoundedRectangle(float x, float y, float w,
    float h, float rx, float ry, Brush* brush, float strokeWidth)
{
    float radius = std::max(0.0f, std::min({rx, ry, w * 0.5f, h * 0.5f}));
    const float radii[4] = {radius,radius,radius,radius};
    impl_->DrawShape(x, y, w, h, radii, strokeWidth, brush,
        impl_->shapeType == 1 ? 3u : 1u);
}

void MetalRenderTarget::FillPerCornerRoundedRectangle(float x, float y,
    float w, float h, float tl, float tr, float br, float bl, Brush* brush)
{
    const float limit = std::min(w, h) * 0.5f;
    float radii[4] = {std::clamp(tl,0.0f,limit),std::clamp(tr,0.0f,limit),
        std::clamp(br,0.0f,limit),std::clamp(bl,0.0f,limit)};
    impl_->DrawShape(x, y, w, h, radii, 0, brush,
        impl_->shapeType == 1 ? 3u : 1u);
}

void MetalRenderTarget::DrawPerCornerRoundedRectangle(float x, float y,
    float w, float h, float tl, float tr, float br, float bl, Brush* brush,
    float strokeWidth)
{
    const float limit = std::min(w, h) * 0.5f;
    float radii[4] = {std::clamp(tl,0.0f,limit),std::clamp(tr,0.0f,limit),
        std::clamp(br,0.0f,limit),std::clamp(bl,0.0f,limit)};
    impl_->DrawShape(x, y, w, h, radii, strokeWidth, brush,
        impl_->shapeType == 1 ? 3u : 1u);
}

void MetalRenderTarget::FillEllipse(float cx, float cy, float rx, float ry,
    Brush* brush)
{
    const auto* radial=dynamic_cast<const RadialGradientGeometryState*>(brush);
    if(impl_->activeEngine==JALIUM_ENGINE_VELLO&&impl_->vello&&impl_->vello->IsReady()&&
        !(radial && SvgRadialNeedsLimitRaster(impl_->EngineBrush(brush),impl_->VelloTransform()))){
        impl_->velloEncoder.EncodeFillEllipse(cx,cy,rx,ry,impl_->EngineBrush(brush),
            impl_->VelloTransform(),impl_->opacity);return;
    }
    const float radii[4] = {};
    impl_->DrawShape(cx-rx, cy-ry, rx*2, ry*2, radii, 0, brush, 2);
}

void MetalRenderTarget::DrawEllipse(float cx, float cy, float rx, float ry,
    Brush* brush, float strokeWidth)
{
    const float radii[4] = {};
    impl_->DrawShape(cx-rx, cy-ry, rx*2, ry*2, radii, strokeWidth, brush, 2);
}

void MetalRenderTarget::FillEllipseBatch(const float* data, uint32_t count)
{
    if (!data) return;
    for (uint32_t i = 0; i < count; ++i) {
        const float* item = data + static_cast<size_t>(i) * 5;
        uint32_t packed = 0; std::memcpy(&packed, item + 4, sizeof(packed));
        MetalSolidBrush brush(((packed >> 0) & 0xff) / 255.0f,
            ((packed >> 8) & 0xff) / 255.0f,
            ((packed >> 16) & 0xff) / 255.0f,
            ((packed >> 24) & 0xff) / 255.0f);
        FillEllipse(item[0], item[1], item[2], item[3], &brush);
    }
}

void MetalRenderTarget::DrawLine(float x1, float y1, float x2, float y2,
    Brush* brush, float strokeWidth)
{
    if (!impl_->drawing || !brush || !(strokeWidth > 0)) return;
    float dx = x2 - x1, dy = y2 - y1;
    float length = std::sqrt(dx * dx + dy * dy);
    if (length < 1e-6f) { FillEllipse(x1, y1, strokeWidth * 0.5f,
        strokeWidth * 0.5f, brush); return; }
    float nx = -dy / length * strokeWidth * 0.5f;
    float ny = dx / length * strokeWidth * 0.5f;
    float local[] = {x1+nx,y1+ny, x2+nx,y2+ny, x2-nx,y2-ny,
                     x1+nx,y1+ny, x2-nx,y2-ny, x1-nx,y1-ny};
    Matrix3x2 transform = impl_->DeviceTransform();
    MetalQuad vertices{};
    for (size_t i = 0; i < vertices.size(); ++i)
        Transform(transform, local[i*2], local[i*2+1], vertices[i].x, vertices[i].y);
    MetalShaderParams params = impl_->Params(brush, 0);
    auto singleSample = impl_->singleSampleShapePipeline && IsPixelAlignedQuad(vertices)
        ? impl_->singleSampleShapePipeline : nil;
    impl_->Draw(vertices, impl_->shapePipeline, params, nil, nil, nil, singleSample);
}

void MetalRenderTarget::FillPolygon(const float* points, uint32_t pointCount,
    Brush* brush, int32_t fillRule)
{
    if (!impl_->drawing || !points || pointCount < 3 || !brush) return;
    for (size_t i=0;i<size_t(pointCount)*2;++i) if (!std::isfinite(points[i])) return;
    if(impl_->activeEngine==JALIUM_ENGINE_VELLO&&impl_->vello&&impl_->vello->IsReady()&&
        dynamic_cast<MetalSolidBrush*>(brush)){
        impl_->velloEncoder.EncodeFillPolygon(points,pointCount,impl_->EngineBrush(brush),
            fillRule==0?FillRule::EvenOdd:FillRule::NonZero,impl_->VelloTransform(),impl_->opacity);
        return;
    }
    Contour contour;
    contour.points.assign(points, points + static_cast<size_t>(pointCount) * 2);
    contour.closed = true;
    impl_->FillContours({contour}, brush, fillRule == 0 ? FillRule::EvenOdd : FillRule::NonZero);
}

void MetalRenderTarget::DrawPolygon(const float* points, uint32_t pointCount,
    Brush* brush, float strokeWidth, bool closed, int32_t lineJoin,
    float miterLimit)
{
    if (!impl_->drawing || !points || pointCount < 2 || !brush ||
        !(strokeWidth > 0) || !std::isfinite(strokeWidth)) return;
    for (size_t i=0;i<size_t(pointCount)*2;++i) if (!std::isfinite(points[i])) return;
    std::vector<StrokeVertex> vertices;
    std::vector<uint32_t> indices;
    std::vector<Contour> outlines;
    const auto t = impl_->DeviceTransform();
    const float scale = MaxScaleFromMatrix(t.m11, t.m12, t.m21, t.m22);
    ExpandStrokePath(vertices, indices, points, pointCount, strokeWidth,
        static_cast<ImpellerJoin>(std::clamp(lineJoin, 0, 2)), miterLimit,
        ImpellerCap::Butt, closed, 1, 1, 1, 1, &outlines, 1 / std::max(scale, 0.01f));
    impl_->FillContours(outlines, brush, FillRule::NonZero);
}

void MetalRenderTarget::FillPath(float startX, float startY,
    const float* commands, uint32_t commandLength, Brush* brush,
    int32_t fillRule, int32_t edgeMode)
{
    if (!impl_->drawing || !commands || commandLength == 0 || !brush) return;
    auto geometry = impl_->PathContours(startX, startY, commands, commandLength);
    if (!geometry) return;
    if (edgeMode != 1 && edgeMode != 2 && !geometry->contours.empty())
        edgeMode = geometry->contours.front().edgeMode;
    if (edgeMode != 1 && edgeMode != 2 && impl_->activeEngine == JALIUM_ENGINE_VELLO &&
        impl_->vello && impl_->vello->IsReady() && dynamic_cast<MetalSolidBrush*>(brush)) {
        impl_->velloEncoder.EncodeFillPath(startX, startY, commands, commandLength,
            impl_->EngineBrush(brush), fillRule == 0 ? FillRule::EvenOdd : FillRule::NonZero,
            impl_->VelloTransform(), impl_->opacity);
        return;
    }
    impl_->FillContours(geometry->contours, brush,
        fillRule == 0 ? FillRule::EvenOdd : FillRule::NonZero, edgeMode);
}

void MetalRenderTarget::StrokePath(float startX, float startY,
    const float* commands, uint32_t commandLength, Brush* brush,
    float strokeWidth, bool closed, int32_t lineJoin, float miterLimit,
    int32_t lineCap, const float* dashPattern, uint32_t dashCount,
    float dashOffset, int32_t edgeMode)
{
    if (!impl_->drawing || !commands || commandLength == 0 || !brush ||
        !(strokeWidth > 0) || !std::isfinite(strokeWidth)) return;
    auto geometry = impl_->PathContours(startX, startY, commands, commandLength);
    if (!geometry) return;
    const auto transform = impl_->DeviceTransform();
    const float scale = MaxScaleFromMatrix(transform.m11, transform.m12,
        transform.m21, transform.m22);
    auto outlines = BuildStrokeContours(geometry->contours, strokeWidth, closed, lineJoin,
        miterLimit, lineCap, dashPattern, dashCount, dashOffset, scale);
    // Joining and crossing primitives are unioned before brush opacity is
    // applied. A translucent stroke has one alpha everywhere in its interior.
    impl_->FillContours(outlines, brush, FillRule::NonZero, edgeMode);
}

void MetalRenderTarget::DrawContentBorder(float x, float y, float w, float h,
    float blRadius, float brRadius, Brush* fillBrush, Brush* strokeBrush,
    float strokeWidth)
{
    if (fillBrush)
        FillPerCornerRoundedRectangle(x, y, w, h, 0, 0, brRadius, blRadius,
            fillBrush);
    if (!strokeBrush || !(strokeWidth > 0)) return;
    DrawLine(x, y, x, y + h - blRadius, strokeBrush, strokeWidth);
    DrawLine(x + w, y, x + w, y + h - brRadius, strokeBrush, strokeWidth);
    std::vector<float> points = {x, y+h-blRadius, x+blRadius,y+h,
        x+w-brRadius,y+h, x+w,y+h-brRadius};
    DrawPolygon(points.data(), static_cast<uint32_t>(points.size()/2),
        strokeBrush, strokeWidth, false, 2, 10);
}

JaliumResult MetalRenderTarget::SetTextGlyphRanges(const uint32_t* pairs, uint32_t count, int32_t mode)
{
    // Build before swapping, so allocation failures cannot retire the old state.
    std::vector<std::pair<uint32_t, uint32_t>> sorted;
    for (uint32_t i = 0; i < count; ++i)
        if (pairs[2 * i + 1]) sorted.emplace_back(pairs[2 * i], pairs[2 * i] + pairs[2 * i + 1]);
    std::sort(sorted.begin(), sorted.end());
    std::vector<uint32_t> merged;
    for (const auto& span : sorted) {
        if (!merged.empty() && span.first <= merged[merged.size() - 2] + merged.back())
            merged.back() = std::max(merged.back(), span.second - merged[merged.size() - 2]);
        else { merged.push_back(span.first); merged.push_back(span.second - span.first); }
    }
    impl_->glyphRanges.swap(merged); impl_->glyphVisibility = mode;
    return JALIUM_OK;
}

void MetalRenderTarget::RenderText(const wchar_t* text, uint32_t textLength,
    TextFormat* format, float x, float y, float w, float h, Brush* brush)
{
    auto* metalFormat = dynamic_cast<MetalTextFormat*>(format);
    if (!metalFormat || !brush || !text || textLength == 0 || w <= 0 || h <= 0)
        return;
    const auto scissor = impl_->CurrentScissor();
    if (!scissor.width || !scissor.height) return;
    const MetalScissorPixels visibilityClip{scissor.x, scissor.y, scissor.width, scissor.height};
    float r=1,g=1,b=1,a=1;
    Brush* maskBrush = nullptr;
    if (auto* solid = dynamic_cast<MetalSolidBrush*>(brush)) {
        r=solid->r; g=solid->g; b=solid->b; a=solid->a;
    } else if (dynamic_cast<MetalLinearGradientBrush*>(brush) ||
               dynamic_cast<MetalRadialGradientBrush*>(brush)) {
        // Cache only glyph coverage. Resolve the current gradient, paint
        // transform and opacity on every draw, including cache hits.
        maskBrush = brush;
    } else return;
    uint32_t pixelWidth=0, pixelHeight=0;
    float deviceX=0, deviceY=0;
    Matrix3x2 transform = impl_->DeviceTransform();
    float matrix[6] = {transform.m11, transform.m12, transform.m21,
        transform.m22, transform.dx, transform.dy};
    const auto [cacheTransform, offsetX, offsetY] = GetTextRasterPlacement(matrix, x, y);
    uint64_t cacheKey=Fnv1a64(text,static_cast<size_t>(textLength)*sizeof(wchar_t));
    auto mix=[&](const void* value,size_t bytes){cacheKey=Fnv1a64(value,bytes,cacheKey);};
    uint64_t formatIdentity=metalFormat->CacheIdentity();mix(&formatIdentity,sizeof(formatIdentity));
    const bool fractionalPositioning = UsesFractionalFontPositioning(*metalFormat);
    mix(&fractionalPositioning, sizeof(fractionalPositioning));
    float layout[]={w,h,r,g,b,a};mix(layout,sizeof(layout));
    mix(cacheTransform.data(), sizeof(cacheTransform[0]) * cacheTransform.size());
    uint32_t viewport[]={impl_->pixelWidth,impl_->pixelHeight};
    mix(viewport,sizeof(viewport));
    mix(&impl_->glyphVisibility, sizeof(impl_->glyphVisibility));
    if (!impl_->glyphRanges.empty()) mix(impl_->glyphRanges.data(), impl_->glyphRanges.size() * sizeof(uint32_t));
    if(auto* cached=impl_->FindTextRaster(cacheKey,offsetX,offsetY)){
        impl_->DrawTextRaster(cached->texture,cached->x+offsetX,cached->y+offsetY,
            cached->width,cached->height,visibilityClip,maskBrush);return;
    }
    const bool rasterized = metalFormat->Rasterize(text, textLength, x, y, w, h, matrix,
        0, 0, static_cast<float>(impl_->pixelWidth), static_cast<float>(impl_->pixelHeight),
        r, g, b, a, impl_->textRasterPixels, pixelWidth, pixelHeight, deviceX, deviceY,
        impl_->glyphRanges.data(), static_cast<uint32_t>(impl_->glyphRanges.size() / 2),
        impl_->glyphVisibility, &visibilityClip);
    id<MTLTexture> texture = impl_->UploadTextRaster(rasterized, pixelWidth, pixelHeight);
    if (!texture) return;
    impl_->CacheTextRaster(cacheKey,texture,deviceX,deviceY,pixelWidth,pixelHeight,offsetX,offsetY);
    impl_->DrawTextRaster(texture, deviceX, deviceY,
        static_cast<float>(pixelWidth), static_cast<float>(pixelHeight), visibilityClip, maskBrush);
}

void MetalRenderTarget::RenderParagraphLine(TextParagraph* paragraph, uint32_t line,
    float x, float y, float opacity)
{ RenderParagraphCore(paragraph, line, x, y, opacity, nullptr, 0, UINT32_MAX); }

JaliumResult MetalRenderTarget::RenderParagraphSlice(TextParagraph* paragraph, uint32_t line,
    float x, float y, uint32_t start, uint32_t length, const float* rgba)
{
    auto* metal = dynamic_cast<MetalTextParagraph*>(paragraph);
    if (!metal) return JALIUM_ERROR_NOT_SUPPORTED;
    RenderParagraphCore(paragraph, line, x, y, 1, rgba, start, length);
    return JALIUM_OK;
}

JaliumResult MetalRenderTarget::RenderParagraphBrush(TextParagraph* paragraph, uint32_t line,
    float x, float y, uint32_t start, uint32_t length, Brush* brush)
{
    if (!dynamic_cast<MetalTextParagraph*>(paragraph)) return JALIUM_ERROR_NOT_SUPPORTED;
    if (!brush || !impl_->encoder) return JALIUM_ERROR_INVALID_ARGUMENT;
    if (auto* solid = dynamic_cast<MetalSolidBrush*>(brush)) {
        float rgba[]{solid->r, solid->g, solid->b, solid->a};
        return RenderParagraphSlice(paragraph, line, x, y, start, length, rgba);
    }
    if (!dynamic_cast<MetalLinearGradientBrush*>(brush) && !dynamic_cast<MetalRadialGradientBrush*>(brush))
        return JALIUM_ERROR_NOT_SUPPORTED;
    const float white[]{1, 1, 1, 1};
    RenderParagraphCore(paragraph, line, x, y, 1, white, start, length, brush);
    return JALIUM_OK;
}

void MetalRenderTarget::RenderParagraphCore(TextParagraph* paragraph, uint32_t line, float x, float y,
    float opacity, const float* paintColor, uint32_t ownerStart, uint32_t ownerLength, Brush* maskBrush)
{
    auto* metal = dynamic_cast<MetalTextParagraph*>(paragraph);
    if (!metal || !impl_->encoder || opacity <= 0) return;
    const auto scissor = impl_->CurrentScissor();
    if (!scissor.width || !scissor.height) return;
    const MetalScissorPixels visibilityClip{scissor.x, scissor.y, scissor.width, scissor.height};
    Matrix3x2 transform = impl_->DeviceTransform();
    float matrix[] = {transform.m11, transform.m12, transform.m21,
        transform.m22, transform.dx, transform.dy};
    const auto [cacheTransform, offsetX, offsetY] = GetTextRasterPlacement(matrix, x, y);
    uint64_t identity = metal->CacheIdentity();
    // A separate cache namespace cannot alias legacy TextFormat identities.
    const uint64_t tag = 0x7061726167726170ull;
    uint64_t cacheKey = Fnv1a64(&tag, sizeof(tag));
    auto mix = [&](const void* value, size_t bytes) { cacheKey = Fnv1a64(value, bytes, cacheKey); };
    mix(&identity, sizeof(identity)); mix(&line, sizeof(line));
    mix(&ownerStart, sizeof(ownerStart)); mix(&ownerLength, sizeof(ownerLength));
    if (paintColor) mix(paintColor, sizeof(float) * 4);
    mix(&opacity, sizeof(opacity));
    mix(cacheTransform.data(), sizeof(cacheTransform[0]) * cacheTransform.size());
    uint32_t viewport[] = {impl_->pixelWidth, impl_->pixelHeight}; mix(viewport, sizeof(viewport));
    mix(&impl_->glyphVisibility, sizeof(impl_->glyphVisibility));
    if (!impl_->glyphRanges.empty()) mix(impl_->glyphRanges.data(), impl_->glyphRanges.size() * sizeof(uint32_t));
    if (auto* cached = impl_->FindTextRaster(cacheKey,offsetX,offsetY)) {
        impl_->DrawTextRaster(cached->texture, cached->x+offsetX, cached->y+offsetY,
            cached->width, cached->height, visibilityClip, maskBrush);
        return;
    }
    uint32_t width = 0, height = 0;
    float deviceX = 0, deviceY = 0;
    const bool rasterized = metal->RasterizeLine(line, x, y, opacity, matrix, impl_->pixelWidth, impl_->pixelHeight,
        impl_->textRasterPixels, width, height, deviceX, deviceY, impl_->glyphRanges.data(),
        static_cast<uint32_t>(impl_->glyphRanges.size() / 2), impl_->glyphVisibility,
        paintColor, ownerStart, ownerLength, &visibilityClip);
    id<MTLTexture> texture = impl_->UploadTextRaster(rasterized, width, height);
    if (!texture) return;
    impl_->CacheTextRaster(cacheKey,texture,deviceX,deviceY,width,height,offsetX,offsetY);
    impl_->DrawTextRaster(texture, deviceX, deviceY, width, height, visibilityClip, maskBrush);
}

void MetalRenderTarget::PushTransform(const float* matrix)
{
    if (!matrix) return;
    Matrix3x2 value{matrix[0],matrix[1],matrix[2],matrix[3],matrix[4],matrix[5]};
    impl_->transforms.push_back(Multiply(impl_->transforms.back(), value));
    impl_->InvalidateDeviceTransform();
}
void MetalRenderTarget::PopTransform()
{
    if (impl_->transforms.size() > 1) {
        impl_->transforms.pop_back();
        impl_->InvalidateDeviceTransform();
    }
}

JaliumResult MetalRenderTarget::PushPathClip(float startX, float startY,
    const float* commands, uint32_t length, int32_t fillRule)
{
    if (!commands || !length) return JALIUM_ERROR_INVALID_ARGUMENT;
    auto geometry = impl_->PathContours(startX, startY, commands, length);
    if (!geometry) return JALIUM_ERROR_INVALID_ARGUMENT;
    return impl_->PushContourClip(geometry->contours,
        fillRule == 0 ? FillRule::EvenOdd : FillRule::NonZero,
        geometry->contours.empty() ? -1 : geometry->contours.front().edgeMode);
}

JaliumResult MetalRenderTarget::PushStrokePathClip(float startX, float startY,
    const float* commands, uint32_t length, float width, bool closed,
    int32_t join, float miter, int32_t cap, const float* dash, uint32_t dashCount,
    float phase, int32_t edgeMode)
{
    auto geometry = impl_->PathContours(startX, startY, commands, length);
    if (!geometry || !(width > 0) || !std::isfinite(width)) return JALIUM_ERROR_INVALID_ARGUMENT;
    const auto transform = impl_->DeviceTransform();
    const float scale = MaxScaleFromMatrix(transform.m11, transform.m12, transform.m21, transform.m22);
    auto contours = BuildStrokeContours(geometry->contours, width, closed, join, miter, cap, dash, dashCount, phase, scale);
    return impl_->PushContourClip(contours, FillRule::NonZero, edgeMode);
}

void MetalRenderTarget::PushClip(float x, float y, float w, float h)
{ impl_->PushBoxClip(x, y, w, h, false); }
void MetalRenderTarget::PushClipAliased(float x, float y, float w, float h)
{ impl_->PushBoxClip(x, y, w, h, true); }
void MetalRenderTarget::PushRoundedRectClip(float x, float y, float w, float h,
    float rx, float ry)
{
    impl_->PushRoundedClip(x, y, w, h, rx, ry, false);
}
JaliumResult MetalRenderTarget::PushEllipticalRectClip(const JaliumEllipticalRectClip& c)
{
    impl_->PushEllipticalClip(c, false);
    return JALIUM_OK;
}
void MetalRenderTarget::PushPerCornerRoundedRectClip(float x, float y, float w,
    float h, float tl, float tr, float br, float bl)
{
    impl_->WillChangeClip();
    ClipState clip;
    Matrix3x2 transform = impl_->DeviceTransform();
    clip.localRect = {x,y,w,h};
    clip.deviceRect = TransformBounds(transform, x,y,w,h);
    clip.deviceToLocal = impl_->DeviceToLocalTransform().matrix;
    clip.radii[0]=tl; clip.radii[1]=tr;
    clip.radii[2]=br; clip.radii[3]=bl; clip.rounded=true;
    impl_->AppendClip(std::move(clip));
}
void MetalRenderTarget::PushRoundedRectClipExclude(float x, float y, float w,
    float h, float rx, float ry)
{ impl_->PushRoundedClip(x, y, w, h, rx, ry, true); }
void MetalRenderTarget::PopClip()
{
    if (impl_->clips.empty()) return;
    impl_->WillChangeClip();
    impl_->clips.pop_back();
    impl_->UpdateClipScissor();
}
void MetalRenderTarget::PunchTransparentRect(float x,float y,float w,float h)
{
    MetalSolidBrush clear(0,0,0,0); const float radii[4]={};
    impl_->DrawShape(x,y,w,h,radii,0,&clear,0,true);
}
void MetalRenderTarget::PushOpacity(float value)
{ impl_->opacities.push_back(impl_->opacity); impl_->opacity*=std::clamp(value,0.0f,1.0f); }
void MetalRenderTarget::PopOpacity()
{ if(!impl_->opacities.empty()){impl_->opacity=impl_->opacities.back();impl_->opacities.pop_back();} }
void MetalRenderTarget::SetShapeType(int type,float n)
{ impl_->shapeType=type; impl_->shapeExponent=std::max(n,1.0f); }
void MetalRenderTarget::SetVSyncEnabled(bool enabled)
{
#if TARGET_OS_OSX
    if (impl_->presentGate && vsyncEnabled_ != enabled) impl_->presentGate->Invalidate();
    impl_->layer.displaySyncEnabled=enabled;
#endif
    vsyncEnabled_=enabled;
}
void MetalRenderTarget::SetExternalPresentPacing(bool enabled)
{ impl_->externalPacing=enabled; }
void MetalRenderTarget::SetPathMsaaSampleCount(uint32_t count)
{ if(count==1||count==2||count==4||count==8)impl_->pendingPathMsaa=count; }
void MetalRenderTarget::SetDpi(float x,float y)
{
    if (!(x > 0) || !(y > 0)) return;
    impl_->dpiX = x;
    impl_->dpiY = y;
    impl_->InvalidateDeviceTransform();
#if TARGET_OS_OSX
    // Non-scaling contents gravity uses this scale to map drawable pixels back
    // to AppKit points. Retina frames must not appear twice their logical size.
    impl_->layer.contentsScale = x / 96.0;
#endif
    if(!impl_->drawing)(void)Resize(width_,height_);
}
void MetalRenderTarget::AddDirtyRect(float x,float y,float w,float h)
{
    if(w<=0||h<=0)return;
    const auto bounds = TransformBounds(impl_->DeviceTransform(), x, y, w, h);
    auto& damage = impl_->damageBounds;
    if (!damage)
        damage.emplace(MetalScissorBounds::EmptyUnion());
    damage->Include(MetalScissorBounds::FromRect(bounds.x, bounds.y, bounds.width, bounds.height));
}
void MetalRenderTarget::SetFullInvalidation(){impl_->fullInvalidation=true;}

void MetalRenderTarget::DrawBitmap(Bitmap* bitmap,float x,float y,float w,float h,
    float opacity)
{ DrawBitmap(bitmap,x,y,w,h,opacity,0); }
void MetalRenderTarget::DrawBitmap(Bitmap* bitmap,float x,float y,float w,float h,
    float opacity,int scalingMode)
{
    auto* metalBitmap=dynamic_cast<MetalBitmap*>(bitmap);if(!metalBitmap)return;
    id<MTLTexture> texture=(__bridge id<MTLTexture>)metalBitmap->EnsureTexture(
        impl_->backend->DeviceHandle(), impl_->backend->CommandQueueHandle());
    impl_->DrawTexture(texture,x,y,w,h,opacity,scalingMode,
        {0,0,static_cast<float>(metalBitmap->GetWidth()),
         static_cast<float>(metalBitmap->GetHeight())});
}

void MetalRenderTarget::DrawVideoSurface(VideoSurface* surface,float x,float y,
    float w,float h,float opacity,int scalingMode)
{
    auto* metal=dynamic_cast<MetalVideoSurface*>(surface);if(!metal)return;
    metal->RetainForCommandBuffer((__bridge void*)impl_->commandBuffer);
    id<MTLTexture> texture=(__bridge id<MTLTexture>)metal->TextureHandle(0);
    id<MTLTexture> chroma=(__bridge id<MTLTexture>)metal->TextureHandle(1);
    if(chroma){
        MetalShaderParams p=impl_->Params(nullptr,0);p[17]=impl_->opacity*opacity;
        p[300]=metal->IsVideoRange()?1.0f:0.0f;
        p[301]=static_cast<float>(metal->YuvMatrix());
        auto quad=impl_->Quad(x,y,w,h);id<MTLRenderCommandEncoder> encoder=impl_->EnsureEncoder();
        NSUInteger offset=0;if(!encoder||!impl_->UploadVertices(quad.data(),quad.size(),offset))return;
        impl_->SetEncoderPipeline(impl_->yuvPipeline);
        [encoder setVertexBuffer:impl_->frame->vertices offset:offset atIndex:0];
        [encoder setFragmentBytes:p.data() length:FragmentParamByteCount(p) atIndex:0];
        [encoder setFragmentTexture:texture atIndex:0];[encoder setFragmentTexture:chroma atIndex:1];
        id<MTLSamplerState> sampler=scalingMode==3?impl_->nearestSampler:
            ((scalingMode==0||scalingMode==2)?impl_->highQualitySampler:impl_->linearSampler);
        impl_->SetEncoderSampler(sampler);
        [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:6];
    }else impl_->DrawTexture(texture,x,y,w,h,opacity,scalingMode,
        {0,0,static_cast<float>(metal->GetWidth()),static_cast<float>(metal->GetHeight())});
}

void MetalRenderTarget::BlitInkLayer(void* bitmap,float x,float y,float opacity)
{
    auto* layer=static_cast<MetalInkLayer*>(bitmap);if(!layer||!layer->texture)return;
    impl_->DrawTexture(layer->texture,x,y,static_cast<float>(layer->width),
        static_cast<float>(layer->height),opacity,0,
        {0,0,static_cast<float>(layer->width),static_cast<float>(layer->height)});
}

bool MetalRenderTarget::SupportsRetainedLayers() const { return true; }

void* MetalRenderTarget::RealizeLayerBegin(void* existingLayer, float x,
    float y, float w, float h)
{
    if (!impl_->drawing || !std::isfinite(x) || !std::isfinite(y) ||
        !std::isfinite(w) || !std::isfinite(h) || w <= 0 || h <= 0) return nullptr;
    const auto transform = impl_->DeviceTransform();
    if (std::abs(transform.m12) > 0.0001f || std::abs(transform.m21) > 0.0001f ||
        std::abs(transform.m11) <= 0.0001f || std::abs(transform.m22) <= 0.0001f)
        return nullptr;
    float x0, y0, x1, y1;
    Transform(transform, x, y, x0, y0);
    Transform(transform, x + w, y + h, x1, y1);
    if (!std::isfinite(x0) || !std::isfinite(y0) ||
        !std::isfinite(x1) || !std::isfinite(y1) || x0 == x1 || y0 == y1)
        return nullptr;
    const float left = std::floor(std::min(x0, x1)), top = std::floor(std::min(y0, y1));
    const float right = std::ceil(std::max(x0, x1)), bottom = std::ceil(std::max(y0, y1));
    const RectF bounds{left, top, right - left, bottom - top};
    // Retained layers are rendered in viewport coordinates. A capture crossing its edge
    // contains only part of the subtree; compositing it after a scroll would
    // sample outside the texture and stretch its last row/column into the gap.
    // Refuse before changing any encoder/clip state so the caller draws normally
    // and retries a complete capture when the subtree moves into the viewport.
    if (!std::isfinite(bounds.x) || !std::isfinite(bounds.y) ||
        !std::isfinite(bounds.width) || !std::isfinite(bounds.height) ||
        bounds.x < 0 || bounds.y < 0 || bounds.width <= 0 || bounds.height <= 0 ||
        bounds.x + bounds.width > impl_->pixelWidth ||
        bounds.y + bounds.height > impl_->pixelHeight)
        return nullptr;
    // Keep neighboring texels for filtered sampling. Small layers share one
    // viewport-sized render target per nesting depth, so stencil, MSAA and
    // shader coordinates stay the same while each cached texture is compact.
    constexpr float samplingPadding = 8;
    const float copyLeft = std::max(0.0f, left - samplingPadding);
    const float copyTop = std::max(0.0f, top - samplingPadding);
    const auto copyWidth = static_cast<uint32_t>(
        std::min(static_cast<float>(impl_->pixelWidth), right + samplingPadding) - copyLeft);
    const auto copyHeight = static_cast<uint32_t>(
        std::min(static_cast<float>(impl_->pixelHeight), bottom + samplingPadding) - copyTop);
    // Large captures can render into their final texture without a large copy.
    const bool compact = uint64_t{copyWidth} * copyHeight <=
        uint64_t{impl_->pixelWidth} * impl_->pixelHeight / 2;
    id<MTLTexture> captureTarget = nil;
    if (compact) {
        const size_t depth = impl_->retainedClipStack.size();
        auto& targets = impl_->retainedCaptureTargets;
        if (targets.size() <= depth) targets.resize(depth + 1);
        if (!targets[depth]) {
            targets[depth] = CreateTexture(impl_->device, impl_->pixelWidth, impl_->pixelHeight);
            targets[depth].label = @"Jalium retained layer capture";
        }
        captureTarget = targets[depth];
        if (!captureTarget) return nullptr;
    }

    const uint32_t textureWidth = compact ? copyWidth : impl_->pixelWidth;
    const uint32_t textureHeight = compact ? copyHeight : impl_->pixelHeight;
    auto* layer = static_cast<MetalRetainedLayer*>(existingLayer);
    id<MTLTexture> texture = layer ? layer->texture : nil;
    id<MTLHeap> heap = layer ? layer->heap : nil;
    if (!texture || texture.width != textureWidth || texture.height != textureHeight) {
        texture = impl_->NewPersistentTexture(textureWidth, textureHeight, &heap);
        if (!texture) return nullptr;
    }
    if (!layer) layer = new MetalRetainedLayer();

    impl_->FlushVello();
    impl_->EndEncoder();
    if (!compact) captureTarget = texture;
    impl_->captureStack.push_back({impl_->currentTarget, {captureTarget, bounds}});
    // A reusable layer must contain its complete subtree. Ancestor clips,
    // including this frame's damage clip, are applied when it is composited.
    impl_->retainedClipStack.push_back(std::move(impl_->clips));
    impl_->clips.clear();
    impl_->currentTarget = captureTarget;
    impl_->UpdateClipScissor();
    if (!impl_->EnsureEncoder(true, MTLClearColorMake(0,0,0,0), true)) {
        impl_->RestoreRetainedCapture();
        if (!existingLayer) delete layer;
        return nullptr;
    }

    layer->texture = texture;
    layer->heap = heap;
    layer->source = compact
        ? RectF{left - copyLeft, top - copyTop, bounds.width, bounds.height}
        : bounds;
    layer->mirrorX = x1 < x0;
    layer->mirrorY = y1 < y0;
    const double physicalWidth = static_cast<double>(x1) - x0;
    const double physicalHeight = static_cast<double>(y1) - y0;
    layer->normalizedOffsetX = ((layer->mirrorX ? right : left) -
        static_cast<double>(x0)) / physicalWidth;
    layer->normalizedOffsetY = ((layer->mirrorY ? bottom : top) -
        static_cast<double>(y0)) / physicalHeight;
    layer->normalizedWidth = bounds.width / std::abs(physicalWidth);
    layer->normalizedHeight = bounds.height / std::abs(physicalHeight);
    return layer;
}

void MetalRenderTarget::RealizeLayerEnd(void* layerHandle)
{
    if (!layerHandle || impl_->captureStack.empty() || impl_->retainedClipStack.empty()) return;
    impl_->FlushVello();
    impl_->EndEncoder();
    auto* layer = static_cast<MetalRetainedLayer*>(layerHandle);
    const auto& capture = impl_->captureStack.back().second;
    if (capture.texture != layer->texture) {
        if (id<MTLBlitCommandEncoder> blit = [impl_->commandBuffer blitCommandEncoder]) {
            const auto left = static_cast<NSUInteger>(capture.bounds.x - layer->source.x);
            const auto top = static_cast<NSUInteger>(capture.bounds.y - layer->source.y);
            [blit copyFromTexture:capture.texture sourceSlice:0 sourceLevel:0
                sourceOrigin:MTLOriginMake(left, top, 0)
                sourceSize:MTLSizeMake(layer->texture.width, layer->texture.height, 1)
                toTexture:layer->texture destinationSlice:0 destinationLevel:0
                destinationOrigin:MTLOriginMake(0, 0, 0)];
            [blit endEncoding];
        } else {
            // Keep the completed render as the layer if the copy could not be encoded.
            layer->texture = capture.texture;
            layer->heap = nil;
            layer->source = capture.bounds;
            impl_->retainedCaptureTargets[impl_->retainedClipStack.size() - 1] = nil;
        }
    }
    impl_->RestoreRetainedCapture();
}

void MetalRenderTarget::CompositeLayer(void* layerHandle, float x, float y,
    float w, float h, float opacity)
{
    auto* layer = static_cast<MetalRetainedLayer*>(layerHandle);
    if (!layer || !layer->texture || !std::isfinite(x) || !std::isfinite(y) ||
        !std::isfinite(w) || !std::isfinite(h) || !std::isfinite(opacity) ||
        w <= 0 || h <= 0 || opacity <= 0) return;
    if (impl_->frame && impl_->frame->gpuRetainedObjects) {
        [impl_->frame->gpuRetainedObjects addObject:layer->texture];
        if (layer->heap) [impl_->frame->gpuRetainedObjects addObject:layer->heap];
    }
    const float drawX = static_cast<float>(x + layer->normalizedOffsetX * w);
    const float drawY = static_cast<float>(y + layer->normalizedOffsetY * h);
    const float drawWidth = static_cast<float>(layer->normalizedWidth * w);
    const float drawHeight = static_cast<float>(layer->normalizedHeight * h);
    float x0, y0, x1, y1;
    const auto transform = impl_->DeviceTransform();
    Transform(transform, drawX, drawY, x0, y0);
    Transform(transform, drawX + drawWidth, drawY + drawHeight, x1, y1);
    const bool samePixelGrid = std::abs(transform.m12) < 1.0e-6f &&
        std::abs(transform.m21) < 1.0e-6f &&
        std::abs(x0 - std::round(x0)) < 1.0e-4f &&
        std::abs(y0 - std::round(y0)) < 1.0e-4f &&
        std::abs(std::abs(x1 - x0) - layer->source.width) < 1.0e-4f &&
        std::abs(std::abs(y1 - y0) - layer->source.height) < 1.0e-4f;
    impl_->DrawTexture(layer->texture, drawX, drawY, drawWidth, drawHeight, opacity,
        samePixelGrid ? 3 : 0, layer->source, false, false, nullptr,
        layer->mirrorX, layer->mirrorY);
}

void MetalRenderTarget::DestroyRetainedLayer(void* layerHandle)
{
    auto* layer = static_cast<MetalRetainedLayer*>(layerHandle);
    if (!layer) return;
    // One empty command buffer per layer exhausts Metal's queue pool after an
    // idle eviction burst, blocking the UI before BeginDraw. The next submitted
    // frame provides one fence for all prior uses, including the current draw.
    impl_->pendingRetainedLayers.emplace_back(layer,impl_->simulatedDeviceLost);
}

void MetalRenderTarget::DrawBackdropFilter(float x,float y,float w,float h,
    const char* filter,const char* material,const char* tint,float tintOpacity,
    float blurRadius,float tl,float tr,float br,float bl)
{
    DrawBackdropFilterEx(x,y,w,h,filter,material,tint,tintOpacity,blurRadius,
        0,1,1,tl,tr,br,bl);
}

void MetalRenderTarget::DrawBackdropFilterEx(float x,float y,float w,float h,
    const char*,const char*,const char* tint,float tintOpacity,float blurRadius,
    float noiseIntensity,float saturation,float luminosity,float tl,float tr,
    float br,float bl)
{
    float rr=0.5f,gg=0.5f,bb=0.5f;
    if(tint&&tint[0]=='#'){
        unsigned value=0;
        if(std::sscanf(tint+1,"%06x",&value)==1){
            rr=((value>>16)&255)/255.0f;gg=((value>>8)&255)/255.0f;bb=(value&255)/255.0f;
        }
    }
    JaliumBackdropMaterialDesc descriptor{};
    descriptor.structSize=sizeof(descriptor);
    descriptor.blurType=JALIUM_BACKDROP_BLUR_GAUSSIAN;
    descriptor.x=x;descriptor.y=y;descriptor.width=w;descriptor.height=h;
    descriptor.blurRadius=blurRadius;descriptor.blurSigma=0;
    descriptor.noiseIntensity=noiseIntensity;
    descriptor.tintR=rr;descriptor.tintG=gg;descriptor.tintB=bb;
    descriptor.tintA=tintOpacity;descriptor.saturation=saturation;
    descriptor.luminosity=luminosity;descriptor.brightness=1;
    descriptor.contrast=1;descriptor.opacity=1;
    descriptor.cornerRadiusTL=tl;descriptor.cornerRadiusTR=tr;
    descriptor.cornerRadiusBR=br;descriptor.cornerRadiusBL=bl;
    DrawBackdropMaterial(descriptor);
}

void MetalRenderTarget::DrawBackdropMaterial(const JaliumBackdropMaterialDesc& d)
{
    if (!impl_->drawing || d.width <= 0 || d.height <= 0) return;
    RectF bounds=TransformBounds(impl_->DeviceTransform(),d.x,d.y,d.width,d.height);
    float scale=std::max(impl_->dpiX,impl_->dpiY)/96.0f;
    auto blur=impl_->BlurBackdrop(bounds,d.blurRadius*scale,d.blurSigma*scale,d.blurType);
    auto blurred=blur.texture;
    if (!blurred) return;
    PushPerCornerRoundedRectClip(d.x,d.y,d.width,d.height,d.cornerRadiusTL,
        d.cornerRadiusTR,d.cornerRadiusBR,d.cornerRadiusBL);

    MetalShaderParams p=impl_->Params(nullptr,0);p[180]=3;
    p[320]=std::max(d.brightness,0.0f);
    p[321]=std::max(d.contrast,0.0f);
    p[322]=std::max(d.saturation,0.0f);
    p[323]=d.hueRotation;
    p[324]=std::clamp(d.grayscale,0.0f,1.0f);
    p[325]=std::clamp(d.sepia,0.0f,1.0f);
    p[326]=std::clamp(d.invert,0.0f,1.0f);
    p[327]=std::max(d.luminosity,0.0f);
    p[328]=d.tintR;p[329]=d.tintG;p[330]=d.tintB;
    p[331]=std::clamp(d.tintA,0.0f,1.0f);
    p[332]=std::max(d.noiseIntensity,0.0f);
    p[333]=std::clamp(d.opacity,0.0f,1.0f);
    impl_->Draw(impl_->Quad(d.x,d.y,d.width,d.height,
        (bounds.x-blur.originX)/blurred.width,(bounds.y-blur.originY)/blurred.height,
        (bounds.x+bounds.width-blur.originX)/blurred.width,
        (bounds.y+bounds.height-blur.originY)/blurred.height),impl_->effectPipeline,p,
        blurred,impl_->linearSampler);
    PopClip();
}

void MetalRenderTarget::DrawGlowingBorderHighlight(float x,float y,float w,
    float h,float phase,float r,float g,float b,float stroke,float trail,
    float dim,float screenW,float screenH)
{
    if(!impl_->drawing||w<=0||h<=0)return;
    auto p=impl_->Params(nullptr,0);p[180]=0;p[181]=x;p[182]=y;p[183]=w;p[184]=h;
    p[185]=r;p[186]=g;p[187]=b;p[188]=stroke;p[189]=trail;p[190]=phase;p[191]=dim;
    impl_->Draw(impl_->Quad(0,0,screenW,screenH),impl_->highlightPipeline,p);
}

void MetalRenderTarget::DrawGlowingBorderTransition(float fx,float fy,float fw,
    float fh,float tx,float ty,float tw,float th,float head,float tail,float phase,
    float r,float g,float b,float stroke,float trail,float dim,float screenW,
    float screenH)
{
    if(!impl_->drawing||fw<=0||fh<=0||tw<=0||th<=0)return;
    auto p=impl_->Params(nullptr,0);p[180]=1;p[181]=fx;p[182]=fy;p[183]=fw;p[184]=fh;
    p[185]=r;p[186]=g;p[187]=b;p[188]=stroke;p[189]=trail;p[190]=phase;p[191]=dim;
    p[192]=head;p[193]=tail;p[194]=tx;p[195]=ty;p[196]=tw;p[197]=th;
    impl_->Draw(impl_->Quad(0,0,screenW,screenH),impl_->highlightPipeline,p);
}

void MetalRenderTarget::DrawRippleEffect(float x,float y,float w,float h,
    float progress,float r,float g,float b,float stroke,float dim,float screenW,
    float screenH)
{
    if(!impl_->drawing||w<=0||h<=0)return;
    auto p=impl_->Params(nullptr,0);p[180]=2;p[181]=x;p[182]=y;p[183]=w;p[184]=h;
    p[185]=r;p[186]=g;p[187]=b;p[188]=stroke;p[191]=dim;p[192]=progress;
    impl_->Draw(impl_->Quad(0,0,screenW,screenH),impl_->highlightPipeline,p);
}

void MetalRenderTarget::CaptureDesktopArea(int32_t screenX,int32_t screenY,
    int32_t width,int32_t height)
{
#if TARGET_OS_OSX
    if(width<=0||height<=0)return;
    __block CGImageRef image=nullptr;
    dispatch_semaphore_t finished=dispatch_semaphore_create(0);
    [SCShareableContent getShareableContentExcludingDesktopWindows:NO
        onScreenWindowsOnly:YES completionHandler:^(SCShareableContent* content,NSError* error){
        if(error||content.displays.count==0){dispatch_semaphore_signal(finished);return;}
        CGRect requested=CGRectMake(screenX,screenY,width,height);
        SCDisplay* selected=content.displays.firstObject;
        for(SCDisplay* display in content.displays){
            if(CGRectIntersectsRect(display.frame,requested)){selected=display;break;}}
        SCContentFilter* filter=[[SCContentFilter alloc]initWithDisplay:selected
            excludingWindows:@[]];
        SCStreamConfiguration* configuration=[SCStreamConfiguration new];
        configuration.width=width;configuration.height=height;
        configuration.showsCursor=NO;configuration.capturesAudio=NO;
        configuration.sourceRect=CGRectMake(screenX-selected.frame.origin.x,
            screenY-selected.frame.origin.y,width,height);
        [SCScreenshotManager captureImageWithFilter:filter configuration:configuration
            completionHandler:^(CGImageRef captured,NSError*){
                if(captured)image=CGImageRetain(captured);
                dispatch_semaphore_signal(finished);
            }];
    }];
    if(dispatch_semaphore_wait(finished,dispatch_time(DISPATCH_TIME_NOW,
        2*NSEC_PER_SEC))!=0)return;
    if(!image)return;
    std::vector<uint8_t> pixels(static_cast<size_t>(width)*height*4);
    CGColorSpaceRef cs=CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef ctx=CGBitmapContextCreate(pixels.data(),width,height,8,width*4,cs,
        kCGImageAlphaPremultipliedFirst|kCGBitmapByteOrder32Little);
    if(ctx)CGContextDrawImage(ctx,CGRectMake(0,0,width,height),image);
    if(ctx)CGContextRelease(ctx);if(cs)CGColorSpaceRelease(cs);CGImageRelease(image);
    MetalBitmap bitmap(width,height,std::move(pixels));
    impl_->desktopCapture.texture=(__bridge id<MTLTexture>)bitmap.EnsureTexture(
        impl_->backend->DeviceHandle(), impl_->backend->CommandQueueHandle());
    impl_->desktopCapture.bounds={0,0,static_cast<float>(width),static_cast<float>(height)};
#else
    (void)screenX;(void)screenY;(void)width;(void)height;
#endif
}

void MetalRenderTarget::DrawDesktopBackdrop(float x,float y,float w,float h,
    float blur,float r,float g,float b,float tint,float noise,float saturation)
{
    auto desktop=impl_->desktopCapture.texture;
    RectF bounds=desktop?impl_->desktopCapture.bounds:
        TransformBounds(impl_->DeviceTransform(),x,y,w,h);
    auto result=desktop
        ? impl_->Blur(desktop,blur,0,JALIUM_BACKDROP_BLUR_GAUSSIAN,false,&bounds)
        : impl_->BlurBackdrop(bounds,blur);
    auto blurred=result.texture;
    if(!blurred)return;
    MetalShaderParams p=impl_->Params(nullptr,0);p[180]=3;
    p[320]=1;p[321]=1;p[322]=std::max(saturation,0.0f);p[323]=0;
    p[324]=p[325]=p[326]=0;p[327]=1;
    p[328]=r;p[329]=g;p[330]=b;p[331]=std::clamp(tint,0.0f,1.0f);
    p[332]=std::max(noise,0.0f);p[333]=1;
    impl_->Draw(impl_->Quad(x,y,w,h,(bounds.x-result.originX)/blurred.width,(bounds.y-result.originY)/blurred.height,
        (bounds.x+bounds.width-result.originX)/blurred.width,(bounds.y+bounds.height-result.originY)/blurred.height),
        impl_->effectPipeline,p,blurred,impl_->linearSampler);
}

void MetalRenderTarget::BeginTransitionCapture(int slot,float x,float y,float w,float h)
{
    if(slot<0||slot>1||!impl_->drawing)return;
    impl_->FlushVello();
    impl_->EndEncoder();
    CapturedTexture capture{impl_->NewTransientTexture(impl_->pixelWidth,impl_->pixelHeight),
        TransformBounds(impl_->DeviceTransform(),x,y,w,h)};
    if(!capture.texture)return;
    impl_->transitionCaptureStyles.push_back({std::move(impl_->clips),impl_->opacity});
    impl_->clips.clear();impl_->opacity=1;
    impl_->activeTransitionSlots.push_back(slot);
    impl_->captureStack.push_back({impl_->currentTarget,capture});
    impl_->currentTarget=capture.texture;
    impl_->transitionSlots[slot]=capture;
    impl_->EnsureEncoder(true,MTLClearColorMake(0,0,0,0));
}
void MetalRenderTarget::EndTransitionCapture(int slot)
{
    if(slot<0||slot>1||impl_->captureStack.empty()||impl_->activeTransitionSlots.empty()||
        impl_->activeTransitionSlots.back()!=slot)return;
    impl_->FlushVello();impl_->EndEncoder();impl_->currentTarget=impl_->captureStack.back().first;
    impl_->captureStack.pop_back();
    auto style=std::move(impl_->transitionCaptureStyles.back());impl_->transitionCaptureStyles.pop_back();
    impl_->clips=std::move(style.clips);impl_->opacity=style.opacity;
    impl_->activeTransitionSlots.pop_back();impl_->UpdateClipScissor();
}
void MetalRenderTarget::DrawTransitionShader(float x,float y,float w,float h,
    float progress,int mode,float cornerRadius)
{
    progress=std::clamp(progress,0.0f,1.0f);
    auto& from=impl_->transitionSlots[0];auto& to=impl_->transitionSlots[1];
    if(!from.texture||!to.texture)return;
    PushRoundedRectClip(x,y,w,h,cornerRadius,cornerRadius);
    MetalShaderParams p=impl_->Params(nullptr,0);p[400]=progress;
    p[401]=static_cast<float>(std::clamp(mode,0,9));p[402]=1.0f;
    p[404]=from.bounds.x/from.texture.width;p[405]=from.bounds.y/from.texture.height;
    p[406]=from.bounds.width/from.texture.width;p[407]=from.bounds.height/from.texture.height;
    p[408]=to.bounds.x/to.texture.width;p[409]=to.bounds.y/to.texture.height;
    p[410]=to.bounds.width/to.texture.width;p[411]=to.bounds.height/to.texture.height;
    auto bounds=TransformBounds(impl_->DeviceTransform(),x,y,w,h);
    p[412]=bounds.width;p[413]=bounds.height;
    auto vertices=impl_->Quad(x,y,w,h);id<MTLRenderCommandEncoder> encoder=impl_->EnsureEncoder();
    NSUInteger offset=0;if(encoder&&impl_->UploadVertices(vertices.data(),vertices.size(),offset)){
        impl_->SetEncoderPipeline(impl_->transitionPipeline);
        [encoder setVertexBuffer:impl_->frame->vertices offset:offset atIndex:0];
        [encoder setFragmentBytes:p.data() length:FragmentParamByteCount(p) atIndex:0];
        [encoder setFragmentTexture:from.texture atIndex:0];
        [encoder setFragmentTexture:to.texture atIndex:1];
        impl_->SetEncoderSampler(impl_->linearSampler);
        [impl_->frame->gpuRetainedObjects addObject:from.texture];
        [impl_->frame->gpuRetainedObjects addObject:to.texture];
        [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:6];}
    PopClip();
}
void MetalRenderTarget::DrawCapturedTransition(int slot,float x,float y,float w,
    float h,float opacity)
{if(slot>=0&&slot<2&&impl_->transitionSlots[slot].texture)impl_->DrawTexture(
    impl_->transitionSlots[slot].texture,x,y,w,h,opacity,0,impl_->transitionSlots[slot].bounds);}

void MetalRenderTarget::BeginEffectCapture(float x,float y,float w,float h)
{
    if(!impl_->drawing)return;impl_->FlushVello();impl_->EndEncoder();
    impl_->effectCaptureAttempts.push_back(false);
    CapturedTexture capture{impl_->NewTransientTexture(impl_->pixelWidth,impl_->pixelHeight),
        TransformBounds(impl_->DeviceTransform(),x,y,w,h)};
    if(!capture.texture)return;
    impl_->effectCaptureAttempts.back()=true;
    impl_->effectCaptureStyles.push_back({std::move(impl_->clips),impl_->opacity});
    impl_->clips.clear();impl_->opacity=1;
    impl_->captureStack.push_back({impl_->currentTarget,capture});
    impl_->currentTarget=capture.texture;impl_->activeEffectCaptures.push_back(capture);
    impl_->inEffectCapture=true;impl_->EnsureEncoder(true,MTLClearColorMake(0,0,0,0));
    PushClip(x,y,w,h);
}
void MetalRenderTarget::EndEffectCapture()
{
    if(impl_->effectCaptureAttempts.empty())return;
    bool captured=impl_->effectCaptureAttempts.back();impl_->effectCaptureAttempts.pop_back();
    if(!captured){impl_->effectCapture={};return;}
    if(!impl_->inEffectCapture||impl_->captureStack.empty()||
        impl_->activeEffectCaptures.empty())return;
    impl_->FlushVello();impl_->EndEncoder();impl_->currentTarget=impl_->captureStack.back().first;
    impl_->captureStack.pop_back();impl_->effectCapture=impl_->activeEffectCaptures.back();
    impl_->activeEffectCaptures.pop_back();
    impl_->inEffectCapture=!impl_->activeEffectCaptures.empty();
    auto style=std::move(impl_->effectCaptureStyles.back());impl_->effectCaptureStyles.pop_back();
    impl_->clips=std::move(style.clips);impl_->opacity=style.opacity;impl_->UpdateClipScissor();
}
void MetalRenderTarget::DrawBlurEffect(float x,float y,float w,float h,
    float radius,float uvOffsetX,float uvOffsetY)
{
    (void)DrawBlurEffectWithKernel(x,y,w,h,radius,0,uvOffsetX,uvOffsetY);
}
JaliumResult MetalRenderTarget::DrawBlurEffectWithKernel(float x,float y,float w,float h,
    float radius,int32_t kernelType,float uvOffsetX,float uvOffsetY)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    if(kernelType<0||kernelType>1)return JALIUM_ERROR_INVALID_ARGUMENT;
    RectF sampled=impl_->EffectSource(x,y,w,h,uvOffsetX,uvOffsetY);
    auto result=impl_->Blur(impl_->effectCapture.texture,radius*impl_->EffectScale(),
        0,kernelType==1?JALIUM_BACKDROP_BLUR_BOX:JALIUM_BACKDROP_BLUR_GAUSSIAN,true,&sampled);
    auto blurred=result.texture;
    if(!blurred)return JALIUM_ERROR_OUT_OF_MEMORY;auto p=impl_->Params(nullptr,0);
    return impl_->Draw(impl_->EffectQuad(x,y,w,h,blurred,
        sampled,result.originX,result.originY),impl_->texturePipeline,p,blurred,impl_->linearSampler)
        ?JALIUM_OK:JALIUM_ERROR_OUT_OF_MEMORY;
}

void MetalRenderTarget::DrawDropShadowEffect(float x,float y,float w,float h,
    float radius,float ox,float oy,float r,float g,float b,float a,float uvOffsetX,
    float uvOffsetY,float tl,float tr,float br,float bl)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return;
    if(tl>0||tr>0||br>0||bl>0)impl_->PaintShadow(RoundedContour(x,y,w,h,tl,tr,br,bl),radius,ox,oy,r,g,b,a);
    else impl_->PaintAlphaShadow(radius,ox,oy,r,g,b,a);
    impl_->CompositeEffectSource(x,y,w,h,uvOffsetX,uvOffsetY);
}
void MetalRenderTarget::DrawOuterGlowEffect(float x,float y,float w,float h,
    float size,float r,float g,float b,float a,float intensity,float uvOffsetX,
    float uvOffsetY,float tl,float tr,float br,float bl)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return;
    if(tl>0||tr>0||br>0||bl>0)impl_->PaintShadow(RoundedContour(x,y,w,h,tl,tr,br,bl),size,0,0,r,g,b,a*intensity);
    else impl_->PaintAlphaShadow(size,0,0,r,g,b,a*intensity);
    impl_->CompositeEffectSource(x,y,w,h,uvOffsetX,uvOffsetY);
}
void MetalRenderTarget::DrawInnerShadowEffect(float x,float y,float w,float h,
    float radius,float ox,float oy,float r,float g,float b,float a,float uvOffsetX,
    float uvOffsetY,
    float tl,float tr,float br,float bl)
{
    (void)DrawInnerShadowEffectElliptical(x,y,w,h,radius,ox,oy,0,r,g,b,a,
        uvOffsetX,uvOffsetY,RoundedContour(x,y,w,h,tl,tr,br,bl));
}

JaliumResult MetalRenderTarget::DrawDropShadowEffectElliptical(float x,float y,float w,float h,
    float blur,float ox,float oy,float r,float g,float b,float a,float uvX,float uvY,
    const JaliumEllipticalRectClip& contour)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    impl_->PaintShadow(contour,blur,ox,oy,r,g,b,a);impl_->CompositeEffectSource(x,y,w,h,uvX,uvY);
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::DrawDropShadowEffectSpreadElliptical(float x,float y,float w,float h,
    float blur,float ox,float oy,float r,float g,float b,float a,float uvX,float uvY,
    const JaliumEllipticalRectClip& contour)
{return DrawDropShadowEffectElliptical(x,y,w,h,blur,ox,oy,r,g,b,a,uvX,uvY,contour);}
JaliumResult MetalRenderTarget::DrawCssBoxShadowEffectElliptical(float x,float y,float w,float h,
    float blur,float ox,float oy,float r,float g,float b,float a,float uvX,float uvY,
    const JaliumEllipticalRectClip& original,const JaliumEllipticalRectClip& spread)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    impl_->PaintShadow(spread,blur,ox,oy,r,g,b,a,&original);
    impl_->CompositeEffectSource(x,y,w,h,uvX,uvY);return JALIUM_OK;
}
JaliumResult MetalRenderTarget::PaintCssOuterShadowLayerElliptical(float,float,float,float,
    float blur,float ox,float oy,float r,float g,float b,float a,
    const JaliumEllipticalRectClip& original,const JaliumEllipticalRectClip& spread)
{
    if(!impl_->drawing)return JALIUM_ERROR_INVALID_STATE;
    impl_->PaintShadow(spread,blur,ox,oy,r,g,b,a,&original);return JALIUM_OK;
}
JaliumResult MetalRenderTarget::PaintCssInnerShadowLayerElliptical(float,float,float,float,
    float blur,float ox,float oy,float spread,float r,float g,float b,float a,
    const JaliumEllipticalRectClip& contour)
{
    if(!impl_->drawing)return JALIUM_ERROR_INVALID_STATE;
    impl_->PaintShadow(InsetContour(contour,spread),blur,ox,oy,r,g,b,a,&contour,true);return JALIUM_OK;
}
JaliumResult MetalRenderTarget::DrawInnerShadowEffectElliptical(float x,float y,float w,float h,
    float blur,float ox,float oy,float spread,float r,float g,float b,float a,float uvX,float uvY,
    const JaliumEllipticalRectClip& contour)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    impl_->CompositeEffectSource(x,y,w,h,uvX,uvY);
    return DrawInnerShadowLayerElliptical(x,y,w,h,blur,ox,oy,spread,r,g,b,a,uvX,uvY,contour);
}
JaliumResult MetalRenderTarget::DrawInnerShadowLayerElliptical(float x,float y,float w,float h,
    float blur,float ox,float oy,float spread,float r,float g,float b,float a,float,float,
    const JaliumEllipticalRectClip& contour)
{return PaintCssInnerShadowLayerElliptical(x,y,w,h,blur,ox,oy,spread,r,g,b,a,contour);}
JaliumResult MetalRenderTarget::DrawFilterDropShadowEffect(float,float,float,float,
    float captureX,float captureY,float captureW,float captureH,
    float blur,float ox,float oy,float r,float g,float b,float a)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    impl_->PaintAlphaShadow(blur,ox,oy,r,g,b,a);
    impl_->CompositeEffectSource(captureX,captureY,captureW,captureH);return JALIUM_OK;
}
JaliumResult MetalRenderTarget::DrawCssTextShadows(float,float,float,float,
    float captureX,float captureY,float captureW,float captureH,
    const float* layers,uint32_t layerCount,bool compositeSource)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    if(!layers&&layerCount)return JALIUM_ERROR_INVALID_ARGUMENT;
    for(uint32_t i=layerCount;i>0;--i){const float* l=layers+(i-1)*7;
        impl_->PaintAlphaShadow(l[0],l[1],l[2],l[3],l[4],l[5],l[6]);}
    if(compositeSource)impl_->CompositeEffectSource(captureX,captureY,captureW,captureH);
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::BeginAlphaMaskCapture(float x,float y,float w,float h)
{
    if(!impl_->drawing)return JALIUM_ERROR_INVALID_STATE;
    auto bounds=TransformBounds(impl_->DeviceTransform(),x,y,w,h);
    if(!std::isfinite(bounds.x)||!std::isfinite(bounds.y)||!std::isfinite(bounds.width)||!std::isfinite(bounds.height))return JALIUM_ERROR_INVALID_ARGUMENT;
    BeginEffectCapture(x,y,w,h);
    if(impl_->effectCaptureAttempts.empty()||!impl_->effectCaptureAttempts.back()){
        EndEffectCapture();return JALIUM_ERROR_OUT_OF_MEMORY;
    }
    // This is an allocation/capture boundary, not another painted shape.
    // Preserve the coverage already rasterized into the subtree's pixels.
    auto& clip=impl_->clips.back();
    float left=std::floor(bounds.x),top=std::floor(bounds.y);
    clip.localRect=clip.deviceRect={left,top,std::ceil(bounds.x+bounds.width)-left,std::ceil(bounds.y+bounds.height)-top};
    clip.deviceToLocal={1,0,0,1,0,0};clip.aliased=true;impl_->RefreshTopClip();
    return JALIUM_OK;
}

bool MetalRenderTarget::SupportsBlendModes() const
{
    return impl_->blendPipeline != nil;
}

JaliumResult MetalRenderTarget::DrawBlendEffect(uint32_t mode, float, float, float, float)
{
    if (!impl_->drawing || !impl_->effectCapture.texture) return JALIUM_ERROR_INVALID_STATE;
    if (mode > 16) return JALIUM_ERROR_INVALID_ARGUMENT;
    if (!impl_->blendPipeline) return JALIUM_ERROR_NOT_SUPPORTED;
    auto source = impl_->effectCapture.texture;
    auto bounds = impl_->effectCapture.bounds;
    const float left = std::max(0.f, std::floor(bounds.x));
    const float top = std::max(0.f, std::floor(bounds.y));
    const float right = std::min(float(impl_->pixelWidth), std::ceil(bounds.x+bounds.width));
    const float bottom = std::min(float(impl_->pixelHeight), std::ceil(bounds.y+bounds.height));
    if (right <= left || bottom <= top) return JALIUM_OK;
    const auto scissor = impl_->CurrentScissor();
    if (!scissor.width || !scissor.height || right <= scissor.x || bottom <= scissor.y ||
        left >= scissor.x+scissor.width || top >= scissor.y+scissor.height) return JALIUM_OK;
    // Sampling a copy avoids a render-target feedback loop. Both textures keep
    // device coordinates, so transforms and nested groups are applied once.
    auto backdrop = impl_->Snapshot(bounds);
    if (!backdrop.texture) return JALIUM_ERROR_OUT_OF_MEMORY;
    auto p = impl_->Params(nullptr, 0);
    p[180] = float(mode);
    const bool drawn = impl_->Draw(Impl::DeviceQuad(left, top, right-left, bottom-top,
        left/source.width, top/source.height, right/source.width, bottom/source.height),
        impl_->blendPipeline, p, source, impl_->nearestSampler, backdrop.texture);
    return drawn ? JALIUM_OK : JALIUM_ERROR_OUT_OF_MEMORY;
}

JaliumResult MetalRenderTarget::DrawAlphaMaskEffect(const uint8_t* pixels,uint32_t bytes,
    uint32_t width,uint32_t height,uint32_t stride,float maskX,float maskY,float maskW,float maskH,
    float captureX,float captureY,float captureW,float captureH)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    if(!AlphaMaskSampler::Valid(pixels,bytes,width,height,stride,maskX,maskY,maskW,maskH))return JALIUM_ERROR_INVALID_ARGUMENT;
    auto transform=impl_->DeviceTransform();float matrix[]={transform.m11,transform.m12,transform.m21,transform.m22,transform.dx,transform.dy};
    AlphaMaskSampler sample(pixels,width,height,stride,maskX,maskY,maskW,maskH,matrix);
    auto mask=std::make_shared<PathClipMask>();auto previous=impl_->CurrentPathClip();
    auto bounds=TransformBounds(transform,maskX,maskY,maskW,maskH);
    double left=std::max(0.,std::floor(double(bounds.x))),top=std::max(0.,std::floor(double(bounds.y)));
    double right=std::min(double(impl_->pixelWidth),std::ceil(double(bounds.x)+bounds.width));
    double bottom=std::min(double(impl_->pixelHeight),std::ceil(double(bounds.y)+bounds.height));
    if(previous){left=std::max(left,double(previous->bounds.x));top=std::max(top,double(previous->bounds.y));
        right=std::min(right,double(previous->bounds.x)+previous->bounds.w);bottom=std::min(bottom,double(previous->bounds.y)+previous->bounds.h);}
    if(!(right>left&&bottom>top))return JALIUM_OK;
    mask->bounds={int(left),int(top),int(right-left),int(bottom-top),1};
    if(uint64_t(mask->bounds.w)*mask->bounds.h>16777216u)return JALIUM_ERROR_OUT_OF_MEMORY;
    mask->coverage.resize(size_t(mask->bounds.w)*mask->bounds.h);
    for(int y=0;y<mask->bounds.h;++y)for(int x=0;x<mask->bounds.w;++x){
        unsigned alpha=sample.At(left+x+.5,top+y+.5);
        if(previous)alpha=(alpha*previous->coverage[size_t(int(top)+y-previous->bounds.y)*previous->bounds.w+int(left)+x-previous->bounds.x]+127)/255;
        mask->coverage[size_t(y)*mask->bounds.w+x]=uint8_t(alpha);
    }
    MTLStorageMode storage=MTLStorageModeShared;
#if TARGET_OS_OSX
    if(!impl_->device.hasUnifiedMemory)storage=MTLStorageModeManaged;
#endif
    mask->texture=CreateTexture(impl_->device,mask->bounds.w,mask->bounds.h,MTLPixelFormatR8Unorm,storage);
    if(!mask->texture)return JALIUM_ERROR_OUT_OF_MEMORY;
    [mask->texture replaceRegion:MTLRegionMake2D(0,0,mask->bounds.w,mask->bounds.h) mipmapLevel:0 withBytes:mask->coverage.data() bytesPerRow:mask->bounds.w];
    impl_->WillChangeClip();ClipState clip;clip.localRect=clip.deviceRect={float(left),float(top),float(right-left),float(bottom-top)};
    clip.aliased=true;clip.pathMask=mask;impl_->AppendClip(std::move(clip));
    (void)captureX;(void)captureY;(void)captureW;(void)captureH;
    bool drawn=false;
    try {
        // The capture already contains transformed device pixels. Resampling
        // them through a rotated quad would apply its geometry coverage again.
        auto source=impl_->effectCapture.texture;auto params=impl_->Params(nullptr,0);
        drawn=impl_->Draw(Impl::DeviceQuad(float(left),float(top),float(right-left),float(bottom-top),
            float(left/source.width),float(top/source.height),float(right/source.width),float(bottom/source.height)),
            impl_->texturePipeline,params,source,impl_->linearSampler);
    }catch(...){PopClip();throw;}
    PopClip();return drawn?JALIUM_OK:JALIUM_ERROR_OUT_OF_MEMORY;
}

JaliumResult MetalRenderTarget::DrawColorMatrixChainEffect(float x,float y,float w,float h,
    const float* matrices,uint32_t matrixCount)
{
    if(!impl_->drawing||!impl_->effectCapture.texture)return JALIUM_ERROR_INVALID_STATE;
    if(!matrices||!matrixCount)return JALIUM_ERROR_INVALID_ARGUMENT;
    if(matrixCount>64)return JALIUM_ERROR_NOT_SUPPORTED;
    id<MTLTexture> source=impl_->effectCapture.texture;RectF bounds=impl_->effectCapture.bounds;
    for(uint32_t i=0;i<matrixCount;++i){auto p=impl_->Params(nullptr,0);p[180]=1;
        const float* m=matrices+i*20;
        for(size_t row=0;row<4;++row){for(size_t col=0;col<4;++col)p[181+row*5+col]=m[row*4+col];
            p[185+row*5]=m[16+row];}
        source=impl_->EffectPass(source,p,impl_->effectPipeline,impl_->EffectQuad(x,y,w,h,source,bounds));
        if(!source)return JALIUM_ERROR_OUT_OF_MEMORY;
        bounds=TransformBounds(impl_->DeviceTransform(),x,y,w,h);
    }
    auto p=impl_->Params(nullptr,0);
    impl_->Draw(impl_->EffectQuad(x,y,w,h,source,bounds),impl_->texturePipeline,p,source,impl_->linearSampler);
    return JALIUM_OK;
}

void MetalRenderTarget::DrawColorMatrixEffect(float x,float y,float w,float h,
    const float* matrix)
{
    if(!matrix||!impl_->effectCapture.texture)return;
    MetalShaderParams p=impl_->Params(nullptr,0);p[180]=1;
    for(int i=0;i<20;++i)p[181+i]=matrix[i];
    RectF s=impl_->effectCapture.bounds;
    impl_->Draw(impl_->EffectQuad(x,y,w,h,impl_->effectCapture.texture,s),impl_->effectPipeline,p,
        impl_->effectCapture.texture,impl_->linearSampler);
}
void MetalRenderTarget::DrawEmbossEffect(float x,float y,float w,float h,
    float amount,float lightX,float lightY,float relief)
{
    if(!impl_->effectCapture.texture)return;
    MetalShaderParams p=impl_->Params(nullptr,0);p[180]=2;
    float length=std::hypot(lightX,lightY);if(length<1e-6f){lightX=1;lightY=0;length=1;}
    float distance=std::max(1.0f,std::round(relief*impl_->EffectScale()));
    p[181]=std::round(lightX/length*distance)/impl_->effectCapture.texture.width;
    p[182]=std::round(lightY/length*distance)/impl_->effectCapture.texture.height;
    p[183]=amount;
    RectF s=impl_->effectCapture.bounds;
    p[184]=(s.x+0.5f)/impl_->effectCapture.texture.width;p[185]=(s.y+0.5f)/impl_->effectCapture.texture.height;
    p[186]=(s.x+s.width-0.5f)/impl_->effectCapture.texture.width;
    p[187]=(s.y+s.height-0.5f)/impl_->effectCapture.texture.height;
    impl_->Draw(impl_->EffectQuad(x,y,w,h,impl_->effectCapture.texture,s),impl_->effectPipeline,p,
        impl_->effectCapture.texture,impl_->linearSampler);
}
void MetalRenderTarget::DrawShaderEffect(float x,float y,float w,float h,
    const uint8_t*,uint32_t,const float*,uint32_t)
{
    impl_->lastShaderResult=JALIUM_ERROR_NOT_SUPPORTED;
    impl_->CompositeEffectSource(x,y,w,h);
}
void MetalRenderTarget::DrawShaderEffectFromSource(float x,float y,float w,float h,
    const char* hlsl,const float* constants,uint32_t constantCount)
{
    if(!impl_->drawing||!impl_->effectCapture.texture){impl_->lastShaderResult=JALIUM_ERROR_INVALID_STATE;return;}
    uint32_t requiredBytes=0;
    id<MTLRenderPipelineState> pipeline=impl_->CustomPipeline(hlsl,requiredBytes);
    if(!pipeline){impl_->CompositeEffectSource(x,y,w,h);return;}
    impl_->FlushVello();auto input=impl_->CropEffectInput();
    auto output=impl_->NewTransientTexture(impl_->pixelWidth,impl_->pixelHeight);
    if(!input||!output){impl_->lastShaderResult=JALIUM_ERROR_OUT_OF_MEMORY;impl_->CompositeEffectSource(x,y,w,h);return;}
    auto previous=impl_->currentTarget;auto clips=std::move(impl_->clips);impl_->clips.clear();
    impl_->currentTarget=output;
    id<MTLRenderCommandEncoder> encoder=impl_->EnsureEncoder(true,MTLClearColorMake(0,0,0,0));
    auto vertices=impl_->Quad(x,y,w,h);
    // The input is a tight screen-space crop, including fractional padding.
    // Derive each UV from its device position; local 0..1 UVs rotate the
    // already transformed capture twice and shrink padded input into the box.
    const auto capture=impl_->effectCapture.bounds;
    const float inputX=std::floor(capture.x),inputY=std::floor(capture.y);
    for(auto& vertex:vertices){vertex.u=(vertex.x-inputX)/input.width;
        vertex.v=(vertex.y-inputY)/input.height;}
    NSUInteger offset=0;
    if(!encoder||!impl_->UploadVertices(vertices.data(),vertices.size(),offset)){
        impl_->EndEncoder();impl_->currentTarget=previous;impl_->clips=std::move(clips);
        impl_->UpdateClipScissor();impl_->lastShaderResult=JALIUM_ERROR_OUT_OF_MEMORY;return;}
    uint32_t valueCount=(std::max<uint32_t>(std::max(constantCount,4u),
        (requiredBytes+3)/4)+3)&~3u;
    std::vector<float> values(valueCount,0);
    if(constants)std::copy_n(constants,constantCount,values.data());
    impl_->SetEncoderPipeline(pipeline);
    [encoder setDepthStencilState:impl_->defaultDepthStencilState];
    [encoder setVertexBuffer:impl_->frame->vertices offset:offset atIndex:0];
    NSUInteger constantBytes=static_cast<NSUInteger>(valueCount)*sizeof(float);
    if(constantBytes<=4096)[encoder setFragmentBytes:values.data() length:constantBytes atIndex:0];
    else{id<MTLBuffer> constantBuffer=[impl_->device newBufferWithBytes:values.data()
            length:constantBytes options:MTLResourceStorageModeShared];
        if(!constantBuffer){impl_->EndEncoder();impl_->currentTarget=previous;impl_->clips=std::move(clips);
            impl_->UpdateClipScissor();impl_->lastShaderResult=JALIUM_ERROR_OUT_OF_MEMORY;return;}
        [impl_->frame->gpuRetainedObjects addObject:constantBuffer];
        [encoder setFragmentBuffer:constantBuffer offset:0 atIndex:0];}
    [encoder setFragmentTexture:input atIndex:0];
    [impl_->frame->gpuRetainedObjects addObject:input];
    impl_->SetEncoderSampler(impl_->linearSampler);
    [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:6];
    impl_->EndEncoder();impl_->currentTarget=previous;impl_->clips=std::move(clips);impl_->UpdateClipScissor();
    auto p=impl_->Params(nullptr,0);
    auto bounds=TransformBounds(impl_->DeviceTransform(),x,y,w,h);
    impl_->Draw(impl_->EffectQuad(x,y,w,h,output,bounds),impl_->texturePipeline,p,output,impl_->linearSampler);
}
JaliumResult MetalRenderTarget::GetLastShaderEffectResult() const {return impl_->lastShaderResult;}
void MetalRenderTarget::DrawLiquidGlass(float x,float y,float w,float h,
    float corner,float blur,float refraction,float chromatic,float r,float g,
    float b,float tint,float lightX,float lightY,float highlight,int shape,
    float exponent,int neighbors,float fusion,const float* neighborData)
{
    if(!impl_->drawing||w<=0||h<=0)return;
    constexpr float padding=32.0f;
    RectF captureBounds=TransformBounds(impl_->DeviceTransform(),x-padding,
        y-padding,w+padding*2,h+padding*2);
    const float scale=impl_->EffectScale();
    // Refraction and the outer dispersion samples can reach beyond the
    // glass outline. Bound them using the entire padded quad, including
    // fusion bridges, rather than cropping to the un-refracted element.
    float dispersionExtent=(w+padding*2)*(h+padding*2)/std::max(w*h,1.0f);
    RectF sampled=Impl::Inflate(captureBounds,std::max(refraction,0.0f)*scale*
        (1+std::max(chromatic,0.0f)*dispersionExtent));
    auto result=impl_->BlurBackdrop(sampled,blur*scale);
    auto blurred=result.texture;
    if(!blurred)return;
    MetalShaderParams p=impl_->Params(nullptr,0);p[180]=4;
    p[340]=std::max(refraction,0.0f);p[341]=std::max(chromatic,0.0f);
    p[342]=lightX;p[343]=lightY;p[344]=std::clamp(highlight,0.0f,1.0f);
    p[345]=r;p[346]=g;p[347]=b;p[348]=std::clamp(tint,0.0f,1.0f);
    p[349]=shape==1?1.0f:0.0f;p[350]=std::max(exponent,1.0f);
    p[351]=x;p[352]=y;p[353]=w;p[354]=h;p[355]=std::max(corner,0.0f);
    p[356]=static_cast<float>(blurred.width);p[357]=static_cast<float>(blurred.height);
    p[358]=impl_->dpiX/96.0f;p[359]=impl_->dpiY/96.0f;
    int count=neighborData?std::clamp(neighbors,0,4):0;p[360]=static_cast<float>(count);
    p[361]=std::max(fusion,0.0f);
    if(neighborData)for(int i=0;i<count;++i)for(int j=0;j<5;++j)
        p[365+i*5+j]=neighborData[i*5+j];
    p[385]=scale;p[386]=(p[358]+p[359])*0.5f;
    Transform(impl_->DeviceTransform(),x+w*0.5f,y+h*0.5f,p[387],p[388]);

    auto vertices=impl_->Quad(x-padding,y-padding,w+padding*2,h+padding*2);
    for(auto& vertex:vertices){vertex.u=(vertex.x-result.originX)/std::max<float>(blurred.width,1);
        vertex.v=(vertex.y-result.originY)/std::max<float>(blurred.height,1);}
    impl_->Draw(vertices,impl_->effectPipeline,p,blurred,impl_->linearSampler);
}

JaliumResult MetalRenderTarget::CreateWebViewVisual(void** visualOut)
{
    if(!visualOut)return JALIUM_ERROR_INVALID_ARGUMENT;*visualOut=nullptr;
    if(!impl_->hostView)return JALIUM_ERROR_NOT_SUPPORTED;
    CALayer* visual=[CALayer layer];visual.masksToBounds=YES;
    visual.anchorPoint=CGPointMake(0,0);
    [((CALayer*)[impl_->hostView layer]) addSublayer:visual];
    *visualOut=(__bridge_retained void*)visual;
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::DestroyWebViewVisual(void* visual)
{
    if(!visual)return JALIUM_ERROR_INVALID_ARGUMENT;
    CALayer* layer=(__bridge_transfer CALayer*)visual;[layer removeFromSuperlayer];
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::SetWebViewVisualPlacement(void* visual,int32_t x,
    int32_t y,int32_t width,int32_t height,int32_t offsetX,int32_t offsetY)
{
    if(!visual||width<0||height<0)return JALIUM_ERROR_INVALID_ARGUMENT;
    CALayer* layer=(__bridge CALayer*)visual;
    [CATransaction begin];[CATransaction setDisableActions:YES];
    layer.frame=CGRectMake(x,y,width,height);
    layer.sublayerTransform=CATransform3DMakeTranslation(offsetX,offsetY,0);
    [CATransaction commit];return JALIUM_OK;
}
JaliumResult MetalRenderTarget::CreateAnimProbe(int32_t x,int32_t y,int32_t width,
    int32_t height,float travel,float period,uint32_t argb,int32_t vertical,
    void** visualOut)
{
    if(!visualOut||width<=0||height<=0||period<=0)return JALIUM_ERROR_INVALID_ARGUMENT;
    *visualOut=nullptr;CALayer* layer=[CALayer layer];
    layer.frame=CGRectMake(x,y,width,height);
    CGFloat a=((argb>>24)&255)/255.0,r=((argb>>16)&255)/255.0,
        g=((argb>>8)&255)/255.0,b=(argb&255)/255.0;
    CGColorSpaceRef colorSpace=CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGFloat components[4]={r,g,b,a};
    CGColorRef probeColor=CGColorCreate(colorSpace,components);
    layer.backgroundColor=probeColor;
    if(probeColor)CGColorRelease(probeColor);
    if(colorSpace)CGColorSpaceRelease(colorSpace);
    NSString* key=vertical?@"position.y":@"position.x";
    CABasicAnimation* animation=[CABasicAnimation animationWithKeyPath:key];
    animation.byValue=@(travel);animation.duration=period;
    animation.autoreverses=YES;animation.repeatCount=HUGE_VALF;
    [layer addAnimation:animation forKey:@"jalium.independent-probe"];
    [((CALayer*)[impl_->hostView layer]) addSublayer:layer];
    *visualOut=(__bridge_retained void*)layer;return JALIUM_OK;
}
JaliumResult MetalRenderTarget::DestroyAnimProbe(void* visual)
{return DestroyWebViewVisual(visual);}

JaliumResult MetalRenderTarget::QueryGpuStats(JaliumGpuStats* out) const
{
    if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out={};
    out->glyphSlotsUsed=static_cast<int32_t>(std::min<size_t>(impl_->textCache.size(),
        static_cast<size_t>(std::numeric_limits<int32_t>::max())));
    out->glyphSlotsTotal = static_cast<int32_t>(kMaxTextCacheEntries);
    out->glyphBytes = static_cast<int64_t>(impl_->textCacheBytes);
    int textures=impl_->sceneTexture?1:0;
    if(impl_->msaaTexture)++textures;if(impl_->msaaBaselineTexture)++textures;
    if(impl_->stencilTexture)++textures;
    int64_t heapBytes=0;
    for(const auto& frame:impl_->frames){
        textures+=static_cast<int>(frame.transientResources.count);
        for(id value in frame.transientHeaps)
            heapBytes+=static_cast<int64_t>(((id<MTLHeap>)value).currentAllocatedSize);
    }
    for(id value in impl_->persistentHeaps)
        heapBytes+=static_cast<int64_t>(((id<MTLHeap>)value).currentAllocatedSize);
    for(const auto& slot:impl_->transitionSlots)if(slot.texture)++textures;
    if(impl_->effectCapture.texture)++textures;if(impl_->desktopCapture.texture)++textures;
    const int64_t sceneBytes=impl_->sceneTexture?
        static_cast<int64_t>(impl_->pixelWidth)*impl_->pixelHeight*4:0;
    int64_t attachmentBytes=sceneBytes;
    if(impl_->msaaTexture)attachmentBytes+=sceneBytes*impl_->pathMsaa;
    if(impl_->msaaBaselineTexture)attachmentBytes+=sceneBytes;
    if(impl_->stencilTexture)attachmentBytes+=
        static_cast<int64_t>(impl_->pixelWidth)*impl_->pixelHeight*impl_->pathMsaa;
    for (id<MTLTexture> capture : impl_->retainedCaptureTargets) {
        if (!capture) continue;
        ++textures;
        attachmentBytes += static_cast<int64_t>(capture.allocatedSize);
    }
    out->textureCount=textures+static_cast<int>(impl_->shadowMaskCache.size());
    out->textureBytes=attachmentBytes+heapBytes+static_cast<int64_t>(impl_->shadowMaskCacheBytes);
    out->swapBufferCount=kFrameCount;
    out->lastFramePresentToReadyNs=impl_->lastGpuNs.load(std::memory_order_acquire);
    out->presentBlockNs=impl_->lastDrawableWaitNs.load(std::memory_order_acquire);
    out->frameGpuWaitNs=0;out->frameWaitableWaitNs=0;
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::QueryGpuTiming(JaliumGpuTimingStats* out) const
{
    if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out={};
    out->totalGpuNs=impl_->lastGpuNs.load(std::memory_order_acquire);
    out->otherNs=out->totalGpuNs;
    out->timingValid=impl_->framesSubmitted.load(std::memory_order_acquire)>0?1:0;
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::WaitForCompletion()
{
    if(impl_->drawing)return JALIUM_ERROR_INVALID_STATE;
    // Diagnostic callers need completed GPU timestamps, not just submitted
    // work. Normal frames remain asynchronous and never use this barrier.
    for(uint32_t i=0;i<kFrameCount;++i)
        dispatch_semaphore_wait(impl_->inFlight,DISPATCH_TIME_FOREVER);
    impl_->ReleasePendingRetainedLayers(impl_->simulatedDeviceLost);
    for(uint32_t i=0;i<kFrameCount;++i)
        dispatch_semaphore_signal(impl_->inFlight);
    return impl_->backend->CheckDeviceStatus();
}
JaliumResult MetalRenderTarget::GetPresentInfo(JaliumPresentInfo* out) const
{
    if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out={};
    // Metal has no DXGI/Vulkan swap-effect namespace. 0 denotes the canonical
    // CAMetalLayer drawable queue and callers already branch on backend type.
    out->swapEffect=0;out->bufferCount=kFrameCount;
    out->tearingEnabled=vsyncEnabled_?0:1;out->waitableEnabled=0;
    out->maxFrameLatency=0;out->composition=impl_->composition?1:0;
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::SetRenderingEngine(JaliumRenderingEngine engine)
{
    JaliumRenderingEngine resolved=ResolveRenderingEngine(engine,JALIUM_BACKEND_METAL);
    if(resolved!=JALIUM_ENGINE_IMPELLER&&resolved!=JALIUM_ENGINE_VELLO)
        return JALIUM_ERROR_NOT_SUPPORTED;
    if(resolved==JALIUM_ENGINE_VELLO&&!impl_->vello){
        // Default Impeller windows do not need Vello's compute pipelines.
        // Keep one initialization attempt per target, including failures.
        impl_->vello=std::make_unique<MetalVelloPipeline>(impl_->device);
        (void)impl_->vello->Initialize();
    }
    if(resolved==JALIUM_ENGINE_VELLO&&(!impl_->vello||!impl_->vello->IsReady()))
        return JALIUM_ERROR_NOT_SUPPORTED;
    if(impl_->drawing)impl_->FlushVello();
    pendingEngine_=resolved;
    if(!impl_->drawing){activeEngine_=resolved;impl_->activeEngine=resolved;}
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::ReclaimIdleResources()
{
    if(impl_->drawing)return JALIUM_ERROR_INVALID_STATE;
    // Acquire every present credit to establish that no command buffer still
    // references frame-local heaps, then restore the semaphore depth.
    for(uint32_t i=0;i<kFrameCount;++i)
        dispatch_semaphore_wait(impl_->inFlight,DISPATCH_TIME_FOREVER);
    impl_->ReleasePendingRetainedLayers(impl_->simulatedDeviceLost);
    impl_->effectCapture={};impl_->desktopCapture={};
    auto& captureTargets = impl_->retainedCaptureTargets;
    if (std::find(captureTargets.begin(), captureTargets.end(), impl_->msaaContentsTarget) !=
        captureTargets.end())
        impl_->ResetMsaaContents();
    captureTargets.clear();
    impl_->activeEffectCaptures.clear();
    impl_->effectCaptureStyles.clear();impl_->effectCaptureAttempts.clear();
    impl_->transitionCaptureStyles.clear();impl_->activeTransitionSlots.clear();
    impl_->textCache.clear();
    impl_->textCacheLru.clear();
    impl_->textCacheBytes = 0;
    std::vector<uint8_t>().swap(impl_->textRasterPixels);
    impl_->shadowMaskCache.clear();impl_->shadowMaskCacheBytes=0;
    impl_->pathCache.Clear();
    impl_->gradientCache.clear();impl_->gradientCacheBytes=0;
    impl_->transitionSlots[0]={};impl_->transitionSlots[1]={};
    if(impl_->vello)impl_->vello->ReclaimIdleResources();
    for(auto& frame:impl_->frames){
        frame.pathMask = nil; frame.pathMaskMsaa = nil; frame.pathStencil = nil;
        [frame.retiredBuffers removeAllObjects];
        [frame.transientResources removeAllObjects];
        [frame.gpuRetainedObjects removeAllObjects];
        [frame.transientHeaps removeAllObjects];
    }
    NSIndexSet* emptyPersistent=[impl_->persistentHeaps indexesOfObjectsPassingTest:
        ^BOOL(id value,NSUInteger,BOOL*){return ((id<MTLHeap>)value).currentAllocatedSize==0;}];
    [impl_->persistentHeaps removeObjectsAtIndexes:emptyPersistent];
    for(uint32_t i=0;i<kFrameCount;++i)dispatch_semaphore_signal(impl_->inFlight);
    return JALIUM_OK;
}
JaliumResult MetalRenderTarget::RequestReadback()
{
    std::scoped_lock lock(impl_->readbackMutex);
    if(impl_->readbackRequested||impl_->readbackCommand)return JALIUM_ERROR_INVALID_STATE;
    impl_->readbackRequested=true;return JALIUM_OK;
}
JaliumResult MetalRenderTarget::FetchReadback(uint8_t* buffer,uint32_t stride,
    int32_t* outWidth,int32_t* outHeight)
{
    std::unique_lock lock(impl_->readbackMutex);
    if(!outWidth||!outHeight)return JALIUM_ERROR_INVALID_ARGUMENT;
    *outWidth=static_cast<int32_t>(impl_->readbackWidth);
    *outHeight=static_cast<int32_t>(impl_->readbackHeight);
    if(!impl_->readbackCommand||!impl_->readbackBuffer)return JALIUM_ERROR_INVALID_STATE;
    if(!buffer)return JALIUM_OK;
    if(stride<impl_->readbackWidth*4)return JALIUM_ERROR_INVALID_ARGUMENT;
    id<MTLCommandBuffer> command=impl_->readbackCommand;
    lock.unlock();[command waitUntilCompleted];lock.lock();
    // Another fetch can consume this capture while the GPU fence is pending.
    // Never report success for that consumed frame or read a newer capture.
    if(impl_->readbackCommand!=command){
        *outWidth=*outHeight=0;
        return JALIUM_ERROR_INVALID_STATE;
    }
    if(command.status==MTLCommandBufferStatusError)return JALIUM_ERROR_DEVICE_LOST;
    const uint8_t* source=static_cast<const uint8_t*>(impl_->readbackBuffer.contents);
    for(uint32_t y=0;y<impl_->readbackHeight;++y)
        std::memcpy(buffer+static_cast<size_t>(y)*stride,
            source+static_cast<size_t>(y)*impl_->readbackRowBytes,
            static_cast<size_t>(impl_->readbackWidth)*4);
    impl_->readbackBuffer=nil;impl_->readbackCommand=nil;
    impl_->readbackWidth=impl_->readbackHeight=impl_->readbackRowBytes=0;
    return JALIUM_OK;
}
bool MetalRenderTarget::DebugRemoveDevice()
{
    impl_->simulatedDeviceLost=true;
    impl_->backend->NoteDeviceError(-1);return true;
}
bool MetalRenderTarget::DebugGetRetainedDestroyCounts(uint64_t* orphaned,
    uint64_t* graveyard)
{
    if(!orphaned||!graveyard)return false;
    *orphaned=impl_->retainedOrphaned.load();*graveyard=impl_->retainedGraveyard.load();
    return true;
}
uint64_t MetalRenderTarget::DebugDevicePointer()
{return reinterpret_cast<uint64_t>(impl_->backend->DeviceHandle());}
bool MetalRenderTarget::DebugInOffscreenCapture()
{return impl_->inEffectCapture||!impl_->captureStack.empty();}

uint32_t MetalRenderTarget::DebugActiveColorSampleCount() const
{
    if (!impl_->encoder) return 0;
    return impl_->encoderUsesMsaa ? impl_->pathMsaa : 1;
}

} // namespace jalium
