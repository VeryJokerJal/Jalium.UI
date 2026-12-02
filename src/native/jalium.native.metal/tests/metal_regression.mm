#include "jalium_api.h"
#include "jalium_platform.h"
#include "jalium_media.h"
#include "metal_backend.h"
#include "../src/metal_present_gate.h"
#include "../src/metal_presentation.h"
#include "../src/metal_shaders.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <future>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#import <AppKit/AppKit.h>
#import <ImageIO/ImageIO.h>
#import <QuartzCore/CAMetalLayer.h>
#import <objc/runtime.h>
#include <dispatch/dispatch.h>

extern "C" void jalium_metal_init();
extern "C" void jalium_fill_path(JaliumRenderTarget*, float, float,
    const float*, uint32_t, JaliumBrush*, int32_t, int32_t);

static void Check(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}

static void TestPresentationCopy()
{
    id<MTLDevice> device = MTLCreateSystemDefaultDevice();
    Check(device != nil, "Metal device for presentation copy");
    NSError* error = nil;
    id<MTLLibrary> library = [device newLibraryWithSource:
        [NSString stringWithUTF8String:jalium::kMetalCoreShaderSource] options:nil error:&error];
    if (!library) throw std::runtime_error(error ? error.localizedDescription.UTF8String : "Presentation shader library");
    auto pipeline = jalium::CreatePresentationPipeline(device, library, &error);
    if (!pipeline) throw std::runtime_error(error ? error.localizedDescription.UTF8String : "Presentation pipeline");
    id<MTLCommandQueue> queue = [device newCommandQueue];

    constexpr NSUInteger width = 6, height = 4;
    constexpr NSUInteger bytesPerPixel = 4, readbackStride = 256;
    std::array<uint8_t, width * height * bytesPerPixel> pixels{};
    for (NSUInteger y = 0; y < height; ++y) {
        for (NSUInteger x = 0; x < width; ++x) {
            const NSUInteger i = (y * width + x) * bytesPerPixel;
            pixels[i] = 15 * x;
            pixels[i + 1] = 20 * y;
            pixels[i + 2] = 9 * (x + y);
            pixels[i + 3] = 25 * (x + y);
        }
    }
    auto textureDescriptor = [](NSUInteger w, NSUInteger h, MTLStorageMode storage, MTLTextureUsage usage) {
        auto* descriptor = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:MTLPixelFormatBGRA8Unorm
            width:w height:h mipmapped:NO];
        descriptor.storageMode = storage;
        descriptor.usage = usage;
        return descriptor;
    };
    auto source = [device newTextureWithDescriptor:textureDescriptor(width, height,
        device.hasUnifiedMemory ? MTLStorageModeShared : MTLStorageModeManaged, MTLTextureUsageShaderRead)];
    Check(source != nil, "Presentation source texture");
    [source replaceRegion:MTLRegionMake2D(0, 0, width, height) mipmapLevel:0
        withBytes:pixels.data() bytesPerRow:width * bytesPerPixel];

    for (NSUInteger scale : {1u, 2u}) {
        const NSUInteger w = width / scale, h = height / scale;
        auto result = [device newTextureWithDescriptor:
            textureDescriptor(w, h, MTLStorageModePrivate, MTLTextureUsageRenderTarget)];
        auto buffer = [device newBufferWithLength:readbackStride * h options:MTLResourceStorageModeShared];
        auto command = [queue commandBuffer];
        Check(result && buffer && command, "Presentation output resources");
        Check(jalium::EncodePresentationCopy(command, result, source, pipeline), "Presentation encoder");
        auto blit = [command blitCommandEncoder];
        [blit copyFromTexture:result sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0)
            sourceSize:MTLSizeMake(w, h, 1) toBuffer:buffer destinationOffset:0
            destinationBytesPerRow:readbackStride destinationBytesPerImage:readbackStride * h];
        [blit endEncoding];
        [command commit];
        [command waitUntilCompleted];
        Check(command.status == MTLCommandBufferStatusCompleted, "Presentation command completed");

        const auto* actual = static_cast<const uint8_t*>(buffer.contents);
        for (NSUInteger y = 0; y < h; ++y) for (NSUInteger x = 0; x < w; ++x) {
            for (NSUInteger c = 0; c < bytesPerPixel; ++c) {
                unsigned sum = 0;
                for (NSUInteger dy = 0; dy < scale; ++dy) for (NSUInteger dx = 0; dx < scale; ++dx)
                    sum += pixels[((y * scale + dy) * width + x * scale + dx) * bytesPerPixel + c];
                const auto count = scale * scale;
                const int expected = static_cast<int>((sum + count / 2) / count);
                const int value = actual[y * readbackStride + x * bytesPerPixel + c];
                Check(std::abs(value - expected) <= (scale == 1 ? 0 : 1),
                    scale == 1 ? "Presentation must copy BGRA texels exactly" :
                        "Presentation must still filter when drawable size differs");
            }
        }
    }
}

static void TestAsyncPresentGate()
{
    jalium::MetalPresentGate<int, int> gate;
    int submittedFrame = 0;
    auto submit = [&](int texture, int frame) {
        return gate.SubmitScene(texture, [&] { submittedFrame = frame; }).startWorker;
    };
    Check(submit(1, 1), "first scene must wake the drawable worker");
    const auto first = gate.TakeRequest();
    Check(first && first->scene == 1, "worker must acquire the submitted scene");

    std::promise<void> drawableAvailable;
    auto worker = std::async(std::launch::async, [&gate, &submittedFrame, generation = first->generation,
            ready = drawableAvailable.get_future()] {
        ready.wait();
        int presented = 0;
        gate.TryPresent(generation, [&] { presented = submittedFrame; });
        return presented;
    });
    const bool secondWorker = submit(1, 2);
    drawableAvailable.set_value();
    Check(worker.get() == 2 && !secondWorker, "one drawable must present the latest committed scene");
    Check(!gate.TakeRequest(), "a successful read must consume pending writes to the same scene");

    Check(submit(1, 3), "next scene must wake an idle worker");
    const auto old = gate.TakeRequest();
    Check(old && gate.IsCurrent(old->generation), "worker must see the old scene before resize");
    gate.Invalidate();
    Check(!submit(2, 4), "resizing must retain the in-flight acquisition's slot");
    Check(!gate.TryPresent(old->generation, [] {}), "resize must prevent a stale scene from presenting");
    const auto resized = gate.TakeRequest();
    Check(resized && resized->scene == 2, "the worker must take the resized scene next");

    // Simulate a drawable timeout followed by a newer submission, then a
    // submission arriving after a successful present was already queued.
    Check(!submit(2, 5), "the existing worker must serve a frame after a timeout");
    const auto retry = gate.TakeRequest();
    Check(retry && gate.TryPresent(retry->generation, [&] {
        Check(submittedFrame == 5, "retry must use the updated scene");
    }), "the newer submission must survive the failed acquisition");
    Check(!submit(2, 6), "submit while the worker is finishing a present");
    const auto final = gate.TakeRequest();
    Check(final && gate.TryPresent(final->generation, [&] {
        Check(submittedFrame == 6, "the last scene must be presented at idle");
    }), "a write after presentation commit must get its own drawable");
    Check(!gate.TakeRequest(), "the worker must return to idle");

    gate.RecordError(4);
    gate.RecordError(0);
    Check(gate.TakeError() == 4 && gate.TakeError() == 0, "report a worker failure once");
}

static void TestDrawableTimeoutRetainsFinalScene()
{
    jalium::MetalPresentGate<int, int> gate;

    Check(gate.SubmitScene(1, [] {}).startWorker, "the first scene needs a worker");
    auto request = gate.TakeRequest();
    Check(request && request->scene == 1, "the worker must see the pending scene");
    gate.RetryPresentation(*request);
    request = gate.TakeRequest();
    Check(request && request->scene == 1, "a timeout must retain the final scene");
    request->drawable = 10;
    Check(gate.PreparePresentation(*request) && request->scene == 1 &&
        gate.TryPresent(request->generation, [] {}), "the final scene must present without further input");
    Check(!gate.TakeRequest(), "a successful retry should leave the worker idle");

    Check(gate.SubmitScene(2, [] {}).startWorker, "a new scene must get its own retry");
    request = gate.TakeRequest();
    Check(request.has_value(), "the second scene must have a request");
    gate.RetryPresentation(*request);
    request = gate.TakeRequest();
    Check(request && request->scene == 2, "the second scene should be retried once");
    gate.RetryPresentation(*request);
    Check(!gate.TakeRequest(), "a permanently unavailable drawable must not spin the worker");

    Check(gate.SubmitScene(3, [] {}).startWorker, "a later frame must wake the worker");
    request = gate.TakeRequest();
    Check(request.has_value() && !gate.SubmitScene(4, [] {}).startWorker,
        "keep one worker while recording a newer scene");
    gate.RetryPresentation(*request);
    request = gate.TakeRequest();
    Check(request && request->scene == 4, "the newer scene must replace the timed-out scene");
    gate.Invalidate();
    gate.RetryPresentation(*request);
    Check(!gate.TakeRequest(), "a resize or close must discard the old scene");

    Check(gate.PrefetchDrawable(), "a new prefetch must wake the worker");
    request = gate.TakeRequest();
    Check(request.has_value() && !request->scene, "prefetch has no scene to retry");
    gate.RetryPresentation(*request);
    Check(!gate.TakeRequest(), "an empty prefetch must return to idle after a timeout");
}

static void TestRejectedDrawableRetainsSelectedScene()
{
    jalium::MetalPresentGate<int, int> gate;
    Check(gate.PrefetchDrawable(), "start acquiring before the first scene");
    auto request = gate.TakeRequest();
    Check(request && !request->scene && !gate.SubmitScene(1, [] {}).startWorker,
        "commit a scene while the worker is acquiring");
    request->drawable = 5;
    Check(gate.PreparePresentation(*request) && request->scene == 1,
        "prepare the scene committed during acquisition");

    gate.RetryPresentation(*request);
    request = gate.TakeRequest();
    Check(request && request->scene == 1 && request->sceneWasRetried && !request->drawable,
        "rejecting the acquired drawable must retain the selected scene for a fresh drawable");
    Check(!gate.SubmitScene(2, [] {}).startWorker, "commit a newer scene during the retry");
    request->drawable = 6;
    Check(gate.PreparePresentation(*request) && request->scene == 2 && !request->sceneWasRetried,
        "the newer scene must keep its own retry when it replaces a retrying scene");

    gate.RetryPresentation(*request);
    request = gate.TakeRequest();
    Check(request && request->scene == 2 && request->sceneWasRetried && !request->drawable,
        "an encoding failure must keep the latest scene even after input stops");
    request->drawable = 7;
    Check(gate.PreparePresentation(*request) && request->scene == 2 &&
        gate.TryPresent(request->generation, [] {}), "present the retained scene");
    Check(!gate.TakeRequest(), "drain the worker after presenting the retained scene");
}

static void TestDrawablePrefetch()
{
    jalium::MetalPresentGate<int, int> gate;
    Check(gate.PrefetchDrawable() && !gate.PrefetchDrawable(), "allow a single early drawable request");
    auto request = gate.TakeRequest();
    Check(request && !request->scene && !request->drawable, "drawable acquisition must start before scene submission");
    request->drawable = 5;
    Check(!gate.PreparePresentation(*request), "hold a ready drawable while the producer is drawing");
    Check(!gate.TakeRequest(), "the worker can exit with a ready drawable");
    int sceneCommits = 0;
    auto commit = [&] { ++sceneCommits; };
    auto submission = gate.SubmitScene(0, commit);
    Check(submission.drawable == 5 && !submission.startWorker && sceneCommits == 0 && !gate.TakeRequest(),
        "the producer can present with its own command buffer and leave no copy queued");

    Check(gate.PrefetchDrawable(), "prefetch the next frame");
    request = gate.TakeRequest();
    Check(request.has_value(), "the second request must exist");
    Check(!gate.SubmitScene(1, [] {}).startWorker && !gate.SubmitScene(2, [] {}).startWorker,
        "one in-flight acquisition must serve all pending writes");
    request->drawable = 6;
    Check(gate.PreparePresentation(*request) && request->scene == 2 && request->drawable == 6,
        "if the scene committed first, the worker must present the latest scene");
    Check(gate.TryPresent(request->generation, [] {}) && !gate.TakeRequest(),
        "a late drawable should leave the worker idle after presentation");

    Check(gate.PrefetchDrawable(), "prefetch for a submission race");
    request = gate.TakeRequest();
    Check(request && !request->drawable, "the producer starts finalizing while acquisition is in progress");
    request->drawable = 7;
    Check(!gate.PreparePresentation(*request), "the drawable arrives while the producer finalizes the frame");
    submission = gate.SubmitScene(3, commit);
    Check(submission.drawable == 7 && !submission.startWorker && sceneCommits == 0,
        "submission must take the late drawable before committing the scene");
    Check(!gate.TakeRequest(), "no second command buffer is queued while the drawable is held by the producer");

    submission = gate.SubmitScene(3, commit);
    Check(!submission.drawable && submission.startWorker && sceneCommits == 1,
        "rejecting the late drawable must commit the scene once and resume acquisition");
    request = gate.TakeRequest();
    Check(request && request->scene == 3 && !request->drawable, "the worker must acquire a fresh drawable");
    Check(gate.TryPresent(request->generation, [] {}) && !gate.TakeRequest(), "the worker must finish the fallback");

    Check(gate.PrefetchDrawable(), "prefetch before resize");
    request = gate.TakeRequest();
    Check(request.has_value(), "the resize fixture must have an acquisition in flight");
    gate.Invalidate();
    request->drawable = 8;
    Check(!gate.PreparePresentation(*request) && !gate.TakeRequest(),
        "an acquisition from the previous size must not enter the new generation");

    Check(gate.PrefetchDrawable(), "prefetch a drawable already ready at resize");
    request = gate.TakeRequest();
    Check(request.has_value(), "the resize fixture must have a drawable request");
    request->drawable = 9;
    Check(!gate.PreparePresentation(*request), "park the ready drawable");
    gate.Invalidate();
    Check(!gate.TakeRequest(), "resize must drain the worker after parking a drawable");
    submission = gate.SubmitScene(4, commit);
    Check(!submission.drawable && submission.startWorker, "resize must discard a parked drawable");
}

@interface DelayedDrawableLayer : CAMetalLayer {
@public
    dispatch_semaphore_t requested;
    dispatch_semaphore_t releaseDrawable;
    std::atomic<bool> calledOnMain;
    std::atomic<bool> finished;
}
@end

@implementation DelayedDrawableLayer
- (id<CAMetalDrawable>)nextDrawable
{
    finished.store(false);
    calledOnMain.store([NSThread isMainThread]);
    dispatch_semaphore_signal(requested);
    if (!calledOnMain.load())
        dispatch_semaphore_wait(releaseDrawable, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC));
    finished.store(true);
    return nil;
}
@end

static void TestPendingDrawableDoesNotBlockScene()
{
    constexpr int size = 32;
    constexpr int resizedSize = 48;
    NSRect bounds = NSMakeRect(0, 0, size, size);
    auto* window = [[NSWindow alloc] initWithContentRect:bounds
        styleMask:NSWindowStyleMaskBorderless backing:NSBackingStoreBuffered defer:NO];
    auto* view = [[NSView alloc] initWithFrame:bounds];
    auto* layer = [DelayedDrawableLayer layer];
    layer->requested = dispatch_semaphore_create(0);
    layer->releaseDrawable = dispatch_semaphore_create(0);
    layer->calledOnMain.store(false);
    layer->finished.store(false);
    window.contentView = view;
    view.wantsLayer = YES;
    view.layer = layer;
    Check(view.window != nil, "a detached view would bypass drawable acquisition");
    std::unique_ptr<JaliumContext, decltype(&jalium_context_destroy)> context(
        jalium_context_create(JALIUM_BACKEND_METAL), jalium_context_destroy);
    Check(context != nullptr, "Metal context creation failed");
    JaliumSurfaceDescriptor descriptor{};
    descriptor.platform = JALIUM_PLATFORM_MACOS;
    descriptor.kind = JALIUM_SURFACE_KIND_NATIVE_WINDOW;
    descriptor.handle0 = reinterpret_cast<intptr_t>((__bridge void*)view);
    const char* setting = std::getenv("JALIUM_MACOS_ASYNC_PRESENT");
    const bool hadOverride = setting != nullptr;
    const std::string overrideValue = hadOverride ? setting : "";
    unsetenv("JALIUM_MACOS_ASYNC_PRESENT");
    std::unique_ptr<JaliumRenderTarget, decltype(&jalium_render_target_destroy)> target(
        jalium_render_target_create_for_surface(context.get(), &descriptor, size, size),
        jalium_render_target_destroy);
    if (hadOverride) setenv("JALIUM_MACOS_ASYNC_PRESENT", overrideValue.c_str(), 1);
    Check(target != nullptr, "Metal target creation failed");

    Check(jalium_render_target_request_readback(target.get()) == JALIUM_OK, "readback request failed");
    Check(jalium_render_target_begin_draw(target.get()) == JALIUM_OK, "BeginDraw failed");
    Check(dispatch_semaphore_wait(layer->requested, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC)) == 0,
        "the attached target must request a drawable before encoding the scene");
    Check(!layer->calledOnMain.load(), "drawable acquisition must stay off AppKit's main thread");
    jalium_render_target_clear(target.get(), 0, 0, 1, 1);
    Check(jalium_render_target_end_draw(target.get()) == JALIUM_OK, "EndDraw failed");

    std::array<uint8_t, size * size * 4> pixels{};
    int32_t width = 0, height = 0;
    Check(jalium_render_target_fetch_readback(target.get(), pixels.data(), size * 4, &width, &height)
        == JALIUM_OK && width == size && height == size && pixels[0] == 255 && pixels[2] == 0,
        "scene rendering and readback must complete while the drawable is unavailable");

    Check(jalium_render_target_request_readback(target.get()) == JALIUM_OK, "new readback request failed");
    Check(jalium_render_target_begin_draw(target.get()) == JALIUM_OK,
        "an in-flight drawable request must leave the GPU credits available for scene updates");
    jalium_render_target_clear(target.get(), 0, 1, 0, 1);
    Check(jalium_render_target_end_draw(target.get()) == JALIUM_OK, "updated scene EndDraw failed");
    Check(jalium_render_target_fetch_readback(target.get(), pixels.data(), size * 4, &width, &height)
        == JALIUM_OK && pixels[0] == 0 && pixels[1] == 255 && pixels[2] == 0 && !layer->finished.load(),
        "a newer scene must reach the GPU while the first drawable is still unavailable");
    Check(jalium_render_target_resize(target.get(), resizedSize, resizedSize) == JALIUM_OK,
        "resize must remain available during acquisition");

    Check(jalium_render_target_begin_draw(target.get()) == JALIUM_OK,
        "the resized scene must also draw during acquisition");
    jalium_render_target_clear(target.get(), 1, 0, 0, 1);
    Check(jalium_render_target_end_draw(target.get()) == JALIUM_OK, "resized scene EndDraw failed");
    dispatch_semaphore_signal(layer->releaseDrawable);
    Check(dispatch_semaphore_wait(layer->requested, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC)) == 0,
        "after the unavailable drawable, the worker must request one for the resized scene");

    target.reset();
    const bool couldCloseWhilePending = !layer->finished.load();
    dispatch_semaphore_signal(layer->releaseDrawable);
    Check(couldCloseWhilePending, "the target destructor must not wait for the drawable");
}

struct Surface {
    std::unique_ptr<JaliumContext, decltype(&jalium_context_destroy)> context;
    NSView* view;
    std::unique_ptr<JaliumRenderTarget, decltype(&jalium_render_target_destroy)> target;
    int width, height;

    Surface(int logicalWidth, int logicalHeight, float scale, uint32_t msaa)
        : context(jalium_context_create(JALIUM_BACKEND_METAL), jalium_context_destroy),
          view([[NSView alloc] initWithFrame:NSMakeRect(0, 0, logicalWidth, logicalHeight)]),
          target(nullptr, jalium_render_target_destroy),
          width(std::lround(logicalWidth * scale)), height(std::lround(logicalHeight * scale))
    {
        Check(context != nullptr, "Metal context creation failed");
        JaliumSurfaceDescriptor descriptor{};
        descriptor.platform = JALIUM_PLATFORM_MACOS;
        descriptor.kind = JALIUM_SURFACE_KIND_NATIVE_WINDOW;
        descriptor.handle0 = reinterpret_cast<intptr_t>((__bridge void*)view);
        target.reset(jalium_render_target_create_for_surface(context.get(), &descriptor, width, height));
        Check(target != nullptr, "Metal target creation failed");
        jalium_render_target_set_dpi(target.get(), 96 * scale, 96 * scale);
        jalium_render_target_set_path_msaa(target.get(), msaa);
    }

    void Begin(bool readback = true)
    {
        if (readback) Check(jalium_render_target_request_readback(target.get()) == JALIUM_OK,
            "GPU readback request failed");
        Check(jalium_render_target_begin_draw(target.get()) == JALIUM_OK, "BeginDraw failed");
    }

    std::vector<uint8_t> End()
    {
        Check(jalium_render_target_end_draw(target.get()) == JALIUM_OK, "EndDraw failed");
        std::vector<uint8_t> pixels(width * height * 4);
        int32_t readWidth = 0, readHeight = 0;
        Check(jalium_render_target_fetch_readback(target.get(), pixels.data(), width * 4,
            &readWidth, &readHeight) == JALIUM_OK && readWidth == width && readHeight == height,
            "GPU readback dimensions are incorrect");
        return pixels;
    }
};

using Brush = std::unique_ptr<JaliumBrush, decltype(&jalium_brush_destroy)>;
static Brush Solid(Surface& surface, float r, float g, float b, float a = 1)
{
    Brush brush(jalium_brush_create_solid(surface.context.get(), r, g, b, a), jalium_brush_destroy);
    Check(brush != nullptr, "Solid brush creation failed");
    return brush;
}

static NSData* EncodePng(const uint8_t* premultipliedBgra, uint32_t width, uint32_t height)
{
    CGColorSpaceRef colorSpace = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGDataProviderRef provider = CGDataProviderCreateWithData(nullptr, premultipliedBgra, width * height * 4, nullptr);
    CGImageRef image = CGImageCreate(width, height, 8, 32, width * 4, colorSpace,
        static_cast<CGBitmapInfo>(kCGImageAlphaPremultipliedFirst) | kCGBitmapByteOrder32Little, provider, nullptr, false,
        kCGRenderingIntentDefault);
    NSMutableData* png = [NSMutableData data];
    CGImageDestinationRef destination = CGImageDestinationCreateWithData(
        (__bridge CFMutableDataRef)png, CFSTR("public.png"), 1, nullptr);
    Check(image && destination, "Asymmetric PNG fixture creation failed");
    CGImageDestinationAddImage(destination, image, nullptr);
    bool encoded = CGImageDestinationFinalize(destination);
    CFRelease(destination); CGImageRelease(image); CGDataProviderRelease(provider);
    CGColorSpaceRelease(colorSpace);
    Check(encoded, "PNG fixture encoding failed");
    return png;
}

static void TestBitmap(float scale, uint32_t msaa)
{
    Surface surface(64, 32, scale, msaa);
    // Top row red/green; bottom row blue/white. Exercise both the rendering
    // decoder and Gallery's media decoder before their pixels reach the GPU.
    const uint8_t source[] = {0,0,255,255, 0,255,0,255, 255,0,0,255, 255,255,255,255};
    NSData* png = EncodePng(source, 2, 2);
    for (auto format : {JALIUM_PF_BGRA8, JALIUM_PF_RGBA8}) {
        jalium_image_t media{};
        Check(jalium_image_decode_memory(static_cast<const uint8_t*>(png.bytes), png.length,
            format, &media) == JALIUM_MEDIA_OK, "Apple media PNG decode failed");
        bool matches = media.width == 2 && media.height == 2 && media.stride_bytes == 8;
        for (int i = 0; matches && i < 16; ++i) {
            int expectedIndex = i;
            if (format == JALIUM_PF_RGBA8 && i % 4 != 1 && i % 4 != 3)
                expectedIndex = i % 4 == 0 ? i + 2 : i - 2;
            matches = media.pixels[i] == source[expectedIndex];
        }
        jalium_image_free(&media);
        Check(matches, "Apple media PNG pixels are vertically reversed or have incorrect channels");
    }
    using Bitmap = std::unique_ptr<JaliumImage, decltype(&jalium_bitmap_destroy)>;
    Bitmap raw(jalium_bitmap_create_from_pixels(surface.context.get(), source, 2, 2, 8), jalium_bitmap_destroy);
    Bitmap decoded(jalium_bitmap_create_from_memory(surface.context.get(),
        static_cast<const uint8_t*>(png.bytes), static_cast<uint32_t>(png.length)), jalium_bitmap_destroy);
    const uint8_t translucent[] = {0,0,255,128};
    Bitmap alpha(jalium_bitmap_create_from_pixels(surface.context.get(), translucent, 1, 1, 4), jalium_bitmap_destroy);
    const uint8_t premultiplied[] = {0,0,128,128};
    NSData* alphaPng = EncodePng(premultiplied, 1, 1);
    jalium_image_t media{};
    Check(jalium_image_decode_memory(static_cast<const uint8_t*>(alphaPng.bytes), alphaPng.length,
        JALIUM_PF_BGRA8, &media) == JALIUM_MEDIA_OK, "Translucent Apple media PNG decode failed");
    bool straightAlpha = media.width == 1 && media.height == 1 && media.pixels[2] >= 254 && media.pixels[3] == 128;
    Bitmap mediaAlpha(jalium_bitmap_create_from_pixels(surface.context.get(), media.pixels,
        media.width, media.height, media.stride_bytes), jalium_bitmap_destroy);
    jalium_image_free(&media);
    Check(straightAlpha, "Apple media must return straight-alpha pixels to the bitmap upload ABI");
    Check(raw && decoded && alpha, "Bitmap resource creation failed");
    surface.Begin();
    jalium_render_target_clear(surface.target.get(), 0, 0, 0, 1);
    jalium_draw_bitmap_ex(surface.target.get(), raw.get(), 0, 0, 16, 16, 1, 3);
    jalium_draw_bitmap_ex(surface.target.get(), decoded.get(), 20, 0, 16, 16, 1, 3);
    jalium_draw_bitmap_ex(surface.target.get(), alpha.get(), 40, 0, 16, 16, 1, 3);
    jalium_draw_bitmap_ex(surface.target.get(), mediaAlpha.get(), 40, 16, 16, 16, 1, 3);
    auto pixels = surface.End();
    auto pixel = [&](int x, int y) { return pixels.data() + (std::lround(y * scale) * surface.width +
        std::lround(x * scale)) * 4; };
    for (int y : {4, 12}) for (int x : {4, 12})
        Check(std::memcmp(pixel(x, y), pixel(x + 20, y), 4) == 0,
            "Decoded PNG is vertically reversed relative to the raw top-down image");
    Check(pixel(4,4)[2] > 250 && pixel(4,12)[0] > 250, "Raw bitmap orientation is incorrect");
    Check(std::abs(int(pixel(44,4)[2]) - 128) <= 1,
        "Straight-alpha bitmap upload was not premultiplied for blending");
    Check(std::abs(int(pixel(44,20)[2]) - 128) <= 1,
        "Apple media pixels were premultiplied twice before blending");
}

static void TestCaptionGlyphs(float scale, uint32_t msaa)
{
    // These are the filled outline paths from Themes/Controls/TitleBar.jalxaml.
    // The outer rectangles wind clockwise; their holes wind counterclockwise.
    const float maximize[] = {
        0,3,13, 0,13,13, 0,13,3, 0,3,3, 5,
        2,12,12, 0,4,12, 0,4,4, 0,12,4, 0,12,12, 5
    };
    const float restore[] = {
        0,3,14, 0,12,14, 0,12,5, 0,3,5, 5,
        2,11,13, 0,4,13, 0,4,6, 0,11,6, 0,11,13, 5,
        2,5,5, 0,6,5, 0,6,4, 0,13,4, 0,13,11,
        0,12,11, 0,12,12, 0,14,12, 0,14,3, 0,5,3, 0,5,5, 5
    };
    for (bool dark : {false, true}) for (bool restored : {false, true}) {
        Surface surface(24, 24, scale, msaa);
        auto ink = Solid(surface, dark ? 1 : 0, dark ? 1 : 0, dark ? 1 : 0);
        surface.Begin();
        const float background = dark ? 0 : 1;
        jalium_render_target_clear(surface.target.get(), background, background, background, 1);
        jalium_fill_path(surface.target.get(), 3, restored ? 5 : 3,
            restored ? restore : maximize,
            restored ? static_cast<uint32_t>(std::size(restore)) : static_cast<uint32_t>(std::size(maximize)),
            ink.get(), 0, -1);
        auto pixels = surface.End();
        auto isInk = [&](float x, float y) {
            auto* pixel = pixels.data() + (static_cast<int>(y * scale) * surface.width +
                static_cast<int>(x * scale)) * 4;
            return dark ? pixel[0] > 245 : pixel[0] < 10;
        };
        Check(!isInk(8.5f, 8.5f), restored ? "Restore glyph's center must remain hollow" :
            "Maximize glyph's center must remain hollow");
        Check(isInk(3.5f, 8.5f) && isInk(restored ? 11.5f : 12.5f, 8.5f) &&
            isInk(8.5f, restored ? 5.5f : 3.5f) && isInk(8.5f, restored ? 13.5f : 12.5f),
            "Caption glyph lost an outline edge");
        if (restored) Check(isInk(9.5f, 3.5f) && isInk(13.5f, 8.5f),
            "Restore glyph lost its rear window outline");
        if (const char* artifactDir = std::getenv("JALIUM_ICON_ARTIFACT_DIR");
            artifactDir && scale == 2 && msaa == 4) {
            NSString* path = [NSString stringWithFormat:@"%s/%s-%s.png", artifactDir,
                restored ? "restore" : "maximize", dark ? "dark" : "light"];
            Check([EncodePng(pixels.data(), surface.width, surface.height) writeToFile:path atomically:YES],
                "Caption glyph artifact write failed");
        }
    }
}

static void TestCompoundPathWinding(float scale, uint32_t msaa)
{
    for (int rule : {0, 1}) for (bool sameDirection : {false, true})
        for (bool reversed : {false, true}) {
        // Outer, hole, island, and a disjoint shape with opposite winding.
        std::vector<std::vector<float>> contours = {
            {3,3, 3,21, 21,21, 21,3},
            {7,7, 17,7, 17,17, 7,17},
            {10,10, 10,14, 14,14, 14,10},
            {27,3, 35,3, 35,11, 27,11}
        };
        auto reverse = [](std::vector<float>& points) {
            for (size_t i = 0, j = points.size() - 2; i < j; i += 2, j -= 2) {
                std::swap(points[i], points[j]);
                std::swap(points[i + 1], points[j + 1]);
            }
        };
        if (sameDirection) reverse(contours[1]);
        if (reversed) for (auto& contour : contours) reverse(contour);
        // A hole may precede its parent in the command stream.
        std::rotate(contours.begin(), contours.begin() + 1, contours.end());
        std::vector<float> commands;
        for (size_t i = 0; i < contours.size(); ++i) {
            const auto& points = contours[i];
            if (i) commands.insert(commands.end(), {2, points[0], points[1]});
            for (size_t v = 2; v < points.size(); v += 2)
                commands.insert(commands.end(), {0, points[v], points[v + 1]});
            commands.push_back(5);
        }
        Surface surface(40, 24, scale, msaa);
        auto ink = Solid(surface, 0, 0, 0, 0.5f);
        surface.Begin();
        jalium_render_target_clear(surface.target.get(), 1, 1, 1, 1);
        jalium_fill_path(surface.target.get(), contours[0][0], contours[0][1],
            commands.data(), static_cast<uint32_t>(commands.size()), ink.get(), rule, -1);
        auto pixels = surface.End();
        auto checkPixel = [&](float x, float y, int expected, const char* message) {
            auto* pixel = pixels.data() + (static_cast<int>(y * scale) * surface.width +
                static_cast<int>(x * scale)) * 4;
            Check(std::abs(int(pixel[0]) - expected) <= 2, message);
        };
        checkPixel(3.5f, 12.5f, 128, "Compound outer outline is missing");
        checkPixel(8.5f, 8.5f, rule == 1 && sameDirection ? 128 : 255,
            "Compound interior does not respect its fill rule");
        checkPixel(11.5f, 11.5f, 128, "Nested island is missing or painted twice");
        checkPixel(28.5f, 4.5f, 128, "Disjoint contour was classified as a hole");
        checkPixel(25.5f, 4.5f, 255, "Compound fill leaked outside its contours");
    }
}

static void TestBackdropPassOrder(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto* target = surface.target.get();
    auto red = Solid(surface, 1, 0, 0);
    auto green = Solid(surface, 0, 1, 0);
    constexpr float identity[] = {
        1, 0, 0, 0, 0,
        0, 1, 0, 0, 0,
        0, 0, 1, 0, 0,
        0, 0, 0, 1, 0,
    };
    JaliumBackdropMaterialDesc material{};
    material.structSize = sizeof(material);
    material.x = 24;
    material.y = 24;
    material.width = 80;
    material.height = 48;
    material.brightness = material.contrast = material.saturation = 1;
    material.luminosity = material.opacity = material.invert = 1;

    for (float radius : {0.0f, 6.0f}) {
        material.blurRadius = radius;
        for (bool capture : {false, true}) {
            surface.Begin();
            jalium_render_target_clear(target, 0, 0, 0, 0);
            if (capture) jalium_effect_begin_capture(target, 16, 16, 96, 64);
            jalium_draw_fill_rectangle(target, 16, 16, 96, 64, red.get());
            jalium_draw_backdrop_material(target, &material);

            jalium_draw_fill_rectangle(target, 51, 35, 26, 26, green.get());
            jalium_draw_backdrop_material(target, &material);
            if (capture) {
                jalium_effect_end_capture(target);
                jalium_draw_color_matrix_effect(target, 16, 16, 96, 64, identity);
            }

            auto pixels = surface.End();
            auto pixel = [&](int x, int y) {
                return pixels.data() + (std::lround(y * scale) * surface.width + std::lround(x * scale)) * 4;
            };
            const auto* center = pixel(64, 48);
            Check(center[0] >= 253 && center[1] <= 2 && center[2] >= 253 && center[3] >= 253,
                "backdrop missed the drawing between passes");
            const auto* twiceInverted = pixel(36, 48);
            Check(twiceInverted[0] <= 2 && twiceInverted[1] <= 2 &&
                twiceInverted[2] >= 253 && twiceInverted[3] >= 253,
                "backdrop did not sample the previous composite");
        }
    }
}

static void TestDirtyRendering(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto background = Solid(surface, 1, 1, 1);
    auto foreground = Solid(surface, 0.05f, 0.2f, 0.8f, 0.65f);
    auto ink = Solid(surface, 0.1f, 0.1f, 0.1f);
    std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
        jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(u"Helvetica"),
            15, 400, 0), jalium_text_format_destroy);
    Check(font != nullptr, "Text format creation failed");
    auto paint = [&] {
        auto* target = surface.target.get();
        jalium_draw_fill_rectangle(target, 0, 0, 128, 96, background.get());
        jalium_push_clip(target, 12.25f, 12.25f, 100, 72);
        jalium_draw_fill_rounded_rectangle(target, 16.25f, 18.25f, 80, 50, 12, 12, foreground.get());
        jalium_draw_text(target, reinterpret_cast<const wchar_t*>(u"Gallery 中文 😀"), 13,
            font.get(), 20, 25, 90, 32, ink.get());
        jalium_pop_clip(target);
        jalium_push_clip(target, 200, 200, 10, 10);
        jalium_draw_fill_rectangle(target, 0, 0, 128, 96, foreground.get());
        jalium_pop_clip(target);
        jalium_draw_fill_rectangle(target, 104.25f, 76.25f, 5, 5, foreground.get());
    };
    surface.Begin();
    jalium_render_target_clear(surface.target.get(), 1, 1, 1, 1);
    paint();
    auto reference = surface.End();
    JaliumGpuStats initial{};
    jalium_render_target_query_gpu_stats(surface.target.get(), &initial);
    for (int frame = 0; frame < 8; ++frame) {
        jalium_render_target_add_dirty_rect(surface.target.get(),
            10.25f + frame, 10.25f, 56.5f, 45.5f);
        surface.Begin();
        paint();
        auto incremental = surface.End();
        int differences = 0;
        for (size_t i = 0; i < reference.size(); ++i)
            if (std::abs(int(reference[i]) - incremental[i]) > 1) ++differences;
        if (differences) std::fprintf(stderr, "dirty rendering: scale=%.1f msaa=%u frame=%d differences=%d\n",
            scale, msaa, frame, differences);
        Check(differences == 0, "Partial redraw differs from an unchanged full redraw");
    }
    JaliumGpuStats final{};
    jalium_render_target_query_gpu_stats(surface.target.get(), &final);
    Check(initial.glyphSlotsUsed > 0 && final.glyphSlotsUsed == initial.glyphSlotsUsed,
        "Changing damage bounds rerasterized and cached identical text");
}

static void TestSingleSampleColorPass()
{
    Surface updated(128, 96, 2, 4);
    Surface reference(128, 96, 2, 4);
    auto samples = [](Surface& surface) {
        auto* target = reinterpret_cast<jalium::RenderTarget*>(surface.target.get());
        return static_cast<jalium::MetalRenderTarget*>(target)->DebugActiveColorSampleCount();
    };
    auto paint = [](Surface& surface) {
        auto accent = Solid(surface, .2f, .7f, .9f, .6f);
        auto ink = Solid(surface, .1f, .1f, .1f);
        auto* target = surface.target.get();
        jalium_push_clip(target, 18.4f, 12.3f, 98.2f, 72.6f);
        jalium_draw_fill_rounded_rectangle(target, 21.3f, 17.6f, 90.2f, 68.3f,
            8, 8, accent.get());
        std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
            jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(u"Helvetica"),
                14, 400, 0), jalium_text_format_destroy);
        Check(font != nullptr, "Single-sample color pass font");
        constexpr char16_t label[] = u"Scroll resources";
        jalium_draw_text(target, reinterpret_cast<const wchar_t*>(label), std::size(label) - 1,
            font.get(), 26.25f, 34.4f, 80, 36, ink.get());
        jalium_draw_line(target, 26, 29.5f, 92, 29.5f, ink.get(), 1);
        jalium_draw_line(target, 23.5f, 23, 23.5f, 62, ink.get(), 1);
        jalium_pop_clip(target);
    };
    auto paintLine = [](Surface& surface) {
        auto red = Solid(surface, .8f, .1f, .2f, .75f);
        jalium_draw_line(surface.target.get(), 27.2f, 3, 49.6f, 11.8f, red.get(), 1.25f);
    };
    auto clear = [](Surface& surface) {
        jalium_render_target_clear(surface.target.get(), .8f, .85f, .9f, 1);
    };
    auto equal = [](const auto& first, const auto& second) {
        Check(std::equal(first.begin(), first.end(), second.begin(), second.end(),
            [](uint8_t a, uint8_t b) { return std::abs(int(a) - b) <= 1; }),
            "Changing color sample count modified rendered pixels");
    };

    updated.Begin();
    clear(updated);
    paint(updated);
    Check(samples(updated) == 1, "Retina rectangles, text and aligned lines must share one single-sample pass");
    paintLine(updated);
    Check(samples(updated) > 1, "A fractional line must promote the color pass to MSAA");
    auto actual = updated.End();

    reference.Begin();
    clear(reference);
    paintLine(reference);
    paint(reference);
    Check(samples(reference) > 1, "Reference content must draw over a multisampled surface");
    equal(actual, reference.End());

    auto repaintSide = [&](Surface& surface, float x, bool forceMsaa) {
        auto* target = surface.target.get();
        jalium_render_target_add_dirty_rect(target, x, 2, 23, 88);
        surface.Begin();
        if (forceMsaa) {
            auto transparent = Solid(surface, 0, 0, 0, 0);
            jalium_draw_line(target, x + 2.2f, 4, x + 6.6f, 8.8f, transparent.get(), 1.25f);
        }
        auto tint = Solid(surface, .2f, .3f, .8f, .4f);
        jalium_draw_fill_rectangle(target, x, 2, 23, 88, tint.get());
        Check((samples(surface) > 1) == forceMsaa,
            "Damage outside the existing antialiased line should only need a single color sample");
        return surface.End();
    };
    // The bounding box of these two updates crosses the line. Switching
    // back to MSAA must restore both sides without flattening its samples.
    for (float x : {2.f, 54.f}) {
        actual = repaintSide(updated, x, false);
        equal(actual, repaintSide(reference, x, true));
    }

    auto repaint = [&](Surface& surface) {
        auto* target = surface.target.get();
        jalium_render_target_add_dirty_rect(target, 26, 1, 25, 15);
        surface.Begin();
        auto tint = Solid(surface, 1, 1, 1, .25f);
        jalium_draw_fill_rectangle(target, 26, 0, 25, 28, tint.get());
        Check(samples(surface) > 1, "Partial redraw must preserve the existing line coverage");
        paintLine(surface);
        return surface.End();
    };
    actual = repaint(updated);
    equal(actual, repaint(reference));

    jalium_render_target_set_full_invalidation(updated.target.get());
    updated.Begin();
    clear(updated);
    paint(updated);
    updated.End();
    jalium_render_target_add_dirty_rect(updated.target.get(), 20, 16, 94, 70);
    updated.Begin();
    clear(updated);
    paint(updated);
    Check(samples(updated) == 1, "A full repaint must allow later updates to return to single sampling");
    updated.End();
}

static void TestChangingDamage(float scale, uint32_t msaa)
{
    Surface incremental(128, 96, scale, msaa);
    Surface full(128, 96, scale, msaa);
    auto background = Solid(incremental, 1, 1, 1);
    auto blue = Solid(incremental, 0, 0.2f, 0.9f, 0.7f);
    auto red = Solid(incremental, 0.9f, 0.1f, 0, 0.7f);
    auto paint = [&](Surface& surface, int frame) {
        auto* target = surface.target.get();
        jalium_draw_fill_rectangle(target, 0, 0, 128, 96, background.get());
        // Fractional right/bottom edges touch one more physical pixel than
        // ceil(width/height). Change both the color and a thin caret each time.
        jalium_draw_fill_rounded_rectangle(target, 16.25f, 18.25f, 80, 50, 12, 12,
            (frame % 2 ? red : blue).get());
        jalium_draw_fill_rectangle(target, 104.25f + frame % 3, 76.25f, 1, 5, blue.get());
    };
    for (int frame = 0; frame < 6; ++frame) {
        if (frame) {
            jalium_render_target_add_dirty_rect(incremental.target.get(), 15.75f, 17.75f, 81, 51);
            jalium_render_target_add_dirty_rect(incremental.target.get(), 103.75f, 75.75f, 4, 6);
        }
        incremental.Begin();
        if (!frame) jalium_render_target_clear(incremental.target.get(), 1, 1, 1, 1);
        paint(incremental, frame); auto actual = incremental.End();
        jalium_render_target_set_full_invalidation(full.target.get());
        full.Begin(); jalium_render_target_clear(full.target.get(), 1, 1, 1, 1);
        paint(full, frame); auto expected = full.End();
        size_t differences = 0;
        for (size_t i = 0; i < actual.size(); ++i)
            if (std::abs(int(actual[i]) - expected[i]) > 1) ++differences;
        if (differences) std::fprintf(stderr, "changing damage: scale=%.1f msaa=%u frame=%d differences=%zu\n",
            scale, msaa, frame, differences);
        Check(differences == 0, "Changed content left stale pixels at fractional damage boundaries");
    }
}

static void TestDirtyClearRetiresColorSamples()
{
    Surface updated(128, 96, 2, 4);
    Surface reference(128, 96, 2, 4);
    auto activeSamples = [](Surface& surface) {
        auto* target = reinterpret_cast<jalium::RenderTarget*>(surface.target.get());
        return static_cast<jalium::MetalRenderTarget*>(target)->DebugActiveColorSampleCount();
    };
    auto line = [](Surface& surface, float x) {
        auto ink = Solid(surface, .12f, .21f, .70f, .7f);
        jalium_draw_line(surface.target.get(), x + .2f, 22.1f, x + 10.6f, 37.4f, ink.get(), 1.25f);
    };
    auto compare = [](const auto& a, const auto& b) {
        Check(a.size() == b.size() && std::equal(a.begin(), a.end(), b.begin(),
            [](uint8_t x, uint8_t y) { return std::abs(int(x) - int(y)) <= 1; }),
            "Partial single-sample painting altered the resolved scene");
    };

    for (Surface* surface : {&updated, &reference}) {
        surface->Begin();
        jalium_render_target_clear(surface->target.get(), .82f, .88f, .9f, 1);
        line(*surface, 6);
        line(*surface, 108);
        Check(activeSamples(*surface) > 1, "Seed the scene with two separate multisampled regions");
        surface->End();
    }

    auto repaint = [&](Surface& surface, int frame, bool forceMsaa) {
        auto* target = surface.target.get();
        jalium_render_target_add_dirty_rect(target, 32, 8, 64, 74);
        surface.Begin();
        if (forceMsaa) line(surface, 54);
        jalium_render_target_clear(target, .65f, .78f, .86f, .75f);
        const bool hadSampledLine = frame == 1 || frame >= 4;
        Check((activeSamples(surface) > 1) == (forceMsaa || hadSampledLine),
            "Partial clears should reuse live samples and retire overwritten regions for later frames");
        auto fill = Solid(surface, .85f, .25f, .24f, .6f);
        jalium_draw_fill_rectangle(target, 48, 46, 28, 18, fill.get());
        if (frame == 0 || frame >= 3) {
            line(surface, 54.f + frame);
            Check(activeSamples(surface) > 1, "Redrawing a sampled edge must restore previously cleared pixels");
        }
        return surface.End();
    };
    for (int frame = 0; frame < 6; ++frame) {
        auto actual = repaint(updated, frame, false);
        compare(actual, repaint(reference, frame, true));
    }

    auto shadeSidebar = [&](Surface& surface) {
        auto* target = surface.target.get();
        jalium_render_target_add_dirty_rect(target, 2, 12, 24, 40);
        surface.Begin();
        auto overlay = Solid(surface, 1, .6f, .2f, .55f);
        jalium_draw_fill_rectangle(target, 2, 12, 24, 40, overlay.get());
        Check(activeSamples(surface) > 1, "Samples outside the scroll clip must still participate in blending");
        return surface.End();
    };
    auto sidebar = shadeSidebar(updated);
    compare(sidebar, shadeSidebar(reference));
}

static void TestClipChanges(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto brush = Solid(surface, 0.2f, 0.4f, 0.8f, 0.7f);
    auto paint = [&](int extraDepth) {
        jalium_render_target_set_full_invalidation(surface.target.get());
        surface.Begin();
        auto* target = surface.target.get();
        jalium_render_target_clear(target, 1, 1, 1, 1);
        jalium_push_clip_aliased(target, 8, 8, 104, 80);
        for (int i = 0; i < extraDepth; ++i) jalium_push_clip(target, 0, 0, 128, 96);
        jalium_push_rounded_rect_clip(target, 12, 12, 80, 60, 8, 8);
        jalium_push_rounded_rect_clip_exclude(target, 30, 28, 24, 20, 4, 4);
        jalium_draw_fill_rectangle(target, 0, 0, 128, 96, brush.get());
        jalium_pop_clip(target);
        jalium_pop_clip(target);
        for (int i = 0; i < extraDepth; ++i) jalium_pop_clip(target);
        jalium_pop_clip(target);
        // A disjoint empty clip must not reuse the preceding nonempty scissor.
        jalium_push_clip(target, 10, 10, 5, 5);
        jalium_push_clip(target, 30, 30, 5, 5);
        jalium_draw_fill_rectangle(target, 0, 0, 128, 96, brush.get());
        jalium_pop_clip(target); jalium_pop_clip(target);
        jalium_draw_fill_rectangle(target, 110, 82, 8, 8, brush.get());
        jalium_push_clip_aliased(target, 102, 18, 10, 14);
        jalium_draw_fill_rectangle(target, 98, 14, 18, 22, brush.get());
        jalium_pop_clip(target);
        jalium_push_clip_aliased(target, 102.875f, 42, 9.125f, 14);
        jalium_draw_fill_rectangle(target, 98, 38, 18, 22, brush.get());
        jalium_pop_clip(target);
        return surface.End();
    };
    auto simple = paint(0);
    auto deep = paint(20);
    for (size_t i = 0; i < simple.size(); ++i)
        Check(std::abs(int(simple[i]) - deep[i]) <= 1, "Changing clip depth altered rounded/excluded clip output");
    auto pixel = [&](int x, int y) { return simple.data() + (std::lround(y * scale) * surface.width +
        std::lround(x * scale)) * 4; };
    Check(pixel(40,38)[0] > 250 && pixel(20,38)[0] < 250 && pixel(116,86)[0] < 250,
        "Clip exclusion or restoring the scissor after PopClip failed");
    Check(pixel(101,24)[0] > 250 && pixel(102,24)[0] < 250 && pixel(112,24)[0] > 250 &&
        pixel(102,48)[0] > 250 && pixel(103,48)[0] < 250,
        "Aligned and fractional aliased clips must keep their exact pixel edges");
}

static void TestGradientBindings(float scale, uint32_t msaa)
{
    Surface surface(64, 32, scale, msaa);
    const JaliumGradientStop redStops[]{{0, 1, 0, 0, 1}, {1, 1, 0, 0, 1}};
    const JaliumGradientStop blueStops[]{{0, 0, 0, 1, 1}, {1, 0, 0, 1, 1}};
    const Brush red(jalium_brush_create_linear_gradient(surface.context.get(),
        0, 0, 64, 0, redStops, 2, 0), jalium_brush_destroy);
    const Brush blue(jalium_brush_create_linear_gradient(surface.context.get(),
        0, 0, 64, 0, blueStops, 2, 0), jalium_brush_destroy);
    Check(red && blue, "Gradient brush creation failed");

    auto* target = surface.target.get();
    for (int frame = 0; frame < 2; ++frame) {
        surface.Begin();
        jalium_render_target_clear(target, 1, 1, 1, 1);
        jalium_draw_fill_rectangle(target, 0, 0, 16, 32, red.get());
        jalium_draw_fill_rectangle(target, 16, 0, 16, 32, red.get());
        for (int i = 0; i < 20; ++i) jalium_push_clip(target, 0, 0, 64, 32);
        jalium_draw_fill_rectangle(target, 32, 0, 16, 32, red.get());
        for (int i = 0; i < 20; ++i) jalium_pop_clip(target);
        jalium_draw_fill_rectangle(target, 48, 0, 16, 16, blue.get());
        jalium_draw_fill_rectangle(target, 48, 16, 16, 16, red.get());

        auto pixels = surface.End();
        auto pixel = [&](int x, int y) {
            return pixels.data() + (std::lround(y * scale) * surface.width + std::lround(x * scale)) * 4;
        };
        for (int x : {8, 24, 40})
            Check(pixel(x, 8)[2] > 250 && pixel(x, 8)[0] < 5,
                "Repeated gradients must stay bound through stencil encoder changes");
        Check(pixel(56, 8)[0] > 250 && pixel(56, 8)[2] < 5 &&
            pixel(56, 24)[2] > 250 && pixel(56, 24)[0] < 5,
            "Changing gradient buffers must update the encoded draw");
    }
}

static void TestTransformChanges(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto* target = surface.target.get();
    auto red = Solid(surface, 1, 0, 0);
    auto green = Solid(surface, 0, 1, 0);
    auto blue = Solid(surface, 0, 0, 1);

    surface.Begin();
    jalium_render_target_clear(target, 1, 1, 1, 1);
    jalium_draw_fill_rectangle(target, 4, 4, 12, 12, red.get());

    const float translate[] = {1, 0, 0, 1, 30, 14};
    jalium_push_transform(target, translate);
    jalium_push_rounded_rect_clip(target, 4, 4, 20, 20, 7, 7);
    jalium_draw_fill_rectangle(target, 0, 0, 40, 40, blue.get());
    jalium_pop_clip(target);
    jalium_pop_transform(target);
    jalium_draw_fill_rectangle(target, 4, 44, 14, 14, green.get());

    jalium_render_target_set_dpi(target, 120 * scale, 120 * scale);
    jalium_draw_fill_rectangle(target, 56, 52, 16, 16, red.get());

    const auto pixels = surface.End();
    auto expect = [&](int x, int y, int expectedBlue, int expectedGreen, int expectedRed) {
        const auto* pixel = pixels.data() + (std::lround(y * scale) * surface.width +
            std::lround(x * scale)) * 4;
        Check(std::abs(pixel[0] - expectedBlue) <= 1 && std::abs(pixel[1] - expectedGreen) <= 1 &&
            std::abs(pixel[2] - expectedRed) <= 1, "A draw used a stale transform after a stack or DPI change");
    };
    expect(10, 10, 0, 0, 255);
    expect(44, 28, 255, 0, 0);
    expect(34, 18, 255, 255, 255);
    expect(10, 50, 0, 255, 0);
    expect(82, 78, 0, 0, 255);
    expect(64, 60, 255, 255, 255);
}

static void TestPathClipBinding(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto* target = surface.target.get();
    auto red = Solid(surface, 1, 0, 0);
    auto green = Solid(surface, 0, 1, 0);
    auto blue = Solid(surface, 0, 0, 1);
    const float outer[] = {2, 12, 12, 0, 116, 12, 0, 12, 84, 5};
    // The intersection updates the path texture while keeping the same scissor.
    const float inner[] = {2, 12, 12, 0, 116, 12, 0, 116, 84, 5};

    for (int depth : {0, 20}) {
        jalium_render_target_set_full_invalidation(target);
        surface.Begin();
        jalium_render_target_clear(target, 1, 1, 1, 1);
        for (int i = 0; i < depth; ++i)
            jalium_push_clip(target, 0, 0, 128, 96);

        Check(jalium_push_path_clip(target, 0, 0, outer, static_cast<uint32_t>(std::size(outer)), 1) == JALIUM_OK,
            "Could not bind the outer path clip");
        jalium_draw_fill_rectangle(target, 0, 16, 128, 14, red.get());
        Check(jalium_push_path_clip(target, 0, 0, inner, static_cast<uint32_t>(std::size(inner)), 1) == JALIUM_OK,
            "Could not bind the nested path clip");
        jalium_draw_fill_rectangle(target, 0, 36, 128, 14, green.get());
        jalium_pop_clip(target);
        jalium_draw_fill_rectangle(target, 0, 52, 128, 14, blue.get());
        jalium_pop_clip(target);
        jalium_draw_fill_rectangle(target, 0, 70, 128, 14, green.get());

        for (int i = 0; i < depth; ++i)
            jalium_pop_clip(target);
        const auto pixels = surface.End();
        auto expect = [&](int x, int y, int expectedBlue, int expectedGreen, int expectedRed) {
            const auto* pixel = pixels.data() + (std::lround(y * scale) * surface.width +
                std::lround(x * scale)) * 4;
            Check(std::abs(pixel[0] - expectedBlue) <= 1 && std::abs(pixel[1] - expectedGreen) <= 1 &&
                std::abs(pixel[2] - expectedRed) <= 1, "A draw used the wrong path clip texture");
        };
        expect(24, 20, 0, 0, 255);
        expect(110, 24, 255, 255, 255);
        expect(66, 42, 0, 255, 0);
        expect(25, 42, 255, 255, 255);
        expect(25, 58, 255, 0, 0);
        expect(97, 58, 255, 255, 255);
        expect(103, 77, 0, 255, 0);
    }
}

static void TestRetainedDamage(float scale, uint32_t msaa)
{
    Surface surface(128, 96, scale, msaa);
    auto red = Solid(surface, 1, 0, 0);
    surface.Begin();
    jalium_render_target_clear(surface.target.get(), 0, 0, 0, 1);
    surface.End();
    jalium_render_target_add_dirty_rect(surface.target.get(), 0, 0, 10, 10);
    surface.Begin();
    jalium_push_clip_aliased(surface.target.get(), 0, 0, 10, 10);
    void* layer = jalium_render_target_realize_layer_begin(surface.target.get(), nullptr, 16, 16, 64, 48);
    Check(layer != nullptr, "Retained layer creation failed");
    jalium_draw_fill_rectangle(surface.target.get(), 16, 16, 64, 48, red.get());
    jalium_render_target_realize_layer_end(surface.target.get(), layer);
    jalium_pop_clip(surface.target.get());
    surface.End();
    jalium_render_target_set_full_invalidation(surface.target.get());
    surface.Begin();
    jalium_render_target_clear(surface.target.get(), 0, 0, 0, 1);
    jalium_render_target_composite_layer(surface.target.get(), layer, 16, 16, 64, 48, 1);
    auto pixels = surface.End();
    jalium_render_target_destroy_retained_layer(surface.target.get(), layer);
    auto pixel = [&](int x, int y) { return pixels.data() + (std::lround(y * scale) * surface.width +
        std::lround(x * scale)) * 4; };
    Check(pixel(20,20)[2] > 250 && pixel(70,58)[2] > 250,
        "A retained layer was captured through the transient frame damage clip");
}

static void TestCompactRetainedLayers()
{
    Surface surface(1024, 768, 1, 1);
    auto* target = surface.target.get();
    auto red = Solid(surface, 1, 0, 0);
    auto green = Solid(surface, 0, 1, 0);
    const auto textureBytes = [&] {
        JaliumGpuStats stats{};
        Check(jalium_render_target_query_gpu_stats(target, &stats) == JALIUM_OK,
            "Read retained layer texture usage");
        return stats.textureBytes;
    };

    surface.Begin();
    jalium_render_target_clear(target, 0, 0, 0, 1);
    surface.End();
    const int64_t before = textureBytes();
    const int64_t viewportBytes = int64_t{surface.width} * surface.height * 4;

    std::array<void*, 20> layers{};
    surface.Begin();
    for (size_t i = 0; i < layers.size(); ++i) {
        const float y = 32 + 16 * static_cast<float>(i);
        layers[i] = jalium_render_target_realize_layer_begin(target, nullptr, 32, y, 256, 12);
        Check(layers[i] != nullptr, "Create compact retained layer");
        jalium_draw_fill_rectangle(target, 32, y, 256, 12, red.get());
        if (i == 0) {
            void* nested = jalium_render_target_realize_layer_begin(target, nullptr, 64, y + 2, 12, 8);
            Check(nested != nullptr, "Create nested compact retained layer");
            jalium_draw_fill_rectangle(target, 64, y + 2, 12, 8, green.get());
            jalium_render_target_realize_layer_end(target, nested);
            jalium_render_target_composite_layer(target, nested, 64, y + 2, 12, 8, 1);
            jalium_render_target_destroy_retained_layer(target, nested);
        }
        jalium_render_target_realize_layer_end(target, layers[i]);
    }
    surface.End();
    const int64_t captured = textureBytes();
    Check(captured - before < 10 * viewportBytes, "Small retained layers used viewport-sized storage");
    Check(jalium_render_target_reclaim_idle_resources(target) == JALIUM_OK,
        "Reclaim the shared capture textures at idle");
    Check(captured - textureBytes() >= 2 * viewportBytes,
        "Idle reclaim left nested capture textures allocated");

    surface.Begin();
    jalium_render_target_clear(target, 0, 0, 0, 1);
    for (size_t i = 0; i < layers.size(); ++i) {
        const float y = 40 + 16 * static_cast<float>(i);
        jalium_render_target_composite_layer(target, layers[i], 16, y, 256, 12, 1);
    }
    const auto pixels = surface.End();
    const auto sample = [&](int x, int y) { return pixels.data() + (y * surface.width + x) * 4; };
    Check(sample(20, 44)[2] > 250 && sample(52, 44)[1] > 250,
        "Nested capture lost outer or inner pixels after idle reclaim");
    Check(sample(20, 44 + 16 * 19)[2] > 250 && sample(20, 54)[2] == 0,
        "A reused capture texture changed the bounds or contents of an earlier layer");
    for (void* layer : layers)
        jalium_render_target_destroy_retained_layer(target, layer);
}

static void TestVelloSubScenes(float scale, uint32_t msaa)
{
    Surface surface(320, 160, scale, msaa);
    auto* target = surface.target.get();
    Check(jalium_render_target_set_engine(target, JALIUM_ENGINE_VELLO) == JALIUM_OK,
        "Vello sub-scenes require the built Vello Metal library");
    auto red = Solid(surface, 1, 0, 0);
    auto green = Solid(surface, 0, 1, 0);
    auto blue = Solid(surface, 0, 0, 1);
    auto fillPathRect = [&](float x, float y, float width, float height, const Brush& brush) {
        const float path[] = {0, x + width, y, 0, x + width, y + height, 0, x, y + height, 5};
        jalium_fill_path(target, x, y, path, static_cast<uint32_t>(std::size(path)), brush.get(), 0, -1);
    };

    for (float right : {60.0f, 43.0f, 60.0f, 47.0f}) {
        jalium_render_target_set_full_invalidation(target);
        surface.Begin();
        jalium_render_target_clear(target, 0, 0, 0, 1);
        fillPathRect(82, 8, 212, 136, red);
        // Flush the large red sub-scene on the right. The smaller sub-scene
        // on the left reuses its scratch texture at a different origin.
        jalium_draw_fill_rectangle(target, 164, 44, 10, 10, blue.get());
        fillPathRect(20, 20, 10, 14, green);
        fillPathRect(right, 20, 8, 14, green);
        jalium_draw_fill_rectangle(target, 2, 2, 5, 5, red.get());
        fillPathRect(26, 20, 9, 14, blue);
        auto pixels = surface.End();

        auto expect = [&](int x, int y, std::array<uint8_t, 4> expected, const char* message) {
            const auto* pixel = pixels.data() +
                (static_cast<int>(y * scale) * surface.width + static_cast<int>(x * scale)) * 4;
            for (size_t i = 0; i < expected.size(); ++i)
                Check(std::abs(int(pixel[i]) - int(expected[i])) <= 1, message);
        };
        expect(4, 4, {0, 0, 255, 255}, "Immediate draw between Vello sub-scenes is missing");
        expect(22, 26, {0, 255, 0, 255}, "First path lost its arguments or origin");
        expect(28, 26, {255, 0, 0, 255}, "Overlapping Vello sub-scenes painted out of order");
        expect(38, 26, {0, 0, 0, 255}, "Reused Vello scratch leaked into an empty tile");
        expect(static_cast<int>(right) + 4, 26, {0, 255, 0, 255}, "Second path lost its arguments or origin");
        expect(74, 50, {0, 0, 0, 255}, "Vello sub-scene exceeded its logical region");
        expect(90, 50, {0, 0, 255, 255}, "Later sub-scenes disturbed the earlier composite");
        expect(168, 48, {255, 0, 0, 255}, "Large Vello sub-scene painted over an immediate draw");
    }
}

static void TestRetainedViewport(float scale, uint32_t msaa, JaliumRenderingEngine engine)
{
    Surface surface(320, 160, scale, msaa);
    auto* target = surface.target.get();
    Check(jalium_render_target_set_engine(target, engine) == JALIUM_OK, "Retained viewport engine");
    auto background = Solid(surface, .12f, .16f, .2f);
    auto ink = Solid(surface, .85f, .9f, 1);
    auto accent = Solid(surface, .3f, .6f, .9f);
    std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
        jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(u"PingFang SC"),
            12, 400, 0), jalium_text_format_destroy);
    Check(font != nullptr, "Retained viewport font");
    constexpr char16_t text[] = u"\u52a0\u5feb\u5e94\u7528\u542f\u52a8\u3002RID \u4e0e NativeAOT \u4e92\u65a5\u3002";
    constexpr float width = 240, height = 64, finalX = 40, finalY = 40;
    auto paint = [&](float x, float y) {
        jalium_draw_fill_rectangle(target, x, y, width, height, background.get());
        jalium_draw_fill_rectangle(target, x + 8, y + 8, 24, 40, accent.get());
        jalium_draw_text(target, reinterpret_cast<const wchar_t*>(text), std::size(text) - 1,
            font.get(), x + 40, y + 20, width - 48, 30, ink.get());
        jalium_draw_fill_rectangle(target, x + 4, y + height - 4, width - 8, 2, accent.get());
    };
    auto capture = [&](void* layer, float x, float y) {
        void* realized = jalium_render_target_realize_layer_begin(target, layer, x, y, width, height);
        // Match Visual's normal-render fallback when a layer cannot be captured.
        paint(x, y);
        if (realized) jalium_render_target_realize_layer_end(target, realized);
        return realized;
    };
    surface.Begin();
    jalium_render_target_clear(target, 0, 0, 0, 1);
    void* reference = capture(nullptr, finalX, finalY);
    Check(reference != nullptr, "Fully visible retained layer");
    jalium_render_target_composite_layer(target, reference, finalX, finalY, width, height, .5f);
    surface.End();
    surface.Begin();
    jalium_render_target_clear(target, 0, 0, 0, 1);
    jalium_render_target_composite_layer(target, reference, finalX, finalY, width, height, .5f);
    auto expected = surface.End();

    for (auto origin : {std::array<float, 2>{40, 132}, {-12, 40}, {40, -16}, {100, 40},
        {-12, -16}, {100, 132}, {40, -80}, {40, 180}}) {
        surface.Begin();
        jalium_render_target_clear(target, 0, 0, 0, 1);
        void* layer = capture(nullptr, origin[0], origin[1]);
        surface.End();
        surface.Begin();
        jalium_render_target_clear(target, 0, 0, 0, 1);
        if (!layer) layer = capture(nullptr, finalX, finalY);
        Check(layer != nullptr, "Layer must recover after scrolling into the viewport");
        // Capture draws into the layer; Clear must still address the parent target.
        jalium_render_target_clear(target, 0, 0, 0, 1);
        jalium_render_target_composite_layer(target, layer, finalX, finalY, width, height, .5f);
        auto actual = surface.End();
        int different = 0, maximum = 0;
        for (size_t i = 0; i < actual.size(); ++i) {
            int delta = std::abs(int(actual[i]) - expected[i]);
            if (delta > 2) ++different;
            maximum = std::max(maximum, delta);
        }
        jalium_render_target_destroy_retained_layer(target, layer);
        if (different)
            std::fprintf(stderr, "retained viewport engine=%d scale=%g msaa=%u origin=(%g,%g) different=%d max=%d\n",
                engine, scale, msaa, origin[0], origin[1], different, maximum);
        if (different || (engine == JALIUM_ENGINE_IMPELLER && scale == 1 && msaa == 1 && origin[1] == 132)) {
            if (const char* output = std::getenv("JALIUM_RETAINED_EVIDENCE_DIR")) {
                NSString* root = [NSString stringWithUTF8String:output];
                [EncodePng(actual.data(), surface.width, surface.height)
                    writeToFile:[root stringByAppendingPathComponent:@"retained-viewport-actual.png"] atomically:YES];
                [EncodePng(expected.data(), surface.width, surface.height)
                    writeToFile:[root stringByAppendingPathComponent:@"retained-viewport-expected.png"] atomically:YES];
            }
        }
        Check(different == 0, "Scrolling a retained layer into view lost or stretched content");
    }
    jalium_render_target_destroy_retained_layer(target, reference);
}

static int hideCalls = 0, unhideCalls = 0;
static void CountHide(id, SEL) { ++hideCalls; }
static void CountUnhide(id, SEL) { ++unhideCalls; }
static NSWindow* cursorWindow;
static NSView* cursorView;
static NSCursor* appliedCursor;
static bool cursorVisible = false, cursorInside = true;
static IMP cursorOriginalVisible;
static void CountCursorSet(id cursor, SEL) { appliedCursor = cursor; }
static void CountCursorClear(id, SEL, BOOL) {}
static NSCursor* AppliedCursor(id, SEL) { return appliedCursor; }
static BOOL CursorAppActive(id, SEL) { return YES; }
static BOOL CursorWindowVisible(id window, SEL selector)
{
    return window == cursorWindow ? cursorVisible :
        reinterpret_cast<BOOL(*)(id, SEL)>(cursorOriginalVisible)(window, selector);
}
static NSPoint CursorMouseLocation(id, SEL)
{
    NSPoint local = NSMakePoint(cursorInside ? NSMidX(cursorView.bounds) : NSMaxX(cursorView.bounds) + 100,
        NSMidY(cursorView.bounds));
    return [cursorWindow convertPointToScreen:[cursorView convertPoint:local toView:nil]];
}
static NSInteger CursorHitWindow(id, SEL, NSPoint, NSInteger)
{
    return cursorInside ? cursorWindow.windowNumber : 0;
}

static void TestCursor()
{
    Check(jalium_platform_init() == JALIUM_OK, "AppKit initialization failed");
    JaliumWindowParams params{};
    params.title = reinterpret_cast<const JaliumUtf16Char*>(u"Cursor regression");
    params.x = params.y = JALIUM_DEFAULT_POS;
    params.width = 320; params.height = 200;
    params.style = JALIUM_WINDOW_STYLE_BORDERLESS;
    // Keep the native window hidden and control ownership metadata only inside
    // this process. Record all cursor calls without changing the system cursor.
    struct CursorMethods {
        Method hide = class_getClassMethod(NSCursor.class, @selector(hide));
        Method unhide = class_getClassMethod(NSCursor.class, @selector(unhide));
        Method set = class_getInstanceMethod(NSCursor.class, @selector(set));
        Method current = class_getClassMethod(NSCursor.class, @selector(currentCursor));
        Method clear = class_getClassMethod(NSCursor.class, @selector(setHiddenUntilMouseMoves:));
        Method active = class_getInstanceMethod(NSApplication.class, @selector(isActive));
        Method visible = class_getInstanceMethod(NSWindow.class, @selector(isVisible));
        Method mouse = class_getClassMethod(NSEvent.class, @selector(mouseLocation));
        Method hit = class_getClassMethod(NSWindow.class, @selector(windowNumberAtPoint:belowWindowWithWindowNumber:));
        IMP originalHide = method_setImplementation(hide, reinterpret_cast<IMP>(CountHide));
        IMP originalUnhide = method_setImplementation(unhide, reinterpret_cast<IMP>(CountUnhide));
        IMP originalSet = method_setImplementation(set, reinterpret_cast<IMP>(CountCursorSet));
        IMP originalCurrent = method_setImplementation(current, reinterpret_cast<IMP>(AppliedCursor));
        IMP originalClear = method_setImplementation(clear, reinterpret_cast<IMP>(CountCursorClear));
        IMP originalActive = method_setImplementation(active, reinterpret_cast<IMP>(CursorAppActive));
        IMP originalVisible = method_setImplementation(visible, reinterpret_cast<IMP>(CursorWindowVisible));
        IMP originalMouse = method_setImplementation(mouse, reinterpret_cast<IMP>(CursorMouseLocation));
        IMP originalHit = method_setImplementation(hit, reinterpret_cast<IMP>(CursorHitWindow));
        CursorMethods() { cursorOriginalVisible = originalVisible; }
        ~CursorMethods() {
            method_setImplementation(hide, originalHide);
            method_setImplementation(unhide, originalUnhide);
            method_setImplementation(set, originalSet);
            method_setImplementation(current, originalCurrent);
            method_setImplementation(clear, originalClear);
            method_setImplementation(active, originalActive);
            method_setImplementation(visible, originalVisible);
            method_setImplementation(mouse, originalMouse);
            method_setImplementation(hit, originalHit);
            cursorWindow = nil; cursorView = nil; appliedCursor = nil;
        }
    } methods;
    std::unique_ptr<JaliumPlatformWindow, decltype(&jalium_window_destroy)> window(
        jalium_window_create(&params), jalium_window_destroy);
    Check(window != nullptr, "Cursor test window creation failed");
    cursorView = (__bridge NSView*)(void*)jalium_window_get_native_handle(window.get());
    cursorWindow = cursorView.window;
    cursorVisible = false; cursorInside = true; appliedCursor = NSCursor.arrowCursor;
    Check(!reinterpret_cast<BOOL(*)(id, SEL)>(cursorOriginalVisible)(cursorWindow, @selector(isVisible)),
        "Cursor fixture unexpectedly showed a native window");
    hideCalls = unhideCalls = 0;
    for (int i = 0; i < 5; ++i) jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HIDDEN);
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HAND);
    Check(hideCalls == 0 && unhideCalls == 0 && appliedCursor == NSCursor.arrowCursor,
        "Hidden window changed the cursor before gaining pointer ownership");
    cursorVisible = true;
    for (int i = 0; i < 5; ++i) jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HIDDEN);
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_ARROW);
    Check(hideCalls == 1 && unhideCalls == 1, "Repeated hidden cursor requests leaked AppKit hide counts");
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HAND);
    Check(NSCursor.currentCursor == NSCursor.pointingHandCursor, "Hand cursor was not applied");
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_IBEAM);
    Check(NSCursor.currentCursor == NSCursor.IBeamCursor, "Text cursor was not applied");
    NSView* view = (__bridge NSView*)(void*)jalium_window_get_native_handle(window.get());
    NSEvent* event = [NSEvent otherEventWithType:NSEventTypeApplicationDefined
        location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:view.window.windowNumber
        context:nil subtype:0 data1:0 data2:0];
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HIDDEN);
    cursorInside = false;
    [view mouseExited:event];
    Check(hideCalls == unhideCalls, "Leaving a window kept its cursor hidden");
    cursorInside = true;
    jalium_window_set_cursor(window.get(), JALIUM_CURSOR_HIDDEN);
    window.reset();
    Check(hideCalls == unhideCalls, "Destroying a window kept its cursor hidden");
    Check(hideCalls == 3 && unhideCalls == 3, "Cursor ownership scenarios did not balance each hide exactly once");
    jalium_platform_shutdown();
}

static void TestRoundedTextLineHeight(float scale, uint32_t msaa)
{
    Surface surface(320, 64, scale, msaa);
    auto ink = Solid(surface, 0, 0, 0);
    const char16_t* text = u"编辑内容🙂 + text";
    for (const char16_t* family : {u"PingFang SC", u"Helvetica"})
    for (float size : {16.0f, 18.0f, 20.0f}) {
        std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
            jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(family),
                size, 400, 0), jalium_text_format_destroy);
        Check(font != nullptr, "Rounded line text format creation failed");
        JaliumTextMetrics metrics{};
        Check(jalium_text_format_get_font_metrics(font.get(), &metrics) == JALIUM_OK,
            "Rounded line font metrics unavailable");
        jalium_text_format_set_word_wrapping(font.get(), 1);
        const float lineHeight = std::round(metrics.lineHeight);
        auto paint = [&](float layoutHeight) {
            surface.Begin();
            jalium_render_target_clear(surface.target.get(), 1, 1, 1, 1);
            jalium_push_clip(surface.target.get(), 4, 4, 300, lineHeight);
            jalium_draw_text(surface.target.get(), reinterpret_cast<const wchar_t*>(text),
                static_cast<uint32_t>(std::char_traits<char16_t>::length(text)), font.get(),
                4, 4, 10000, layoutHeight, ink.get());
            jalium_pop_clip(surface.target.get());
            return surface.End();
        };
        const auto pixels = paint(lineHeight);
        const auto reference = paint(std::ceil(metrics.lineHeight));
        size_t visible = 0;
        for (size_t offset = 0; offset < pixels.size(); offset += 4)
            visible += std::min({pixels[offset], pixels[offset + 1], pixels[offset + 2]}) < 200;
        if (visible < 32) {
            std::fprintf(stderr, "Rounded text size=%g natural_height=%g frame_height=%g ink_pixels=%zu\n",
                size, metrics.lineHeight, lineHeight, visible);
            throw std::runtime_error("Rounding the measured editor line height removed all text");
        }
        for (size_t offset = 0; offset < pixels.size(); ++offset)
            Check(std::abs(int(pixels[offset]) - reference[offset]) <= 1,
                "Fitting a rounded editor line shifted its baseline or escaped its clip");
    }
}

static void TestPlainTextBrushAlpha(float scale, uint32_t msaa)
{
    Surface surface(320, 64, scale, msaa);
    std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
        jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(u"Helvetica"),
            32, 400, 0), jalium_text_format_destroy);
    Check(font != nullptr, "Text alpha font creation failed");
    for (const char16_t* text : {u"MMMM", u"中文 Miii", u"🙂", u"中文🙂 Miii e\u0301"}) {
        auto paint = [&](float alpha) {
            auto ink = Solid(surface, 0.12f, 0.35f, 0.73f, alpha);
            surface.Begin();
            jalium_render_target_clear(surface.target.get(), 0, 0, 0, 0);
            jalium_draw_text(surface.target.get(), reinterpret_cast<const wchar_t*>(text),
                static_cast<uint32_t>(std::char_traits<char16_t>::length(text)),
                font.get(), 4.25f, 4.5f, 304, 56, ink.get());
            return surface.End();
        };
        const auto opaque = paint(1);
        size_t visible = 0;
        for (size_t offset = 3; offset < opaque.size(); offset += 4) visible += opaque[offset] > 32;
        Check(visible > 32, "Text alpha reference contains no visible glyphs");
        for (float alpha : {0.5f, 0.25f, 0.0f, 0.5f}) {
            const auto pixels = paint(alpha);
            int maxDifference = 0;
            for (size_t offset = 0; offset < pixels.size(); ++offset)
                maxDifference = std::max(maxDifference,
                    std::abs(int(pixels[offset]) - int(std::lround(opaque[offset] * alpha))));
            std::fprintf(stderr, "TEXT_ALPHA scale=%g msaa=%u units=%zu alpha=%g max_difference=%d\n",
                scale, msaa, std::char_traits<char16_t>::length(text), alpha, maxDifference);
            Check(maxDifference <= 2, "Plain text brush alpha differs from its opaque premultiplied glyph pixels");
        }
    }
}

static void Benchmark()
{
    Surface surface(800, 500, 2, 4);
    auto background = Solid(surface, 0.15f, 0.15f, 0.15f);
    auto ink = Solid(surface, 0.9f, 0.9f, 0.9f);
    std::unique_ptr<JaliumTextFormat, decltype(&jalium_text_format_destroy)> font(
        jalium_text_format_create(surface.context.get(), reinterpret_cast<const wchar_t*>(u"Helvetica"),
            14, 400, 0), jalium_text_format_destroy);
    constexpr int frames = 24;
    auto paint = [&](int frame, bool readback) {
        if (frame) jalium_render_target_add_dirty_rect(surface.target.get(), 0, 0, 800 - frame, 500);
        surface.Begin(readback);
        jalium_render_target_clear(surface.target.get(), 0.15f, 0.15f, 0.15f, 1);
        for (int row = 0; row < 24; ++row) {
            jalium_push_clip(surface.target.get(), 0, row * 20, 790, 20);
            jalium_draw_fill_rectangle(surface.target.get(), 0, row * 20, 790, 20, background.get());
            jalium_draw_text(surface.target.get(), reinterpret_cast<const wchar_t*>(u"Cacheable Gallery label"),
                23, font.get(), 8, row * 20, 780, 20, ink.get());
            jalium_pop_clip(surface.target.get());
        }
        if (readback) surface.End();
        else Check(jalium_render_target_end_draw(surface.target.get()) == JALIUM_OK, "Benchmark EndDraw failed");
    };
    paint(0, true);
    auto start = std::chrono::steady_clock::now();
    for (int frame = 1; frame <= frames; ++frame) paint(frame, frame == frames);
    double elapsed = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
    JaliumGpuStats stats{};
    jalium_render_target_query_gpu_stats(surface.target.get(), &stats);
    JaliumGpuTimingStats timing{};
    jalium_render_target_query_gpu_timing(surface.target.get(), &timing);
    std::printf("Retina 4x MSAA: frames=%d elapsed_ms=%.3f ms_per_frame=%.3f last_gpu_ms=%.3f text_entries=%d text_bytes=%lld\n",
        frames, elapsed, elapsed / frames, timing.totalGpuNs / 1e6, stats.glyphSlotsUsed,
        static_cast<long long>(stats.glyphBytes));
}

int main(int argc, char** argv)
{
    @autoreleasepool {
        [NSApplication sharedApplication];
        if (argc > 1 && std::strcmp(argv[1], "--cursor") == 0) {
            try { TestCursor(); std::printf("PASS AppKit cursor balance\n"); return 0; }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        jalium_metal_init();
        if (argc > 1 && std::strcmp(argv[1], "--text-line-height") == 0) {
            try {
                for (float scale : {1.0f, 2.0f}) for (uint32_t msaa : {1u, 4u})
                    TestRoundedTextLineHeight(scale, msaa);
                std::printf("PASS rounded editor text line heights at 1x/2x and 1x/4x MSAA\n");
                return 0;
            }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        if (argc > 1 && std::strcmp(argv[1], "--text-alpha") == 0) {
            try {
                for (float scale : {1.0f, 2.0f}) for (uint32_t msaa : {1u, 4u})
                    TestPlainTextBrushAlpha(scale, msaa);
                std::printf("PASS plain text brush alpha at 1x/2x and 1x/4x MSAA\n");
                return 0;
            }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        if (argc > 1 && std::strcmp(argv[1], "--benchmark") == 0) {
            try { Benchmark(); return 0; }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        if (argc > 1 && std::strcmp(argv[1], "--vello-sub-scenes") == 0) {
            try {
                for (float scale : {1.0f, 2.0f}) for (uint32_t msaa : {1u, 4u})
                    TestVelloSubScenes(scale, msaa);
                std::puts("PASS Vello sub-scene output reuse at 1x/2x DPI and 1x/4x MSAA");
                return 0;
            }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        if (argc > 1 && std::strcmp(argv[1], "--retained-viewport") == 0) {
            try {
                for (auto engine : {JALIUM_ENGINE_IMPELLER, JALIUM_ENGINE_VELLO})
                    for (float scale : {1.0f, 1.25f, 1.5f, 2.0f}) for (uint32_t msaa : {1u, 4u})
                        TestRetainedViewport(scale, msaa, engine);
                std::puts("PASS retained viewport scrolling: both engines, 1x/1.25x/1.5x/2x DPI, 1x/4x MSAA");
                return 0;
            }
            catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 1; }
        }
        int failures = 0;
        auto run = [&](const char* name, auto test) {
            // Keep the last entered case even if the GPU stalls and CTest
            // terminates this process before stdout's buffer is flushed.
            std::fprintf(stderr, "RUN %s\n", name);
            try { test(); std::printf("PASS %s\n", name); }
            catch (const std::exception& error) { ++failures; std::fprintf(stderr, "FAIL %s: %s\n", name, error.what()); }
            std::fflush(stdout);
        };
        run("asynchronous presentation ordering", TestAsyncPresentGate);
        run("drawable timeout retains the final scene", TestDrawableTimeoutRetainsFinalScene);
        run("drawable rejection retains the selected scene", TestRejectedDrawableRetainsSelectedScene);
        run("drawable acquisition overlaps scene encoding", TestDrawablePrefetch);
        run("drawable pixel copy and resize filtering", TestPresentationCopy);
        for (float scale : {1.0f, 2.0f}) for (uint32_t msaa : {1u, 4u}) {
            std::fprintf(stderr, "METAL_REGRESSION_CONTEXT scale=%g msaa=%u\n", scale, msaa);
            run("bitmap orientation/alpha", [&] { TestBitmap(scale, msaa); });
            run("hollow maximize/restore glyphs", [&] { TestCaptionGlyphs(scale, msaa); });
            run("compound fill rules/winding/islands", [&] { TestCompoundPathWinding(scale, msaa); });
            run("backdrop pass ordering", [&] { TestBackdropPassOrder(scale, msaa); });
            run("dirty redraw/text cache", [&] { TestDirtyRendering(scale, msaa); });
            run("ordinary text brush alpha", [&] { TestPlainTextBrushAlpha(scale, msaa); });
            run("rounded editor text line heights", [&] { TestRoundedTextLineHeight(scale, msaa); });
            run("changing fractional damage", [&] { TestChangingDamage(scale, msaa); });
            run("rounded/excluded/deep/empty clips", [&] { TestClipChanges(scale, msaa); });
            run("gradient bindings across encoder changes", [&] { TestGradientBindings(scale, msaa); });
            run("draw and clip transforms after stack and DPI changes", [&] { TestTransformChanges(scale, msaa); });
            run("path clip rebinding", [&] { TestPathClipBinding(scale, msaa); });
            run("retained layer damage", [&] { TestRetainedDamage(scale, msaa); });
        }
        run("compact retained layer storage and nested capture", TestCompactRetainedLayers);
        run("single-sample color pass, promotion and partial redraw", TestSingleSampleColorPass);
        run("partial clear retires overwritten color samples", TestDirtyClearRetiresColorSamples);
        run("AppKit cursor balance", TestCursor);
        run("default async present allows scene updates, readback, resize, and close", TestPendingDrawableDoesNotBlockScene);
        return failures ? 1 : 0;
    }
}
