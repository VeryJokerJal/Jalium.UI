#import <AppKit/AppKit.h>
#import <Metal/Metal.h>
#import <QuartzCore/QuartzCore.h>
#import <objc/runtime.h>
#include <algorithm>
#include <array>
#include <cstdio>
#include <cstdint>
#include <mutex>

// Instrument only this test process and the window's own CAMetalLayer. The
// renderer and its public ABI stay unchanged. Buffering avoids per-frame I/O.
namespace {
constexpr size_t SampleCapacity = 65536;
std::mutex probeMutex;
std::array<double, SampleCapacity> presentedTimes;
size_t sampleCount = 0;
uint64_t acquired = 0;
uint64_t unavailable = 0;
uint64_t droppedSamples = 0;
uint64_t pendingCallbacks = 0;
uint64_t phaseDroppedAtStart = 0;
uint64_t epoch = 0;
double phaseStart = 0.0;
double phaseEnd = 0.0;
bool collecting = false;
bool installed = false;
CAMetalLayer* targetLayer = nil;
Method nextDrawableMethod = nullptr;
IMP originalNextDrawable = nullptr;

id<CAMetalDrawable> ProbeNextDrawable(id receiver, SEL selector)
{
    auto original = reinterpret_cast<id<CAMetalDrawable> (*)(id, SEL)>(originalNextDrawable);
    id<CAMetalDrawable> drawable = original(receiver, selector);
    uint64_t capturedEpoch;
    {
        std::lock_guard<std::mutex> lock(probeMutex);
        if (!installed || receiver != targetLayer)
            return drawable;
        capturedEpoch = epoch;
        if (!drawable) {
            if (collecting) ++unavailable;
            return drawable;
        }
        if (collecting) ++acquired;
        ++pendingCallbacks;
    }

    [drawable addPresentedHandler:^(id<MTLDrawable> presented) {
        std::lock_guard<std::mutex> lock(probeMutex);
        if (capturedEpoch != epoch) return;
        if (pendingCallbacks) --pendingCallbacks;
        const double time = presented.presentedTime;
        if (!installed || !(time > 0.0)) return;
        if (sampleCount < presentedTimes.size())
            presentedTimes[sampleCount++] = time;
        else
            ++droppedSamples;
    }];
    return drawable;
}
}

extern "C" int jalium_frame_probe_install(uintptr_t viewHandle)
{
    if (!viewHandle || !NSThread.isMainThread) return 0;
    id object = (__bridge id)(void*)viewHandle;
    if (![object isKindOfClass:[NSView class]]) return 0;
    NSView* view = (NSView*)object;
    if (![view.layer isKindOfClass:[CAMetalLayer class]]) return 0;

    std::lock_guard<std::mutex> lock(probeMutex);
    if (installed) return targetLayer == view.layer;
    nextDrawableMethod = class_getInstanceMethod([CAMetalLayer class], @selector(nextDrawable));
    if (!nextDrawableMethod) return 0;
    targetLayer = (CAMetalLayer*)view.layer;
    ++epoch;
    sampleCount = 0;
    droppedSamples = pendingCallbacks = 0;
    originalNextDrawable = method_getImplementation(nextDrawableMethod);
    method_setImplementation(nextDrawableMethod, (IMP)ProbeNextDrawable);
    installed = true;
    return 1;
}

extern "C" int jalium_frame_probe_begin()
{
    std::lock_guard<std::mutex> lock(probeMutex);
    if (!installed) return 0;
    // Emit once before each measured window, never on the per-frame path.
    std::printf("JALIUM_FRAME_PACING_VSYNC %d\n", targetLayer.displaySyncEnabled ? 1 : 0);
    std::fflush(stdout);
    phaseStart = CACurrentMediaTime();
    phaseEnd = 0.0;
    phaseDroppedAtStart = droppedSamples;
    acquired = unavailable = 0;
    collecting = true;
    return 1;
}

extern "C" double jalium_frame_probe_close()
{
    std::lock_guard<std::mutex> lock(probeMutex);
    phaseEnd = CACurrentMediaTime();
    collecting = false;
    return std::max(0.0, phaseEnd - phaseStart);
}

extern "C" int jalium_frame_probe_end(double* destination, int capacity,
    uint64_t* drawableAcquisitions, uint64_t* unavailableDrawables, uint64_t* dropped,
    uint64_t* pending)
{
    std::lock_guard<std::mutex> lock(probeMutex);
    size_t copied = 0;
    uint64_t truncated = 0;
    for (size_t index = 0; index < sampleCount; ++index) {
        const double time = presentedTimes[index];
        if (time < phaseStart || time >= phaseEnd) continue;
        if (destination && copied < static_cast<size_t>(std::max(0, capacity)))
            destination[copied++] = time;
        else
            ++truncated;
    }
    if (drawableAcquisitions) *drawableAcquisitions = acquired;
    if (unavailableDrawables) *unavailableDrawables = unavailable;
    if (dropped) *dropped = droppedSamples - phaseDroppedAtStart + truncated;
    if (pending) *pending = pendingCallbacks;
    return static_cast<int>(copied);
}

extern "C" int jalium_frame_probe_restore()
{
    std::lock_guard<std::mutex> lock(probeMutex);
    collecting = false;
    ++epoch;
    if (!installed) return 1;
    if (method_getImplementation(nextDrawableMethod) != (IMP)ProbeNextDrawable) return 0;
    method_setImplementation(nextDrawableMethod, originalNextDrawable);
    installed = false;
    targetLayer = nil;
    // In-flight nextDrawable invocations can still call the saved IMP.
    return 1;
}
