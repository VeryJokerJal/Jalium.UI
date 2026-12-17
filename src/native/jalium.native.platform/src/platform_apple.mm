#include "jalium_platform.h"
#include "jalium_apple_font.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <limits>
#include <mutex>
#include <pthread.h>
#include <string>
#include <vector>
#include <unordered_map>
#include <unordered_set>

#import <TargetConditionals.h>
#import <CoreFoundation/CoreFoundation.h>
#import <QuartzCore/QuartzCore.h>
#if TARGET_OS_OSX
#import <AppKit/AppKit.h>
#import <Carbon/Carbon.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#include "platform_apple_window_startup_geometry.h"
#include "platform_apple_screen_coordinates.h"
#include "platform_apple_pasteboard.h"
#include <IOKit/hidsystem/IOLLEvent.h>
#else
#import <UIKit/UIKit.h>
#endif

struct JaliumDispatcher {
    std::atomic<uint32_t> refs{1};
    std::atomic<bool> alive{true};
    std::atomic<bool> queued{false};
    std::mutex mutex;
    JaliumDispatcherCallback callback = nullptr;
    void* userData = nullptr;
};

struct JaliumTimer {
    dispatch_source_t source = nullptr;
    dispatch_semaphore_t fired = nullptr;
    std::mutex mutex;
    JaliumTimerCallback callback = nullptr;
    void* userData = nullptr;
    std::atomic<bool> alive{true};
    std::atomic<bool> signalPending{false};
    CADisplayLink* displayLink = nil;
    id displayLinkTarget = nil;
};

@class JaliumAppleView;
#if TARGET_OS_OSX
struct AppleGestureState;
struct AppleTabletState;
@class JaliumAppleWindowDelegate;
@class JaliumAppleAccessibilityBridge;
namespace { struct AppleContentFocus; }
struct JaliumAppleDragSource {
    NSWindow* window = nil;
    NSDraggingSession* session = nil;
    bool running = true;
    bool cancelRequested = false;
    uint32_t allowedEffects = JALIUM_DRAG_EFFECT_NONE;
    uint32_t performedEffect = JALIUM_DRAG_EFFECT_NONE;
    uint32_t feedbackEffect = JALIUM_DRAG_EFFECT_NONE;
    JaliumDragFeedbackCallback feedback = nullptr;
    JaliumDragQueryContinueCallback query = nullptr;
    void* userData = nullptr;
};
#endif

struct JaliumPlatformWindow {
#if TARGET_OS_OSX
    NSWindow* window = nil;
    bool creating = false;
    // A prior AppKit observer may complete a newer request before the old
    // SDK setter writes its value. Keep the latest intent until unwind.
    uint64_t titleRequestVersion = 0;
    NSString* requestedTitle = nil;
    uint64_t opacityRequestVersion = 0;
    double requestedOpacity = 1.0;
    uint64_t sizeLimitsRequestVersion = 0;
    int32_t requestedMinWidth = 0, requestedMinHeight = 0;
    int32_t requestedMaxWidth = 0, requestedMaxHeight = 0;
    std::shared_ptr<AppleGestureState> gestures;
    uint64_t gestureDispatchGeneration = 0;
    std::shared_ptr<AppleTabletState> tablets;
    uint64_t tabletDispatchGeneration = 0;
    JaliumAppleWindowDelegate* delegate = nil;
    NSArray* stateCompletionObservers = nil;
    NSVisualEffectView* backdropView = nil;
    NSMenu* systemMenu = nil;
    JaliumEditingCommandQuery editingCommandQuery = nullptr;
    void* editingCommandUserData = nullptr;
    NSRect restoreFrame = NSZeroRect;
    NSSize restoreContentSize = NSZeroSize;
    NSUInteger restoreStyleMask = 0;
    NSRect maximizedFrame = NSZeroRect;
    bool hasRestoreFrame = false;
    bool pendingStartupPlacement = false;
    bool applyingState = false;
    bool applyingWindowState = false;
    bool applyingAppleStyle = false;
    bool pendingAppleStyle = false;
    uint64_t surfaceAppearanceSequence = 0;
    bool appKitZooming = false;
    bool requestedNativeZoom = false;
    bool interactiveResize = false;
    bool nativeClosing = false;
    uint64_t ownerRequestSequence = 0;
    bool applyingOwner = false;
    dispatch_block_t pendingOwnerChange = nil;
    bool fullScreenTransition = false;
    std::shared_ptr<AppleContentFocus> fullScreenContentFocus;
    uint64_t stateRequestSequence = 0;
    uint64_t geometrySequence = 0;
    uint64_t fullScreenRequestSequence = 0;
    bool miniaturizing = false;
    uint64_t miniaturizationSequence = 0;
    uint64_t pendingMiniaturizationRequest = 0;
    uint64_t deminiaturizationSequence = 0;
    uint64_t pendingDeminiaturizationRequest = 0;
    bool pendingDeminiaturizationStart = false;
    bool pendingActivation = false;
    bool pendingMainSelection = false;
    uint64_t selectionGeneration = 0;
    bool showInTaskbar = true;
    bool extendedTitleBar = false;
    double titleBarContentHeight = 31.0;
    bool aligningTitleBarButtons = false;
    bool dragTargetActive = false;
    uint64_t dragTargetGeneration = 0;
    uint64_t dragTargetNativeSequence = 0;
    NSPasteboard* dragTargetPasteboard = nil;
    id dragTargetSource = nil;
    std::shared_ptr<JaliumAppleDragSource> dragSource;
    NSHashTable<NSDraggingSession*>* retiredDragSources = nil;
    JaliumWindowState requestedState = JALIUM_WINDOW_STATE_NORMAL;
    JaliumWindowState beforeMinimize = JALIUM_WINDOW_STATE_NORMAL;
    JaliumWindowState beforeFullScreen = JALIUM_WINDOW_STATE_NORMAL;
#else
    UIWindow* window = nil;
    __weak UIView* sceneRoot = nil;
#endif
    JaliumAppleView* view = nil;
    JaliumEventCallback callback = nullptr;
    void* userData = nullptr;
    int32_t width = 0;
    int32_t height = 0;
    int32_t x = 0;
    int32_t y = 0;
    uint32_t style = 0;
    JaliumWindowState state = JALIUM_WINDOW_STATE_NORMAL;
    bool visible = false;
    bool destroying = false;
    bool deminiaturizing = false;
    bool enabled = true;
    float scale = 1.0f;
    uint64_t dragSession = 0;
    uint32_t dragEffect = JALIUM_DRAG_EFFECT_NONE;
};

namespace {

std::mutex g_windowsMutex;
std::vector<JaliumPlatformWindow*> g_windows;
std::atomic<int32_t> g_exitCode{0};
std::atomic<bool> g_quit{false};
__weak id g_rootView = nil;
#if !TARGET_OS_OSX
struct SceneRoot { std::string id; __weak UIView* view=nil; uint32_t claims=0; };
std::vector<SceneRoot> g_sceneRoots;
#endif

void RetainDispatcher(JaliumDispatcher* dispatcher)
{ dispatcher->refs.fetch_add(1, std::memory_order_relaxed); }
void ReleaseDispatcher(JaliumDispatcher* dispatcher)
{ if (dispatcher->refs.fetch_sub(1, std::memory_order_acq_rel) == 1) delete dispatcher; }

int64_t MonotonicMillis()
{
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

void FireTimer(JaliumTimer* timer)
{
    if(!timer||!timer->alive.load(std::memory_order_acquire))return;
    if(!timer->signalPending.exchange(true,std::memory_order_acq_rel))
        dispatch_semaphore_signal(timer->fired);
    JaliumTimerCallback callback=nullptr;void* data=nullptr;
    {std::scoped_lock lock(timer->mutex);callback=timer->callback;data=timer->userData;}
    if(callback)callback(data);
}

NSString* StringFromUtf16(const JaliumUtf16Char* value)
{
    if (!value) return @"";
    size_t length = 0;
    while (value[length] != 0 && length < (1u << 20)) ++length;
    return [[NSString alloc] initWithCharacters:
        reinterpret_cast<const unichar*>(value) length:length];
}

#if TARGET_OS_OSX
std::atomic<uint64_t> g_nextAppleDragTargetId{1};
NSMutableArray<NSMenu*>* g_trackingMenus;
id g_menuTrackingBeginObserver;
id g_menuTrackingEndObserver;
struct AppleDisplayChangeTarget {
    JaliumPlatformWindow* window;
    NSWindow* __weak nativeWindow;
};
struct AppleDisplayChangeState {
    std::atomic<bool> active{true};
    bool broadcasting = false; // Main thread only.
    std::vector<AppleDisplayChangeTarget> pending; // Main thread only.
};
std::shared_ptr<AppleDisplayChangeState> g_displayChangeState;
id g_displayChangeObserver;

void ObserveNativeMenuTracking()
{
    g_trackingMenus = [NSMutableArray new];
    auto* notifications = NSNotificationCenter.defaultCenter;
    g_menuTrackingBeginObserver = [notifications addObserverForName:NSMenuDidBeginTrackingNotification
        object:nil queue:nil usingBlock:^(NSNotification* notification) {
            if (![notification.object isKindOfClass:NSMenu.class]) return;
            [g_trackingMenus removeObjectIdenticalTo:notification.object];
            [g_trackingMenus addObject:notification.object];
        }];
    g_menuTrackingEndObserver = [notifications addObserverForName:NSMenuDidEndTrackingNotification
        object:nil queue:nil usingBlock:^(NSNotification* notification) {
            [g_trackingMenus removeObjectIdenticalTo:notification.object];
        }];
}

NSUInteger Utf16IndexFromUtf8Offset(NSString* text, int32_t offset)
{
    NSData* bytes = [text dataUsingEncoding:NSUTF8StringEncoding];
    NSUInteger count = std::min<NSUInteger>(std::max(0, offset), bytes.length);
    const auto* data = static_cast<const uint8_t*>(bytes.bytes);
    while (count > 0 && count < bytes.length && (data[count] & 0xc0) == 0x80) --count;
    NSString* prefix = [[NSString alloc] initWithBytes:data length:count encoding:NSUTF8StringEncoding];
    return prefix.length;
}

bool ValidTextRange(NSRange range, NSUInteger length)
{
    return range.location != NSNotFound && range.location <= length &&
        range.length <= length - range.location && range.location <= INT32_MAX && range.length <= INT32_MAX;
}

NSRange NormalizedTextRange(NSString* text, NSRange range)
{
    if (range.length) return [text rangeOfComposedCharacterSequencesForRange:range];
    if (range.location < text.length)
        range.location = [text rangeOfComposedCharacterSequenceAtIndex:range.location].location;
    return range;
}
#endif

void DispatchWindowEvent(JaliumPlatformWindow* window, JaliumPlatformEvent& event)
{
    if (!window || !window->callback) return;
    event.window = window;
    window->callback(&event, window->userData);
}

void DispatchSimple(JaliumPlatformWindow* window, JaliumEventType type)
{
    JaliumPlatformEvent event{};
    event.type = type;
    DispatchWindowEvent(window, event);
}

#if TARGET_OS_OSX
bool IsLiveWindow(JaliumPlatformWindow* window)
{
    std::scoped_lock lock(g_windowsMutex);
    return std::find(g_windows.begin(), g_windows.end(), window) != g_windows.end();
}

bool IsLiveWindow(JaliumPlatformWindow* window, NSWindow* nativeWindow)
{
    // A callback can destroy its window and immediately allocate another at
    // the same address. Retain the original AppKit object across the callback
    // and require both registration and native identity before continuing.
    return IsLiveWindow(window) && window->window == nativeWindow;
}

// Keep native close observations local to one factory call, including SDK
// notifications emitted before its delegate can be attached.
struct AppleWindowCreationScope {
    inline static thread_local AppleWindowCreationScope* current = nullptr;
    AppleWindowCreationScope* parent = current;
    __unsafe_unretained NSWindow* preparingWindow = nil;
    bool deferredClose = false;
    NSHashTable<NSWindow*>* closedWindows = [[NSHashTable alloc] initWithOptions:
        NSPointerFunctionsStrongMemory | NSPointerFunctionsObjectPointerPersonality capacity:0];
    id closeObserver = nil;
    AppleWindowCreationScope()
    {
        current = this;
        NSHashTable<NSWindow*>* closed = closedWindows;
        closeObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowWillCloseNotification
            object:nil queue:nil usingBlock:^(NSNotification* note) {
                if (NSThread.isMainThread && [note.object isKindOfClass:NSWindow.class]) [closed addObject:note.object];
            }];
    }
    static bool DeferClose(NSWindow* window)
    {
        for (auto* scope = current; scope; scope = scope->parent) {
            if (scope->preparingWindow == window) { scope->deferredClose = true; return true; }
        }
        return false;
    }
    bool Closed(NSWindow* window) { return window && [closedWindows containsObject:window]; }
    void Stop()
    {
        id observer = closeObserver; closeObserver = nil;
        if (observer) [NSNotificationCenter.defaultCenter removeObserver:observer];
        [closedWindows removeAllObjects];
    }
    ~AppleWindowCreationScope() { Stop(); current = parent; }
};

std::vector<AppleDisplayChangeTarget> CaptureAppleDisplayChangeTargets()
{
    // The notification may arrive off the main thread. Capture registration
    // and native identity together before later windows can enter its scope.
    // Weak native identities do not extend an AppKit object's lifetime on the
    // posting thread; each actual callback retains its native target on main.
    std::scoped_lock lock(g_windowsMutex);
    std::vector<AppleDisplayChangeTarget> targets;
    targets.reserve(g_windows.size());
    for (auto* window : g_windows)
        targets.push_back({window, window->window});
    return targets;
}

void BroadcastAppleDisplayChange(std::shared_ptr<AppleDisplayChangeState> state,
    std::vector<AppleDisplayChangeTarget> targets);

void QueueAppleDisplayChange(std::shared_ptr<AppleDisplayChangeState> state,
    std::vector<AppleDisplayChangeTarget> targets)
{
    // A host can pump AppKit from within a main-dispatch-queue callback.
    // Another block on that same serial queue cannot run until it returns.
    CFRunLoopPerformBlock(CFRunLoopGetMain(), kCFRunLoopCommonModes, ^{
        BroadcastAppleDisplayChange(state, targets);
    });
    CFRunLoopWakeUp(CFRunLoopGetMain());
}

void BroadcastAppleDisplayChange(std::shared_ptr<AppleDisplayChangeState> state,
    std::vector<AppleDisplayChangeTarget> targets)
{
    if (!state->active.load(std::memory_order_acquire)) return;
    if (!NSThread.isMainThread) {
        QueueAppleDisplayChange(state, std::move(targets));
        return;
    }
    if (state->broadcasting) {
        for (const auto& target : targets) {
            NSWindow* nativeWindow = target.nativeWindow;
            if (!nativeWindow) continue;
            const bool known = std::any_of(state->pending.begin(), state->pending.end(),
                [&](const auto& pending) {
                    return pending.window == target.window && pending.nativeWindow == nativeWindow;
                });
            if (!known) state->pending.push_back(target);
        }
        return;
    }
    state->broadcasting = true;
    // A notification callback may destroy itself or another window, create a
    // replacement at the same address, or shut down/reinitialize the platform.
    // Never hold the registry lock across application callbacks.
    for (const auto& target : targets) {
        if (!state->active.load(std::memory_order_acquire)) break;
        NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = target.nativeWindow;
        if (nativeWindow && IsLiveWindow(target.window, nativeWindow) && !target.window->destroying)
            DispatchSimple(target.window, JALIUM_EVENT_MONITORS_CHANGED);
    }
    state->broadcasting = false;
    if (!state->pending.empty() && state->active.load(std::memory_order_acquire)) {
        auto pending = std::move(state->pending);
        state->pending.clear();
        QueueAppleDisplayChange(state, std::move(pending));
    }
}

void ObserveAppleDisplayChanges()
{
    auto state = std::make_shared<AppleDisplayChangeState>();
    g_displayChangeState = state;
    g_displayChangeObserver = [NSNotificationCenter.defaultCenter
        addObserverForName:NSApplicationDidChangeScreenParametersNotification
        object:NSApp queue:nil usingBlock:^(NSNotification*) {
            BroadcastAppleDisplayChange(state, CaptureAppleDisplayChangeTargets());
        }];
}

CGFloat DesktopTop()
{
    return NSMaxY(NSScreen.screens.firstObject.frame);
}

NSPoint FrameworkScreenPoint(NSPoint point, NSScreen* screen)
{
    screen = screen ?: NSScreen.screens.firstObject;
    NSRect frame = screen.frame;
    double primaryScale = NSScreen.screens.firstObject.backingScaleFactor ?: 1.0;
    double scale = screen.backingScaleFactor ?: 1.0;
    using jalium::platform::apple::ScreenCoordinate;
    return NSMakePoint(ScreenCoordinate(point.x, NSMinX(frame), primaryScale, scale),
        ScreenCoordinate(DesktopTop() - point.y, DesktopTop() - NSMaxY(frame), primaryScale, scale));
}

NSScreen* ScreenForFrameworkPoint(NSPoint point, NSScreen* fallback)
{
    for (NSScreen* screen in NSScreen.screens) {
        NSPoint origin = FrameworkScreenPoint(NSMakePoint(NSMinX(screen.frame), NSMaxY(screen.frame)), screen);
        double scale = screen.backingScaleFactor ?: 1.0;
        NSRect bounds = NSMakeRect(origin.x, origin.y, screen.frame.size.width * scale, screen.frame.size.height * scale);
        if (NSPointInRect(point, bounds)) return screen;
    }
    return fallback ?: NSScreen.screens.firstObject;
}

NSPoint NativeScreenPoint(NSPoint point, NSScreen* screen)
{
    double top = DesktopTop();
    double primaryScale = NSScreen.screens.firstObject.backingScaleFactor ?: 1.0;
    using jalium::platform::apple::ScreenPoint;
    return NSMakePoint(ScreenPoint(point.x, NSMinX(screen.frame), primaryScale, screen.backingScaleFactor),
        top - ScreenPoint(point.y, top - NSMaxY(screen.frame), primaryScale, screen.backingScaleFactor));
}

void PublishWindowState(JaliumPlatformWindow* window, JaliumWindowState state)
{
    if (!window || window->state == state) return;
    window->state = state;
    JaliumPlatformEvent event{};
    event.type = JALIUM_EVENT_STATE_CHANGED;
    event.stateChanged.newState = state;
    DispatchWindowEvent(window, event);
}

bool UpdateWindowGeometry(JaliumPlatformWindow* window)
{
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)window->view;
    // Creation also measures its privately held owner before registration.
    bool registered = IsLiveWindow(window, nativeWindow);
    uint64_t sequence = window->geometrySequence;
    float scale = window->scale;
    auto current = [&] {
        return (!registered || IsLiveWindow(window, nativeWindow)) && !window->destroying &&
            window->window == nativeWindow && (NSView*)window->view == view &&
            window->geometrySequence == sequence;
    };
    struct Snapshot { NSRect frame; NSSize size; NSPoint origin; };
    auto read = [&](Snapshot& snapshot) {
        snapshot.frame = nativeWindow.frame;
        if (!current()) return false;
        snapshot.size = view.bounds.size;
        if (!current()) return false;
        NSScreen* screen = nativeWindow.screen;
        if (!current()) return false;
        snapshot.origin = FrameworkScreenPoint(NSMakePoint(NSMinX(snapshot.frame), NSMaxY(snapshot.frame)), screen);
        return current();
    };
    Snapshot snapshot, next;
    if (!read(snapshot)) return false;
    for (int attempt = 0; attempt < 8; ++attempt) {
        if (!read(next)) return false;
        if (NSEqualRects(snapshot.frame, next.frame) && NSEqualSizes(snapshot.size, next.size) &&
            NSEqualPoints(snapshot.origin, next.origin)) {
            window->width = lround(next.size.width * scale);
            window->height = lround(next.size.height * scale);
            window->x = lround(next.origin.x);
            window->y = lround(next.origin.y);
            return true;
        }
        snapshot = next;
    }
    return false;
}

NSUInteger AppleStyleMask(uint32_t style)
{
    NSUInteger mask = (style & JALIUM_WINDOW_STYLE_BORDERLESS)
        ? NSWindowStyleMaskBorderless : NSWindowStyleMaskTitled;
    if (style & JALIUM_WINDOW_STYLE_CLOSABLE) mask |= NSWindowStyleMaskClosable;
    if (style & JALIUM_WINDOW_STYLE_MINIMIZABLE) mask |= NSWindowStyleMaskMiniaturizable;
    if (style & JALIUM_WINDOW_STYLE_RESIZABLE) mask |= NSWindowStyleMaskResizable;
    return mask;
}

// A prior SDK observer can finish a newer request before the old setter
// writes. Reconcile only when its requested value changed while unwinding.
template<typename Requested, typename Setter, typename Getter, typename Live>
bool ApplyAppleLatestValue(Requested requested, Setter set, Getter get, Live live)
{
    while (live()) {
        auto value = requested();
        set(value);
        if (!live()) return false;
        auto latest = requested();
        if (value == latest) return true;
        auto actual = get();
        if (!live()) return false;
        if (requested() == latest && actual == latest) return true;
    }
    return false;
}

bool ApplyAppleWindowLevel(JaliumPlatformWindow* window)
{
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    auto live = [&] { return (!registered || IsLiveWindow(window, nativeWindow)) &&
        !window->destroying && window->window == nativeWindow; };
    return ApplyAppleLatestValue(
        [&] { return (window->style & JALIUM_WINDOW_STYLE_TOPMOST) ? NSFloatingWindowLevel : NSNormalWindowLevel; },
        [&](NSWindowLevel level) { nativeWindow.level = level; },
        [&] { return nativeWindow.level; }, live);
}

void ApplyAppleSurfaceAppearance(JaliumPlatformWindow* window)
{
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    auto live = [&] { return (!registered || IsLiveWindow(window, nativeWindow)) &&
        !window->destroying && window->window == nativeWindow; };
    while (live()) {
        NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)window->view;
        NSVisualEffectView* __attribute__((objc_precise_lifetime)) backdrop = window->backdropView;
        uint32_t style = window->style;
        uint64_t sequence = ++window->surfaceAppearanceSequence;
        auto current = [&] { return live() && window->surfaceAppearanceSequence == sequence &&
            window->style == style && (NSView*)window->view == view && window->backdropView == backdrop; };
        auto apply = [&] {
            bool explicitTransparency = (style & JALIUM_WINDOW_STYLE_TRANSPARENT) != 0;
            bool hasBackdrop = backdrop != nil;
            bool reduceTransparency = hasBackdrop &&
                NSWorkspace.sharedWorkspace.accessibilityDisplayShouldReduceTransparency;
            if (!current()) return;
            bool transparent = (explicitTransparency || hasBackdrop) && !reduceTransparency;
            nativeWindow.ignoresMouseEvents = (style & JALIUM_WINDOW_STYLE_INPUT_TRANSPARENT) != 0;
            if (!current()) return;
            nativeWindow.opaque = !transparent;
            if (!current()) return;
            NSColor* background = transparent ? NSColor.clearColor : NSColor.windowBackgroundColor;
            if (!current()) return;
            nativeWindow.backgroundColor = background;
            if (!current()) return;
            nativeWindow.hasShadow = hasBackdrop || !explicitTransparency;
            if (!current()) return;
            backdrop.hidden = reduceTransparency;
            if (!current()) return;
            // A renderer may already have installed a layer before this runtime update.
            // With reduced transparency the window paints an opaque system background
            // beneath the alpha-preserving renderer, instead of losing its clear pixels.
            CALayer* layer = view.layer;
            if (!current()) return;
            layer.opaque = !(explicitTransparency || hasBackdrop);
        };
        apply();
        if (!live() || current()) return;
        // Repair the property written after a prior callback completed the
        // newer appearance; keep all window and layer flags consistent.
    }
}

void RefreshWindowMenuItem(JaliumPlatformWindow* window)
{
    if (!window) return;
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    if (!nativeWindow) return;
    // A property observer or Window-menu callback can retire the C++ owner.
    // Destruction still calls this helper to remove its retained native item.
    auto live = [&] { return !registered || IsLiveWindow(window, nativeWindow); };
    auto listed = [&] { return live() && !window->destroying && window->visible && window->showInTaskbar; };
    if (!ApplyAppleLatestValue(
        [&] { return !window->showInTaskbar; },
        [&](bool excluded) { nativeWindow.excludedFromWindowsMenu = excluded; },
        [&] { return bool(nativeWindow.excludedFromWindowsMenu); }, live)) return;
    if (listed()) {
        NSString* title = nativeWindow.title;
        if (!listed()) return;
        // AppKit does not automatically list borderless managed-chrome windows.
        [NSApp addWindowsItem:nativeWindow title:title filename:NO];
        if (!listed()) return;
        title = nativeWindow.title;
        if (!listed()) return;
        [NSApp changeWindowsItem:nativeWindow title:title filename:NO];
        if (!listed()) return;
        [NSApp updateWindowsItem:nativeWindow];
    } else [NSApp removeWindowsItem:nativeWindow];
}

void ApplyAppleWindowParticipation(JaliumPlatformWindow* window)
{
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    auto live = [&] { return (!registered || IsLiveWindow(window, nativeWindow)) &&
        !window->destroying && window->window == nativeWindow; };
    auto requested = [&] {
        // Menu/cycling participation is independent of fullscreen eligibility.
        // Only popup surfaces accompany another window's fullscreen Space.
        NSUInteger behavior = (window->style & JALIUM_WINDOW_STYLE_POPUP)
            ? NSWindowCollectionBehaviorFullScreenAuxiliary : NSWindowCollectionBehaviorFullScreenPrimary;
        if (!window->showInTaskbar)
            behavior |= NSWindowCollectionBehaviorTransient | NSWindowCollectionBehaviorIgnoresCycle;
        return behavior;
    };
    if (!ApplyAppleLatestValue(requested,
        [&](NSUInteger behavior) { nativeWindow.collectionBehavior = behavior; },
        [&] { return NSUInteger(nativeWindow.collectionBehavior); }, live)) return;
    RefreshWindowMenuItem(window);
}

void AlignAppleTitleBarButtons(JaliumPlatformWindow* window)
{
    if (!window || !IsLiveWindow(window) || !window->extendedTitleBar ||
        window->aligningTitleBarButtons || window->fullScreenTransition) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) content = (NSView*)window->view;
    if (!nativeWindow || !content) return;
    window->aligningTitleBarButtons = true;
    struct ResetAlignment {
        JaliumPlatformWindow* owner; NSWindow* native;
        ~ResetAlignment() {
            if (IsLiveWindow(owner, native)) owner->aligningTitleBarButtons = false;
        }
    } reset{window, nativeWindow};
    // A getter or layout write can retire the owner or request new geometry.
    // Retry a newer request without recursively aligning AppKit's containers.
    for (int attempt = 0; attempt < 8; ++attempt) {
        if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
            !window->extendedTitleBar || window->fullScreenTransition) return;
        CGFloat height = window->titleBarContentHeight;
        uint64_t geometry = window->geometrySequence, state = window->stateRequestSequence;
        auto current = [&] {
            return IsLiveWindow(window, nativeWindow) && !window->destroying &&
                (NSView*)window->view == content && window->extendedTitleBar &&
                !window->fullScreenTransition && window->titleBarContentHeight == height &&
                window->geometrySequence == geometry && window->stateRequestSequence == state;
        };
        bool aligned = [&] {
            NSUInteger mask = nativeWindow.styleMask;
            if (!current()) return false;
            if (!(mask & NSWindowStyleMaskTitled) || (mask & NSWindowStyleMaskFullScreen)) return true;
            NSView* root = nativeWindow.contentView;
            if (!current()) return false;
            NSView* rootParent = root.superview;
            if (!current()) return false;
            for (NSNumber* number in @[@(NSWindowCloseButton), @(NSWindowMiniaturizeButton), @(NSWindowZoomButton)]) {
                NSButton* button = [nativeWindow standardWindowButton:static_cast<NSWindowButton>(number.unsignedIntegerValue)];
                if (!current()) return false;
                if (!button) continue;
                NSView* buttonParent = button.superview;
                if (!current()) return false;
                if (!buttonParent) continue;
                NSRect buttonBounds = button.bounds;
                if (!current()) return false;
                NSRect targetBounds = [button convertRect:buttonBounds toView:content];
                if (!current()) return false;
                BOOL flipped = content.isFlipped;
                if (!current()) return false;
                NSRect contentBounds = content.bounds;
                if (!current()) return false;
                targetBounds.origin.y = (flipped ? height / 2 : NSHeight(contentBounds) - height / 2)
                    - NSHeight(targetBounds) / 2;
                // Keep native hit-test containers tall enough, anchored at the
                // top edge, without changing the application's client view.
                for (NSView* container = buttonParent; container && container != rootParent;) {
                    NSView* parent = container.superview;
                    if (!current()) return false;
                    if (!parent) break;
                    NSRect local = [content convertRect:targetBounds toView:container];
                    if (!current()) return false;
                    BOOL containerFlipped = container.isFlipped;
                    if (!current()) return false;
                    NSRect bounds = container.bounds;
                    if (!current()) return false;
                    CGFloat overflow = containerFlipped ? NSMaxY(local) - NSMaxY(bounds)
                        : NSMinY(bounds) - NSMinY(local);
                    if (overflow > 0.01) {
                        NSRect frame = container.frame;
                        if (!current()) return false;
                        BOOL parentFlipped = parent.isFlipped;
                        if (!current()) return false;
                        if (!parentFlipped) frame.origin.y -= overflow;
                        frame.size.height += overflow;
                        container.frame = frame;
                        if (!current()) return false;
                    }
                    container = parent;
                }
                NSPoint center = [button convertPoint:NSMakePoint(NSMidX(buttonBounds), NSMidY(buttonBounds)) toView:content];
                if (!current()) return false;
                center.y = flipped ? height / 2 : NSHeight(contentBounds) - height / 2;
                NSPoint target = [content convertPoint:center toView:buttonParent];
                if (!current()) return false;
                NSRect frame = button.frame;
                if (!current()) return false;
                CGFloat y = target.y - NSHeight(frame) / 2;
                if (std::abs(frame.origin.y - y) > 0.01) {
                    [button setFrameOrigin:NSMakePoint(frame.origin.x, y)];
                    if (!current()) return false;
                }
            }
            return true;
        }();
        if (aligned) return;
    }
}

NSRect MaximizedFrameForScreen(NSWindow* nativeWindow, NSScreen* screen);
bool CaptureNormalFrame(JaliumPlatformWindow* window);
void ApplyQueuedWindowState(JaliumPlatformWindow* window);

void SynchronizeRestoreStyle(JaliumPlatformWindow* window)
{
    if (!window->hasRestoreFrame) return;
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    auto live = [&] { return !registered || IsLiveWindow(window, nativeWindow); };
    NSUInteger style = nativeWindow.styleMask;
    if (!live() || window->restoreStyleMask == style) return;
    NSPoint topLeft = NSMakePoint(NSMinX(window->restoreFrame), NSMaxY(window->restoreFrame));
    NSSize content = window->restoreContentSize;
    NSRect frame = [nativeWindow frameRectForContentRect:NSMakeRect(0, 0, content.width, content.height)];
    if (!live()) return;
    style = nativeWindow.styleMask;
    if (!live()) return;
    frame.origin = NSMakePoint(topLeft.x, topLeft.y - frame.size.height);
    window->restoreFrame = frame;
    window->restoreStyleMask = style;
}

struct AppleContentFocus {
    NSView* target = nil;
    NSString* text = nil;
    NSArray<NSValue*>* ranges = nil;
    bool fieldEditor = false;
    bool visible = false;

    template<typename Live>
    bool Capture(NSWindow* nativeWindow, NSView* content, bool wasVisible, Live live)
    {
        visible = wasVisible;
        NSResponder* responder = nativeWindow.firstResponder;
        if (!live()) return false;
        if (![responder isKindOfClass:NSView.class]) return true;
        target = (NSView*)responder;
        if ([responder isKindOfClass:NSTextView.class]) {
            fieldEditor = ((NSTextView*)responder).fieldEditor;
            if (!live()) return false;
            if (fieldEditor) {
                id delegate = ((NSTextView*)responder).delegate;
                if (!live()) return false;
                target = [delegate isKindOfClass:NSControl.class] ? (NSView*)delegate : nil;
                if ([delegate isKindOfClass:NSCell.class]) {
                    target = ((NSCell*)delegate).controlView;
                    if (!live()) return false;
                }
                if (![target isKindOfClass:NSControl.class]) { target = nil; return true; }
                NSText* editor = ((NSControl*)target).currentEditor;
                if (!live()) return false;
                if (editor != responder) { target = nil; return true; }
                text = [editor.string copy];
                if (!live()) return false;
                ranges = [((NSTextView*)editor).selectedRanges copy];
                if (!live()) return false;
            }
        }
        NSWindow* owner = target.window;
        if (!live()) return false;
        bool inside = target == content || [target isDescendantOf:content];
        if (!live()) return false;
        if (owner != nativeWindow || !inside) target = nil;
        return true;
    }

    template<typename Live>
    bool Restore(NSWindow* nativeWindow, NSView* content, bool enabled, bool isVisible, Live live)
    {
        if (!target || !enabled || isVisible != visible) return live();
        NSResponder* responder = nativeWindow.firstResponder;
        if (!live()) return false;
        // Preserve a newer responder chosen by an application callback.
        if (responder && responder != nativeWindow) return true;
        NSWindow* owner = target.window;
        if (!live()) return false;
        bool inside = target == content || [target isDescendantOf:content];
        if (!live()) return false;
        if (owner != nativeWindow || !inside) return true;
        bool hidden = target.hiddenOrHasHiddenAncestor;
        if (!live()) return false;
        if (hidden) return true;
        if ([target isKindOfClass:NSControl.class]) {
            bool acceptsInput = ((NSControl*)target).enabled;
            if (!live()) return false;
            if (!acceptsInput) return true;
        }
        responder = nativeWindow.firstResponder;
        if (!live()) return false;
        if (responder && responder != nativeWindow) return true;
        bool accepted = [nativeWindow makeFirstResponder:target];
        if (!live()) return false;
        if (!accepted || !fieldEditor) return true;
        NSText* editor = ((NSControl*)target).currentEditor;
        if (!live()) return false;
        responder = nativeWindow.firstResponder;
        if (!live()) return false;
        if (editor != responder || ![editor isKindOfClass:NSTextView.class]) return true;
        NSString* currentText = editor.string;
        if (!live()) return false;
        if (![currentText isEqualToString:text] || ranges.count == 0) return true;
        for (NSValue* value in ranges) {
            NSRange range = value.rangeValue;
            if (range.location > currentText.length || range.length > currentText.length - range.location) return true;
        }
        NSText* activeEditor = ((NSControl*)target).currentEditor;
        if (!live()) return false;
        responder = nativeWindow.firstResponder;
        if (!live()) return false;
        if (activeEditor != editor || responder != editor) return true;
        ((NSTextView*)editor).selectedRanges = ranges;
        return live();
    }
};

void ApplyAppleStyle(JaliumPlatformWindow* window)
{
    if (window->applyingAppleStyle) { window->pendingAppleStyle = true; return; }
    window->pendingAppleStyle = false;
    bool registered = IsLiveWindow(window);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) contentView = (NSView*)window->view;
    auto live = [&] { return (!registered || IsLiveWindow(window, nativeWindow)) &&
        !window->destroying && (NSView*)window->view == contentView; };
    NSView* __attribute__((objc_precise_lifetime)) inputRoot = nativeWindow.contentView;
    if (!live()) return;
    AppleContentFocus focus;
    if (!focus.Capture(nativeWindow, inputRoot, window->visible, live)) return;
    uint32_t appearanceStyle = window->style;
    ApplyAppleSurfaceAppearance(window);
    if (!live() || window->style != appearanceStyle) return;
    if (!ApplyAppleWindowLevel(window) || !live()) return;
    NSUInteger currentMask = nativeWindow.styleMask;
    if (!live()) return;
    if (window->fullScreenTransition || (currentMask & NSWindowStyleMaskFullScreen)) return;
    if (registered && window->state == JALIUM_WINDOW_STATE_NORMAL &&
        !window->applyingWindowState && !window->appKitZooming && !window->miniaturizing &&
        !window->deminiaturizing && !window->pendingStartupPlacement) {
        CaptureNormalFrame(window);
        if (!IsLiveWindow(window, nativeWindow)) return;
    }
    NSSize contentSize = contentView.bounds.size;
    if (!live()) return;
    NSRect originalFrame = nativeWindow.frame;
    if (!live()) return;
    NSPoint topLeft = NSMakePoint(NSMinX(originalFrame), NSMaxY(originalFrame));
    bool wasApplyingState = window->applyingState;
    bool wasApplyingWindowState = window->applyingWindowState;
    window->applyingAppleStyle = true;
    window->applyingWindowState = true;
    window->applyingState = true;
    NSUInteger mask = AppleStyleMask(window->style);
    bool extended = window->extendedTitleBar && (mask & NSWindowStyleMaskTitled);
    if (extended) mask |= NSWindowStyleMaskFullSizeContentView;
    nativeWindow.styleMask = mask;
    if (!live()) return;
    SynchronizeRestoreStyle(window);
    if (!live()) return;
    bool maximized = window->state == JALIUM_WINDOW_STATE_MAXIMIZED ||
        (window->state == JALIUM_WINDOW_STATE_MINIMIZED && window->beforeMinimize == JALIUM_WINDOW_STATE_MAXIMIZED);
    if (maximized) {
        NSScreen* screen = nativeWindow.screen;
        if (!live()) return;
        if (!screen) { screen = NSScreen.mainScreen; if (!live()) return; }
        NSRect frame = MaximizedFrameForScreen(nativeWindow, screen);
        if (!live()) return;
        [nativeWindow setFrame:frame display:NO];
        if (!live()) return;
        frame = nativeWindow.frame;
        if (!live()) return;
        window->maximizedFrame = frame;
    } else {
        [nativeWindow setContentSize:contentSize];
        if (registered && !IsLiveWindow(window, nativeWindow)) return;
        [nativeWindow setFrameTopLeftPoint:topLeft];
        if (registered && !IsLiveWindow(window, nativeWindow)) return;
    }
    nativeWindow.titleVisibility = extended ? NSWindowTitleHidden : NSWindowTitleVisible;
    if (!live()) return;
    nativeWindow.titlebarAppearsTransparent = extended;
    if (!live()) return;
    ApplyAppleWindowParticipation(window);
    if (!live()) return;
    const NSWindowButton buttons[] = {NSWindowCloseButton, NSWindowMiniaturizeButton, NSWindowZoomButton};
    const uint32_t capabilities[] = {JALIUM_WINDOW_STYLE_CLOSABLE, JALIUM_WINDOW_STYLE_MINIMIZABLE, JALIUM_WINDOW_STYLE_MAXIMIZABLE};
    for (int i = 0; i < 3; ++i) {
        NSButton* __attribute__((objc_precise_lifetime)) button = [nativeWindow standardWindowButton:buttons[i]];
        if (!live()) return;
        button.enabled = window->enabled && (window->style & capabilities[i]);
        if (!live()) return;
    }
    [nativeWindow layoutIfNeeded];
    if (!live()) return;
    // A field editor is shared by its window and can be detached by a frame
    // replacement. Restore its logical control, retaining the selection,
    // rather than selecting the managed root or a detached NSTextView.
    inputRoot = nativeWindow.contentView;
    if (!live()) return;
    if (!focus.Restore(nativeWindow, inputRoot, window->enabled, window->visible, live)) return;
    if (registered && !IsLiveWindow(window, nativeWindow)) return;
    window->applyingState = wasApplyingState;
    window->applyingWindowState = wasApplyingWindowState;
    window->applyingAppleStyle = false;
    if (window->pendingAppleStyle) {
        // Apply one style per drain; newer styles and state requests wait for
        // the SDK's current frame callbacks to unwind.
        dispatch_async(dispatch_get_main_queue(), ^{
            if (IsLiveWindow(window, nativeWindow) && !window->destroying) ApplyAppleStyle(window);
        });
    } else if (registered && !wasApplyingWindowState) ApplyQueuedWindowState(window);
}

bool CaptureNormalFrame(JaliumPlatformWindow* window)
{
    if (!IsLiveWindow(window) || window->destroying) return false;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)window->view;
    auto state = window->state;
    auto current = [&] {
        return IsLiveWindow(window, nativeWindow) && !window->destroying &&
            (NSView*)window->view == view && window->state == state;
    };
    // SDK getters can close their Window or start another state request.
    // Commit the complete normal snapshot only while its original owner and
    // state still survive, keeping both native objects alive across each read.
    struct Snapshot { NSRect frame; NSSize content; NSUInteger style; };
    auto read = [&](Snapshot& snapshot) {
        snapshot.frame = nativeWindow.frame;
        if (!current()) return false;
        snapshot.content = view.bounds.size;
        if (!current()) return false;
        snapshot.style = nativeWindow.styleMask;
        return current();
    };
    Snapshot snapshot, next;
    if (!read(snapshot)) return false;
    // A getter can return its pre-callback value even when that callback has
    // changed the normal frame. Re-read the entire tuple until consecutive
    // reads agree; otherwise an old frame can replace a newer content size
    // or a nested capture made by Move/Resize during minimize preparation.
    for (int attempt = 0; attempt < 8; ++attempt) {
        if (!read(next)) return false;
        if (NSEqualRects(snapshot.frame, next.frame) &&
            NSEqualSizes(snapshot.content, next.content) && snapshot.style == next.style) {
            window->restoreFrame = next.frame;
            window->restoreContentSize = next.content;
            window->restoreStyleMask = next.style;
            window->hasRestoreFrame = true;
            return true;
        }
        snapshot = next;
    }
    // An embedding getter that changes geometry on every read cannot supply
    // a coherent tuple. Keep the previous snapshot and stop this operation
    // rather than trapping the main thread in an unbounded capture loop.
    return false;
}

bool ApplyPendingStartupPlacement(JaliumPlatformWindow* window)
{
    if (!window->pendingStartupPlacement) return true;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    window->pendingStartupPlacement = false;
    bool wasApplyingState = window->applyingState;
    window->applyingState = true;
    [nativeWindow setFrame:window->restoreFrame display:NO];
    if (!IsLiveWindow(window, nativeWindow)) return false;
    window->applyingState = wasApplyingState;
    // Retain a newer placement made by a move/resize callback. Otherwise
    // save AppKit's actual aligned frame before publishing Normal.
    if (!window->pendingStartupPlacement) CaptureNormalFrame(window);
    return IsLiveWindow(window, nativeWindow);
}

void ApplyWindowState(JaliumPlatformWindow* window, JaliumWindowState state);
void ApplyQueuedWindowState(JaliumPlatformWindow* window);

bool BeginFullScreenTransition(JaliumPlatformWindow* window)
{
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)window->view;
    uint64_t request = window->stateRequestSequence;
    window->fullScreenRequestSequence = request;
    window->fullScreenTransition = true;
    auto live = [&] {
        return IsLiveWindow(window, nativeWindow) && !window->destroying &&
            (NSView*)window->view == view && window->fullScreenTransition &&
            window->fullScreenRequestSequence == request;
    };
    NSView* __attribute__((objc_precise_lifetime)) inputRoot = nativeWindow.contentView;
    if (!live()) return false;
    auto focus = std::make_shared<AppleContentFocus>();
    if (!focus->Capture(nativeWindow, inputRoot, window->visible, live)) return false;
    window->fullScreenContentFocus = std::move(focus);
    return true;
}

void RestoreFullScreenContentFocus(JaliumPlatformWindow* window,
    const std::shared_ptr<AppleContentFocus>& focus)
{
    if (!focus || !IsLiveWindow(window) || window->destroying || !window->enabled ||
        !window->visible || window->fullScreenTransition) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)window->view;
    auto live = [&] {
        return IsLiveWindow(window, nativeWindow) && !window->destroying &&
            (NSView*)window->view == view && window->enabled && window->visible &&
            !window->fullScreenTransition;
    };
    bool visible = nativeWindow.visible;
    if (!live() || !visible) return;
    NSView* __attribute__((objc_precise_lifetime)) inputRoot = nativeWindow.contentView;
    if (!live()) return;
    // Reuse style-transition ownership, newer-responder and shared-field-editor
    // checks. A completion never activates the window or reuses stale ranges.
    focus->Restore(nativeWindow, inputRoot, window->enabled, window->visible, live);
}

void InvalidateAppleGestures(JaliumPlatformWindow* window);
void InvalidateAppleTablets(JaliumPlatformWindow* window);

void CancelPendingWindowSelection(JaliumPlatformWindow* window, bool retireTablets = true)
{
    ++window->selectionGeneration;
    InvalidateAppleGestures(window);
    if (retireTablets) InvalidateAppleTablets(window);
    window->pendingActivation = false;
    window->pendingMainSelection = false;
}

void ApplyPendingWindowSelection(JaliumPlatformWindow* window)
{
    if (!IsLiveWindow(window) || window->destroying || !window->enabled || !window->visible ||
        !window->window.visible || window->window.miniaturized || window->miniaturizing ||
        window->deminiaturizing || window->fullScreenTransition || window->appKitZooming ||
        window->applyingWindowState || window->requestedState != window->state) return;
    bool activate = window->pendingActivation, main = window->pendingMainSelection;
    if (!activate && !main) return;
    NSWindow* nativeWindow = window->window;
    window->pendingActivation = false;
    window->pendingMainSelection = false;
    // App activation is a cooperative request. Key/main selection and the
    // eventual activation events still come from AppKit's actual window.
    [NSApp activate];
    if (!IsLiveWindow(window, nativeWindow) || !window->enabled || !window->visible) return;
    if (activate) {
        [nativeWindow makeKeyAndOrderFront:nil];
        if (IsLiveWindow(window, nativeWindow) && window->enabled && window->visible)
            [nativeWindow makeFirstResponder:(NSView*)window->view];
    } else if (nativeWindow.canBecomeMainWindow) {
        [nativeWindow makeMainWindow];
    }
}

void RequestWindowSelection(JaliumPlatformWindow* window, bool activate)
{
    NSWindow* nativeWindow = window->window;
    if (activate) window->pendingActivation = true;
    else window->pendingMainSelection = true;
    if (window->miniaturizing || nativeWindow.miniaturized)
        ApplyWindowState(window, window->beforeMinimize);
    if (IsLiveWindow(window, nativeWindow)) ApplyPendingWindowSelection(window);
}

void CompleteWindowMinimization(JaliumPlatformWindow* window, NSWindow* nativeWindow)
{
    if (!IsLiveWindow(window, nativeWindow) || window->destroying) return;
    if (!window->miniaturizing && window->state == JALIUM_WINDOW_STATE_MINIMIZED) return;
    uint64_t sequence = window->miniaturizationSequence;
    bool minimized = nativeWindow.miniaturized;
    if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
        window->miniaturizationSequence != sequence || !minimized) return;
    // Late completions cannot put an already restored window back into the
    // minimized state. Share this acknowledgement with native-state recovery.
    if (!window->miniaturizing) window->beforeMinimize = window->state;
    window->miniaturizing = true;
    window->pendingMiniaturizationRequest = 0;
    sequence = ++window->miniaturizationSequence;
    PublishWindowState(window, JALIUM_WINDOW_STATE_MINIMIZED);
    if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
        window->miniaturizationSequence != sequence || !window->miniaturizing) return;
    window->miniaturizing = false;
    if (window->requestedState != window->state || window->requestedNativeZoom ||
        window->pendingActivation || window->pendingMainSelection) {
        __weak NSWindow* weakWindow = nativeWindow;
        dispatch_async(dispatch_get_main_queue(), ^{
            NSWindow* __attribute__((objc_precise_lifetime)) currentWindow = weakWindow;
            if (currentWindow && IsLiveWindow(window, currentWindow) && !window->destroying &&
                window->miniaturizationSequence == sequence) ApplyQueuedWindowState(window);
        });
    }
}

void ScheduleWindowMinimizationRecovery(JaliumPlatformWindow* window)
{
    __weak NSWindow* weakWindow = window->window;
    uint64_t sequence = window->miniaturizationSequence;
    uint64_t request = window->pendingMiniaturizationRequest;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = weakWindow;
        auto current = [&] {
            return nativeWindow && IsLiveWindow(window, nativeWindow) && !window->destroying &&
                window->miniaturizationSequence == sequence &&
                window->pendingMiniaturizationRequest == request && window->miniaturizing;
        };
        if (!current()) return;
        bool minimized = nativeWindow.miniaturized;
        if (!current()) return;
        // The native bit can change before AppKit finishes its animation.
        // Completion comes from the delegate or our independent observer;
        // treating this timer as completion can cancel the SDK's did event.
        if (minimized) return;
        window->miniaturizing = false;
        // Retain a pending request identity for a late start. Do not retry a
        // silent minimize; drain the latest explicit state or selection.
        if (window->requestedState != JALIUM_WINDOW_STATE_MINIMIZED)
            ApplyQueuedWindowState(window);
    });
}

void CompleteWindowDeminiaturization(JaliumPlatformWindow* window, NSWindow* nativeWindow)
{
    if (!IsLiveWindow(window, nativeWindow) || window->destroying) return;
    if (!window->deminiaturizing && !window->pendingDeminiaturizationRequest &&
        window->state != JALIUM_WINDOW_STATE_MINIMIZED) return;
    uint64_t sequence = window->deminiaturizationSequence;
    bool minimized = nativeWindow.miniaturized;
    if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
        window->deminiaturizationSequence != sequence || minimized) return;
    // Native restorations retain AppKit's previous normal/maximized state.
    // An outstanding request retains any newer state queued by its callbacks.
    if (!window->deminiaturizing && !window->pendingDeminiaturizationRequest)
        window->requestedState = window->beforeMinimize;
    window->miniaturizing = false;
    window->pendingMiniaturizationRequest = 0;
    ++window->miniaturizationSequence;
    window->deminiaturizing = true;
    window->pendingDeminiaturizationStart = false;
    window->pendingDeminiaturizationRequest = 0;
    sequence = ++window->deminiaturizationSequence;
    if (window->beforeMinimize == JALIUM_WINDOW_STATE_NORMAL &&
        !ApplyPendingStartupPlacement(window)) return;
    if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
        window->deminiaturizationSequence != sequence) return;
    PublishWindowState(window, window->beforeMinimize);
    if (!IsLiveWindow(window, nativeWindow) || window->destroying ||
        window->deminiaturizationSequence != sequence || !window->deminiaturizing) return;
    window->deminiaturizing = false;
    if (window->pendingStartupPlacement || window->requestedState != window->state ||
        window->requestedNativeZoom || window->pendingActivation || window->pendingMainSelection) {
        __weak NSWindow* weakWindow = nativeWindow;
        dispatch_async(dispatch_get_main_queue(), ^{
            NSWindow* __attribute__((objc_precise_lifetime)) currentWindow = weakWindow;
            if (currentWindow && IsLiveWindow(window, currentWindow) && !window->destroying &&
                window->deminiaturizationSequence == sequence) ApplyQueuedWindowState(window);
        });
    }
}

void ScheduleWindowDeminiaturizationRecovery(JaliumPlatformWindow* window)
{
    __weak NSWindow* weakWindow = window->window;
    uint64_t sequence = window->deminiaturizationSequence;
    uint64_t request = window->pendingDeminiaturizationRequest;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = weakWindow;
        auto current = [&] {
            return nativeWindow && IsLiveWindow(window, nativeWindow) && !window->destroying &&
                window->deminiaturizationSequence == sequence &&
                window->pendingDeminiaturizationRequest == request && window->deminiaturizing;
        };
        if (!current()) return;
        bool minimized = nativeWindow.miniaturized;
        if (!current()) return;
        // A cleared native bit does not acknowledge the end of restoration.
        // Wait for the actual notification before applying queued work/focus.
        if (!minimized) return;
        window->deminiaturizing = false;
        window->pendingDeminiaturizationStart = false;
        // Preserve identity for a late completion, without retrying the same
        // request automatically when the SDK made no observable progress.
        if (window->stateRequestSequence != request) ApplyQueuedWindowState(window);
    });
}

void ObserveWindowStateCompletions(JaliumPlatformWindow* window)
{
    __weak NSWindow* weakWindow = window->window;
    NSMutableArray* observers = [NSMutableArray new];
    for (NSNotificationName name : {NSWindowDidMiniaturizeNotification, NSWindowDidDeminiaturizeNotification}) {
        id observer = [NSNotificationCenter.defaultCenter addObserverForName:name
            object:window->window queue:nil usingBlock:^(NSNotification* note) {
                // AppKit window transitions run on the main thread. Ignore a
                // foreign off-thread post rather than mutating window state.
                if (!NSThread.isMainThread) return;
                NSWindow* nativeWindow = weakWindow;
                if (!nativeWindow || note.object != nativeWindow) return;
                if ([note.name isEqual:NSWindowDidMiniaturizeNotification])
                    CompleteWindowMinimization(window, nativeWindow);
                else
                    CompleteWindowDeminiaturization(window, nativeWindow);
            }];
        [observers addObject:observer];
        if (window->destroying) {
            for (id value in observers) [NSNotificationCenter.defaultCenter removeObserver:value];
            return;
        }
    }
    window->stateCompletionObservers = observers.copy;
}

void RequestWindowDeminiaturization(JaliumPlatformWindow* window)
{
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    window->deminiaturizing = true;
    window->pendingDeminiaturizationStart = true;
    window->pendingDeminiaturizationRequest = window->stateRequestSequence;
    uint64_t sequence = ++window->deminiaturizationSequence;
    [nativeWindow deminiaturize:nil];
    if (IsLiveWindow(window, nativeWindow) && !window->destroying &&
        window->deminiaturizationSequence == sequence && window->deminiaturizing)
        ScheduleWindowDeminiaturizationRecovery(window);
}

bool BeginWindowMinimize(JaliumPlatformWindow* window)
{
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    uint64_t request = ++window->stateRequestSequence;
    window->pendingMiniaturizationRequest = request;
    CancelPendingWindowSelection(window);
    bool captured = window->state != JALIUM_WINDOW_STATE_NORMAL || CaptureNormalFrame(window);
    if (!IsLiveWindow(window, nativeWindow)) return false;
    if (!captured || window->stateRequestSequence != request) {
        if (window->pendingMiniaturizationRequest == request)
            window->pendingMiniaturizationRequest = 0;
        return false;
    }
    window->beforeMinimize = window->state;
    window->requestedState = JALIUM_WINDOW_STATE_MINIMIZED;
    window->requestedNativeZoom = false;
    window->miniaturizing = true;
    return true;
}

NSRect MaximizedFrameForScreen(NSWindow* nativeWindow, NSScreen* screen)
{
    NSRect frame = screen.visibleFrame;
    NSRect content = [nativeWindow contentRectForFrameRect:frame];
    content.size.width = std::clamp(content.size.width,
        nativeWindow.contentMinSize.width, nativeWindow.contentMaxSize.width);
    content.size.height = std::clamp(content.size.height,
        nativeWindow.contentMinSize.height, nativeWindow.contentMaxSize.height);
    NSRect constrained = [nativeWindow frameRectForContentRect:content];
    constrained.origin.y = NSMaxY(frame) - constrained.size.height;
    return constrained;
}

void SetWindowZoomed(JaliumPlatformWindow* window, bool zoomed)
{
    if (zoomed == (window->state == JALIUM_WINDOW_STATE_MAXIMIZED)) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    uint64_t request = window->stateRequestSequence;
    auto current = [&] {
        return IsLiveWindow(window, nativeWindow) && window->stateRequestSequence == request;
    };
    NSRect frame = NSZeroRect;
    if (zoomed) {
        if (!CaptureNormalFrame(window) || !current()) return;
        NSScreen* screen = nativeWindow.screen ?: NSScreen.mainScreen;
        if (!current()) return;
        frame = MaximizedFrameForScreen(nativeWindow, screen);
        if (!current()) return;
        window->maximizedFrame = frame;
    } else if (window->hasRestoreFrame) {
        frame = window->restoreFrame;
    } else {
        frame = nativeWindow.frame;
        if (!current()) return;
    }
    // Queue state requests made by callbacks until this frame change completes.
    // The restore query also uses the saved normal frame during a restore's
    // state notification, before AppKit has applied that frame.
    window->applyingWindowState = true;
    // State precedes resize, so managed RestoreBounds captures the normal size.
    PublishWindowState(window, zoomed ? JALIUM_WINDOW_STATE_MAXIMIZED : JALIUM_WINDOW_STATE_NORMAL);
    if (!IsLiveWindow(window, nativeWindow)) return;
    bool wasApplyingState = window->applyingState;
    window->applyingState = true;
    [nativeWindow setFrame:frame display:YES];
    if (!IsLiveWindow(window, nativeWindow)) return;
    window->applyingState = wasApplyingState;
    window->applyingWindowState = false;
    ApplyQueuedWindowState(window);
}

void ApplyWindowState(JaliumPlatformWindow* window, JaliumWindowState state)
{
    if (!IsLiveWindow(window) || window->destroying) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    uint64_t request = ++window->stateRequestSequence;
    auto current = [&] {
        return IsLiveWindow(window, nativeWindow) && window->stateRequestSequence == request;
    };
    if (state == JALIUM_WINDOW_STATE_MINIMIZED) CancelPendingWindowSelection(window);
    // An explicit framework request replaces any earlier native Zoom action.
    window->requestedNativeZoom = false;
    window->requestedState = state;
    if (window->fullScreenTransition || window->appKitZooming || window->applyingWindowState ||
        window->miniaturizing || window->deminiaturizing) return;
    bool fullScreen = (nativeWindow.styleMask & NSWindowStyleMaskFullScreen) != 0;
    if (!current()) return;
    if (fullScreen) {
        if (state != JALIUM_WINDOW_STATE_FULLSCREEN) {
            if (!BeginFullScreenTransition(window)) return;
            [nativeWindow toggleFullScreen:nil];
        }
        return;
    }
    bool minimized = nativeWindow.miniaturized;
    if (!current()) return;
    if (state != JALIUM_WINDOW_STATE_MINIMIZED && minimized) {
        // AppKit may reject deminiaturizing an ordered-out window without a
        // completion notification. Retain the state request until Show makes
        // the surface available again instead of entering a permanent wait.
        if (!window->visible) return;
        // AppKit may finish deminiaturizing in a later event. Reapplying Zoom
        // before that acknowledgement mistakes the maximized frame for a new
        // normal frame and destroys RestoreBounds.
        RequestWindowDeminiaturization(window);
        return;
    }
    if (state == JALIUM_WINDOW_STATE_FULLSCREEN) {
        window->beforeFullScreen = window->state;
        if (!BeginFullScreenTransition(window)) return;
        [nativeWindow toggleFullScreen:nil];
    } else if (state == JALIUM_WINDOW_STATE_MINIMIZED) {
        if (!minimized) {
            window->beforeMinimize = window->state;
            [nativeWindow miniaturize:nil];
        }
    } else {
        SetWindowZoomed(window, state == JALIUM_WINDOW_STATE_MAXIMIZED);
    }
}

void ApplyQueuedWindowState(JaliumPlatformWindow* window)
{
    if (!IsLiveWindow(window) || window->destroying || window->fullScreenTransition ||
        window->appKitZooming || window->applyingWindowState || window->pendingAppleStyle ||
        window->miniaturizing || window->deminiaturizing) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
    if (window->pendingStartupPlacement && window->state == JALIUM_WINDOW_STATE_NORMAL) {
        window->applyingWindowState = true;
        if (!ApplyPendingStartupPlacement(window)) return;
        window->applyingWindowState = false;
        if (window->pendingStartupPlacement) {
            // One frame change per drain. Let AppKit unwind callbacks before
            // applying a newer placement or capturing it for another state.
            dispatch_async(dispatch_get_main_queue(), ^{
                if (IsLiveWindow(window, nativeWindow)) ApplyQueuedWindowState(window);
            });
            return;
        }
    }
    bool nativeZoom = window->requestedNativeZoom;
    window->requestedNativeZoom = false;
    if (nativeZoom) {
        uint64_t requestSequence = window->stateRequestSequence;
        auto state = window->state, requestedState = window->requestedState;
        bool minimized = false;
        for (int pass = 0; pass < 2; ++pass) {
            minimized = nativeWindow.miniaturized;
            bool visible = nativeWindow.visible;
            if (!IsLiveWindow(window, nativeWindow)) return;
            if (window->stateRequestSequence != requestSequence || window->state != state ||
                window->requestedState != requestedState || window->requestedNativeZoom ||
                window->miniaturizing || window->deminiaturizing || window->fullScreenTransition ||
                window->applyingWindowState) return;
            if (!window->enabled || !window->visible || (!visible && !minimized) ||
                !(window->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE)) {
                window->requestedState = window->state;
                return;
            }
        }
        if (minimized && requestedState != JALIUM_WINDOW_STATE_MINIMIZED) {
            // A minimized window is natively invisible. Restore it before
            // replaying best-fit Zoom or completing a paired cancellation.
            window->requestedNativeZoom = true;
            RequestWindowDeminiaturization(window);
            return;
        }
    }
    if (window->requestedState == window->state) {
        ApplyPendingWindowSelection(window);
        return;
    }
    if (nativeZoom && window->requestedState == JALIUM_WINDOW_STATE_MAXIMIZED)
        [window->window zoom:nil];
    else ApplyWindowState(window, window->requestedState);
    if (IsLiveWindow(window, nativeWindow)) ApplyPendingWindowSelection(window);
}
#endif

int32_t ModifiersFromFlags(NSUInteger flags)
{
    int32_t result = JALIUM_MOD_NONE;
#if TARGET_OS_OSX
    if (flags & NSEventModifierFlagShift) result |= JALIUM_MOD_SHIFT;
    if (flags & NSEventModifierFlagControl) result |= JALIUM_MOD_CTRL;
    if (flags & NSEventModifierFlagOption) result |= JALIUM_MOD_ALT;
    if (flags & NSEventModifierFlagCommand) result |= JALIUM_MOD_META;
    if (flags & NSEventModifierFlagCapsLock) result |= JALIUM_MOD_CAPS;
#else
    if (flags & UIKeyModifierShift) result |= JALIUM_MOD_SHIFT;
    if (flags & UIKeyModifierControl) result |= JALIUM_MOD_CTRL;
    if (flags & UIKeyModifierAlternate) result |= JALIUM_MOD_ALT;
    if (flags & UIKeyModifierCommand) result |= JALIUM_MOD_META;
    if (flags & UIKeyModifierAlphaShift) result |= JALIUM_MOD_CAPS;
#endif
    return result;
}

int32_t VirtualKeyFromCharacter(unichar c)
{
    if (c >= 'a' && c <= 'z') return c - 'a' + 'A';
    if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
#if TARGET_OS_OSX
    if (c >= NSF1FunctionKey && c <= NSF24FunctionKey) return 0x70 + c - NSF1FunctionKey;
#endif
    switch (c) {
        case 0x1b: return 0x1b;
        case '\r': case '\n': return 0x0d;
        case '\t': case 0x19: return 0x09; // AppKit emits back-tab for Shift+Tab.
        case 0x08: case 0x7f: return 0x08;
        case ';': case ':': return 0xba;
        case '=': case '+': return 0xbb;
        case ',': case '<': return 0xbc;
        case '-': case '_': return 0xbd;
        case '.': case '>': return 0xbe;
        case '/': case '?': return 0xbf;
        case '`': case '~': return 0xc0;
        case '[': case '{': return 0xdb;
        case '\\': case '|': return 0xdc;
        case ']': case '}': return 0xdd;
        case '\'': case '"': return 0xde;
#if TARGET_OS_OSX
        case NSLeftArrowFunctionKey: return 0x25;
        case NSUpArrowFunctionKey: return 0x26;
        case NSRightArrowFunctionKey: return 0x27;
        case NSDownArrowFunctionKey: return 0x28;
        case NSHomeFunctionKey: return 0x24;
        case NSEndFunctionKey: return 0x23;
        case NSPageUpFunctionKey: return 0x21;
        case NSPageDownFunctionKey: return 0x22;
        case NSDeleteFunctionKey: return 0x2e;
        case NSInsertFunctionKey: return 0x2d;
        case NSHelpFunctionKey: return 0x2f;
#endif
        default: return static_cast<int32_t>(c);
    }
}

#if TARGET_OS_OSX
int32_t AppleVirtualKeyFromLayoutText(NSString* text)
{
    unichar character = text.length ? [text characterAtIndex:0] : 0;
    if (character >= 0xff01 && character <= 0xff5e) character -= 0xfee0;
    if ((character >= 'a' && character <= 'z') ||
        (character >= 'A' && character <= 'Z') ||
        (character >= '0' && character <= '9')) return VirtualKeyFromCharacter(character);
    if (character >= NSF1FunctionKey && character <= NSF24FunctionKey) return VirtualKeyFromCharacter(character);
    switch (character) {
        case ';': case ':': case '=': case '+': case ',': case '<':
        case '-': case '_': case '.': case '>': case '/': case '?':
        case '`': case '~': case '[': case '{': case '\\': case '|':
        case ']': case '}': case '\'': case '"': return VirtualKeyFromCharacter(character);
        case NSLeftArrowFunctionKey: case NSUpArrowFunctionKey: case NSRightArrowFunctionKey: case NSDownArrowFunctionKey:
        case NSHomeFunctionKey: case NSEndFunctionKey: case NSPageUpFunctionKey: case NSPageDownFunctionKey:
        case NSDeleteFunctionKey: case NSInsertFunctionKey: case NSHelpFunctionKey: return VirtualKeyFromCharacter(character);
        default: return 0;
    }
}

int32_t AppleVirtualKeyFromPhysicalKey(unsigned short key)
{
    // A layout can expose dead, accented or non-Roman text without a VK
    // identity. Fall back only for known keyboard positions; Unicode values
    // must never become navigation, mouse or modifier key numbers.
    switch (key) {
        case 0x00: return 'A'; case 0x01: return 'S'; case 0x02: return 'D';
        case 0x03: return 'F'; case 0x04: return 'H'; case 0x05: return 'G';
        case 0x06: return 'Z'; case 0x07: return 'X'; case 0x08: return 'C';
        case 0x09: return 'V'; case 0x0b: return 'B'; case 0x0c: return 'Q';
        case 0x0d: return 'W'; case 0x0e: return 'E'; case 0x0f: return 'R';
        case 0x10: return 'Y'; case 0x11: return 'T'; case 0x1f: return 'O';
        case 0x20: return 'U'; case 0x22: return 'I'; case 0x23: return 'P';
        case 0x25: return 'L'; case 0x26: return 'J'; case 0x28: return 'K';
        case 0x2d: return 'N'; case 0x2e: return 'M';
        case 0x18: return 0xbb; case 0x1b: return 0xbd;
        case 0x21: return 0xdb; case 0x1e: return 0xdd;
        case 0x2a: return 0xdc; case 0x27: return 0xde;
        case 0x29: return 0xba; case 0x2b: return 0xbc;
        case 0x2f: return 0xbe; case 0x2c: return 0xbf; case 0x32: return 0xc0;
        default: return 0;
    }
}

int32_t AppleVirtualKeyForEvent(NSEvent* event, bool asciiLayout)
{
    // Navigation, function and numeric-pad identities are independent of text layout.
    // Removing Function/NumericPad during character translation changes arrow,
    // Home and End characters into ASCII control codes on AppKit.
    switch (event.keyCode) {
        case 0x12: return '1'; // Number-row identity survives AZERTY/IME text.
        case 0x13: return '2';
        case 0x14: return '3';
        case 0x15: return '4';
        case 0x17: return '5';
        case 0x16: return '6';
        case 0x1a: return '7';
        case 0x1c: return '8';
        case 0x19: return '9';
        case 0x1d: return '0';
        case 0x24: return 0x0d;
        case 0x30: return 0x09;
        case 0x31: return 0x20;
        case 0x33: return 0x08;
        case 0x35: return 0x1b;
        case 0x0a: return 0xe2; // ISO extra key.
        case 0x5d: return 0xdc; // JIS Yen: OEM backslash, never RightAlt.
        case 0x5e: return 0xe2; // JIS Ro/underscore extra key.
        case 0x5f: return 0x6c; // JIS keypad separator.
        case 0x66: return 0xf0; // Eisu: DbeAlphanumeric.
        case 0x68: return 0x15; // KanaMode.
        case 0x72: return 0x2f; // Help.
        case 0x7a: return 0x70; // F1-F20 (HIToolbox physical key codes).
        case 0x78: return 0x71;
        case 0x63: return 0x72;
        case 0x76: return 0x73;
        case 0x60: return 0x74;
        case 0x61: return 0x75;
        case 0x62: return 0x76;
        case 0x64: return 0x77;
        case 0x65: return 0x78;
        case 0x6d: return 0x79;
        case 0x67: return 0x7a;
        case 0x6f: return 0x7b;
        case 0x69: return 0x7c;
        case 0x6b: return 0x7d;
        case 0x71: return 0x7e;
        case 0x6a: return 0x7f;
        case 0x40: return 0x80;
        case 0x4f: return 0x81;
        case 0x50: return 0x82;
        case 0x5a: return 0x83;
        case 0x73: return 0x24;
        case 0x74: return 0x21;
        case 0x75: return 0x2e;
        case 0x77: return 0x23;
        case 0x79: return 0x22;
        case 0x7b: return 0x25;
        case 0x7c: return 0x27;
        case 0x7d: return 0x28;
        case 0x7e: return 0x26;
        case 0x41: return 0x6e;
        case 0x43: return 0x6a;
        case 0x45: return 0x6b;
        case 0x47: return 0x0c;
        case 0x4b: return 0x6f;
        case 0x4c: return 0x0d;
        case 0x4e: return 0x6d;
        case 0x51: return 0xbb;
        case 0x52: return 0x60;
        case 0x53: return 0x61;
        case 0x54: return 0x62;
        case 0x55: return 0x63;
        case 0x56: return 0x64;
        case 0x57: return 0x65;
        case 0x58: return 0x66;
        case 0x59: return 0x67;
        case 0x5b: return 0x68;
        case 0x5c: return 0x69;
    }
    // The Command layer supplies AppKit's Roman key equivalents for a
    // non-ASCII layout, including Greek Q which otherwise produces ';'.
    // ASCII layouts retain their ordinary layer until Command is held (for
    // example Dvorak-QWERTY Command). Shift/Option/Caps affect text, not VKs.
    NSEventModifierFlags modifiers = event.modifierFlags & NSEventModifierFlagCommand;
    if (!asciiLayout) modifiers |= NSEventModifierFlagCommand;
    NSString* chars = [event charactersByApplyingModifiers:modifiers] ?: event.charactersIgnoringModifiers;
    int32_t key = AppleVirtualKeyFromLayoutText(chars);
    if (!key && !modifiers) key = AppleVirtualKeyFromLayoutText([event charactersByApplyingModifiers:NSEventModifierFlagCommand]);
    return key ? key : AppleVirtualKeyFromPhysicalKey(event.keyCode);
}

struct AppleKeyboardSource {
    bool ascii = true;
    std::string id;
};
struct AppleKeyboardMap {
    AppleKeyboardSource source;
    std::array<int32_t, 128> plain{}, command{};
};
static std::shared_ptr<const AppleKeyboardMap> g_appleKeyboardMap;
static bool g_appleKeyboardObserver = false;
static char g_appleKeyboardObserverToken;

AppleKeyboardSource CurrentAppleKeyboardSource()
{
    AppleKeyboardSource result;
    TISInputSourceRef source = TISCopyCurrentKeyboardLayoutInputSource();
    if (!source) return result;
    CFTypeRef ascii = TISGetInputSourceProperty(source, kTISPropertyInputSourceIsASCIICapable);
    if (ascii && CFGetTypeID(ascii) == CFBooleanGetTypeID()) result.ascii = CFBooleanGetValue(static_cast<CFBooleanRef>(ascii));
    CFTypeRef id = TISGetInputSourceProperty(source, kTISPropertyInputSourceID);
    if (id && CFGetTypeID(id) == CFStringGetTypeID()) result.id = [(__bridge NSString*)id UTF8String] ?: "";
    CFRelease(source);
    return result;
}

void RebuildAppleKeyboardMap(const AppleKeyboardSource& source)
{
    // TIS and AppKit layout translation belong to the UI thread. Publish an
    // immutable complete map so background state queries never call them.
    if (!pthread_main_np()) return;
    @autoreleasepool {
        auto map = std::make_shared<AppleKeyboardMap>();
        map->source = source;
        for (unsigned short scan = 0; scan < map->plain.size(); ++scan) {
            for (bool command : {false, true}) {
                NSEvent* event = [NSEvent keyEventWithType:NSEventTypeKeyDown location:NSZeroPoint
                    modifierFlags:command ? NSEventModifierFlagCommand : 0 timestamp:0 windowNumber:0 context:nil
                    characters:@"" charactersIgnoringModifiers:@"" isARepeat:NO keyCode:scan];
                (command ? map->command : map->plain)[scan] = event ? AppleVirtualKeyForEvent(event, source.ascii) : 0;
            }
        }
        std::atomic_store(&g_appleKeyboardMap, std::shared_ptr<const AppleKeyboardMap>(std::move(map)));
    }
}

void AppleKeyboardSourceChanged(CFNotificationCenterRef, void*, CFStringRef, const void*, CFDictionaryRef)
{
    if (pthread_main_np()) RebuildAppleKeyboardMap(CurrentAppleKeyboardSource());
    else dispatch_async(dispatch_get_main_queue(), ^{ RebuildAppleKeyboardMap(CurrentAppleKeyboardSource()); });
}

std::shared_ptr<const AppleKeyboardMap> AppleKeyboardMapSnapshot()
{
    auto map = std::atomic_load(&g_appleKeyboardMap);
    if (!pthread_main_np()) return map;
    if (!g_appleKeyboardObserver) {
        CFNotificationCenterAddObserver(CFNotificationCenterGetDistributedCenter(), &g_appleKeyboardObserverToken,
            AppleKeyboardSourceChanged, kTISNotifySelectedKeyboardInputSourceChanged, nullptr,
            CFNotificationSuspensionBehaviorDeliverImmediately);
        g_appleKeyboardObserver = true;
    }
    AppleKeyboardSource source = CurrentAppleKeyboardSource();
    if (!map || map->source.ascii != source.ascii || map->source.id != source.id) {
        RebuildAppleKeyboardMap(source);
        map = std::atomic_load(&g_appleKeyboardMap);
    }
    return map;
}

int32_t VirtualKeyForAppleEvent(NSEvent* event)
{
    auto map = AppleKeyboardMapSnapshot();
    return AppleVirtualKeyForEvent(event, map ? map->source.ascii : true);
}

uint32_t EffectsFromOperation(NSDragOperation operation)
{
    uint32_t result=JALIUM_DRAG_EFFECT_NONE;
    if(operation&NSDragOperationCopy)result|=JALIUM_DRAG_EFFECT_COPY;
    if(operation&NSDragOperationMove)result|=JALIUM_DRAG_EFFECT_MOVE;
    if(operation&NSDragOperationLink)result|=JALIUM_DRAG_EFFECT_LINK;
    return result;
}

NSDragOperation OperationFromEffects(uint32_t effects)
{
    NSDragOperation result=NSDragOperationNone;
    if(effects&JALIUM_DRAG_EFFECT_COPY)result|=NSDragOperationCopy;
    if(effects&JALIUM_DRAG_EFFECT_MOVE)result|=NSDragOperationMove;
    if(effects&JALIUM_DRAG_EFFECT_LINK)result|=NSDragOperationLink;
    return result;
}

static NSString* const AppleMimeWrapper = @"application/x-jalium-pasteboard-mime-";
// Match ClipboardPlatform.MaxClipboardPayloadBytes before copying a promised
// representation across the native/managed boundary.
static constexpr NSUInteger MaxApplePasteboardPayloadBytes = jalium::platform::apple::MaxPasteboardPayloadBytes;

NSPasteboardType PasteboardTypeFromMime(const char* mime)
{
    if (!mime) return nil;
    NSString* value = [NSString stringWithUTF8String:mime];
    if (!value.length) return nil;
    NSString* base = [[value componentsSeparatedByString:@";"][0] lowercaseString];
    if ([base isEqualToString:@"text/plain"] || [value isEqualToString:@"UTF8_STRING"]) return NSPasteboardTypeString;
    if ([base isEqualToString:@"text/uri-list"]) return NSPasteboardTypeURL;
    if ([base isEqualToString:@"image/png"]) return NSPasteboardTypePNG;
    if ([base isEqualToString:@"image/tiff"]) return NSPasteboardTypeTIFF;
    if ([base isEqualToString:@"text/html"]) return NSPasteboardTypeHTML;
    if ([base isEqualToString:@"text/rtf"] || [base isEqualToString:@"application/rtf"]) return NSPasteboardTypeRTF;
    if ([base isEqualToString:@"audio/wav"] || [base isEqualToString:@"audio/x-wav"]) return UTTypeWAV.identifier;
    // Pasteboard types are UTIs, not MIME names. Dynamic UTIs retain unknown
    // MIME tags and conform to public.data so generic destinations can accept them.
    if ([value containsString:@"/"]) {
        UTType* type = [UTType typeWithMIMEType:value conformingToType:UTTypeData];
        if (type.dynamic && ![type.preferredMIMEType isEqualToString:value]) {
            // UTType lowercases MIME tags. Registered framework names carry
            // case-sensitive base64, so wrap such dynamic tags in lowercase hex.
            NSMutableString* encoded = [NSMutableString stringWithString:AppleMimeWrapper];
            for (const unsigned char* byte = reinterpret_cast<const unsigned char*>(mime); *byte; ++byte)
                [encoded appendFormat:@"%02x", *byte];
            type = [UTType typeWithMIMEType:encoded conformingToType:UTTypeData];
        }
        return type.identifier;
    }
    return value;
}

const char* MimeForPasteboardType(NSPasteboardType type, std::string& storage)
{
    NSString* value = nil;
    if ([type isEqualToString:NSPasteboardTypeString]) value = @"text/plain;charset=utf-8";
    else if ([type isEqualToString:NSPasteboardTypeURL] || [type isEqualToString:NSPasteboardTypeFileURL]) value = @"text/uri-list";
    else if ([type isEqualToString:NSPasteboardTypePNG]) value = @"image/png";
    else if ([type isEqualToString:NSPasteboardTypeTIFF]) value = @"image/tiff";
    else if ([type isEqualToString:NSPasteboardTypeHTML]) value = @"text/html";
    else if ([type isEqualToString:NSPasteboardTypeRTF]) value = @"text/rtf";
    else if ([type isEqualToString:UTTypeWAV.identifier]) value = @"audio/wav";
    else value = [UTType typeWithIdentifier:type].preferredMIMEType ?: type;
    if ([value hasPrefix:AppleMimeWrapper]) {
        NSString* hex = [value substringFromIndex:AppleMimeWrapper.length];
        NSMutableData* decoded = [NSMutableData data];
        bool valid = hex.length != 0 && hex.length % 2 == 0;
        auto digit = [](unichar ch) -> int { return ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'a' && ch <= 'f' ? ch - 'a' + 10 : -1; };
        for (NSUInteger index = 0; valid && index < hex.length; index += 2) {
            int high = digit([hex characterAtIndex:index]), low = digit([hex characterAtIndex:index + 1]);
            if (high < 0 || low < 0) { valid = false; break; }
            uint8_t byte = static_cast<uint8_t>(high * 16 + low); [decoded appendBytes:&byte length:1];
        }
        NSString* original = valid ? [[NSString alloc] initWithData:decoded encoding:NSUTF8StringEncoding] : nil;
        if ([original containsString:@"/"] && [original rangeOfCharacterFromSet:NSCharacterSet.newlineCharacterSet].location == NSNotFound)
            value = original;
    }
    storage = value.UTF8String ?: "";
    return storage.c_str();
}

std::string PasteboardTypesUtf8(NSPasteboard* pasteboard)
{
    std::string result;
    NSMutableSet<NSString*>* seen = [NSMutableSet set];
    for (NSPasteboardType type in pasteboard.types) {
        std::string mime; MimeForPasteboardType(type, mime);
        NSString* value = [NSString stringWithUTF8String:mime.c_str()];
        if (!value || [seen containsObject:value]) continue;
        [seen addObject:value];
        if (!result.empty()) result.push_back('\n');
        result += mime;
    }
    if ([pasteboard.types containsObject:NSPasteboardTypeTIFF] && ![seen containsObject:@"image/png"])
        result += "\nimage/png";
    return result;
}

NSData* ReadApplePasteboardData(NSPasteboard* pasteboard, const char* mime)
{
    NSPasteboardType type = PasteboardTypeFromMime(mime);
    if (!type) return nil;
    if ([type isEqualToString:NSPasteboardTypeURL]) {
        return jalium::platform::apple::ReadPasteboardUriList(pasteboard);
    }
    if ([type isEqualToString:NSPasteboardTypeString])
        return [[pasteboard stringForType:type] dataUsingEncoding:NSUTF8StringEncoding];
    if ([type isEqualToString:NSPasteboardTypePNG] && ![pasteboard.types containsObject:type]) {
        NSData* tiff = [pasteboard dataForType:NSPasteboardTypeTIFF];
        if (tiff.length > MaxApplePasteboardPayloadBytes) return nil;
        NSBitmapImageRep* image = tiff ? [NSBitmapImageRep imageRepWithData:tiff] : nil;
        return [image representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
    }
    return [pasteboard dataForType:type];
}

JaliumResult CopyApplePasteboardData(NSData* data, uint8_t** out, uint32_t* size)
{
    if (!data) return JALIUM_OK;
    NSUInteger length = data.length;
    if (length > MaxApplePasteboardPayloadBytes) return JALIUM_ERROR_INVALID_ARGUMENT;
    auto* bytes = static_cast<uint8_t*>(malloc(std::max<NSUInteger>(length, 1)));
    if (!bytes) return JALIUM_ERROR_OUT_OF_MEMORY;
    if (length) memcpy(bytes, data.bytes, length);
    *out = bytes; *size = static_cast<uint32_t>(length);
    return JALIUM_OK;
}

uint32_t AppleDragKeyStates(NSEvent* event)
{
    NSEventModifierFlags flags = event ? event.modifierFlags : NSEvent.modifierFlags;
    NSUInteger buttons = NSEvent.pressedMouseButtons;
    // Owned mouse-down/dragged events also cover the initiation callback before
    // AppKit updates pressedMouseButtons (and deterministic delegate fixtures).
    if (event.type == NSEventTypeLeftMouseDown || event.type == NSEventTypeLeftMouseDragged) buttons |= 1;
    if (event.type == NSEventTypeLeftMouseUp) buttons &= ~NSUInteger(1);
    uint32_t keys = 0;
    if (buttons & 1) keys |= 0x01;
    if (buttons & 2) keys |= 0x02;
    if (buttons & 4) keys |= 0x10;
    if (flags & NSEventModifierFlagShift) keys |= 0x04;
    if (flags & NSEventModifierFlagControl) keys |= 0x08;
    if (flags & NSEventModifierFlagOption) keys |= 0x20;
    if (flags & NSEventModifierFlagCommand) keys |= 0x40;
    return keys;
}

bool CanReceiveAppleDrag(JaliumPlatformWindow* window)
{
    return NSThread.isMainThread && IsLiveWindow(window) && !window->destroying &&
        window->enabled && window->visible && window->window.visible;
}

void CancelAppleDragSource(const std::shared_ptr<JaliumAppleDragSource>& source)
{
    if (!source) return;
    // A completed operation keeps its result when its completion callback
    // closes the window. An interrupted operation returns cancellation.
    if (source->running) {
        source->performedEffect = JALIUM_DRAG_EFFECT_NONE;
        if (source->session) {
            NSEvent* escape = [NSEvent keyEventWithType:NSEventTypeKeyDown location:NSZeroPoint
                modifierFlags:0 timestamp:NSProcessInfo.processInfo.systemUptime
                windowNumber:source->window.windowNumber context:nil characters:@"\x1b"
                charactersIgnoringModifiers:@"\x1b" isARepeat:NO keyCode:53];
            [NSApp postEvent:escape atStart:YES];
        }
    }
    source->running = false;
    source->feedback = nullptr; source->query = nullptr; source->userData = nullptr;
}

void CancelAppleDrag(JaliumPlatformWindow* window)
{
    window->dragTargetActive = false;
    ++window->dragTargetGeneration;
    window->dragTargetNativeSequence = 0;
    window->dragTargetPasteboard = nil;
    window->dragTargetSource = nil;
    window->dragSession = 0;
    window->dragEffect = JALIUM_DRAG_EFFECT_NONE;
    CancelAppleDragSource(window->dragSource);
}

std::shared_ptr<JaliumAppleDragSource> ActiveAppleDragSource(
    JaliumPlatformWindow* window, NSDraggingSession* session)
{
    if (!CanReceiveAppleDrag(window)) return {};
    auto source = window->dragSource;
    if (!session || !source || !source->running || source->window != window->window ||
        [window->retiredDragSources containsObject:session] ||
        (source->session && source->session != session)) return {};
    return source;
}

std::shared_ptr<JaliumAppleDragSource> AppleDragSourceForView(id candidate)
{
    JaliumPlatformWindow* owner = nullptr;
    {
        std::scoped_lock lock(g_windowsMutex);
        for (auto* peer : g_windows)
            if (peer->view == candidate) { owner = peer; break; }
    }
    return CanReceiveAppleDrag(owner) && owner->dragSource && owner->dragSource->running
        ? owner->dragSource : nullptr;
}

bool AppleDragCancelled(id candidate)
{
    auto source = AppleDragSourceForView(candidate);
    return source && source->cancelRequested;
}

JaliumDragContinueAction QueryAppleDragSource(JaliumPlatformWindow* window,
    const std::shared_ptr<JaliumAppleDragSource>& source, NSEvent* event, NSPoint screenPoint)
{
    if (!source->query || !source->running) return JALIUM_DRAG_CONTINUE;
    bool escape = event.type == NSEventTypeKeyDown && event.keyCode == 53;
    JaliumDragContinueAction action = source->query(AppleDragKeyStates(event) & 0x3f,
        escape ? 1 : 0, source->userData);
    if (!IsLiveWindow(window, source->window) || window->dragSource != source || !source->running)
        return JALIUM_DRAG_CANCEL;
    // AppKit's private tracking loop can bypass a local event monitor and
    // continue preparing the destination before consuming the posted Escape.
    // Retain Cancel so operation masks, owned targets and completion agree.
    if (action == JALIUM_DRAG_CANCEL) {
        source->cancelRequested = true;
        source->feedbackEffect = JALIUM_DRAG_EFFECT_NONE;
    }
    if (action == JALIUM_DRAG_CANCEL && !escape) {
        NSEvent* cancel = [NSEvent keyEventWithType:NSEventTypeKeyDown location:NSZeroPoint
            modifierFlags:0 timestamp:NSProcessInfo.processInfo.systemUptime windowNumber:source->window.windowNumber
            context:nil characters:@"\x1b" charactersIgnoringModifiers:@"\x1b" isARepeat:NO keyCode:53];
        [NSApp postEvent:cancel atStart:YES];
    } else if (action == JALIUM_DRAG_DROP && event.type != NSEventTypeLeftMouseUp) {
        NSEvent* release = [NSEvent mouseEventWithType:NSEventTypeLeftMouseUp
            location:[source->window convertPointFromScreen:screenPoint] modifierFlags:event.modifierFlags
            timestamp:NSProcessInfo.processInfo.systemUptime windowNumber:source->window.windowNumber context:nil
            eventNumber:0 clickCount:1 pressure:0];
        [NSApp postEvent:release atStart:YES];
    }
    return action;
}

void DispatchDragEvent(JaliumPlatformWindow* window,id<NSDraggingInfo> info,
    JaliumEventType type,const char* dataMime=nullptr,const uint8_t* data=nullptr,
    uint32_t dataSize=0)
{
    if(!CanReceiveAppleDrag(window))return;
    NSPoint point=info ? [(NSView*)window->view convertPoint:info.draggingLocation fromView:nil] : NSZeroPoint;
    std::string types=info ? PasteboardTypesUtf8(info.draggingPasteboard) : std::string();
    if(type==JALIUM_EVENT_DRAG_ENTER) {
        ++window->dragTargetGeneration;
        window->dragTargetNativeSequence = static_cast<uint64_t>(info.draggingSequenceNumber);
        // AppKit reuses the native sequence when a drag reenters a view. The
        // public response token identifies this visit, including reentrant
        // callbacks, so a retired response cannot select its successor's effect.
        window->dragSession = g_nextAppleDragTargetId.fetch_add(1, std::memory_order_relaxed);
        if (!window->dragSession)
            window->dragSession = g_nextAppleDragTargetId.fetch_add(1, std::memory_order_relaxed);
        window->dragTargetPasteboard = info.draggingPasteboard;
        window->dragTargetSource = [info respondsToSelector:@selector(draggingSource)] ? info.draggingSource : nil;
        window->dragTargetActive = true;
        window->dragEffect = JALIUM_DRAG_EFFECT_NONE;
    }
    JaliumPlatformEvent event{};event.type=type;
    event.drag.x=point.x*window->scale;event.drag.y=point.y*window->scale;
    event.drag.keyStates = AppleDragKeyStates(NSApp.currentEvent);
    event.drag.allowedEffects=EffectsFromOperation(info.draggingSourceOperationMask);
    event.drag.sessionId=window->dragSession;event.drag.mimeTypes=types.c_str();
    event.drag.dataMimeType=dataMime;event.drag.data=data;event.drag.dataSize=dataSize;
    uint64_t generation = window->dragTargetGeneration;
    DispatchWindowEvent(window,event);
    if (!CanReceiveAppleDrag(window) || window->dragTargetGeneration != generation ||
        window->dragSession != event.drag.sessionId || !window->dragTargetActive) return;
    auto source = AppleDragSourceForView(window->dragTargetSource);
    if (!source) return;
    source->feedbackEffect = source->cancelRequested || type == JALIUM_EVENT_DRAG_LEAVE ? JALIUM_DRAG_EFFECT_NONE :
        window->dragEffect & event.drag.allowedEffects;
    if (source->feedback) source->feedback(source->feedbackEffect, source->userData);
}
#endif

#if !TARGET_OS_OSX
UIView* AcquireRootView()
{
    {std::scoped_lock lock(g_windowsMutex);
        for(auto& root:g_sceneRoots)if(root.view&&root.claims==0){++root.claims;return root.view;}}
    if (g_rootView && [g_rootView isKindOfClass:[UIView class]]) return g_rootView;
    for (UIScene* scene in UIApplication.sharedApplication.connectedScenes) {
        if (![scene isKindOfClass:[UIWindowScene class]]) continue;
        for (UIWindow* window in ((UIWindowScene*)scene).windows) {
            if (window.isKeyWindow && window.rootViewController.view)
                return window.rootViewController.view;
        }
    }
    return nil;
}

void ReleaseRootView(UIView* view)
{
    if(!view)return;std::scoped_lock lock(g_windowsMutex);
    for(auto& root:g_sceneRoots)if(root.view==view&&root.claims){--root.claims;break;}
}
#endif

} // namespace

@interface JaliumDisplayLinkTarget : NSObject
@property(nonatomic,assign) JaliumTimer* timer;
- (void)displayLinkTick:(CADisplayLink*)link;
@end
@implementation JaliumDisplayLinkTarget
- (void)displayLinkTick:(CADisplayLink*)link { FireTimer(_timer); (void)link; }
@end

#if TARGET_OS_OSX

static bool QueryWindowAccessibilityInfo(JaliumPlatformWindow* window, JaliumAccessibilityRequest* request);
static id QueryWindowAccessibilityButton(JaliumPlatformWindow* window, int32_t kind);
static bool QueryWindowPopupKeyboard(JaliumPlatformWindow* window);

static bool CanWriteWindowAccessibility(JaliumPlatformWindow* window)
{
    return NSThread.isMainThread && window && IsLiveWindow(window) && !window->destroying &&
        window->enabled && window->visible && (window->window.visible || window->window.miniaturized);
}

static bool CanChangeAccessibilityWindowFrame(JaliumPlatformWindow* window)
{
    return CanWriteWindowAccessibility(window) && !window->window.miniaturized &&
        !window->fullScreenTransition && !window->appKitZooming && !window->applyingWindowState &&
        !window->miniaturizing && !window->deminiaturizing &&
        !(window->window.styleMask & NSWindowStyleMaskFullScreen);
}

static NSSize ConstrainAccessibilityFrameSize(NSWindow* window, NSSize requested)
{
    NSRect content = [window contentRectForFrameRect:NSMakeRect(0, 0, requested.width, requested.height)];
    NSSize minimum = window.contentMinSize, maximum = window.contentMaxSize;
    content.size.width = std::clamp(content.size.width, minimum.width, maximum.width);
    content.size.height = std::clamp(content.size.height, minimum.height, maximum.height);
    return [window frameRectForContentRect:content].size;
}

@interface JaliumAppleWindow : NSWindow
@property(nonatomic, assign) JaliumPlatformWindow* jaliumOwner;
@property(nonatomic) BOOL queryingPopupKeyboard;
@property(nonatomic, weak) NSWindow* keyWindowBeforeMouseDown;
@property(nonatomic) uint64_t responderFocusSequence;
@property(nonatomic, weak) NSView* responderFocusView;
@property(nonatomic) BOOL responderFocusState;
@end

static BOOL PerformNativeSheetEditingEquivalent(JaliumAppleWindow* owner, NSWindow* sheet, NSEvent* event)
{
    JaliumAppleWindow* __attribute__((objc_precise_lifetime)) keepAlive = owner;
    if (event.type != NSEventTypeKeyDown || !(event.modifierFlags & NSEventModifierFlagCommand) ||
        (event.modifierFlags & (NSEventModifierFlagControl | NSEventModifierFlagOption))) return NO;
    NSString* key = event.charactersIgnoringModifiers.lowercaseString;
    bool shift = (event.modifierFlags & NSEventModifierFlagShift) != 0;
    SEL action = nullptr;
    if ([key isEqualToString:@"z"]) action = shift ? @selector(redo:) : @selector(undo:);
    else if (!shift) {
        if ([key isEqualToString:@"a"]) action = @selector(selectAll:);
        else if ([key isEqualToString:@"c"]) action = @selector(copy:);
        else if ([key isEqualToString:@"x"]) action = @selector(cut:);
        else if ([key isEqualToString:@"v"]) action = @selector(paste:);
    }
    if (!action) return NO;
    NSResponder* firstResponder = sheet.firstResponder;
    NSResponder* target = firstResponder;
    while (target && target != sheet && ![target respondsToSelector:action]) target = target.nextResponder;
    if (!target || target == sheet) return NO;
    NSWindow* targetWindow = [target isKindOfClass:NSView.class] ? [(NSView*)target window] :
        [target isKindOfClass:NSWindow.class] ? (NSWindow*)target : nil;
    if (targetWindow != sheet || [targetWindow isKindOfClass:JaliumAppleWindow.class]) return NO;
    JaliumPlatformWindow* platform = owner.jaliumOwner;
    auto current = [&] {
        if (!IsLiveWindow(platform, owner) || !platform->enabled) return false;
        NSWindow* leaf = owner.attachedSheet;
        while (leaf.attachedSheet) leaf = leaf.attachedSheet;
        if (leaf != sheet || sheet.firstResponder != firstResponder) return false;
        NSResponder* responder = firstResponder;
        while (responder && responder != sheet && responder != target) responder = responder.nextResponder;
        return responder == target && (![target isKindOfClass:NSView.class] || [(NSView*)target window] == sheet);
    };
    if (!current()) return YES;
    // Bound owner events bypass NSApplication's menu pass, and the panel need
    // not be the application's key window. Resolve only its native responder
    // chain and preserve AppKit's editing validation; never reach the document
    // or file commands behind the panel as a fallback.
    NSMenuItem* item = [[NSMenuItem alloc] initWithTitle:@"" action:action keyEquivalent:key];
    item.target = target;
    BOOL allowed = YES;
    if ([target respondsToSelector:@selector(validateMenuItem:)])
        allowed = [(id<NSMenuItemValidation>)target validateMenuItem:item];
    else if ([target respondsToSelector:@selector(validateUserInterfaceItem:)])
        allowed = [(id<NSUserInterfaceValidations>)target validateUserInterfaceItem:item];
    // Validation may replace focus, detach the sheet, disable or destroy the
    // owner. Retire this key rather than executing or rerouting its old action.
    if (!current()) return YES;
    if (!allowed) return NO;
    return [NSApp sendAction:action to:target from:sheet];
}

@implementation JaliumAppleWindow
- (void)close {
    // SDK initialization can publish this object before ARC ownership has been
    // configured. Finish that SDK call before honoring a synchronous close.
    if (AppleWindowCreationScope::DeferClose(self)) return;
    [super close];
}
- (BOOL)makeFirstResponder:(NSResponder*)responder {
    JaliumAppleWindow* __attribute__((objc_precise_lifetime)) keepAlive = self;
    ++_responderFocusSequence;
    JaliumPlatformWindow* owner = _jaliumOwner;
    NSView* view = owner && IsLiveWindow(owner, self) && !owner->destroying ? (NSView*)owner->view : nil;
    auto current = [&](uint64_t sequence) {
        NSWindow* actualWindow = view.window;
        return sequence == _responderFocusSequence && _jaliumOwner == owner && owner &&
            IsLiveWindow(owner, self) && !owner->destroying && (NSView*)owner->view == view && actualWindow == self;
    };
    if (view && _responderFocusView != view) {
        uint64_t sequence = _responderFocusSequence;
        bool before = self.firstResponder == view;
        if (current(sequence)) { _responderFocusView = view; _responderFocusState = before; }
    }
    BOOL accepted = [super makeFirstResponder:responder];
    uint64_t sequence = _responderFocusSequence;
    if (!view || !current(sequence)) return accepted;
    bool after = self.firstResponder == view;
    if (current(sequence)) {
        // NSTextField may select its field editor through a nested call. Keep
        // the last acknowledged surface state across that SDK handover.
        bool changed = _responderFocusState != after;
        _responderFocusView = view; _responderFocusState = after;
        if (changed) DispatchSimple(owner, after ? JALIUM_EVENT_RESPONDER_FOCUS_GAINED : JALIUM_EVENT_RESPONDER_FOCUS_LOST);
    }
    (void)keepAlive;
    return accepted;
}
- (void)layoutIfNeeded {
    JaliumAppleWindow* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    auto* owner = _jaliumOwner;
    bool registered = owner && IsLiveWindow(owner, self);
    // Resolve embedding callbacks before AppKit enters its atomic layout.
    // A retired original must not continue through that SDK layout pass.
    AlignAppleTitleBarButtons(owner);
    if (registered && (_jaliumOwner != owner || !IsLiveWindow(owner, self))) return;
    [super layoutIfNeeded];
    AlignAppleTitleBarButtons(_jaliumOwner);
}
- (BOOL)isAccessibilitySelectorAllowed:(SEL)selector {
    if (selector == @selector(setAccessibilityFrame:))
        return CanChangeAccessibilityWindowFrame(_jaliumOwner);
    if (selector == @selector(setAccessibilityMinimized:))
        return CanChangeAccessibilityWindowFrame(_jaliumOwner)
            ? (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MINIMIZABLE) != 0
            : CanWriteWindowAccessibility(_jaliumOwner) && self.miniaturized &&
                !_jaliumOwner->fullScreenTransition && !_jaliumOwner->appKitZooming && !_jaliumOwner->applyingWindowState &&
                !_jaliumOwner->miniaturizing && !_jaliumOwner->deminiaturizing;
    if (selector == @selector(setAccessibilityFocused:))
        return CanWriteWindowAccessibility(_jaliumOwner) && self.canBecomeKeyWindow;
    if (selector == @selector(setAccessibilityMain:))
        return CanWriteWindowAccessibility(_jaliumOwner) && self.canBecomeMainWindow;
    return [super isAccessibilitySelectorAllowed:selector];
}
- (BOOL)respondsToSelector:(SEL)selector {
    if (selector == @selector(setAccessibilityFrame:) || selector == @selector(setAccessibilityMinimized:) ||
        selector == @selector(setAccessibilityFocused:) || selector == @selector(setAccessibilityMain:))
        return [self isAccessibilitySelectorAllowed:selector];
    return [super respondsToSelector:selector];
}
- (BOOL)accessibilityIsAttributeSettable:(NSAccessibilityAttributeName)attribute {
    // NSWindow's legacy attribute metadata still advertises Minimized from
    // its style mask alone. Keep that client path consistent with the modern
    // selectors and our managed enabled/visible state.
    if ([attribute isEqualToString:NSAccessibilityPositionAttribute])
        return CanChangeAccessibilityWindowFrame(_jaliumOwner);
    if ([attribute isEqualToString:NSAccessibilitySizeAttribute])
        return CanChangeAccessibilityWindowFrame(_jaliumOwner) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_RESIZABLE) != 0;
    if ([attribute isEqualToString:NSAccessibilityMinimizedAttribute])
        return [self isAccessibilitySelectorAllowed:@selector(setAccessibilityMinimized:)];
    if ([attribute isEqualToString:NSAccessibilityFocusedAttribute])
        return [self isAccessibilitySelectorAllowed:@selector(setAccessibilityFocused:)];
    if ([attribute isEqualToString:NSAccessibilityMainAttribute])
        return [self isAccessibilitySelectorAllowed:@selector(setAccessibilityMain:)];
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    return [super accessibilityIsAttributeSettable:attribute];
#pragma clang diagnostic pop
}
- (void)setAccessibilityFrame:(NSRect)frame {
    if (!CanChangeAccessibilityWindowFrame(_jaliumOwner) ||
        !std::isfinite(frame.origin.x) || !std::isfinite(frame.origin.y) ||
        !std::isfinite(frame.size.width) || !std::isfinite(frame.size.height) ||
        frame.size.width <= 0 || frame.size.height <= 0 ||
        !std::isfinite(NSMaxX(frame)) || !std::isfinite(NSMaxY(frame))) return;
    // Use NSWindow's real geometry setters for both frame styles. Inherited AX
    // setters can leave the actual window unchanged; all clients need the same
    // constraints and callbacks.
    if (!(_jaliumOwner->style & JALIUM_WINDOW_STYLE_RESIZABLE)) {
        frame.size = self.frame.size;
    } else {
        frame.size = ConstrainAccessibilityFrameSize(self, frame.size);
    }
    // Resize at the current top-left first. Borderless setFrame: omits the
    // move notification, so a combined edit must finish with AppKit's origin
    // setter after the size is final. Its event then has the final top-left.
    NSRect before = self.frame;
    if (!NSEqualSizes(frame.size, before.size)) {
        NSRect resized = before;
        resized.size = frame.size;
        resized.origin.y = NSMaxY(before) - frame.size.height;
        [self setFrame:resized display:YES];
        // A resize callback may close the window or issue newer geometry. Do
        // not apply the old combined edit's move over that callback's result.
        if (!_jaliumOwner || !CanChangeAccessibilityWindowFrame(_jaliumOwner) ||
            !NSEqualRects(self.frame, resized)) return;
    }
    if (!_jaliumOwner || !CanChangeAccessibilityWindowFrame(_jaliumOwner)) return;
    if (!NSEqualPoints(frame.origin, self.frame.origin)) [self setFrameOrigin:frame.origin];
}
- (void)accessibilitySetValue:(id)value forAttribute:(NSAccessibilityAttributeName)attribute {
    bool position = [attribute isEqualToString:NSAccessibilityPositionAttribute];
    bool size = [attribute isEqualToString:NSAccessibilitySizeAttribute];
    if (position || size) {
        if (!CanChangeAccessibilityWindowFrame(_jaliumOwner) || ![value isKindOfClass:NSValue.class] ||
            (size && !(_jaliumOwner->style & JALIUM_WINDOW_STYLE_RESIZABLE))) return;
        NSRect frame = self.frame;
        if (position) {
            if (std::strcmp([value objCType], @encode(NSPoint)) != 0) return;
            // AppKit's in-process NSValue position is the frame's bottom-left;
            // ApplicationServices performs the external top-left conversion.
            frame.origin = [value pointValue];
        } else {
            if (std::strcmp([value objCType], @encode(NSSize)) != 0) return;
            CGFloat top = NSMaxY(frame);
            frame.size = [value sizeValue];
            if (!std::isfinite(frame.size.width) || !std::isfinite(frame.size.height) ||
                frame.size.width <= 0 || frame.size.height <= 0) return;
            // AXSize does not request a position. Anchor the already-clamped
            // size, rather than moving the upper edge by the clamp delta.
            frame.size = ConstrainAccessibilityFrameSize(self, frame.size);
            frame.origin.y = top - frame.size.height;
        }
        [self setAccessibilityFrame:frame];
        return;
    }
    if ([attribute isEqualToString:NSAccessibilityMinimizedAttribute] ||
        [attribute isEqualToString:NSAccessibilityFocusedAttribute] ||
        [attribute isEqualToString:NSAccessibilityMainAttribute]) {
        if (!CanWriteWindowAccessibility(_jaliumOwner) || ![value isKindOfClass:NSNumber.class] ||
            !std::isfinite([value doubleValue])) return;
        BOOL requested = [value boolValue];
        if ([attribute isEqualToString:NSAccessibilityMinimizedAttribute]) [self setAccessibilityMinimized:requested];
        else if ([attribute isEqualToString:NSAccessibilityFocusedAttribute]) [self setAccessibilityFocused:requested];
        else [self setAccessibilityMain:requested];
        return;
    }
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    [super accessibilitySetValue:value forAttribute:attribute];
#pragma clang diagnostic pop
}
- (void)setAccessibilityMinimized:(BOOL)minimized {
    if (![self isAccessibilitySelectorAllowed:@selector(setAccessibilityMinimized:)] ||
        self.miniaturized == minimized) return;
    ApplyWindowState(_jaliumOwner, minimized ? JALIUM_WINDOW_STATE_MINIMIZED : _jaliumOwner->beforeMinimize);
}
- (void)setAccessibilityFocused:(BOOL)focused {
    // AXFocused can select a focusable element with YES; NO cannot unfocus it.
    // resignKeyWindow is an AppKit notification override, not a focus action.
    if (!focused || ![self isAccessibilitySelectorAllowed:@selector(setAccessibilityFocused:)]) return;
    uint64_t generation = _jaliumOwner->selectionGeneration;
    __weak JaliumAppleWindow* weakWindow = self;
    dispatch_async(dispatch_get_main_queue(), ^{
        JaliumAppleWindow* window = weakWindow;
        if (!window || !CanWriteWindowAccessibility(window.jaliumOwner) ||
            window.jaliumOwner->selectionGeneration != generation) return;
        // The generic AppKit setter stores an AX-only value. Activation must
        // reach the real key window, and managed activation handlers may open
        // a modal loop, so return to the AX client before running them.
        jalium_window_activate(window.jaliumOwner);
    });
}
- (void)setAccessibilityMain:(BOOL)main {
    // Match NSWindow's AX main selection: select another window with YES.
    // Calling resignMainWindow directly only clears its notification flag,
    // leaving NSApplication.mainWindow pointing at it and breaking reselection.
    if (!main || ![self isAccessibilitySelectorAllowed:@selector(setAccessibilityMain:)]) return;
    uint64_t generation = _jaliumOwner->selectionGeneration;
    __weak JaliumAppleWindow* weakWindow = self;
    dispatch_async(dispatch_get_main_queue(), ^{
        JaliumAppleWindow* window = weakWindow;
        if (!window || !CanWriteWindowAccessibility(window.jaliumOwner) || !window.canBecomeMainWindow ||
            window.jaliumOwner->selectionGeneration != generation) return;
        RequestWindowSelection(window.jaliumOwner, false);
    });
}
- (BOOL)isAccessibilityFocused {
    return NSThread.isMainThread && _jaliumOwner && IsLiveWindow(_jaliumOwner) &&
        !_jaliumOwner->destroying && self.keyWindow;
}
- (BOOL)isAccessibilityMain {
    return NSThread.isMainThread && _jaliumOwner && IsLiveWindow(_jaliumOwner) &&
        !_jaliumOwner->destroying && self.mainWindow;
}
- (id)accessibilityDefaultButton {
    return QueryWindowAccessibilityButton(_jaliumOwner, JALIUM_AX_DEFAULT_BUTTON) ?: [super accessibilityDefaultButton];
}
- (id)accessibilityCancelButton {
    return QueryWindowAccessibilityButton(_jaliumOwner, JALIUM_AX_CANCEL_BUTTON) ?: [super accessibilityCancelButton];
}
- (id)accessibilityCloseButton {
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner) || _jaliumOwner->destroying) return nil;
    return [super accessibilityCloseButton] ?: QueryWindowAccessibilityButton(_jaliumOwner, JALIUM_AX_CLOSE_BUTTON);
}
- (id)accessibilityMinimizeButton {
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner) || _jaliumOwner->destroying) return nil;
    return [super accessibilityMinimizeButton] ?: QueryWindowAccessibilityButton(_jaliumOwner, JALIUM_AX_MINIMIZE_BUTTON);
}
- (id)accessibilityZoomButton {
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner) || _jaliumOwner->destroying) return nil;
    return [super accessibilityZoomButton] ?: QueryWindowAccessibilityButton(_jaliumOwner, JALIUM_AX_ZOOM_BUTTON);
}
- (BOOL)isAccessibilityEnabled {
    // AppKit has no knowledge of the enabled state managed by ShowDialog.
    return NSThread.isMainThread && _jaliumOwner && !_jaliumOwner->destroying && _jaliumOwner->enabled;
}
- (BOOL)isAccessibilityModal {
    JaliumAccessibilityRequest request{};
    if (QueryWindowAccessibilityInfo(_jaliumOwner, &request))
        return (request.flags & JALIUM_AX_MODAL) != 0;
    return [super isAccessibilityModal];
}
- (NSAccessibilitySubrole)accessibilitySubrole {
    bool popup = _jaliumOwner && (_jaliumOwner->style & JALIUM_WINDOW_STYLE_POPUP);
    JaliumAccessibilityRequest request{};
    if (QueryWindowAccessibilityInfo(_jaliumOwner, &request)) {
        if (request.flags & JALIUM_AX_DIALOG) return NSAccessibilityDialogSubrole;
        // AppKit infers a dialog when canBecomeMainWindow returns NO. A
        // disabled ordinary owner remains a standard window during modality.
        if (!popup) return NSAccessibilityStandardWindowSubrole;
    }
    return [super accessibilitySubrole];
}
- (NSString*)accessibilityRoleDescription {
    bool popup = _jaliumOwner && (_jaliumOwner->style & JALIUM_WINDOW_STYLE_POPUP);
    JaliumAccessibilityRequest request{};
    if (QueryWindowAccessibilityInfo(_jaliumOwner, &request)) {
        if (request.flags & JALIUM_AX_DIALOG)
            return NSAccessibilityRoleDescription(self.accessibilityRole, NSAccessibilityDialogSubrole);
        if (!popup)
            return NSAccessibilityRoleDescription(self.accessibilityRole, NSAccessibilityStandardWindowSubrole);
    }
    return [super accessibilityRoleDescription];
}
- (BOOL)canBecomeKeyWindow {
    auto* owner = _jaliumOwner;
    if (!owner || !owner->enabled) return NO;
    if (!(owner->style & JALIUM_WINDOW_STYLE_INPUT_TRANSPARENT)) return YES;
    if (!(owner->style & JALIUM_WINDOW_STYLE_POPUP) || !NSThread.isMainThread ||
        _queryingPopupKeyboard || !IsLiveWindow(owner, self) || owner->destroying || !owner->visible) return NO;
    JaliumAppleWindow* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    JaliumAppleView* view = owner->view;
    NSWindow* key = NSApp.keyWindow;
    auto style = owner->style;
    auto generation = owner->selectionGeneration;
    BOOL eligible = NO;
    _queryingPopupKeyboard = YES;
    @try { eligible = QueryWindowPopupKeyboard(owner); }
    @catch (NSException*) { eligible = NO; }
    @finally { _queryingPopupKeyboard = NO; }
    // The managed query can hide, disable, reparent, or destroy its host.
    // Never dereference the original owner until its identity is revalidated.
    return eligible && _jaliumOwner == owner && IsLiveWindow(owner, self) &&
        !owner->destroying && owner->enabled && owner->visible && owner->view == view &&
        owner->style == style && owner->selectionGeneration == generation && NSApp.keyWindow == key;
}
- (BOOL)canBecomeMainWindow { return _jaliumOwner && _jaliumOwner->enabled &&
    !(_jaliumOwner->style & JALIUM_WINDOW_STYLE_POPUP); }
- (BOOL)validateUserInterfaceItem:(id<NSValidatedUserInterfaceItem>)item {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return NO;
    SEL action = item.action;
    if (action == @selector(performClose:) || action == @selector(close))
        return (_jaliumOwner->style & JALIUM_WINDOW_STYLE_CLOSABLE) != 0;
    BOOL changingFrame = _jaliumOwner->fullScreenTransition || _jaliumOwner->appKitZooming ||
        _jaliumOwner->applyingWindowState || _jaliumOwner->miniaturizing || _jaliumOwner->deminiaturizing;
    if (action == @selector(performMiniaturize:) || action == @selector(miniaturize:))
        return !changingFrame && !self.miniaturized && !(self.styleMask & NSWindowStyleMaskFullScreen) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MINIMIZABLE);
    if (action == @selector(zoom:) || action == @selector(performZoom:))
        return !changingFrame && !self.miniaturized && !(self.styleMask & NSWindowStyleMaskFullScreen) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE);
    if (action == @selector(toggleFullScreen:))
        return !changingFrame && !self.miniaturized &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE);
    return [super validateUserInterfaceItem:item];
}
- (BOOL)validateMenuItem:(NSMenuItem*)item {
    SEL action = item.action;
    if (action == @selector(toggleFullScreen:) &&
        ([item.title isEqualToString:@"Enter Full Screen"] || [item.title isEqualToString:@"Exit Full Screen"]))
        item.title = (_jaliumOwner && _jaliumOwner->state == JALIUM_WINDOW_STATE_FULLSCREEN)
            ? @"Exit Full Screen" : @"Enter Full Screen";
    if (!_jaliumOwner || !_jaliumOwner->enabled || action == @selector(performClose:) || action == @selector(close) ||
        action == @selector(performMiniaturize:) || action == @selector(miniaturize:) ||
        action == @selector(zoom:) || action == @selector(performZoom:) || action == @selector(toggleFullScreen:))
        return [self validateUserInterfaceItem:item];
    return [super validateMenuItem:item];
}
- (void)miniaturize:(id)sender {
    auto* owner = _jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = self;
    if (!owner || !IsLiveWindow(owner, nativeWindow) || owner->miniaturizing) return;
    bool minimized = nativeWindow.miniaturized;
    if (!IsLiveWindow(owner, nativeWindow) || owner->miniaturizing || minimized) return;
    // Cover native chrome/menu actions as well as the platform API. Begin
    // before AppKit's will-miniaturize observers can request a newer state.
    if (!BeginWindowMinimize(owner)) return;
    uint64_t sequence = owner->miniaturizationSequence;
    uint64_t request = owner->pendingMiniaturizationRequest;
    [super miniaturize:sender];
    if (!IsLiveWindow(owner, nativeWindow) || sequence != owner->miniaturizationSequence ||
        request != owner->pendingMiniaturizationRequest) return;
    // AppKit may return before either acknowledgement. Recover from the real
    // native state if no start notification was delivered to our delegate.
    ScheduleWindowMinimizationRecovery(owner);
}
- (void)deminiaturize:(id)sender {
    auto* owner = _jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = self;
    if (!owner || !IsLiveWindow(owner, nativeWindow) || owner->destroying ||
        (owner->deminiaturizing && !owner->pendingDeminiaturizationStart)) return;
    if (!owner->pendingDeminiaturizationStart) {
        uint64_t request = owner->stateRequestSequence;
        bool minimized = nativeWindow.miniaturized;
        if (!IsLiveWindow(owner, nativeWindow) || owner->destroying || owner->deminiaturizing ||
            owner->stateRequestSequence != request) return;
        if (!minimized) {
            [super deminiaturize:sender];
            return;
        }
        owner->requestedState = owner->beforeMinimize;
        owner->pendingDeminiaturizationRequest = ++owner->stateRequestSequence;
        ++owner->deminiaturizationSequence;
        owner->deminiaturizing = true;
    }
    owner->pendingDeminiaturizationStart = false;
    uint64_t sequence = owner->deminiaturizationSequence;
    [super deminiaturize:sender];
    if (IsLiveWindow(owner, nativeWindow) && !owner->destroying &&
        owner->deminiaturizationSequence == sequence && owner->deminiaturizing)
        ScheduleWindowDeminiaturizationRecovery(owner);
}
- (void)performMiniaturize:(id)sender {
    if (!_jaliumOwner || !_jaliumOwner->enabled ||
        !(_jaliumOwner->style & JALIUM_WINDOW_STYLE_MINIMIZABLE)) return;
    // Borderless windows have no native button for performMiniaturize to flash.
    // Use the same state path as their managed caption button and Command-M.
    if (_jaliumOwner->style & JALIUM_WINDOW_STYLE_BORDERLESS)
        ApplyWindowState(_jaliumOwner, JALIUM_WINDOW_STATE_MINIMIZED);
    else [super performMiniaturize:sender];
}
- (void)performClose:(id)sender {
    if (!_jaliumOwner || !_jaliumOwner->enabled ||
        !(_jaliumOwner->style & JALIUM_WINDOW_STYLE_CLOSABLE)) return;
    // AppKit's implementation requires a native close button. Custom chrome
    // has none, so send its menu action through the same cancellable request
    // as the managed caption and Command-W. The callback may destroy us.
    if (_jaliumOwner->style & JALIUM_WINDOW_STYLE_BORDERLESS)
        DispatchSimple(_jaliumOwner, JALIUM_EVENT_CLOSE_REQUESTED);
    else [super performClose:sender];
}
- (BOOL)isZoomed {
    if (_jaliumOwner && _jaliumOwner->appKitZooming) return [super isZoomed];
    return _jaliumOwner && (_jaliumOwner->state == JALIUM_WINDOW_STATE_MAXIMIZED ||
    (_jaliumOwner->state == JALIUM_WINDOW_STATE_MINIMIZED &&
     _jaliumOwner->beforeMinimize == JALIUM_WINDOW_STATE_MAXIMIZED));
}
- (void)zoom:(id)sender {
    auto* owner = _jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = self;
    if (!owner || !IsLiveWindow(owner, nativeWindow) || !owner->enabled ||
        !(owner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE) ||
        owner->fullScreenTransition || owner->appKitZooming) return;
    uint64_t request = owner->stateRequestSequence;
    bool wasVisible = owner->visible;
    NSUInteger mask = nativeWindow.styleMask;
    if (!IsLiveWindow(owner, nativeWindow) || owner->stateRequestSequence != request ||
        owner->visible != wasVisible || !owner->enabled ||
        !(owner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE) ||
        (mask & NSWindowStyleMaskFullScreen)) return;
    // A native action accepted by a getter is newer than the framework
    // request that is still validating that getter's returned value.
    request = ++owner->stateRequestSequence;
    auto current = [&] {
        return IsLiveWindow(owner, nativeWindow) && !owner->destroying &&
            owner->stateRequestSequence == request && owner->enabled && owner->visible == wasVisible &&
            (owner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE) &&
            !owner->fullScreenTransition && !owner->appKitZooming;
    };
    if (owner->applyingWindowState || owner->miniaturizing || owner->deminiaturizing) {
        // Preserve AppKit's best-fit Zoom, rather than turning the deferred
        // action into the framework's work-area Fill. A later state request
        // replaces it, and two pending Zoom actions cancel each other.
        bool zoomed = owner->requestedNativeZoom
            ? owner->requestedState == JALIUM_WINDOW_STATE_MAXIMIZED : nativeWindow.zoomed;
        if (!current()) return;
        owner->requestedState = zoomed ? JALIUM_WINDOW_STATE_NORMAL : JALIUM_WINDOW_STATE_MAXIMIZED;
        owner->requestedNativeZoom = true;
        return;
    }
    owner->requestedNativeZoom = false;
    bool zoomed = nativeWindow.zoomed;
    if (!current()) return;
    if (zoomed) {
        ApplyWindowState(owner, JALIUM_WINDOW_STATE_NORMAL);
        return;
    }
    // AppKit's Zoom uses its standard frame and any delegate best-fit frame.
    // Fill / WindowState.Maximized use our exact work-area frame separately.
    if (!CaptureNormalFrame(owner) || !IsLiveWindow(owner, nativeWindow) ||
        owner->stateRequestSequence != request) return;
    owner->applyingState = true;
    owner->appKitZooming = true;
    owner->requestedState = JALIUM_WINDOW_STATE_MAXIMIZED;
    [super zoom:sender];
    if (!IsLiveWindow(owner, nativeWindow)) return;
    NSRect frame = nativeWindow.frame;
    if (!IsLiveWindow(owner, nativeWindow)) return;
    owner->maximizedFrame = frame;
    owner->applyingState = false;
    owner->appKitZooming = false;
    PublishWindowState(owner, JALIUM_WINDOW_STATE_MAXIMIZED);
    if (IsLiveWindow(owner, nativeWindow)) ApplyQueuedWindowState(owner);
}
- (void)sendEvent:(NSEvent*)event {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return;
    if (self.attachedSheet && (event.type == NSEventTypeKeyDown ||
        event.type == NSEventTypeKeyUp || event.type == NSEventTypeFlagsChanged)) {
        // Bound input can still name the owner while a native sheet is open.
        // Keep its keyboard session inside AppKit rather than dispatching to
        // the document responder behind it. Mouse coordinates stay untouched.
        NSWindow* sheet = self.attachedSheet;
        while (sheet.attachedSheet) sheet = sheet.attachedSheet;
        NSEvent* key = [NSEvent keyEventWithType:event.type location:event.locationInWindow
            modifierFlags:event.modifierFlags timestamp:event.timestamp windowNumber:sheet.windowNumber
            context:nil characters:event.type == NSEventTypeFlagsChanged ? @"" : event.characters
            charactersIgnoringModifiers:event.type == NSEventTypeFlagsChanged ? @"" : event.charactersIgnoringModifiers
            isARepeat:event.type == NSEventTypeKeyDown && event.isARepeat keyCode:event.keyCode];
        if (PerformNativeSheetEditingEquivalent(self, sheet, key)) return;
        [sheet sendEvent:key];
        return;
    }
    // AppKit switches the key window before asking the view about first mouse.
    // Save the source for this dispatch only, including nested mouse events.
    if (event.type == NSEventTypeLeftMouseDown && NSThread.isMainThread) {
        JaliumAppleWindow* __attribute__((objc_precise_lifetime)) keepAlive = self;
        NSWindow* previous = _keyWindowBeforeMouseDown;
        _keyWindowBeforeMouseDown = NSApp.active ? NSApp.keyWindow : nil;
        @try { [super sendEvent:event]; }
        @finally { keepAlive.keyWindowBeforeMouseDown = previous; }
        return;
    }
    [super sendEvent:event];
}
- (BOOL)performKeyEquivalent:(NSEvent*)event {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return NO;
    if (self.attachedSheet) {
        NSWindow* sheet = self.attachedSheet;
        while (sheet.attachedSheet) sheet = sheet.attachedSheet;
        NSEvent* key = [NSEvent keyEventWithType:event.type location:event.locationInWindow
            modifierFlags:event.modifierFlags timestamp:event.timestamp windowNumber:sheet.windowNumber
            context:nil characters:event.characters charactersIgnoringModifiers:event.charactersIgnoringModifiers
            isARepeat:event.isARepeat keyCode:event.keyCode];
        return [sheet performKeyEquivalent:key] || PerformNativeSheetEditingEquivalent(self, sheet, key);
    }
    NSString* key = event.charactersIgnoringModifiers.lowercaseString;
    NSUInteger flags = event.modifierFlags;
    if (event.keyCode == 0x30 && (flags & NSEventModifierFlagControl) &&
        !(flags & (NSEventModifierFlagCommand | NSEventModifierFlagOption))) {
        // AppKit consumes Control-Tab for native window tabs before keyDown.
        // Jalium's focusable controls live inside one content responder, so
        // preserve the key for managed focus navigation instead.
        JaliumPlatformEvent managed{}; managed.type = JALIUM_EVENT_KEY_DOWN;
        managed.key.keyCode = 0x09; managed.key.scanCode = event.keyCode;
        managed.key.modifiers = ModifiersFromFlags(flags); managed.key.isRepeat = event.isARepeat;
        DispatchWindowEvent(_jaliumOwner, managed);
        return YES;
    }
    if ((flags & NSEventModifierFlagCommand) &&
        !(flags & (NSEventModifierFlagOption | NSEventModifierFlagShift))) {
        if ([key isEqualToString:@"w"] && !(flags & NSEventModifierFlagControl) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_CLOSABLE)) {
            // Document hosts can bind Command-W to close a tab. Consult their
            // native menu before falling back to a cancellable window close.
            if ([NSApp.mainMenu performKeyEquivalent:event]) return YES;
            DispatchSimple(_jaliumOwner, JALIUM_EVENT_CLOSE_REQUESTED);
            return YES;
        }
        if ([key isEqualToString:@"m"] && !(flags & NSEventModifierFlagControl) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MINIMIZABLE)) {
            ApplyWindowState(_jaliumOwner, JALIUM_WINDOW_STATE_MINIMIZED);
            return YES;
        }
        if ([key isEqualToString:@"f"] && (flags & NSEventModifierFlagControl) &&
            (_jaliumOwner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE)) {
            ApplyWindowState(_jaliumOwner,
                _jaliumOwner->state == JALIUM_WINDOW_STATE_FULLSCREEN
                    ? _jaliumOwner->beforeFullScreen : JALIUM_WINDOW_STATE_FULLSCREEN);
            return YES;
        }
    }
    return [super performKeyEquivalent:event];
}
@end

@interface JaliumAppleWindowMenuTarget : NSObject <NSMenuItemValidation>
@property(nonatomic, weak) JaliumAppleWindow* window;
@end

@implementation JaliumAppleWindowMenuTarget
- (JaliumAppleWindow*)validWindow {
    JaliumAppleWindow* window = _window;
    auto* owner = window.jaliumOwner;
    return owner && IsLiveWindow(owner, window) && owner->enabled && owner->visible && window.visible
        ? window : nil;
}
- (BOOL)validateMenuItem:(NSMenuItem*)item {
    JaliumAppleWindow* window = [self validWindow];
    return window && [window validateMenuItem:item];
}
- (void)performMiniaturize:(id)sender {
    [[self validWindow] performMiniaturize:sender];
}
- (void)zoom:(id)sender { [[self validWindow] zoom:sender]; }
- (void)performClose:(id)sender { [[self validWindow] performClose:sender]; }
- (void)toggleFullScreen:(id)sender {
    JaliumAppleWindow* window = [self validWindow];
    auto* owner = window.jaliumOwner;
    if (owner && (owner->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE))
        ApplyWindowState(owner, owner->state == JALIUM_WINDOW_STATE_FULLSCREEN
            ? owner->beforeFullScreen : JALIUM_WINDOW_STATE_FULLSCREEN);
}
@end

static NSMenu* CreateAppleWindowMenu(JaliumAppleWindowMenuTarget* target)
{
    NSMenu* menu = [[NSMenu alloc] initWithTitle:@"Window"];
    SEL actions[] = {@selector(performMiniaturize:), @selector(zoom:), @selector(toggleFullScreen:), @selector(performClose:)};
    NSString* titles[] = {@"Minimize", @"Zoom", @"Enter Full Screen", @"Close"};
    NSString* keys[] = {@"m", @"", @"f", @"w"};
    for (int index = 0; index < 4; ++index) {
        NSMenuItem* item = nil;
        // Preserve the host's labels, localization and key equivalents. An
        // explicit target keeps a menu for a secondary window on that window.
        for (NSMenuItem* candidate in NSApp.windowsMenu.itemArray)
            if (candidate.action == actions[index]) { item = candidate.copy; break; }
        if (!item) {
            item = [[NSMenuItem alloc] initWithTitle:titles[index] action:actions[index] keyEquivalent:keys[index]];
            if (index == 2) item.keyEquivalentModifierMask = NSEventModifierFlagCommand | NSEventModifierFlagControl;
        }
        item.target = target;
        if (index == 3) [menu addItem:NSMenuItem.separatorItem];
        [menu addItem:item];
    }
    return menu;
}

static NSCursor* CursorForShape(JaliumCursorShape shape)
{
    switch (shape) {
        case JALIUM_CURSOR_HAND: return NSCursor.pointingHandCursor;
        case JALIUM_CURSOR_IBEAM: return NSCursor.IBeamCursor;
        case JALIUM_CURSOR_CROSSHAIR: return NSCursor.crosshairCursor;
        case JALIUM_CURSOR_RESIZE_ALL: return NSCursor.openHandCursor;
        case JALIUM_CURSOR_NOT_ALLOWED: return NSCursor.operationNotAllowedCursor;
        default: break;
    }
    if (@available(macOS 15.0, *)) {
        switch (shape) {
            case JALIUM_CURSOR_RESIZE_NS: return NSCursor.rowResizeCursor;
            case JALIUM_CURSOR_RESIZE_EW: return NSCursor.columnResizeCursor;
            case JALIUM_CURSOR_RESIZE_NESW:
                return [NSCursor frameResizeCursorFromPosition:NSCursorFrameResizePositionTopRight
                    inDirections:NSCursorFrameResizeDirectionsAll];
            case JALIUM_CURSOR_RESIZE_NWSE:
                return [NSCursor frameResizeCursorFromPosition:NSCursorFrameResizePositionTopLeft
                    inDirections:NSCursorFrameResizeDirectionsAll];
            default: break;
        }
    }
    return NSCursor.arrowCursor;
}

static BOOL IsAppleTextServiceType(NSPasteboardType type)
{
    // AppKit still passes the legacy alias when invoking system Services.
    return [type isEqualToString:NSPasteboardTypeString] || [type isEqualToString:@"NSStringPboardType"];
}

@interface JaliumAppleView : NSView <NSTextInputClient,NSDraggingDestination,NSDraggingSource,NSUserInterfaceValidations>
@property(nonatomic, readonly) uint64_t geometryRevision;
@property(nonatomic, assign) JaliumPlatformWindow* jaliumOwner;
@property(nonatomic, strong) NSMutableAttributedString* markedText;
@property(nonatomic, copy) NSString* surroundingText;
@property(nonatomic) NSRange selectionRange;
@property(nonatomic) NSRange markedReplacementRange;
@property(nonatomic) NSRange markedSelectionRange;
@property(nonatomic) NSRect imeRect;
@property(nonatomic) BOOL imeEnabled;
@property(nonatomic) uint64_t textInputGeneration;
@property(nonatomic) uint64_t markedTextRevision;
@property(nonatomic, strong) id writingToolsAdapter;
@property(nonatomic) BOOL textServicesEnabled;
@property(nonatomic) uint64_t writingToolsGeneration;
@property(nonatomic) BOOL menuEscapeKeyDown;
@property(nonatomic) JaliumCursorShape cursorShape;
@property(nonatomic) BOOL cursorHidden;
@property(nonatomic, strong) NSCursor* shapeCursor;
@property(nonatomic, strong) JaliumAppleAccessibilityBridge* accessibilityBridge;
@property(nonatomic) NSUInteger cursorMouseButtons;
@property(nonatomic, strong) NSTrackingArea* cursorTrackingArea;
- (void)applyCursor;
- (BOOL)canApplyCursorForWindow:(NSWindow*)window;
- (void)restoreCursor;
- (void)noteTabletCursorButton:(NSInteger)button type:(NSEventType)type active:(BOOL)active;
- (BOOL)canDispatchPointerForWindow:(NSWindow*)window owner:(JaliumPlatformWindow*)owner;
- (void)cancelCursorTracking;
- (void)cancelMarkedText;
@end

// One NSView hosts multiple managed editors. Native callbacks may retire
// and reenable that context before returning, including a round trip to the
// same editor. Keep input operations bound to their original identity.
struct AppleTextInputContext {
    __strong JaliumAppleView* view;
    __strong NSWindow* window;
    JaliumPlatformWindow* owner;
    uint64_t generation, selection;
    explicit AppleTextInputContext(JaliumAppleView* client)
        : view(client), window(client.window), owner(client.jaliumOwner),
          generation(client.textInputGeneration),
          selection(owner && IsLiveWindow(owner, window) ? owner->selectionGeneration : 0) {}
    bool IsSameContext() const {
        if (!owner || view.jaliumOwner != owner || !IsLiveWindow(owner, window) ||
            generation != view.textInputGeneration) return false;
        NSWindow* actualWindow = view.window;
        return actualWindow == window && view.jaliumOwner == owner && IsLiveWindow(owner, window) &&
            owner->view == view && selection == owner->selectionGeneration;
    }
    bool IsCurrent() const { return IsSameContext() && owner->enabled && view.imeEnabled; }
};

#include "platform_apple_accessibility.inc"
#include "platform_apple_writing_tools.inc"
#include "platform_apple_gestures.inc"
#include "platform_apple_tablets.inc"

// Only popup hosts share their owner's input. Ordinary owned windows (e.g.
// dialogs) start a separate group even when AppKit gives them a parent.
static NSWindow* PopupInputOwner(NSWindow* window)
{
    for (int depth = 0; depth < 4096 && [window isKindOfClass:JaliumAppleWindow.class]; ++depth) {
        auto* owner = ((JaliumAppleWindow*)window).jaliumOwner;
        if (!owner || !IsLiveWindow(owner, window) || owner->destroying || !owner->visible || !owner->enabled)
            return nil;
        if (!(owner->style & JALIUM_WINDOW_STYLE_POPUP)) return window;
        window = window.parentWindow;
    }
    return nil;
}

@implementation JaliumAppleView
- (void)viewWillMoveToWindow:(NSWindow*)window {
    JaliumAppleView* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    auto* owner = _jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) previous = self.window;
    if (owner && _jaliumOwner == owner && previous != window && IsLiveWindow(owner, previous)) {
        InvalidateAppleGestures(owner);
        InvalidateAppleTablets(owner);
    }
    [super viewWillMoveToWindow:window];
}
- (void)beginGestureWithEvent:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleGestureDispatchContext context(self);
    auto result = SendAppleGesture(context, event, 0, 1);
    if (result != AppleGestureDisposition::Retired && context.CanForward())
        [super beginGestureWithEvent:event];
}
- (void)endGestureWithEvent:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleGestureDispatchContext context(self);
    auto result = SendAppleGesture(context, event, 0, 2);
    if (result != AppleGestureDisposition::Retired && context.CanForward())
        [super endGestureWithEvent:event];
}
- (void)magnifyWithEvent:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleGestureDispatchContext context(self);
    auto result = SendAppleGesture(context, event, JALIUM_APPLE_GESTURE_MAGNIFY, 0);
    if (result == AppleGestureDisposition::Unhandled && context.CanForward())
        [super magnifyWithEvent:event];
}
- (void)rotateWithEvent:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleGestureDispatchContext context(self);
    auto result = SendAppleGesture(context, event, JALIUM_APPLE_GESTURE_ROTATE, 0);
    if (result == AppleGestureDisposition::Unhandled && context.CanForward())
        [super rotateWithEvent:event];
}
@synthesize imeEnabled = _imeEnabled;
@synthesize markedText = _markedText;
- (void)setImeEnabled:(BOOL)value {
    if (_imeEnabled != value) { ++_textInputGeneration; _imeEnabled = value; }
}
- (void)setMarkedText:(NSMutableAttributedString*)value {
    ++_markedTextRevision;
    _markedText = value;
}
// NSView geometry can change without an NSWindow notification. Track those
// writes so a getter returning its old value cannot validate an obsolete query.
#define JALIUM_TRACK_VIEW_GEOMETRY(setter, valueType, sameValue) \
- (void)setter:(valueType)value { \
    JaliumAppleView* __attribute__((objc_precise_lifetime)) keepAlive = self; \
    (void)keepAlive; bool changed = !(sameValue); \
    if (changed) ++_geometryRevision; \
    [super setter:value]; \
    if (changed) ++_geometryRevision; \
}
JALIUM_TRACK_VIEW_GEOMETRY(setFrame, NSRect, NSEqualRects([super frame], value))
JALIUM_TRACK_VIEW_GEOMETRY(setFrameOrigin, NSPoint, NSEqualPoints([super frame].origin, value))
JALIUM_TRACK_VIEW_GEOMETRY(setFrameSize, NSSize, NSEqualSizes([super frame].size, value))
JALIUM_TRACK_VIEW_GEOMETRY(setBounds, NSRect, NSEqualRects([super bounds], value))
JALIUM_TRACK_VIEW_GEOMETRY(setBoundsOrigin, NSPoint, NSEqualPoints([super bounds].origin, value))
JALIUM_TRACK_VIEW_GEOMETRY(setBoundsSize, NSSize, NSEqualSizes([super bounds].size, value))
JALIUM_TRACK_VIEW_GEOMETRY(setFrameRotation, CGFloat, [super frameRotation] == value)
JALIUM_TRACK_VIEW_GEOMETRY(setBoundsRotation, CGFloat, [super boundsRotation] == value)
#undef JALIUM_TRACK_VIEW_GEOMETRY
+ (Class)layerClass { return [CAMetalLayer class]; }
- (instancetype)initWithFrame:(NSRect)frame {self=[super initWithFrame:frame];if(self){
    _imeEnabled = YES;
    _selectionRange = NSMakeRange(NSNotFound, 0);
    _markedReplacementRange = NSMakeRange(NSNotFound, 0);
    _shapeCursor = NSCursor.arrowCursor;
    [NSNotificationCenter.defaultCenter addObserver:self
        selector:@selector(scrollerStyleChanged:)
        name:NSPreferredScrollerStyleDidChangeNotification object:nil];
    [NSWorkspace.sharedWorkspace.notificationCenter addObserver:self
        selector:@selector(scrollerStyleChanged:)
        name:NSWorkspaceAccessibilityDisplayOptionsDidChangeNotification object:nil];
    [self registerForDraggedTypes:@[UTTypeData.identifier, UTTypeItem.identifier,
        NSPasteboardTypeHTML, NSPasteboardTypeRTF, NSPasteboardTypeString,NSPasteboardTypeURL,
        NSPasteboardTypeFileURL,NSPasteboardTypePNG,NSPasteboardTypeTIFF]];}return self;}
- (void)dealloc {
    [NSNotificationCenter.defaultCenter removeObserver:self];
    [NSWorkspace.sharedWorkspace.notificationCenter removeObserver:self];
}
- (void)scrollerStyleChanged:(NSNotification*)notification {
    if (!NSThread.isMainThread) {
        // Notification centers invoke selectors on the posting thread. Keep
        // view/owner access on main and do not retain a retired native window.
        __weak JaliumAppleView* weakView = self;
        CFRunLoopPerformBlock(CFRunLoopGetMain(), kCFRunLoopCommonModes, ^{
            JaliumAppleView* view = weakView;
            if (view) [view scrollerStyleChanged:nil];
        });
        CFRunLoopWakeUp(CFRunLoopGetMain());
        return;
    }
    JaliumAppleView* __attribute__((objc_precise_lifetime)) view = self;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = view.window;
    auto* owner = view.jaliumOwner;
    if (!owner || !IsLiveWindow(owner, nativeWindow) || owner->destroying) return;
    ApplyAppleSurfaceAppearance(owner);
    if (IsLiveWindow(owner, nativeWindow) && !owner->destroying)
        DispatchSimple(owner, JALIUM_EVENT_SCROLLBAR_SETTINGS_CHANGED);
    (void)notification;
}
- (BOOL)isFlipped { return YES; }
- (NSArray*)accessibilityChildren {
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner, self.window) ||
        _jaliumOwner->destroying || !_jaliumOwner->visible || !self.window.visible) return @[];
    JaliumAppleAccessibilityBridge* bridge = _accessibilityBridge;
    if (!bridge) return super.accessibilityChildren;
    JaliumAccessibilityRequest request{};
    request.nodeId = 1; request.operation = JALIUM_AX_INFO;
    id root = [bridge query:&request] ? [bridge element:1] : nil;
    return root ? @[root] : @[];
}
- (id)accessibilityHitTest:(NSPoint)point {
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner, self.window) ||
        _jaliumOwner->destroying || !_jaliumOwner->visible || !self.window.visible) return nil;
    JaliumAppleAccessibilityBridge* bridge = _accessibilityBridge;
    return bridge ? [bridge hitTest:point] : [super accessibilityHitTest:point];
}
- (id)accessibilityFocusedUIElement {
    // A retained view can outlive its closed Window. Do not fall back to
    // AppKit's cached responder after its managed owner has been detached.
    if (!NSThread.isMainThread || !_jaliumOwner || !IsLiveWindow(_jaliumOwner) ||
        _jaliumOwner->destroying || !_jaliumOwner->enabled || !_jaliumOwner->visible ||
        !self.window.visible || !self.window.keyWindow) return nil;
    JaliumAppleAccessibilityBridge* bridge = _accessibilityBridge;
    return bridge ? [bridge focusedElement] : [super accessibilityFocusedUIElement];
}
- (BOOL)acceptsFirstMouse:(NSEvent*)event {
    // AppKit otherwise consumes the first press to switch key windows. Let
    // the normal mouse route handle popup content and outside dismissal once.
    if (!NSThread.isMainThread || !NSApp.active) return NO;
    NSWindow* window = self.window;
    if (![window isKindOfClass:JaliumAppleWindow.class]) return NO;
    NSWindow* key = ((JaliumAppleWindow*)window).keyWindowBeforeMouseDown;
    if (!key || key == window || ![self canDispatchPointerForWindow:window owner:_jaliumOwner] ||
        (_jaliumOwner->style & JALIUM_WINDOW_STYLE_INPUT_TRANSPARENT)) return NO;
    NSWindow* owner = PopupInputOwner(window);
    return owner && owner == PopupInputOwner(key);
}
- (BOOL)acceptsFirstResponder { return _jaliumOwner && _jaliumOwner->enabled; }
- (BOOL)becomeFirstResponder { ++_textInputGeneration; DispatchSimple(_jaliumOwner, JALIUM_EVENT_FOCUS_GAINED); return YES; }
- (BOOL)resignFirstResponder {
    AppleTextInputContext lifetime(self);
    InvalidateAppleWritingTools(self);
    if (!lifetime.IsSameContext()) return YES;
    ++_textInputGeneration; [self restoreCursor];
    DispatchSimple(_jaliumOwner, JALIUM_EVENT_FOCUS_LOST); return YES;
}
- (NSTextInputContext*)inputContext {
    return _jaliumOwner && _jaliumOwner->enabled && self.imeEnabled ? super.inputContext : nil;
}
- (void)restoreCursor {
    // NSCursor hide/unhide uses a process-wide nesting count. Balance only
    // this view's hide request, including when focus or the window disappears.
    if (_cursorHidden) { [NSCursor unhide]; _cursorHidden = NO; }
}
- (void)cancelCursorTracking {
    _cursorMouseButtons = 0;
    [self restoreCursor];
}
- (BOOL)canApplyCursorForWindow:(NSWindow*)window {
    JaliumPlatformWindow* owner = _jaliumOwner;
    if (!owner || !window || !IsLiveWindow(owner, window)) return NO;
    BOOL nativeReady = NSApp.active && window.visible && !window.miniaturized &&
        !window.attachedSheet && !self.hiddenOrHasHiddenAncestor;
    // Native view/window methods can run embedding code. Check registration
    // and identity again before dereferencing the owner after those calls.
    return nativeReady && self.window == window && _jaliumOwner == owner &&
        IsLiveWindow(owner, window) && owner->enabled && !owner->destroying &&
        !owner->miniaturizing && !owner->dragSource && !owner->dragTargetActive;
}
- (void)applyCursor {
    JaliumAppleView* __attribute__((objc_precise_lifetime)) client = self;
    NSWindow* __attribute__((objc_precise_lifetime)) window = client.window;
    // Cursor setters and retained view callbacks can run after focus, sheet or
    // visibility changes. Only the active client under the physical pointer may
    // replace/hide the cursor; losing ownership balances this view's hide only.
    if (![self canApplyCursorForWindow:window]) {
        [self cancelCursorTracking];
        return;
    }
    // AppKit keeps a mouse gesture with its original responder outside the
    // window. Only buttons delivered to this view can extend cursor ownership;
    // a fresh snapshot releases stale capture if mouse-up was consumed elsewhere.
    _cursorMouseButtons &= NSEvent.pressedMouseButtons & 0x1f;
    if (!_cursorMouseButtons) {
        NSPoint point = NSEvent.mouseLocation;
        NSPoint local = [self convertPoint:[window convertPointFromScreen:point] fromView:nil];
        if (!NSPointInRect(local, self.visibleRect) ||
            [NSWindow windowNumberAtPoint:point belowWindowWithWindowNumber:0] != window.windowNumber) {
            [self restoreCursor];
            return;
        }
        // Recheck once: a callback can insert a native child while the first
        // SDK traversal still returns this parent. Revalidate lifecycle and
        // visible geometry after each call without an unbounded retry loop.
        for (int pass = 0; pass < 2; ++pass) {
            if ([self hitTest:[self convertPoint:local toView:self.superview]] != self) {
                [self restoreCursor];
                return;
            }
            if (![self canApplyCursorForWindow:window]) {
                [self cancelCursorTracking];
                return;
            }
            NSPoint currentPoint = NSEvent.mouseLocation;
            NSPoint currentLocal = [self convertPoint:[window convertPointFromScreen:currentPoint] fromView:nil];
            if (!NSEqualPoints(point, currentPoint) || !NSEqualPoints(local, currentLocal) ||
                !NSPointInRect(currentLocal, self.visibleRect) ||
                [NSWindow windowNumberAtPoint:currentPoint belowWindowWithWindowNumber:0] != window.windowNumber) {
                [self restoreCursor];
                return;
            }
        }
    }
    if (![self canApplyCursorForWindow:window]) {
        [self cancelCursorTracking];
        return;
    }
    if (_cursorShape == JALIUM_CURSOR_HIDDEN) {
        if (!_cursorHidden) { [NSCursor hide]; _cursorHidden = YES; }
        return;
    }
    [self restoreCursor];
    [NSCursor setHiddenUntilMouseMoves:NO];
    NSCursor* cursor = _shapeCursor;
    if (NSCursor.currentCursor != cursor) [cursor set];
}
- (void)cursorUpdate:(NSEvent*)event { [self applyCursor]; }
- (void)resetCursorRects {
    [super resetCursorRects];
    [self addCursorRect:self.visibleRect cursor:_shapeCursor];
}
- (void)updateTrackingAreas {
    [super updateTrackingAreas];
    if (_cursorTrackingArea && [self.trackingAreas containsObject:_cursorTrackingArea])
        [self removeTrackingArea:_cursorTrackingArea];
    NSTrackingArea* area = [[NSTrackingArea alloc] initWithRect:self.bounds
        options:NSTrackingMouseEnteredAndExited|NSTrackingMouseMoved|NSTrackingCursorUpdate|
                NSTrackingActiveInActiveApp|NSTrackingInVisibleRect|NSTrackingEnabledDuringMouseDrag
        owner:self userInfo:nil];
    _cursorTrackingArea = area;
    [self addTrackingArea:area];
}
- (BOOL)canDispatchPointerForWindow:(NSWindow*)window owner:(JaliumPlatformWindow*)owner {
    // Native queries can hide, detach or destroy an embedded surface. Recheck
    // the original registration before reading its owner, and read readiness
    // twice so a query returning its pre-callback value cannot revive input.
    for (int pass = 0; pass < 2; ++pass) {
        if (!owner || !window || _jaliumOwner != owner || !IsLiveWindow(owner, window)) return NO;
        BOOL ready = self.window == window && window.visible && !window.miniaturized &&
            !window.attachedSheet && !self.hiddenOrHasHiddenAncestor;
        if (!ready || self.window != window || _jaliumOwner != owner ||
            !IsLiveWindow(owner, window) || owner->destroying || !owner->enabled ||
            !owner->visible || owner->miniaturizing) return NO;
    }
    return YES;
}

- (void)noteTabletCursorButton:(NSInteger)button type:(NSEventType)type active:(BOOL)active {
    if (button < 0 || button > 4) return;
    NSUInteger bit = NSUInteger(1) << button;
    if (active && (type == NSEventTypeLeftMouseDown || type == NSEventTypeRightMouseDown ||
        type == NSEventTypeOtherMouseDown || type == NSEventTypeLeftMouseDragged ||
        type == NSEventTypeRightMouseDragged || type == NSEventTypeOtherMouseDragged)) _cursorMouseButtons |= bit;
    else if (type == NSEventTypeLeftMouseUp || type == NSEventTypeRightMouseUp || type == NSEventTypeOtherMouseUp)
        _cursorMouseButtons &= ~bit;
}
- (void)tabletPoint:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleTabletDispatchContext context(self);
    auto result = SendAppleTablet(context, event);
    if (result == AppleTabletDisposition::Unhandled && context.Ready()) [super tabletPoint:event];
}
- (void)tabletProximity:(NSEvent*)event {
    if (!NSThread.isMainThread) return;
    AppleTabletDispatchContext context(self);
    auto result = SendAppleTablet(context, event);
    if (result == AppleTabletDisposition::Unhandled && context.Ready()) [super tabletProximity:event];
}
- (void)dispatchMouse:(NSEvent*)native type:(JaliumEventType)type button:(int32_t)button {
    if (!NSThread.isMainThread) return;
    AppleTabletDispatchContext tabletContext(self);
    auto tablet = SendAppleTablet(tabletContext, native, type, button);
    if (tablet != AppleTabletDisposition::Unhandled) {
        if (tablet == AppleTabletDisposition::Handled && tabletContext.Current() &&
            (type == JALIUM_EVENT_MOUSE_MOVE || type == JALIUM_EVENT_MOUSE_UP)) [self applyCursor];
        return;
    }

    JaliumAppleView* __attribute__((objc_precise_lifetime)) client = self;
    JaliumPlatformWindow* owner = client.jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) window = client.window;
    if (![client canDispatchPointerForWindow:window owner:owner]) {
        [client cancelCursorTracking];
        return;
    }
    // Snapshot SDK values before using the owner. Any event/view getter can
    // run embedding code, including the other-button query formerly made by
    // an unretained wrapper before this method entered.
    NSInteger nativeButton = native.buttonNumber;
    NSEventType nativeType = native.type;
    if (button < 0) {
        if (nativeButton < 2 || nativeButton > 4) {
            if (![client canDispatchPointerForWindow:window owner:owner]) [client cancelCursorTracking];
            return;
        }
        button = static_cast<int32_t>(nativeButton);
    }
    NSPoint location = native.locationInWindow;
    NSEventModifierFlags modifiers = native.modifierFlags;
    int32_t clickCount = static_cast<int32_t>(native.clickCount);
    NSUInteger buttons = NSEvent.pressedMouseButtons;
    BOOL active = NSApp.active;
    NSPoint point = [client convertPoint:location fromView:nil];
    if (![client canDispatchPointerForWindow:window owner:owner]) {
        [client cancelCursorTracking];
        return;
    }
    bool knownButton = nativeButton >= 0 && nativeButton <= 4;
    if (knownButton) {
        NSUInteger bit = NSUInteger(1) << nativeButton;
        if (active && (type == JALIUM_EVENT_MOUSE_DOWN || nativeType == NSEventTypeLeftMouseDragged ||
            nativeType == NSEventTypeRightMouseDragged || nativeType == NSEventTypeOtherMouseDragged))
            client->_cursorMouseButtons |= bit;
        else if (type == JALIUM_EVENT_MOUSE_UP) client->_cursorMouseButtons &= ~bit;
    }
    JaliumPlatformEvent event{}; event.type=type;
    event.mouse.x=point.x*owner->scale;event.mouse.y=point.y*owner->scale;
    event.mouse.button=button;event.mouse.modifiers=ModifiersFromFlags(modifiers);
    event.mouse.clickCount=clickCount;
    if (nativeType == NSEventTypeLeftMouseDown || nativeType == NSEventTypeLeftMouseDragged) buttons |= 1;
    else if (nativeType == NSEventTypeLeftMouseUp) buttons &= ~NSUInteger(1);
    if (nativeType == NSEventTypeRightMouseDown || nativeType == NSEventTypeRightMouseDragged) buttons |= 2;
    else if (nativeType == NSEventTypeRightMouseUp) buttons &= ~NSUInteger(2);
    if (knownButton && (nativeType == NSEventTypeOtherMouseDown || nativeType == NSEventTypeOtherMouseDragged))
        buttons |= NSUInteger(1) << nativeButton;
    else if (knownButton && nativeType == NSEventTypeOtherMouseUp) buttons &= ~(NSUInteger(1) << nativeButton);
    event.mouse.buttonStates = 0x80000000 | (static_cast<uint32_t>(buttons) & 0x1f);
    DispatchWindowEvent(owner,event);
    // The callback can destroy the owner and release its content view. Cursor
    // work must finish while this method still retains the original client.
    if (type == JALIUM_EVENT_MOUSE_MOVE || type == JALIUM_EVENT_MOUSE_UP) [client applyCursor];
}
- (void)mouseMoved:(NSEvent*)e {[self dispatchMouse:e type:JALIUM_EVENT_MOUSE_MOVE button:0];}
- (void)mouseDragged:(NSEvent*)e {[self mouseMoved:e];}
- (void)rightMouseDragged:(NSEvent*)e {[self mouseMoved:e];}
- (void)otherMouseDragged:(NSEvent*)e {[self mouseMoved:e];}
- (void)mouseDown:(NSEvent*)e {[self dispatchMouse:e type:JALIUM_EVENT_MOUSE_DOWN button:JALIUM_MOUSE_BUTTON_LEFT];}
- (void)mouseUp:(NSEvent*)e {[self dispatchMouse:e type:JALIUM_EVENT_MOUSE_UP button:JALIUM_MOUSE_BUTTON_LEFT];}
- (void)rightMouseDown:(NSEvent*)e {[self dispatchMouse:e type:JALIUM_EVENT_MOUSE_DOWN button:JALIUM_MOUSE_BUTTON_RIGHT];}
- (void)rightMouseUp:(NSEvent*)e {[self dispatchMouse:e type:JALIUM_EVENT_MOUSE_UP button:JALIUM_MOUSE_BUTTON_RIGHT];}
- (void)otherMouseDown:(NSEvent*)e {
    [self dispatchMouse:e type:JALIUM_EVENT_MOUSE_DOWN button:-1];
}
- (void)otherMouseUp:(NSEvent*)e {
    [self dispatchMouse:e type:JALIUM_EVENT_MOUSE_UP button:-1];
}
- (void)mouseEntered:(NSEvent*)e {
    // AppKit can deliver an already-queued tracking entry after Hide, detach
    // or minimization. It must not revive hover on an unavailable surface.
    JaliumAppleView* __attribute__((objc_precise_lifetime)) client = self;
    JaliumPlatformWindow* owner = client.jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) window = client.window;
    if (![client canDispatchPointerForWindow:window owner:owner]) {
        [client cancelCursorTracking];
        return;
    }
    DispatchSimple(owner,JALIUM_EVENT_MOUSE_ENTER);[client applyCursor];
}
- (void)mouseExited:(NSEvent*)e {
    JaliumAppleView* __attribute__((objc_precise_lifetime)) client = self;
    JaliumPlatformWindow* owner = client.jaliumOwner;
    if (!owner || !IsLiveWindow(owner) || !owner->enabled) return;
    DispatchSimple(owner,JALIUM_EVENT_MOUSE_LEAVE);[client applyCursor];
}
- (void)scrollWheel:(NSEvent*)native {
    JaliumAppleView* __attribute__((objc_precise_lifetime)) client = self;
    JaliumPlatformWindow* owner = client.jaliumOwner;
    NSWindow* __attribute__((objc_precise_lifetime)) window = client.window;
    if (![client canDispatchPointerForWindow:window owner:owner]) {
        [client cancelCursorTracking];
        return;
    }
    NSPoint location = native.locationInWindow;
    BOOL precise = native.hasPreciseScrollingDeltas;
    CGFloat deltaX = native.scrollingDeltaX, deltaY = native.scrollingDeltaY;
    NSEventModifierFlags modifiers = native.modifierFlags;
    NSEventPhase phase = native.phase, momentum = native.momentumPhase;
    NSUInteger buttons = NSEvent.pressedMouseButtons;
    NSPoint point=[client convertPoint:location fromView:nil];
    if (![client canDispatchPointerForWindow:window owner:owner]) {
        [client cancelCursorTracking];
        return;
    }
    JaliumPlatformEvent event{};event.type=JALIUM_EVENT_MOUSE_WHEEL;
    event.wheel.x=point.x*owner->scale;event.wheel.y=point.y*owner->scale;
    // The platform ABI carries wheel notches. Managed scrolling expands one
    // notch to three 16-point lines; AppKit instead supplies points for precise
    // devices and individual lines for a conventional mouse wheel.
    const CGFloat unitsPerNotch = precise ? 48.0 : 3.0;
    // AppKit's positive X moves toward the start; the shared ABI uses rightward X.
    // AppKit has already applied the user's natural-scrolling preference.
    event.wheel.deltaX=-deltaX/unitsPerNotch;
    event.wheel.deltaY=deltaY/unitsPerNotch;
    event.wheel.modifiers=ModifiersFromFlags(modifiers);
    event.wheel.isPrecise=precise;
    event.wheel.phase=static_cast<int32_t>(phase);
    event.wheel.momentumPhase=static_cast<int32_t>(momentum);
    // Wheel and momentum packets can arrive while a button is held, or after
    // its release outside this view. Publish the current system snapshot.
    event.wheel.buttonStates=0x80000000 | (static_cast<uint32_t>(buttons) & 0x1f);
    DispatchWindowEvent(owner,event);
}
- (void)keyDown:(NSEvent*)native {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return;
    if (self.window.attachedSheet) {
        [self.window sendEvent:native];
        return;
    }
    if (VirtualKeyForAppleEvent(native) == 0x1b) {
        // Targeted input can reach the content responder while AppKit's menu
        // loop owns the keyboard. Escape dismisses that menu before either
        // managed IsCancel handling or the editor's composition cancellation.
        // Keep repeats and the release paired with the consumed press even
        // though cancelTracking ends tracking synchronously.
        if (self.menuEscapeKeyDown && native.isARepeat) return;
        self.menuEscapeKeyDown = NO;
        NSMenu* menu = g_trackingMenus.lastObject;
        if (menu) {
            self.menuEscapeKeyDown = YES;
            [menu cancelTracking];
            return;
        }
    }
    // Targeted events can arrive at the responder without NSApplication's
    // key-equivalent pass. Keep window shortcuts available on that path too.
    if ((native.modifierFlags & NSEventModifierFlagCommand) &&
        [self.window performKeyEquivalent:native]) return;
    JaliumPlatformEvent event{};event.type=JALIUM_EVENT_KEY_DOWN;
    event.key.keyCode=VirtualKeyForAppleEvent(native);event.key.scanCode=native.keyCode;
    event.key.modifiers=ModifiersFromFlags(native.modifierFlags);event.key.isRepeat=native.isARepeat;
    // While an IME owns marked text, editing keys belong to AppKit. Sending
    // Backspace to managed text as well would delete committed content.
    // Application shortcuts remain available during composition. A shortcut
    // which changes managed focus will discard the old marked segment through
    // the normal IME-context update before AppKit interprets this event.
    if(!self.markedText || (native.modifierFlags & NSEventModifierFlagCommand))
        DispatchWindowEvent(_jaliumOwner,event);
    if (_jaliumOwner && _jaliumOwner->enabled && self.imeEnabled) [self interpretKeyEvents:@[native]];
}
- (void)keyUp:(NSEvent*)native {
    if (_jaliumOwner && _jaliumOwner->enabled && self.window.attachedSheet) {
        [self.window sendEvent:native];
        return;
    }
    if (self.menuEscapeKeyDown && VirtualKeyForAppleEvent(native) == 0x1b) {
        self.menuEscapeKeyDown = NO;
        return;
    }
    if (!_jaliumOwner || !_jaliumOwner->enabled) return;
    JaliumPlatformEvent event{};event.type=JALIUM_EVENT_KEY_UP;
    event.key.keyCode=VirtualKeyForAppleEvent(native);
    event.key.scanCode=native.keyCode;event.key.modifiers=ModifiersFromFlags(native.modifierFlags);
    DispatchWindowEvent(_jaliumOwner,event);
}
- (void)flagsChanged:(NSEvent*)native {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return;
    if (self.window.attachedSheet) {
        [self.window sendEvent:native];
        return;
    }
    int32_t key = 0;
    NSUInteger mask = 0;
    switch (native.keyCode) {
        case 0x38: key = 0xa0; mask = NX_DEVICELSHIFTKEYMASK; break;
        case 0x3c: key = 0xa1; mask = NX_DEVICERSHIFTKEYMASK; break;
        case 0x3b: key = 0xa2; mask = NX_DEVICELCTLKEYMASK; break;
        case 0x3e: key = 0xa3; mask = NX_DEVICERCTLKEYMASK; break;
        case 0x3a: key = 0xa4; mask = NX_DEVICELALTKEYMASK; break;
        case 0x3d: key = 0xa5; mask = NX_DEVICERALTKEYMASK; break;
        case 0x37: key = 0x5b; mask = NX_DEVICELCMDKEYMASK; break;
        case 0x36: key = 0x5c; mask = NX_DEVICERCMDKEYMASK; break;
        case 0x39: key = 0x14; mask = NSEventModifierFlagCapsLock; break;
        default: return;
    }
    JaliumPlatformEvent event{};
    event.type = (native.modifierFlags & mask) ? JALIUM_EVENT_KEY_DOWN : JALIUM_EVENT_KEY_UP;
    event.key.keyCode = key; event.key.scanCode = native.keyCode;
    event.key.modifiers = ModifiersFromFlags(native.modifierFlags);
    DispatchWindowEvent(_jaliumOwner, event);
}
- (int32_t)requestTextRange:(NSRange)range replacement:(NSString*)replacement {
    AppleTextInputContext context(self);
    uint64_t markedRevision = self.markedTextRevision;
    if (!context.IsCurrent()) return -1;
    if (!_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled ||
        !self.surroundingText || !ValidTextRange(range, self.surroundingText.length)) return -1;
    JaliumPlatformEvent event{}; event.type = JALIUM_EVENT_IME_TEXT_REQUEST;
    std::string utf8 = replacement.UTF8String ?: "";
    event.imeTextRequest.utf8Text = replacement ? utf8.c_str() : nullptr;
    event.imeTextRequest.start = static_cast<int32_t>(range.location);
    event.imeTextRequest.length = static_cast<int32_t>(range.length);
    event.imeTextRequest.replace = replacement != nil;
    int32_t applied = 0;
    event.imeTextRequest.applied = &applied;
    DispatchWindowEvent(_jaliumOwner, event);
    return context.IsCurrent() && markedRevision == self.markedTextRevision ? applied : -1;
}
- (int32_t)queryTextGeometry:(int32_t)kind range:(NSRange)range point:(NSPoint)point
    result:(JaliumImeGeometryResult*)result {
    AppleTextInputContext context(self);
    uint64_t markedRevision = self.markedTextRevision;
    if (!context.IsCurrent()) return -1;
    if (!_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled ||
        range.location > INT32_MAX || range.length > INT32_MAX) return -1;
    JaliumPlatformEvent event{}; event.type = JALIUM_EVENT_IME_GEOMETRY_REQUEST;
    event.imeGeometryRequest.kind = kind;
    event.imeGeometryRequest.start = static_cast<int32_t>(range.location);
    event.imeGeometryRequest.length = static_cast<int32_t>(range.length);
    event.imeGeometryRequest.x = point.x * _jaliumOwner->scale;
    event.imeGeometryRequest.y = point.y * _jaliumOwner->scale;
    event.imeGeometryRequest.result = result;
    DispatchWindowEvent(_jaliumOwner, event);
    return context.IsCurrent() && markedRevision == self.markedTextRevision ? result->handled : -1;
}
- (void)dispatchCommittedText:(NSString*)text composition:(BOOL)composition {
    AppleTextInputContext context(self);
    if (!context.IsCurrent()) return;
    if (composition) {
        JaliumPlatformEvent event{}; event.type = JALIUM_EVENT_COMPOSITION_END;
        std::string utf8 = text.UTF8String ?: ""; event.composition.utf8Text = utf8.c_str();
        DispatchWindowEvent(_jaliumOwner, event);
        return;
    }
    for (NSUInteger i = 0; i < text.length;) {
        unichar hi = [text characterAtIndex:i++]; uint32_t cp = hi;
        if (hi >= 0xd800 && hi <= 0xdbff && i < text.length) {
            unichar lo = [text characterAtIndex:i];
            if (lo >= 0xdc00 && lo <= 0xdfff) { ++i; cp = 0x10000 + ((hi - 0xd800) << 10) + (lo - 0xdc00); }
        }
        JaliumPlatformEvent event{}; event.type = JALIUM_EVENT_CHAR_INPUT;
        event.character.codepoint = cp;
        if (!context.IsCurrent()) return;
        DispatchWindowEvent(_jaliumOwner, event);
        if (!context.IsCurrent()) return;
    }
}
- (NSAttributedString*)textStorageSnapshot {
    if (!self.surroundingText && !self.markedText) return nil;
    auto* storage = [[NSMutableAttributedString alloc] initWithString:self.surroundingText ?: @""];
    if (self.markedText) {
        NSRange replacement = self.markedReplacementRange;
        if (ValidTextRange(replacement, storage.length))
            [storage replaceCharactersInRange:replacement withAttributedString:self.markedText];
        else if (!self.surroundingText)
            [storage appendAttributedString:self.markedText];
    }
    return storage;
}
- (void)insertText:(id)value replacementRange:(NSRange)range {
    AppleTextInputContext context(self);
    if (!context.IsCurrent()) return;
    if (!_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled) return;
    NSString* text = [value isKindOfClass:NSAttributedString.class] ? [value string] : value;
    if (![text isKindOfClass:NSString.class] || !context.IsCurrent()) return;
    if (self.surroundingText) {
        BOOL hadMarkedText = self.markedText != nil;
        NSRange requested = range.location == NSNotFound
            ? (self.markedText ? self.markedRange : self.selectionRange) : range;
        NSString* virtualText = self.textStorageSnapshot.string;
        if (!ValidTextRange(requested, virtualText.length)) return;
        NSRange committed = requested;
        NSString* replacement = text;
        if (self.markedText) {
            NSRange mark = self.markedRange;
            NSRange original = self.markedReplacementRange;
            NSUInteger end = NSMaxRange(requested);
            NSUInteger committedEnd = end <= mark.location ? end :
                end < NSMaxRange(mark) ? NSMaxRange(original) : end - mark.length + original.length;
            committed.location = std::min(requested.location, original.location);
            committed.length = std::max(committedEnd, NSMaxRange(original)) - committed.location;
            NSString* updated = [virtualText stringByReplacingCharactersInRange:requested withString:text];
            NSUInteger replacementLength = updated.length - (self.surroundingText.length - committed.length);
            replacement = [updated substringWithRange:NSMakeRange(committed.location, replacementLength)];
        }
        self.markedText = nil;
        self.markedReplacementRange = NSMakeRange(NSNotFound, 0);
        int32_t applied = [self requestTextRange:committed replacement:replacement];
        // Preserve ordinary input for native clients which predate the range
        // request event. An explicit rejection never falls through to insertion.
        if (applied == 0 && range.location == NSNotFound && context.IsCurrent())
            [self dispatchCommittedText:text composition:hadMarkedText];
        return;
    }
    // Private editors intentionally expose no document snapshot. They can
    // still compose and commit at the current caret, without range queries.
    if (range.location != NSNotFound) return;
    BOOL hadMarkedText = self.markedText != nil;
    self.markedText=nil;
    [self dispatchCommittedText:text composition:hadMarkedText];
}
- (void)setMarkedText:(id)value selectedRange:(NSRange)selected replacementRange:(NSRange)replacement {
    AppleTextInputContext context(self);
    InvalidateAppleWritingTools(self);
    if (!context.IsCurrent()) return;
    if (!_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled) return;
    NSString* text=[value isKindOfClass:[NSAttributedString class]]?[value string]:value;
    if (![text isKindOfClass:NSString.class] || !context.IsCurrent()) return;
    if (self.markedText && replacement.location != NSNotFound &&
        !NSEqualRanges(replacement, self.markedRange)) {
        // A replacement of a different span ends the previous marked segment;
        // its preserved prefix/suffix become committed storage before re-anchoring.
        uint64_t priorMarkedRevision = self.markedTextRevision;
        [self unmarkText];
        if (!context.IsCurrent() || self.markedTextRevision != priorMarkedRevision + 1) return;
    }
    BOOL starting=self.markedText==nil;
    if (starting) {
        NSRange anchor = replacement.location == NSNotFound ? self.selectionRange : replacement;
        if (self.surroundingText) {
            if (!ValidTextRange(anchor, self.surroundingText.length)) return;
            if (!NSEqualRanges(anchor, self.selectionRange) && [self requestTextRange:anchor replacement:nil] != 1) return;
            anchor = self.selectionRange;
        } else {
            if (replacement.location != NSNotFound) return;
            anchor = NSMakeRange(0, 0);
        }
        self.markedReplacementRange = anchor;
    }
    self.markedText = [value isKindOfClass:NSAttributedString.class]
        ? [value mutableCopy] : [[NSMutableAttributedString alloc] initWithString:text];
    NSUInteger cursor = std::min(selected.location, text.length);
    self.markedSelectionRange = NSMakeRange(cursor, std::min(selected.length, text.length - cursor));
    uint64_t markedRevision = self.markedTextRevision;
    if(starting)DispatchSimple(_jaliumOwner,JALIUM_EVENT_COMPOSITION_START);
    if (!context.IsCurrent() || markedRevision != self.markedTextRevision) return;
    JaliumPlatformEvent event{};event.type=JALIUM_EVENT_COMPOSITION_UPDATE;
    std::string utf8=text.UTF8String?:"";event.composition.utf8Text=utf8.c_str();
    event.composition.cursor=static_cast<int32_t>(cursor);
    DispatchWindowEvent(_jaliumOwner,event);
    if (!context.IsCurrent() || markedRevision != self.markedTextRevision) return;
    if (text.length == 0) {
        self.markedText = nil;
        self.markedReplacementRange = NSMakeRange(NSNotFound, 0);
        DispatchSimple(_jaliumOwner, JALIUM_EVENT_COMPOSITION_END);
    }
}
- (void)unmarkText {
    if (!self.markedText) return;
    [self insertText:self.markedText.string replacementRange:NSMakeRange(NSNotFound, 0)];
}
- (BOOL)hasMarkedText{return self.markedText.length>0;}
- (NSRange)markedRange{return self.markedText.length?NSMakeRange(self.markedReplacementRange.location,self.markedText.length):NSMakeRange(NSNotFound,0);}
- (NSRange)selectedRange{return self.markedText ? NSMakeRange(self.markedReplacementRange.location + self.markedSelectionRange.location,
    self.markedSelectionRange.length) : _selectionRange;}
- (void)setSelectedRange:(NSRange)value{_selectionRange=value;}
- (NSArray<NSAttributedStringKey>*)validAttributesForMarkedText{return @[];}
- (NSAttributedString*)attributedSubstringForProposedRange:(NSRange)range actualRange:(NSRangePointer)actual {
    if (actual) *actual = NSMakeRange(NSNotFound, 0);
    if (!_jaliumOwner || !self.imeEnabled) return nil;
    NSAttributedString* storage = self.textStorageSnapshot;
    if (!storage || range.location == NSNotFound || range.location > storage.length) return nil;
    range.length = std::min(range.length, storage.length - range.location);
    if (range.length != 0) range = [storage.string rangeOfComposedCharacterSequencesForRange:range];
    if (actual) *actual = range;
    return [storage attributedSubstringFromRange:range];
}
- (NSAttributedString*)attributedString { return self.textStorageSnapshot ?: [[NSAttributedString alloc] initWithString:@""]; }
- (NSUInteger)characterIndexForPoint:(NSPoint)point {
    AppleTextInputContext context(self);
    uint64_t markedRevision = self.markedTextRevision;
    if (!context.IsCurrent()) return NSNotFound;
    if (!self.window || !_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled ||
        !std::isfinite(point.x) || !std::isfinite(point.y)) return NSNotFound;
    NSPoint local = [self convertPoint:[self.window convertPointFromScreen:point] fromView:nil];
    if (!context.IsCurrent()) return NSNotFound;
    NSRange marked = self.markedRange;
    if (marked.location != NSNotFound) {
        JaliumImeGeometryResult result{};
        int32_t handled = [self queryTextGeometry:3 range:NSMakeRange(0, 0) point:local result:&result];
        if (!context.IsCurrent() || markedRevision != self.markedTextRevision) return NSNotFound;
        if (handled == 1 && result.characterIndex >= 0 && static_cast<NSUInteger>(result.characterIndex) <= marked.length)
            return marked.location + result.characterIndex;
    }
    JaliumImeGeometryResult result{};
    int32_t handled = [self queryTextGeometry:1 range:NSMakeRange(0, 0) point:local result:&result];
    if (!context.IsCurrent() || markedRevision != self.markedTextRevision) return NSNotFound;
    if (handled == 1 && self.surroundingText && result.characterIndex >= 0 &&
        static_cast<NSUInteger>(result.characterIndex) <= self.surroundingText.length) {
        NSUInteger index = result.characterIndex;
        index = NormalizedTextRange(self.surroundingText, NSMakeRange(index, 0)).location;
        if (marked.location != NSNotFound && index >= marked.location) {
            if (index < NSMaxRange(self.markedReplacementRange)) return NSNotFound;
            index = index - self.markedReplacementRange.length + marked.length;
        }
        return index;
    }
    if (handled == 0 && NSPointInRect(local, self.imeRect)) return self.selectedRange.location;
    return NSNotFound;
}
- (NSRect)firstRectForCharacterRange:(NSRange)range actualRange:(NSRangePointer)actual {
    if (actual) *actual = NSMakeRange(NSNotFound, 0);
    AppleTextInputContext context(self);
    uint64_t markedRevision = self.markedTextRevision;
    if (!context.IsCurrent()) return NSZeroRect;
    if (!self.window || !_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled) return NSZeroRect;
    // A request with no document index asks for the current candidate anchor;
    // do not invent an absolute index for private editors or selected text.
    if (range.location == NSNotFound) {
        NSRect caret = self.imeRect; caret.size.width = 0;
        return [self.window convertRectToScreen:[self convertRect:caret toView:nil]];
    }
    NSAttributedString* storage = self.textStorageSnapshot;
    if (!storage || range.location > storage.length) return NSZeroRect;
    range.length = std::min(range.length, storage.length - range.location);
    range = NormalizedTextRange(storage.string, range);
    NSRange query = range;
    NSRange marked = self.markedRange;
    int32_t kind = 0;
    NSInteger documentDelta = 0;
    if (marked.location != NSNotFound) {
        if (range.location < marked.location) {
            query.length = std::min(query.length, marked.location - range.location);
        } else if (range.location < NSMaxRange(marked) ||
            (range.location == NSMaxRange(marked) && range.length == 0)) {
            kind = 2;
            query.location -= marked.location;
            query.length = std::min(query.length, marked.length - query.location);
            documentDelta = marked.location;
        } else {
            documentDelta = static_cast<NSInteger>(marked.length) - static_cast<NSInteger>(self.markedReplacementRange.length);
            query.location = static_cast<NSUInteger>(static_cast<NSInteger>(range.location) - documentDelta);
        }
    }
    JaliumImeGeometryResult result{};
    int32_t handled = [self queryTextGeometry:kind range:query point:NSZeroPoint result:&result];
    if (!context.IsCurrent() || markedRevision != self.markedTextRevision) return NSZeroRect;
    if (handled == 1 && result.start >= 0 && result.length >= 0 &&
        static_cast<NSUInteger>(result.start) >= query.location &&
        static_cast<NSUInteger>(result.start) <= NSMaxRange(query) &&
        static_cast<NSUInteger>(result.length) <= NSMaxRange(query) - result.start &&
        (query.length == 0 || result.length > 0) &&
        std::isfinite(result.x) && std::isfinite(result.y) && std::isfinite(result.width) &&
        std::isfinite(result.height) && result.width >= 0 && result.height > 0) {
        if (actual) *actual = NSMakeRange(static_cast<NSUInteger>(result.start + documentDelta), result.length);
        CGFloat scale = _jaliumOwner->scale;
        NSRect rectangle = NSMakeRect(result.x / scale, result.y / scale, result.width / scale, result.height / scale);
        return [self.window convertRectToScreen:[self convertRect:rectangle toView:nil]];
    }
    // Keep caret-only hosts working, but never claim their caret is geometry
    // for an arbitrary character range.
    if (handled == 0 && range.length == 0 && range.location == self.selectedRange.location) {
        if (actual) *actual = range;
        NSRect caret = self.imeRect; caret.size.width = 0;
        return [self.window convertRectToScreen:[self convertRect:caret toView:nil]];
    }
    return NSZeroRect;
}
- (void)doCommandBySelector:(SEL)selector {
    if (!_jaliumOwner || !_jaliumOwner->enabled || !self.imeEnabled) return;
    // A text input method can hand Escape back as cancelOperation: without
    // sending an empty marked-text update. keyDown deliberately did not send
    // that editing key to managed input, so this callback must cancel pre-edit.
    if (selector == @selector(cancelOperation:) && self.markedText) {
        [self cancelMarkedText];
        return;
    }
    // keyDown already forwarded editing commands to managed input. AppKit
    // invokes this callback during interpretKeyEvents; forwarding again would
    // delete two characters for a single Backspace.
    (void)selector;
}
- (void)cancelMarkedText {
    AppleTextInputContext lifetime(self);
    if (!lifetime.IsCurrent() || !self.markedText) return;
    NSTextInputContext* context = self.inputContext;
    if (!lifetime.IsCurrent()) return;
    self.markedText = nil;
    self.markedReplacementRange = NSMakeRange(NSNotFound, 0);
    self.markedSelectionRange = NSMakeRange(0, 0);
    // Clear the client first: discard can call back into the text-input client.
    uint64_t markedRevision = self.markedTextRevision;
    [context discardMarkedText];
    if (lifetime.IsCurrent() && markedRevision == self.markedTextRevision)
        DispatchSimple(_jaliumOwner, JALIUM_EVENT_COMPOSITION_END);
}
- (void)dispatchEditingKey:(int32_t)key modifiers:(uint32_t)modifiers {
    if (!_jaliumOwner || !_jaliumOwner->enabled) return;
    JaliumPlatformEvent event{};event.type=JALIUM_EVENT_KEY_DOWN;
    event.key.keyCode=key;event.key.modifiers=modifiers;
    DispatchWindowEvent(_jaliumOwner,event);
    event.type=JALIUM_EVENT_KEY_UP;DispatchWindowEvent(_jaliumOwner,event);
}
- (BOOL)validateUserInterfaceItem:(id<NSValidatedUserInterfaceItem>)item {
    JaliumPlatformWindow* owner = _jaliumOwner;
    NSWindow* nativeWindow = self.window;
    if (!NSThread.isMainThread || !owner || !IsLiveWindow(owner, nativeWindow) ||
        !owner->enabled || !owner->visible || !nativeWindow.visible || nativeWindow.miniaturized)
        return NO;
    SEL action = item.action;
    int32_t command = action == @selector(copy:) ? JALIUM_EDIT_COPY :
        action == @selector(cut:) ? JALIUM_EDIT_CUT :
        action == @selector(paste:) ? JALIUM_EDIT_PASTE :
        action == @selector(selectAll:) ? JALIUM_EDIT_SELECT_ALL :
        action == @selector(undo:) ? JALIUM_EDIT_UNDO :
        action == @selector(redo:) ? JALIUM_EDIT_REDO : -1;
    // Preserve selectors supplied by the application and hosts predating the query bridge.
    if (command < 0 || !owner->editingCommandQuery) return YES;
    auto query = owner->editingCommandQuery;
    void* userData = owner->editingCommandUserData;
    BOOL allowed = query(command, userData) != 0;
    // Custom CanExecute handlers can close or replace this window while queried.
    return allowed && IsLiveWindow(owner, nativeWindow) && owner->enabled && owner->visible &&
        nativeWindow.visible && !nativeWindow.miniaturized;
}
// Services retain the specific managed text peer, not the shared input view.
- (id)validRequestorForSendType:(NSPasteboardType)sendType returnType:(NSPasteboardType)returnType {
    const BOOL sends = sendType.length != 0, receives = returnType.length != 0;
    if ((sends || receives) && (!sends || IsAppleTextServiceType(sendType)) &&
        (!receives || IsAppleTextServiceType(returnType))) {
        JaliumAppleAccessibilityElement* peer = [self.accessibilityBridge focusedElement];
        if ([peer canServeTextService:receives] &&
            (!sends || peer.accessibilitySelectedTextRange.length != 0) &&
            [peer canServeTextService:receives]) return peer;
    }
    return [super validRequestorForSendType:sendType returnType:returnType];
}
// Standard AppKit responder actions let native menus, services and automation
// invoke the same managed editing commands as keyboard gestures.
// Preserve their Command identity: physical Control-A is a text navigation
// command, while selectAll: must reach the framework's primary shortcut.
- (void)copy:(id)sender {[self dispatchEditingKey:'C' modifiers:JALIUM_MOD_META];(void)sender;}
- (void)cut:(id)sender {[self dispatchEditingKey:'X' modifiers:JALIUM_MOD_META];(void)sender;}
- (void)paste:(id)sender {[self dispatchEditingKey:'V' modifiers:JALIUM_MOD_META];(void)sender;}
- (void)selectAll:(id)sender {[self dispatchEditingKey:'A' modifiers:JALIUM_MOD_META];(void)sender;}
- (void)undo:(id)sender {[self dispatchEditingKey:'Z' modifiers:JALIUM_MOD_META];(void)sender;}
- (void)redo:(id)sender {[self dispatchEditingKey:'Z' modifiers:JALIUM_MOD_META|JALIUM_MOD_SHIFT];(void)sender;}
- (NSInteger)conversationIdentifier{return (NSInteger)(__bridge void*)self;}
- (NSDragOperation)draggingEntered:(id<NSDraggingInfo>)sender {
    JaliumPlatformWindow* window = _jaliumOwner;
    if (!sender || !CanReceiveAppleDrag(window)) return NSDragOperationNone;
    [self cancelCursorTracking];
    uint64_t generation = window->dragTargetGeneration + 1;
    DispatchDragEvent(window, sender, JALIUM_EVENT_DRAG_ENTER);
    if (_jaliumOwner != window || !CanReceiveAppleDrag(window) ||
        window->dragTargetGeneration != generation || !window->dragTargetActive ||
        window->dragTargetNativeSequence != static_cast<uint64_t>(sender.draggingSequenceNumber)) return NSDragOperationNone;
    return OperationFromEffects(window->dragEffect & EffectsFromOperation(sender.draggingSourceOperationMask));
}
- (NSDragOperation)draggingUpdated:(id<NSDraggingInfo>)sender {
    JaliumPlatformWindow* window = _jaliumOwner;
    uint64_t sequence = static_cast<uint64_t>(sender.draggingSequenceNumber);
    if (!sender || !CanReceiveAppleDrag(window) || !window->dragTargetActive || window->dragTargetNativeSequence != sequence) return NSDragOperationNone;
    uint64_t generation = window->dragTargetGeneration;
    DispatchDragEvent(window, sender, JALIUM_EVENT_DRAG_OVER);
    if (_jaliumOwner != window || !CanReceiveAppleDrag(window) || !window->dragTargetActive ||
        window->dragTargetGeneration != generation || window->dragTargetNativeSequence != sequence)
        return NSDragOperationNone;
    return OperationFromEffects(window->dragEffect & EffectsFromOperation(sender.draggingSourceOperationMask));
}
- (void)draggingExited:(id<NSDraggingInfo>)sender {
    JaliumPlatformWindow* window = _jaliumOwner;
    if (!CanReceiveAppleDrag(window) || !window->dragTargetActive) return;
    uint64_t sequence = window->dragTargetNativeSequence;
    if (sender && static_cast<uint64_t>(sender.draggingSequenceNumber) != sequence) return;
    uint64_t generation = window->dragTargetGeneration;
    DispatchDragEvent(window, sender, JALIUM_EVENT_DRAG_LEAVE);
    if (_jaliumOwner == window && IsLiveWindow(window) && window->dragTargetGeneration == generation &&
        window->dragTargetNativeSequence == sequence) {
        window->dragTargetActive = false;
        window->dragTargetNativeSequence = 0;
        window->dragTargetPasteboard = nil; window->dragTargetSource = nil;
        window->dragSession = 0;
    }
}
- (void)draggingEnded:(id<NSDraggingInfo>)sender {
    if (sender) [self draggingExited:sender];
}
- (BOOL)prepareForDragOperation:(id<NSDraggingInfo>)sender {
    JaliumPlatformWindow* window = _jaliumOwner;
    return sender && CanReceiveAppleDrag(window) && window->dragTargetActive &&
        !AppleDragCancelled(window->dragTargetSource) &&
        window->dragTargetNativeSequence == static_cast<uint64_t>(sender.draggingSequenceNumber) &&
        (window->dragEffect & EffectsFromOperation(sender.draggingSourceOperationMask)) != JALIUM_DRAG_EFFECT_NONE;
}
- (BOOL)performDragOperation:(id<NSDraggingInfo>)sender {
    JaliumPlatformWindow* window = _jaliumOwner;
    uint64_t sequence = static_cast<uint64_t>(sender.draggingSequenceNumber);
    if (!sender || !CanReceiveAppleDrag(window) || !window->dragTargetActive || window->dragTargetNativeSequence != sequence ||
        AppleDragCancelled(window->dragTargetSource)) return NO;
    uint64_t generation = window->dragTargetGeneration;
    // Keep the visit pasteboard available to the managed lazy reader until all
    // Drop handlers have snapshotted their representations. Legacy listeners
    // still receive the first representation in the unchanged event ABI.
    NSPasteboard* pasteboard = window->dragTargetPasteboard;
    std::string mimeStorage; NSData* payload = nil;
    NSUInteger payloadSize = 0;
    for (NSPasteboardType type in pasteboard.types) {
        MimeForPasteboardType(type, mimeStorage);
        payload = ReadApplePasteboardData(pasteboard, mimeStorage.c_str());
        // Each promised read can retire this visit or start its successor.
        if (_jaliumOwner != window || !CanReceiveAppleDrag(window) || !window->dragTargetActive ||
            window->dragTargetGeneration != generation || window->dragTargetNativeSequence != sequence ||
            AppleDragCancelled(window->dragTargetSource)) return NO;
        payloadSize = payload.length;
        if (payload && payloadSize <= MaxApplePasteboardPayloadBytes) break;
        payload = nil;
    }
    if (!payload) return NO;
    const uint8_t* payloadBytes = static_cast<const uint8_t*>(payload.bytes);
    if (_jaliumOwner != window || !CanReceiveAppleDrag(window) || !window->dragTargetActive ||
        window->dragTargetGeneration != generation || window->dragTargetNativeSequence != sequence ||
        AppleDragCancelled(window->dragTargetSource)) return NO;
    DispatchDragEvent(window, sender, JALIUM_EVENT_DROP, mimeStorage.c_str(),
        payloadBytes, static_cast<uint32_t>(payloadSize));
    if (_jaliumOwner != window || !CanReceiveAppleDrag(window) || !window->dragTargetActive ||
        window->dragTargetGeneration != generation || window->dragTargetNativeSequence != sequence) return NO;
    BOOL accepted = (window->dragEffect & EffectsFromOperation(sender.draggingSourceOperationMask)) != JALIUM_DRAG_EFFECT_NONE;
    window->dragTargetActive = false;
    window->dragTargetNativeSequence = 0;
    window->dragTargetPasteboard = nil; window->dragTargetSource = nil;
    window->dragSession = 0;
    return accepted;
}
- (NSDragOperation)draggingSession:(NSDraggingSession*)session sourceOperationMaskForDraggingContext:(NSDraggingContext)context {
    auto source = ActiveAppleDragSource(_jaliumOwner, session);
    (void)context;
    return source && !source->cancelRequested ? OperationFromEffects(source->allowedEffects) : NSDragOperationNone;
}
- (void)draggingSession:(NSDraggingSession*)session movedToPoint:(NSPoint)screenPoint {
    JaliumPlatformWindow* window = _jaliumOwner;
    auto source = ActiveAppleDragSource(window, session);
    if (!source) return;
    (void)QueryAppleDragSource(window, source, NSApp.currentEvent, screenPoint);
    if (_jaliumOwner != window || ActiveAppleDragSource(window, session) != source) return;
    if (source->feedback) source->feedback(source->feedbackEffect, source->userData);
    (void)screenPoint;
}
- (void)draggingSession:(NSDraggingSession*)session endedAtPoint:(NSPoint)screenPoint operation:(NSDragOperation)operation {
    JaliumPlatformWindow* window = _jaliumOwner;
    auto source = ActiveAppleDragSource(window, session);
    if (!source) return;
    source->performedEffect = source->cancelRequested ? JALIUM_DRAG_EFFECT_NONE :
        EffectsFromOperation(operation) & source->allowedEffects;
    source->running = false;
    JaliumPlatformEvent event{}; event.type = JALIUM_EVENT_DRAG_FINISHED;
    event.drag.allowedEffects = source->performedEffect;
    DispatchWindowEvent(window, event);
    (void)screenPoint;
}
- (BOOL)ignoreModifierKeysForDraggingSession:(NSDraggingSession*)session {(void)session;return NO;}
@end

@interface JaliumAppleWindowDelegate : NSObject <NSWindowDelegate>
@property(nonatomic, assign) JaliumPlatformWindow* owner;
@end
@implementation JaliumAppleWindowDelegate
- (BOOL)windowShouldClose:(NSWindow*)sender {
    if (_owner && _owner->enabled) DispatchSimple(_owner,JALIUM_EVENT_CLOSE_REQUESTED);
    return NO;
}
- (void)windowWillClose:(NSNotification*)note {
    if (!_owner) return;
    _owner->nativeClosing = true;
    jalium_window_destroy(_owner);
}
- (void)windowDidResize:(NSNotification*)note {
    if (!_owner) return;
    JaliumAppleWindowDelegate* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    auto* owner = _owner;
    NSWindow* __attribute__((objc_precise_lifetime)) originalWindow = owner->window;
    NSView* __attribute__((objc_precise_lifetime)) originalView = (NSView*)owner->view;
    uint64_t sequence = ++owner->geometrySequence;
    auto current = [&] {
        return _owner == owner && IsLiveWindow(owner, originalWindow) && !owner->destroying &&
            (NSView*)owner->view == originalView && owner->geometrySequence == sequence;
    };
    AlignAppleTitleBarButtons(_owner);
    if (!current()) return;
    NSSize content = originalView.bounds.size;
    if (!current()) return;
    bool sizeChanged = lround(content.width * _owner->scale) != _owner->width ||
        lround(content.height * _owner->scale) != _owner->height;
    // System Fill / Move & Resize changes the frame without live resizing.
    // Framework setters, style updates, Zoom and fullscreen transitions mark
    // their own changes, so only external sizing disables managed SizeToContent.
    bool liveResize = originalWindow.inLiveResize;
    if (!current()) return;
    bool userResize = !_owner->applyingState && !_owner->appKitZooming && !_owner->applyingWindowState &&
        !_owner->miniaturizing && !_owner->deminiaturizing &&
        !_owner->fullScreenTransition &&
        (sizeChanged || liveResize || _owner->interactiveResize);
    bool normalizesMaximized = false;
    if (userResize && _owner->state == JALIUM_WINDOW_STATE_MAXIMIZED) {
        auto* window = _owner;
        NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = window->window;
        uint64_t request = window->stateRequestSequence;
        auto current = [&] {
            return _owner == window && IsLiveWindow(window, nativeWindow) && !window->destroying &&
                window->state == JALIUM_WINDOW_STATE_MAXIMIZED && window->stateRequestSequence == request &&
                window->geometrySequence == sequence;
        };
        NSRect actual = nativeWindow.frame;
        if (!current()) return;
        normalizesMaximized = !NSEqualRects(actual, window->maximizedFrame);
        if (normalizesMaximized && !window->interactiveResize) {
            bool liveResize = nativeWindow.inLiveResize;
            if (!current()) return;
            if (!liveResize) {
                NSScreen* screen = nativeWindow.screen ?: NSScreen.mainScreen;
                if (!current()) return;
                NSRect workArea = MaximizedFrameForScreen(nativeWindow, screen);
                if (!current()) return;
                NSRect latest = nativeWindow.frame;
                if (!current() || !NSEqualRects(actual, latest)) return;
                // Dock/menu-bar changes can correct a filled frame after its
                // original request. Exact current work-area alignment remains
                // Maximized; other geometry and live resizing remain user edits.
                if (NSEqualRects(actual, workArea)) {
                    window->maximizedFrame = actual;
                    userResize = false;
                    normalizesMaximized = false;
                }
            }
        }
    }
    if (!current()) return;
    // A newer native geometry change retires deferred startup positioning
    // before its state callback can request another placement.
    if (userResize && _owner->state != JALIUM_WINDOW_STATE_MINIMIZED)
        _owner->pendingStartupPlacement = false;
    // Zoom is AppKit-driven, but managed SizeToContent must see the state before
    // it sees the new size. The normal frame was saved before entering AppKit.
    if (_owner->appKitZooming && _owner->state == JALIUM_WINDOW_STATE_NORMAL) {
        PublishWindowState(_owner, JALIUM_WINDOW_STATE_MAXIMIZED);
        if (!current()) return;
    }
    if (normalizesMaximized && _owner->state == JALIUM_WINDOW_STATE_MAXIMIZED) {
        _owner->requestedState = JALIUM_WINDOW_STATE_NORMAL;
        PublishWindowState(_owner, JALIUM_WINDOW_STATE_NORMAL);
        if (!current()) return;
    }
    int previousX = _owner->x, previousY = _owner->y;
    if (!UpdateWindowGeometry(_owner) || !current()) return;
    // setFrame: can resize and relocate a window without windowDidMove:.
    // Publish the actual position before size callbacks so managed Left/Top
    // and subsequent moves agree with the restored frame.
    if (_owner->x != previousX || _owner->y != previousY) {
        JaliumPlatformEvent moved{}; moved.type = JALIUM_EVENT_MOVE;
        moved.move.x = _owner->x; moved.move.y = _owner->y;
        DispatchWindowEvent(_owner, moved);
        if (!current()) return;
    }
    JaliumPlatformEvent e{}; e.type = JALIUM_EVENT_RESIZE;
    e.resize.width = _owner->width; e.resize.height = _owner->height;
    e.resize.isUserInitiated = userResize;
    DispatchWindowEvent(_owner, e);
}
- (void)windowDidMove:(NSNotification*)note {
    if (!_owner) return;
    JaliumAppleWindowDelegate* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    auto* owner = _owner;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = owner->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)owner->view;
    uint64_t sequence = ++owner->geometrySequence;
    auto current = [&] {
        return _owner == owner && IsLiveWindow(owner, nativeWindow) && !owner->destroying &&
            (NSView*)owner->view == view && owner->geometrySequence == sequence;
    };
    if (_owner->appKitZooming && _owner->state == JALIUM_WINDOW_STATE_NORMAL) {
        PublishWindowState(_owner, JALIUM_WINDOW_STATE_MAXIMIZED);
        if (!current()) return;
    }
    if (!UpdateWindowGeometry(_owner) || !current()) return;
    JaliumPlatformEvent e{}; e.type = JALIUM_EVENT_MOVE;
    e.move.x = _owner->x; e.move.y = _owner->y;
    DispatchWindowEvent(_owner, e);
}
- (void)windowDidChangeBackingProperties:(NSNotification*)note {
    if (!_owner) return;
    InvalidateAppleGestures(_owner);
    InvalidateAppleTablets(_owner);
    JaliumAppleWindowDelegate* __attribute__((objc_precise_lifetime)) keepAlive = self;
    (void)keepAlive;
    auto* owner = _owner;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = owner->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)owner->view;
    uint64_t sequence = ++owner->geometrySequence;
    auto current = [&] {
        return _owner == owner && IsLiveWindow(owner, nativeWindow) && !owner->destroying &&
            (NSView*)owner->view == view && owner->geometrySequence == sequence;
    };
    float scale = nativeWindow.backingScaleFactor;
    if (!current()) return;
    _owner->scale = scale;
    if (!UpdateWindowGeometry(_owner) || !current()) return;
    JaliumPlatformEvent e{}; e.type = JALIUM_EVENT_DPI_CHANGED;
    e.dpiChanged.dpiX = e.dpiChanged.dpiY = lround(96 * _owner->scale);
    e.dpiChanged.suggestedX = _owner->x;
    e.dpiChanged.suggestedY = _owner->y;
    e.dpiChanged.suggestedWidth = _owner->width;
    e.dpiChanged.suggestedHeight = _owner->height;
    DispatchWindowEvent(_owner, e);
    if (!current()) return;
    [self windowDidResize:note];
}
- (void)windowDidBecomeKey:(NSNotification*)note {
    DispatchSimple(_owner,JALIUM_EVENT_ACTIVATE);
    if (_owner) [_owner->view applyCursor];
}
- (void)windowDidResignKey:(NSNotification*)note {InvalidateAppleGestures(_owner);InvalidateAppleTablets(_owner);if(_owner)[_owner->view cancelCursorTracking];DispatchSimple(_owner,JALIUM_EVENT_DEACTIVATE);}
- (void)windowWillMiniaturize:(NSNotification*)note {
    if (!_owner) return;
    [_owner->view cancelCursorTracking];
    if (!_owner->miniaturizing) {
        if (_owner->pendingMiniaturizationRequest) {
            // A previously unacknowledged request may start after recovery.
            // Preserve the latest explicit request and the current state.
            if (_owner->state == JALIUM_WINDOW_STATE_NORMAL) CaptureNormalFrame(_owner);
            if (!_owner) return;
            _owner->beforeMinimize = _owner->state;
            _owner->miniaturizing = true;
        } else if (!BeginWindowMinimize(_owner)) return;
    }
    if (!_owner) return;
    _owner->pendingMiniaturizationRequest = 0;
    ++_owner->miniaturizationSequence;
    // Stop custom resize tracking at the start of AppKit's animation, before
    // miniaturized and the framework state change at its completion.
    _owner->interactiveResize = false;
    ScheduleWindowMinimizationRecovery(_owner);
}
- (void)windowDidMiniaturize:(NSNotification*)note {
    if (!_owner) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = _owner->window;
    CompleteWindowMinimization(_owner, nativeWindow);
}
- (void)windowDidDeminiaturize:(NSNotification*)note {
    if (!_owner) return;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = _owner->window;
    CompleteWindowDeminiaturization(_owner, nativeWindow);
}
- (void)windowWillEnterFullScreen:(NSNotification*)note {
    InvalidateAppleGestures(_owner);
    InvalidateAppleTablets(_owner);
    if (!_owner) return;
    _owner->beforeFullScreen = _owner->state;
    if (!_owner->fullScreenTransition) {
        _owner->requestedState = JALIUM_WINDOW_STATE_FULLSCREEN;
        ++_owner->stateRequestSequence;
        if (!BeginFullScreenTransition(_owner)) return;
    }
    if (_owner->state == JALIUM_WINDOW_STATE_NORMAL) CaptureNormalFrame(_owner);
}
- (void)windowWillExitFullScreen:(NSNotification*)note {
    InvalidateAppleGestures(_owner);
    InvalidateAppleTablets(_owner);
    if (!_owner) return;
    if (!_owner->fullScreenTransition) {
        _owner->requestedState = _owner->beforeFullScreen;
        ++_owner->stateRequestSequence;
        BeginFullScreenTransition(_owner);
    }
}
- (void)windowDidEnterFullScreen:(NSNotification*)note {
    if (!_owner) return;
    // Starting the inverse transition inside AppKit's completion notification
    // is ignored. Drain the pending request after AppKit unwinds its transition.
    __weak JaliumAppleView* weakView = _owner->view;
    uint64_t completedRequest = _owner->fullScreenRequestSequence;
    dispatch_async(dispatch_get_main_queue(), ^{
        JaliumPlatformWindow* window = weakView.jaliumOwner;
        if (!IsLiveWindow(window) || !window->fullScreenTransition ||
            window->fullScreenRequestSequence != completedRequest) return;
        auto inputFocus = std::move(window->fullScreenContentFocus);
        window->fullScreenTransition = false;
        window->applyingWindowState = true;
        PublishWindowState(window, JALIUM_WINDOW_STATE_FULLSCREEN);
        if (weakView.jaliumOwner != window) return;
        RestoreFullScreenContentFocus(window, inputFocus);
        if (weakView.jaliumOwner != window) return;
        window->applyingWindowState = false;
        ApplyQueuedWindowState(window);
    });
}
- (void)windowDidExitFullScreen:(NSNotification*)note {
    if (!_owner) return;
    // AppKit restores its frame after notifying delegates. Applying the next
    // state inside the notification captures the fullscreen frame as RestoreBounds.
    __weak JaliumAppleView* weakView = _owner->view;
    uint64_t completedRequest = _owner->fullScreenRequestSequence;
    dispatch_async(dispatch_get_main_queue(), ^{
        JaliumPlatformWindow* window = weakView.jaliumOwner;
        if (!IsLiveWindow(window) || !window->fullScreenTransition ||
            window->fullScreenRequestSequence != completedRequest) return;
        auto inputFocus = std::move(window->fullScreenContentFocus);
        window->fullScreenTransition = false;
        window->applyingWindowState = true;
        ApplyAppleStyle(window);
        if (weakView.jaliumOwner != window) return;
        // AppKit can still expose its expanded exit frame here. Restore the
        // framework's saved geometry before publishing Normal or draining a
        // queued Zoom/minimize, which would otherwise save that expanded frame
        // as the next normal RestoreBounds. State callbacks then see the
        // restored surface and may apply newer geometry without being undone.
        if (window->beforeFullScreen == JALIUM_WINDOW_STATE_NORMAL && window->hasRestoreFrame) {
            [window->window setFrame:window->restoreFrame display:YES];
            if (weakView.jaliumOwner != window) return;
        } else if (window->beforeFullScreen == JALIUM_WINDOW_STATE_MAXIMIZED) {
            NSScreen* screen = window->window.screen ?: NSScreen.mainScreen;
            [window->window setFrame:MaximizedFrameForScreen(window->window, screen) display:YES];
            if (weakView.jaliumOwner != window) return;
            window->maximizedFrame = window->window.frame;
        }
        PublishWindowState(window, window->beforeFullScreen);
        if (weakView.jaliumOwner != window) return;
        RestoreFullScreenContentFocus(window, inputFocus);
        if (weakView.jaliumOwner != window) return;
        window->applyingWindowState = false;
        ApplyQueuedWindowState(window);
    });
}
- (void)windowDidFailToEnterFullScreen:(NSWindow*)window {
    if (!_owner) return;
    [self finishFailedFullScreenTransitionWithState:_owner->state];
}
- (void)windowDidFailToExitFullScreen:(NSWindow*)window {
    if (!_owner) return;
    [self finishFailedFullScreenTransitionWithState:JALIUM_WINDOW_STATE_FULLSCREEN];
}
- (void)finishFailedFullScreenTransitionWithState:(JaliumWindowState)actualState {
    if (!_owner || !_owner->fullScreenTransition) return;
    uint64_t failedRequest = _owner->fullScreenRequestSequence;
    __weak JaliumAppleView* weakView = _owner->view;
    // Keep callbacks and new transitions out of AppKit's failure stack, just
    // as on successful completion. Reject duplicate or retired completions.
    dispatch_async(dispatch_get_main_queue(), ^{
        JaliumPlatformWindow* current = weakView.jaliumOwner;
        if (!IsLiveWindow(current) || !current->fullScreenTransition ||
            current->fullScreenRequestSequence != failedRequest) return;
        // Abandon only the request that actually failed. A later identical
        // request is still newer and gets one attempt of its own.
        if (current->stateRequestSequence == failedRequest) {
            current->requestedState = actualState;
            current->requestedNativeZoom = false;
        }
        auto inputFocus = std::move(current->fullScreenContentFocus);
        current->fullScreenTransition = false;
        current->applyingWindowState = true;
        current->state = actualState;
        // Entry failure returns to an ordinary frame. Apply any style deferred
        // by the transition before observers receive the recovered state.
        // A failed exit still has the native fullscreen mask and keeps deferring.
        ApplyAppleStyle(current);
        if (weakView.jaliumOwner != current || !IsLiveWindow(current)) return;
        JaliumPlatformEvent e{}; e.type = JALIUM_EVENT_STATE_CHANGED;
        e.stateChanged.newState = actualState; DispatchWindowEvent(current, e);
        if (weakView.jaliumOwner != current || !IsLiveWindow(current)) return;
        RestoreFullScreenContentFocus(current, inputFocus);
        if (weakView.jaliumOwner != current || !IsLiveWindow(current)) return;
        current->applyingWindowState = false;
        ApplyQueuedWindowState(current);
    });
}
- (void)windowDidChangeScreen:(NSNotification*)note {
    if (!_owner) return;
    [self windowDidMove:note];
    if (_owner) DispatchSimple(_owner, JALIUM_EVENT_MONITORS_CHANGED);
}
@end

#else

#if TARGET_OS_TV
@interface JaliumAppleView : UIView <UIKeyInput>
#else
@interface JaliumAppleView : UIView <UIKeyInput,UIDropInteractionDelegate>
#endif
@property(nonatomic, assign) JaliumPlatformWindow* jaliumOwner;
#if !TARGET_OS_TV
@property(nonatomic, strong) UITextInputAssistantItem* jaliumAssistant;
@property(nonatomic) NSInteger lastOrientation;
#endif
@end
@implementation JaliumAppleView
+ (Class)layerClass{return [CAMetalLayer class];}
- (instancetype)initWithFrame:(CGRect)frame {self=[super initWithFrame:frame];if(self){
#if !TARGET_OS_TV
    _lastOrientation=-1;NSNotificationCenter* center=NSNotificationCenter.defaultCenter;[center addObserver:self selector:@selector(keyboardFrameChanged:) name:UIKeyboardWillChangeFrameNotification object:nil];[center addObserver:self selector:@selector(keyboardHidden:) name:UIKeyboardWillHideNotification object:nil];
    [self addInteraction:[[UIDropInteraction alloc]initWithDelegate:self]];
#endif
    }return self;}
- (void)dealloc {[NSNotificationCenter.defaultCenter removeObserver:self];}
- (BOOL)canBecomeFirstResponder{return YES;}
- (BOOL)hasText{return YES;}
- (void)insertText:(NSString*)text {for(NSUInteger i=0;i<text.length;){unichar hi=[text characterAtIndex:i++];uint32_t cp=hi;if(hi>=0xd800&&hi<=0xdbff&&i<text.length){unichar lo=[text characterAtIndex:i];if(lo>=0xdc00&&lo<=0xdfff){++i;cp=0x10000+((hi-0xd800)<<10)+(lo-0xdc00);}}JaliumPlatformEvent e{};e.type=JALIUM_EVENT_CHAR_INPUT;e.character.codepoint=cp;DispatchWindowEvent(_jaliumOwner,e);}}
- (void)deleteBackward {JaliumPlatformEvent e{};e.type=JALIUM_EVENT_KEY_DOWN;e.key.keyCode=0x08;DispatchWindowEvent(_jaliumOwner,e);}
- (void)layoutSubviews {[super layoutSubviews];if(!_jaliumOwner)return;CGFloat scale=self.contentScaleFactor;_jaliumOwner->scale=scale;_jaliumOwner->width=lround(self.bounds.size.width*scale);_jaliumOwner->height=lround(self.bounds.size.height*scale);JaliumPlatformEvent e{};e.type=JALIUM_EVENT_RESIZE;e.resize.width=_jaliumOwner->width;e.resize.height=_jaliumOwner->height;DispatchWindowEvent(_jaliumOwner,e);
#if !TARGET_OS_TV
    UIInterfaceOrientation native=self.window.windowScene.interfaceOrientation;NSInteger orientation=(native==UIInterfaceOrientationLandscapeLeft?1:native==UIInterfaceOrientationPortraitUpsideDown?2:native==UIInterfaceOrientationLandscapeRight?3:0);if(orientation!=self.lastOrientation){self.lastOrientation=orientation;JaliumPlatformEvent changed{};changed.type=JALIUM_EVENT_ORIENTATION_CHANGED;changed.orientationChanged.orientation=(int32_t)orientation;DispatchWindowEvent(_jaliumOwner,changed);}
#endif
}
- (void)safeAreaInsetsDidChange {[super safeAreaInsetsDidChange];if(!_jaliumOwner)return;UIEdgeInsets i=self.safeAreaInsets;CGFloat scale=self.contentScaleFactor;JaliumPlatformEvent e{};e.type=JALIUM_EVENT_SAFE_AREA_CHANGED;e.safeArea.top=i.top*scale;e.safeArea.bottom=i.bottom*scale;e.safeArea.left=i.left*scale;e.safeArea.right=i.right*scale;DispatchWindowEvent(_jaliumOwner,e);}
#if !TARGET_OS_TV
- (void)keyboardFrameChanged:(NSNotification*)notification {if(!_jaliumOwner||!self.window)return;CGRect screen=[notification.userInfo[UIKeyboardFrameEndUserInfoKey] CGRectValue];CGRect local=[self convertRect:screen fromView:nil];CGRect overlap=CGRectIntersection(self.bounds,local);JaliumPlatformEvent e{};e.type=JALIUM_EVENT_KEYBOARD_CHANGED;e.keyboard.visible=!CGRectIsNull(overlap)&&overlap.size.height>0.5;e.keyboard.heightPx=e.keyboard.visible?(int32_t)lround(overlap.size.height*self.contentScaleFactor):0;DispatchWindowEvent(_jaliumOwner,e);}
- (void)keyboardHidden:(NSNotification*)notification {if(!_jaliumOwner)return;JaliumPlatformEvent e{};e.type=JALIUM_EVENT_KEYBOARD_CHANGED;e.keyboard.visible=0;e.keyboard.heightPx=0;DispatchWindowEvent(_jaliumOwner,e);(void)notification;}
#endif
- (void)dispatchTouchSample:(UITouch*)touch type:(JaliumEventType)type flags:(uint32_t)sampleFlags primary:(BOOL)primary {CGPoint p=[touch locationInView:self];JaliumPlatformEvent e{};e.type=type;e.pointer.pointerId=(uint32_t)((uintptr_t)(__bridge void*)touch&0xffffffffu);e.pointer.x=p.x*self.contentScaleFactor;e.pointer.y=p.y*self.contentScaleFactor;e.pointer.pressure=touch.maximumPossibleForce>0?touch.force/touch.maximumPossibleForce:1;e.pointer.pointerType=touch.type==UITouchTypePencil?JALIUM_POINTER_PEN:JALIUM_POINTER_TOUCH;e.pointer.flags=JALIUM_POINTER_FLAG_IN_RANGE|sampleFlags|(primary?JALIUM_POINTER_FLAG_PRIMARY:0)|(type==JALIUM_EVENT_POINTER_UP||type==JALIUM_EVENT_POINTER_CANCEL?0:JALIUM_POINTER_FLAG_IN_CONTACT);e.pointer.toolType=touch.type==UITouchTypePencil?JALIUM_POINTER_TOOL_PENCIL:JALIUM_POINTER_TOOL_UNKNOWN;e.pointer.buttons=type==JALIUM_EVENT_POINTER_UP?0:JALIUM_POINTER_BUTTON_PRIMARY;e.pointer.timestampMillis=(int64_t)llround(touch.timestamp*1000.0);if(touch.type==UITouchTypePencil){CGFloat azimuth=[touch azimuthAngleInView:self];CGFloat tilt=(M_PI_2-touch.altitudeAngle)*180.0/M_PI;e.pointer.tiltX=cos(azimuth)*tilt;e.pointer.tiltY=sin(azimuth)*tilt;e.pointer.twist=azimuth*180.0/M_PI;}DispatchWindowEvent(_jaliumOwner,e);}
- (void)dispatchTouches:(NSSet<UITouch*>*)touches event:(UIEvent*)event type:(JaliumEventType)type {UITouch* primary=event.allTouches.anyObject;for(UITouch* touch in touches){BOOL isPrimary=touch==primary;if(type==JALIUM_EVENT_POINTER_MOVE){NSArray<UITouch*>* coalesced=[event coalescedTouchesForTouch:touch];for(UITouch* sample in coalesced)[self dispatchTouchSample:sample type:type flags:JALIUM_POINTER_FLAG_COALESCED primary:isPrimary];NSArray<UITouch*>* predicted=[event predictedTouchesForTouch:touch];for(UITouch* sample in predicted)[self dispatchTouchSample:sample type:type flags:JALIUM_POINTER_FLAG_PREDICTED primary:isPrimary];if(coalesced.count==0)[self dispatchTouchSample:touch type:type flags:0 primary:isPrimary];}else [self dispatchTouchSample:touch type:type flags:0 primary:isPrimary];}}
- (void)touchesBegan:(NSSet<UITouch*>*)t withEvent:(UIEvent*)e {[self dispatchTouches:t event:e type:JALIUM_EVENT_POINTER_DOWN];}
- (void)touchesMoved:(NSSet<UITouch*>*)t withEvent:(UIEvent*)e {[self dispatchTouches:t event:e type:JALIUM_EVENT_POINTER_MOVE];}
- (void)touchesEnded:(NSSet<UITouch*>*)t withEvent:(UIEvent*)e {[self dispatchTouches:t event:e type:JALIUM_EVENT_POINTER_UP];}
- (void)touchesCancelled:(NSSet<UITouch*>*)t withEvent:(UIEvent*)e {[self dispatchTouches:t event:e type:JALIUM_EVENT_POINTER_CANCEL];}
- (int32_t)virtualKeyForPress:(UIPress*)press {UIKey* key=press.key;if(key){NSString* chars=key.charactersIgnoringModifiers;return VirtualKeyFromCharacter(chars.length?[chars characterAtIndex:0]:0);}switch(press.type){case UIPressTypeUpArrow:return 0x26;case UIPressTypeDownArrow:return 0x28;case UIPressTypeLeftArrow:return 0x25;case UIPressTypeRightArrow:return 0x27;case UIPressTypeSelect:return 0x0d;case UIPressTypeMenu:return 0x1b;case UIPressTypePlayPause:return 0xb3;default:return 0;}}
- (void)dispatchPresses:(NSSet<UIPress*>*)presses type:(JaliumEventType)type {for(UIPress* press in presses){int32_t virtualKey=[self virtualKeyForPress:press];if(!virtualKey)continue;UIKey* key=press.key;JaliumPlatformEvent e{};e.type=type;e.key.keyCode=virtualKey;e.key.scanCode=key?(int32_t)key.keyCode:(int32_t)press.type;e.key.modifiers=key?ModifiersFromFlags(key.modifierFlags):0;DispatchWindowEvent(_jaliumOwner,e);}}
- (void)pressesBegan:(NSSet<UIPress*>*)presses withEvent:(UIPressesEvent*)event {[self dispatchPresses:presses type:JALIUM_EVENT_KEY_DOWN];[super pressesBegan:presses withEvent:event];}
- (void)pressesEnded:(NSSet<UIPress*>*)presses withEvent:(UIPressesEvent*)event {[self dispatchPresses:presses type:JALIUM_EVENT_KEY_UP];[super pressesEnded:presses withEvent:event];}
#if !TARGET_OS_TV
- (std::string)dropTypes:(id<UIDropSession>)session {std::string result;for(UIDragItem* item in session.items)for(NSString* type in item.itemProvider.registeredTypeIdentifiers){const char* utf8=type.UTF8String;if(!utf8)continue;if(!result.empty())result.push_back('\n');result+=utf8;}return result;}
- (void)dispatchDropSession:(id<UIDropSession>)session type:(JaliumEventType)type mime:(const char*)mime data:(const uint8_t*)data size:(uint32_t)size {if(!_jaliumOwner)return;CGPoint point=[session locationInView:self];std::string types=[self dropTypes:session];uint64_t identifier=(uint64_t)(__bridge void*)session;_jaliumOwner->dragSession=identifier;if(type==JALIUM_EVENT_DRAG_ENTER)_jaliumOwner->dragEffect=JALIUM_DRAG_EFFECT_NONE;JaliumPlatformEvent event{};event.type=type;event.drag.x=point.x*self.contentScaleFactor;event.drag.y=point.y*self.contentScaleFactor;event.drag.allowedEffects=JALIUM_DRAG_EFFECT_COPY|JALIUM_DRAG_EFFECT_MOVE;event.drag.sessionId=identifier;event.drag.mimeTypes=types.c_str();event.drag.dataMimeType=mime;event.drag.data=data;event.drag.dataSize=size;DispatchWindowEvent(_jaliumOwner,event);}
- (BOOL)dropInteraction:(UIDropInteraction*)interaction canHandleSession:(id<UIDropSession>)session {(void)interaction;return session.items.count>0;}
- (void)dropInteraction:(UIDropInteraction*)interaction sessionDidEnter:(id<UIDropSession>)session {(void)interaction;[self dispatchDropSession:session type:JALIUM_EVENT_DRAG_ENTER mime:nullptr data:nullptr size:0];}
- (UIDropProposal*)dropInteraction:(UIDropInteraction*)interaction sessionDidUpdate:(id<UIDropSession>)session {(void)interaction;[self dispatchDropSession:session type:JALIUM_EVENT_DRAG_OVER mime:nullptr data:nullptr size:0];UIDropOperation operation=UIDropOperationCancel;if(_jaliumOwner->dragEffect&JALIUM_DRAG_EFFECT_MOVE)operation=UIDropOperationMove;else if(_jaliumOwner->dragEffect&JALIUM_DRAG_EFFECT_COPY)operation=UIDropOperationCopy;return [[UIDropProposal alloc]initWithDropOperation:operation];}
- (void)dropInteraction:(UIDropInteraction*)interaction sessionDidExit:(id<UIDropSession>)session {(void)interaction;[self dispatchDropSession:session type:JALIUM_EVENT_DRAG_LEAVE mime:nullptr data:nullptr size:0];_jaliumOwner->dragSession=0;}
- (void)dropInteraction:(UIDropInteraction*)interaction performDrop:(id<UIDropSession>)session {(void)interaction;UIDragItem* item=session.items.firstObject;NSString* type=item.itemProvider.registeredTypeIdentifiers.firstObject;if(!type){[self dispatchDropSession:session type:JALIUM_EVENT_DROP mime:nullptr data:nullptr size:0];return;}__weak JaliumAppleView* weakSelf=self;[item.itemProvider loadDataRepresentationForTypeIdentifier:type completionHandler:^(NSData* data,NSError*){dispatch_async(dispatch_get_main_queue(),^{JaliumAppleView* strongSelf=weakSelf;if(!strongSelf)return;[strongSelf dispatchDropSession:session type:JALIUM_EVENT_DROP mime:type.UTF8String data:(const uint8_t*)data.bytes size:(uint32_t)data.length];strongSelf.jaliumOwner->dragSession=0;});}];}
#endif
@end

#endif

JaliumResult jalium_platform_init_impl()
{
#if TARGET_OS_OSX
    [NSApplication sharedApplication];
    [NSApp registerServicesMenuSendTypes:@[NSPasteboardTypeString] returnTypes:@[NSPasteboardTypeString]];
    ObserveNativeMenuTracking();
    ObserveAppleDisplayChanges();
    AppleKeyboardMapSnapshot();
#endif
    g_quit.store(false);return JALIUM_OK;
}
void jalium_platform_shutdown_impl()
{
#if TARGET_OS_OSX
    auto* notifications = NSNotificationCenter.defaultCenter;
    if (g_displayChangeState) g_displayChangeState->active.store(false, std::memory_order_release);
    g_displayChangeState.reset();
    if (g_displayChangeObserver) [notifications removeObserver:g_displayChangeObserver];
    g_displayChangeObserver = nil;
    if (g_menuTrackingBeginObserver) [notifications removeObserver:g_menuTrackingBeginObserver];
    if (g_menuTrackingEndObserver) [notifications removeObserver:g_menuTrackingEndObserver];
    g_menuTrackingBeginObserver = nil;
    g_menuTrackingEndObserver = nil;
    g_trackingMenus = nil;
    if (g_appleKeyboardObserver) {
        CFNotificationCenterRemoveObserver(CFNotificationCenterGetDistributedCenter(), &g_appleKeyboardObserverToken,
            kTISNotifySelectedKeyboardInputSourceChanged, nullptr);
        g_appleKeyboardObserver = false;
    }
    std::atomic_store(&g_appleKeyboardMap, std::shared_ptr<const AppleKeyboardMap>{});
#endif
}
JaliumPlatform jalium_platform_get_current_impl()
{
#if TARGET_OS_OSX
    return JALIUM_PLATFORM_MACOS;
#elif TARGET_OS_TV
    return JALIUM_PLATFORM_TVOS;
#elif TARGET_OS_VISION
    return JALIUM_PLATFORM_VISIONOS;
#else
    return JALIUM_PLATFORM_IOS;
#endif
}

int32_t jalium_platform_prefers_overlay_scrollbars(void)
{
#if TARGET_OS_OSX
    return NSScroller.preferredScrollerStyle == NSScrollerStyleOverlay;
#else
    return 1;
#endif
}

int32_t jalium_platform_prefers_reduced_motion(void)
{
#if TARGET_OS_OSX
    return NSWorkspace.sharedWorkspace.accessibilityDisplayShouldReduceMotion;
#else
    return UIAccessibilityIsReduceMotionEnabled();
#endif
}

#if TARGET_OS_OSX
namespace {
struct WordNavigationContext {
    NSString* text;
    NSAttributedString* attributed;
    NSTextContentStorage* content;
    NSTextLayoutManager* layout;

    explicit WordNavigationContext(NSString* value) : text(value) {
        attributed = [[NSAttributedString alloc] initWithString:value];
        content = [[NSTextContentStorage alloc] init];
        layout = [[NSTextLayoutManager alloc] init];
        [content addTextLayoutManager:layout];
        // Word navigation needs the logical paragraph's bidi order; it does
        // not use this text container for managed visual-line navigation.
        layout.textContainer = [[NSTextContainer alloc] initWithSize:NSMakeSize(1000000, 1000000)];
        content.attributedString = attributed;
    }
};

NSUInteger SnapWordCluster(NSString* text, NSUInteger index, bool forward) {
    if (index == 0 || index >= text.length) return MIN(index, text.length);
    NSRange cluster = [text rangeOfComposedCharacterSequenceAtIndex:index];
    return index == cluster.location ? index : forward ? NSMaxRange(cluster) : cluster.location;
}

// TextKit objects stay on their creating thread. Keep only one small current
// document per thread; large/transient documents are released after the query.
WordNavigationContext* GetWordContext(NSString* text, std::unique_ptr<WordNavigationContext>& transient) {
    static thread_local std::unique_ptr<WordNavigationContext> current;
    if (text.length > 65536) {
        transient = std::make_unique<WordNavigationContext>(text);
        return transient.get();
    }
    if (!current || ![current->text isEqualToString:text])
        current = std::make_unique<WordNavigationContext>(text);
    return current.get();
}
}
#endif

int32_t jalium_platform_text_word_boundary(
    const JaliumUtf16Char* characters, uint32_t length, int32_t index, int32_t direction)
{
#if TARGET_OS_OSX
    if ((!characters && length) || length > INT32_MAX || index < 0 ||
        static_cast<uint32_t>(index) > length || direction < 0 || direction > 3) return -1;
    if (!length) return 0;
    @autoreleasepool { @try {
        NSString* text = [[NSString alloc] initWithCharacters:reinterpret_cast<const unichar*>(characters) length:length];
        if (!text) return -1;
        NSUInteger origin = SnapWordCluster(text, index, direction == 0);
        std::unique_ptr<WordNavigationContext> transient;
        auto* context = GetWordContext(text, transient);
        auto* content = context->content;
        id<NSTextLocation> location = [content locationFromLocation:content.documentRange.location withOffset:origin];
        if (!location) return -1;
        NSTextSelection* selection = [[NSTextSelection alloc] initWithLocation:location affinity:NSTextSelectionAffinityDownstream];
        auto nativeDirection = static_cast<NSTextSelectionNavigationDirection>(direction);
        NSTextSelection* destination = [context->layout.textSelectionNavigation destinationSelectionForTextSelection:selection
            direction:nativeDirection destination:NSTextSelectionNavigationDestinationWord extending:NO confined:NO];
        if (!destination || !destination.textRanges.count) return static_cast<int32_t>(origin);
        NSInteger offset = [content offsetFromLocation:content.documentRange.location
            toLocation:destination.textRanges.firstObject.location];
        if (offset < 0 || offset > length) return -1;
        return static_cast<int32_t>(SnapWordCluster(text, offset, offset >= origin));
    } @catch (NSException*) { return -1; } }
#else
    (void)characters; (void)length; (void)index; (void)direction;
    return -1;
#endif
}

int32_t jalium_platform_text_word_selection_boundary(
    const JaliumUtf16Char* characters, uint32_t length, int32_t start, int32_t rangeLength, int32_t direction)
{
#if TARGET_OS_OSX
    if ((!characters && length) || length > INT32_MAX || start < 0 || rangeLength < 0 ||
        static_cast<uint32_t>(start) > length || static_cast<uint32_t>(rangeLength) > length - start ||
        direction < 0 || direction > 3) return -1;
    if (!rangeLength) return jalium_platform_text_word_boundary(characters, length, start, direction);
    @autoreleasepool { @try {
        NSString* text = [[NSString alloc] initWithCharacters:reinterpret_cast<const unichar*>(characters) length:length];
        if (!text) return -1;
        NSUInteger first = SnapWordCluster(text, start, false);
        NSUInteger end = SnapWordCluster(text, start + rangeLength, true);
        std::unique_ptr<WordNavigationContext> transient;
        auto* context = GetWordContext(text, transient);
        auto* content = context->content;
        auto firstLocation = [content locationFromLocation:content.documentRange.location withOffset:first];
        auto endLocation = [content locationFromLocation:content.documentRange.location withOffset:end];
        if (!firstLocation || !endLocation) return -1;
        NSTextRange* range = [[NSTextRange alloc] initWithLocation:firstLocation endLocation:endLocation];
        NSTextSelection* selection = [[NSTextSelection alloc] initWithRange:range affinity:NSTextSelectionAffinityDownstream
            granularity:NSTextSelectionGranularityCharacter];
        NSTextSelection* destination = [context->layout.textSelectionNavigation destinationSelectionForTextSelection:selection
            direction:static_cast<NSTextSelectionNavigationDirection>(direction)
            destination:NSTextSelectionNavigationDestinationWord extending:NO confined:NO];
        if (!destination || !destination.textRanges.count) return -1;
        NSInteger offset = [content offsetFromLocation:content.documentRange.location
            toLocation:destination.textRanges.firstObject.location];
        if (offset < 0 || offset > length) return -1;
        return static_cast<int32_t>(SnapWordCluster(text, offset, offset >= first));
    } @catch (NSException*) { return -1; } }
#else
    (void)characters; (void)length; (void)start; (void)rangeLength; (void)direction;
    return -1;
#endif
}

JaliumResult jalium_platform_text_word_range(
    const JaliumUtf16Char* characters, uint32_t length, int32_t index, int32_t* start, int32_t* rangeLength)
{
    if (start) *start = 0;
    if (rangeLength) *rangeLength = 0;
#if TARGET_OS_OSX
    if (!start || !rangeLength || (!characters && length) || length > INT32_MAX || index < 0 ||
        static_cast<uint32_t>(index) > length) return JALIUM_ERROR_INVALID_ARGUMENT;
    if (!length) return JALIUM_OK;
    @autoreleasepool { @try {
        NSString* text = [[NSString alloc] initWithCharacters:reinterpret_cast<const unichar*>(characters) length:length];
        if (!text) return JALIUM_ERROR_INVALID_ARGUMENT;
        NSUInteger origin = SnapWordCluster(text, MIN(static_cast<NSUInteger>(index), text.length - 1), false);
        std::unique_ptr<WordNavigationContext> transient;
        auto* context = GetWordContext(text, transient);
        // AppKit's mouse selection deliberately uses different linguistic
        // units from TextKit keyboard movement (e.g. Japanese and Thai).
        NSRange word = [context->attributed doubleClickAtIndex:origin];
        if (word.location == NSNotFound || word.location > text.length || word.length > text.length - word.location)
            return JALIUM_ERROR_INVALID_ARGUMENT;
        NSUInteger first = SnapWordCluster(text, word.location, false);
        NSUInteger end = SnapWordCluster(text, NSMaxRange(word), true);
        *start = static_cast<int32_t>(first);
        *rangeLength = static_cast<int32_t>(end - first);
        return JALIUM_OK;
    } @catch (NSException*) { return JALIUM_ERROR_INVALID_ARGUMENT; } }
#else
    (void)characters; (void)length; (void)index;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

void jalium_apple_set_root_view(intptr_t nativeView)
{g_rootView=nativeView?(__bridge id)(void*)nativeView:nil;}
void jalium_apple_register_scene_root(const char* sceneId,intptr_t nativeView)
{
#if TARGET_OS_OSX
    (void)sceneId;(void)nativeView;
#else
    if(!sceneId||!*sceneId||!nativeView)return;UIView* view=(__bridge UIView*)(void*)nativeView;
    std::scoped_lock lock(g_windowsMutex);auto it=std::find_if(g_sceneRoots.begin(),g_sceneRoots.end(),
        [&](const SceneRoot& root){return root.id==sceneId;});
    if(it==g_sceneRoots.end())g_sceneRoots.push_back({sceneId,view,0});else it->view=view;
    g_rootView=view;
#endif
}
void jalium_apple_unregister_scene_root(const char* sceneId)
{
#if TARGET_OS_OSX
    (void)sceneId;
#else
    if(!sceneId)return;std::vector<JaliumPlatformWindow*> affected;
    {std::scoped_lock lock(g_windowsMutex);auto it=std::find_if(g_sceneRoots.begin(),g_sceneRoots.end(),
        [&](const SceneRoot& root){return root.id==sceneId;});if(it==g_sceneRoots.end())return;
        UIView* view=it->view;for(auto* window:g_windows)if(window->sceneRoot==view)affected.push_back(window);
        g_sceneRoots.erase(it);}
    for(auto* window:affected)DispatchSimple(window,JALIUM_EVENT_CLOSE_REQUESTED);
#endif
}
void jalium_apple_notify_lifecycle(int32_t eventType)
{
    JaliumEventType type=(JaliumEventType)eventType;
    if(type!=JALIUM_EVENT_APP_PAUSE&&type!=JALIUM_EVENT_APP_RESUME&&
       type!=JALIUM_EVENT_APP_DESTROY&&type!=JALIUM_EVENT_LOW_MEMORY)return;
    std::vector<JaliumPlatformWindow*> copy;{std::scoped_lock lock(g_windowsMutex);copy=g_windows;}
    for(auto* window:copy)DispatchSimple(window,type);
}

JaliumPlatformWindow* jalium_window_create(const JaliumWindowParams* params)
{
    if(!params||params->width<=0||params->height<=0)return nullptr;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread) return nullptr;
#endif
    auto result=std::make_unique<JaliumPlatformWindow>();
    result->width=params->width;result->height=params->height;
    result->x=params->x;result->y=params->y;result->style=params->style;
#if TARGET_OS_OSX
    result->creating = true;
    AppleWindowCreationScope creation;
    auto cancelled = [&] {
        if (result->destroying) return true;
        bool alreadyClosed = creation.Closed(result->window);
        if (!creation.deferredClose && !alreadyClosed) return false;
        result->nativeClosing = alreadyClosed;
        jalium_window_destroy(result.get());
        return true;
    };
    AppleKeyboardMapSnapshot();
    NSUInteger mask = AppleStyleMask(params->style);
    CGFloat scale = NSScreen.mainScreen.backingScaleFactor ?: 1.0;
    NSRect rect=NSMakeRect(0, 0, params->width / scale, params->height / scale);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = nil;
    {
        JaliumAppleWindow* __attribute__((objc_precise_lifetime)) allocated = [JaliumAppleWindow alloc];
        creation.preparingWindow = allocated;
        struct FinishPreparation {
            AppleWindowCreationScope& creation;
            ~FinishPreparation() { creation.preparingWindow = nil; }
        } preparation{creation};
        nativeWindow = [allocated initWithContentRect:rect styleMask:mask backing:NSBackingStoreBuffered defer:NO];
        result->window = nativeWindow;
        if (!nativeWindow) return nullptr;
        nativeWindow.releasedWhenClosed = NO;
    }
    if (cancelled()) return nullptr;
    ((JaliumAppleWindow*)nativeWindow).jaliumOwner = result.get();
    if (cancelled()) return nullptr;
    result->delegate = [JaliumAppleWindowDelegate new];
    result->delegate.owner = result.get();
    nativeWindow.delegate = result->delegate;
    if (cancelled()) return nullptr;
    [nativeWindow center];
    if (cancelled()) return nullptr;
    NSRect frame = nativeWindow.frame;
    if (cancelled()) return nullptr;
    NSScreen* screen = nativeWindow.screen;
    if (cancelled()) return nullptr;
    NSPoint defaults = FrameworkScreenPoint(NSMakePoint(NSMinX(frame), NSMaxY(frame)), screen);
    if (cancelled()) return nullptr;
    NSPoint requested = NSMakePoint(params->x == JALIUM_DEFAULT_POS ? defaults.x : params->x,
        params->y == JALIUM_DEFAULT_POS ? defaults.y : params->y);
    screen = nativeWindow.screen;
    if (cancelled()) return nullptr;
    NSScreen* destination = ScreenForFrameworkPoint(requested, screen);
    if (cancelled()) return nullptr;
    NSPoint topLeft = NativeScreenPoint(requested, destination);
    if (cancelled()) return nullptr;
    if (params->x == JALIUM_DEFAULT_POS) topLeft.x = NSMinX(frame);
    if (params->y == JALIUM_DEFAULT_POS) topLeft.y = NSMaxY(frame);
    [nativeWindow setFrameTopLeftPoint:topLeft];
    if (cancelled()) return nullptr;
    result->view=[[JaliumAppleView alloc]initWithFrame:NSMakeRect(0,0,rect.size.width,rect.size.height)];
    if (cancelled()) return nullptr;
    result->view.autoresizingMask=NSViewWidthSizable|NSViewHeightSizable;
    if (cancelled()) return nullptr;
    result->view.jaliumOwner=result.get();
    if (cancelled()) return nullptr;
    // Keep the native material and renderer as siblings.
    NSRect contentFrame = result->view.frame;
    if (cancelled()) return nullptr;
    NSView* content = [[NSView alloc] initWithFrame:contentFrame];
    if (cancelled()) return nullptr;
    [content addSubview:result->view];
    if (cancelled()) return nullptr;
    nativeWindow.contentView=content;
    if (cancelled()) return nullptr;
    nativeWindow.title=StringFromUtf16(params->title);
    if (cancelled()) return nullptr;
    nativeWindow.acceptsMouseMovedEvents=YES;
    if (cancelled()) return nullptr;
    CGFloat backingScale = nativeWindow.backingScaleFactor;
    if (cancelled()) return nullptr;
    result->scale=backingScale;
    frame=nativeWindow.frame;
    if (cancelled()) return nullptr;
    screen=nativeWindow.screen;
    if (cancelled()) return nullptr;
    NSPoint positioned = FrameworkScreenPoint(NSMakePoint(NSMinX(frame), NSMaxY(frame)), screen);
    if (cancelled()) return nullptr;
    result->x=lround(positioned.x); result->y=lround(positioned.y);
    ApplyAppleStyle(result.get());
    if (cancelled()) return nullptr;
    UpdateWindowGeometry(result.get());
    if (cancelled()) return nullptr;
    if (params->parentHandle) {
        jalium_window_set_owner(result.get(), params->parentHandle);
        if (cancelled()) return nullptr;
    }
    ObserveWindowStateCompletions(result.get());
    if (cancelled()) return nullptr;
    creation.Stop();
    if (cancelled()) return nullptr;
    result->creating = false;
#else
    UIView* root=AcquireRootView();if(!root)return nullptr;
    result->sceneRoot=root;
    result->view=[[JaliumAppleView alloc]initWithFrame:root.bounds];
    result->view.autoresizingMask=UIViewAutoresizingFlexibleWidth|UIViewAutoresizingFlexibleHeight;
    result->view.jaliumOwner=result.get();
#if TARGET_OS_VISION
    // Spatial scenes have a view-specific scale, not a global UIScreen.
    CGFloat sceneScale=root.traitCollection.displayScale;
    result->view.contentScaleFactor=sceneScale>0?sceneScale:root.contentScaleFactor;
#else
    result->view.contentScaleFactor=UIScreen.mainScreen.scale;
#endif
    result->scale=result->view.contentScaleFactor;[root addSubview:result->view];
    result->width=lround(root.bounds.size.width*result->scale);
    result->height=lround(root.bounds.size.height*result->scale);
#endif
    {std::scoped_lock lock(g_windowsMutex);g_windows.push_back(result.get());}
    return result.release();
}

int32_t jalium_apple_window_set_tablet_callback(JaliumPlatformWindow* window, JaliumAppleTabletCallback callback, void* userData)
{
#if TARGET_OS_OSX
    if (!NSThread.isMainThread) return JALIUM_ERROR_INVALID_STATE;
    if (!window || !IsLiveWindow(window) || window->destroying) return JALIUM_ERROR_INVALID_ARGUMENT;
    InvalidateAppleTablets(window);
    auto state = std::make_shared<AppleTabletState>();
    state->callback = callback; state->userData = userData;
    state->owner = window; state->window = window->window;
    window->tablets = state;
    gAppleTabletStates.erase(std::remove_if(gAppleTabletStates.begin(), gAppleTabletStates.end(),
        [](const auto& weak) { return weak.expired(); }), gAppleTabletStates.end());
    gAppleTabletStates.push_back(state);
    return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

int32_t jalium_apple_window_set_gesture_callback(JaliumPlatformWindow* window,
    JaliumAppleGestureCallback callback, void* userData)
{
#if TARGET_OS_OSX
    if (!NSThread.isMainThread) return JALIUM_ERROR_INVALID_STATE;
    if (!window || !IsLiveWindow(window) || window->destroying) return JALIUM_ERROR_INVALID_ARGUMENT;
    auto previous = window->gestures;
    auto state = std::make_shared<AppleGestureState>();
    state->callback = callback; state->userData = userData;
    window->gestures = state;
    if (previous) {
        auto oldCallback = previous->callback; void* oldData = previous->userData;
        uint64_t sequence = previous->sequence; bool claimed = previous->claimed || previous->kinds != 0;
        previous->callback = nullptr; ClearAppleGesture(previous);
        // Install first: a cancellation callback's newer registration wins.
        if (oldCallback && claimed && sequence) {
            JaliumAppleGestureEvent event{}; event.size = sizeof(event);
            event.sequence = sequence; event.phase = JALIUM_APPLE_GESTURE_CANCEL; event.scale = 1;
            oldCallback(&event, oldData);
        }
    }
    return JALIUM_OK;
#else
    (void)window; (void)callback; (void)userData; return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

void jalium_window_destroy(JaliumPlatformWindow* window)
{
    if(!window || window->destroying)return;
    window->destroying = true;
    #if TARGET_OS_OSX
    InvalidateAppleTablets(window);
    InvalidateAppleWritingTools(window->view);
    for (id observer in window->stateCompletionObservers)
        [NSNotificationCenter.defaultCenter removeObserver:observer];
    window->stateCompletionObservers = nil;
    CancelAppleDrag(window);
    [window->systemMenu cancelTrackingWithoutAnimation];
    [window->view.accessibilityBridge detach];
    window->view.accessibilityBridge = nil;
    RefreshWindowMenuItem(window);
    #endif
    {std::scoped_lock lock(g_windowsMutex);std::erase(g_windows,window);}
    window->view.jaliumOwner=nullptr;
#if TARGET_OS_OSX
    [window->view cancelCursorTracking];
    ((JaliumAppleWindow*)window->window).jaliumOwner = nullptr;
    [window->window.parentWindow removeChildWindow:window->window];
    for (NSWindow* child in window->window.childWindows.copy)
        [window->window removeChildWindow:child];
    window->delegate.owner=nullptr;
    window->window.delegate=nil;[window->window orderOut:nil];
    if (!window->nativeClosing) [window->window close];
#else
    ReleaseRootView(window->sceneRoot);
    [window->view removeFromSuperview];
#endif
    DispatchSimple(window,JALIUM_EVENT_DESTROYED);
#if TARGET_OS_OSX
    // The factory owns an unpublished object until its last SDK callback
    // unwinds. Cancellation detaches it now; the unique_ptr frees it once.
    if (window->creating) return;
#endif
    delete window;
}
void jalium_window_show(JaliumPlatformWindow* w){if(!w)return;w->visible=true;
#if TARGET_OS_OSX
    jalium_apple_window_show(w, (w->style & JALIUM_WINDOW_STYLE_POPUP) == 0);
#else
    w->view.hidden=NO;[w->view becomeFirstResponder];
#endif
}
void jalium_apple_window_show(JaliumPlatformWindow* w, int32_t activate)
{
    if (!w) return;
    w->visible = true;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    RefreshWindowMenuItem(w);
    if (!IsLiveWindow(w, nativeWindow) || !w->visible) return;
    // orderFront may constrain the first displayed frame to the screen's
    // available area. This is part of Show, and must not clear a maximized
    // state requested before showing or replace its saved normal frame.
    bool wasApplyingState = w->applyingState;
    w->applyingState = true;
    if (w->miniaturizing || w->deminiaturizing) {
        if (activate && w->enabled) w->pendingActivation = true;
        w->applyingState = wasApplyingState;
        return;
    }
    if (activate && w->enabled) {
        [nativeWindow makeKeyAndOrderFront:nil];
        if (IsLiveWindow(w, nativeWindow)) [nativeWindow makeFirstResponder:w->view];
    } else {
        [nativeWindow orderFront:nil];
    }
    if (IsLiveWindow(w, nativeWindow)) {
        w->applyingState = wasApplyingState;
        if (w->state == JALIUM_WINDOW_STATE_MAXIMIZED) {
            NSRect frame = nativeWindow.frame;
            if (!IsLiveWindow(w, nativeWindow)) return;
            w->maximizedFrame = frame;
        }
        ApplyQueuedWindowState(w);
    }
#else
    w->view.hidden = NO;
    if (activate && w->enabled) [w->view becomeFirstResponder];
#endif
}

int32_t jalium_apple_window_set_style(JaliumPlatformWindow* w, uint32_t style)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    w->style = style;
    ApplyAppleStyle(w);
    return JALIUM_OK;
#else
    (void)style;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_set_editing_command_query(
    JaliumPlatformWindow* w, JaliumEditingCommandQuery query, void* userData)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w)) return JALIUM_ERROR_INVALID_STATE;
    w->editingCommandQuery = query;
    w->editingCommandUserData = userData;
    return JALIUM_OK;
#else
    (void)query; (void)userData;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_set_titlebar_extended(JaliumPlatformWindow* w, int32_t extended)
{
    if (!w || (extended != 0 && extended != 1)) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    bool requested = extended != 0;
    if (w->extendedTitleBar == requested) return JALIUM_OK;
    w->extendedTitleBar = requested;
    // ApplyAppleStyle preserves the client size, top-left position and focus.
    // During fullscreen it defers frame changes until AppKit completes exit.
    ApplyAppleStyle(w);
    return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

int32_t jalium_apple_window_set_titlebar_content_height(JaliumPlatformWindow* w, double height)
{
    if (!w || !std::isfinite(height) || height <= 0) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!IsLiveWindow(w) || w->destroying) return JALIUM_ERROR_INVALID_STATE;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    w->titleBarContentHeight = height;
    [nativeWindow layoutIfNeeded];
    return IsLiveWindow(w, nativeWindow) && !w->destroying ? JALIUM_OK : JALIUM_ERROR_INVALID_STATE;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

int32_t jalium_apple_window_get_restore_bounds(JaliumPlatformWindow* w,
    int32_t* x, int32_t* y, int32_t* width, int32_t* height)
{
    if (!w || !x || !y || !width || !height) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || w->destroying) return JALIUM_ERROR_INVALID_STATE;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)w->view;
    struct Snapshot {
        NSRect frame; NSSize content; NSPoint origin; NSScreen* screen;
        JaliumWindowState state; uint64_t geometry, request, viewRevision; float scale; bool currentFrame;
    };
    auto live = [&] { return IsLiveWindow(w, nativeWindow) && !w->destroying && (NSView*)w->view == view; };
    auto usesCurrentFrame = [&] { return w->state == JALIUM_WINDOW_STATE_NORMAL &&
        !w->fullScreenTransition && !w->applyingWindowState && !w->miniaturizing && !w->deminiaturizing; };
    auto read = [&](Snapshot& snapshot) {
        if (!live()) return false;
        snapshot.state = w->state; snapshot.geometry = w->geometrySequence;
        snapshot.request = w->stateRequestSequence; snapshot.scale = w->scale;
        snapshot.currentFrame = usesCurrentFrame();
        snapshot.viewRevision = snapshot.currentFrame ? w->view.geometryRevision : 0;
        NSRect savedFrame = w->restoreFrame; NSSize savedContent = w->restoreContentSize;
        if (!snapshot.currentFrame && !w->hasRestoreFrame) return false;
        auto current = [&] { return live() && w->state == snapshot.state &&
            w->geometrySequence == snapshot.geometry && w->stateRequestSequence == snapshot.request &&
            w->scale == snapshot.scale && usesCurrentFrame() == snapshot.currentFrame &&
            (!snapshot.currentFrame || w->view.geometryRevision == snapshot.viewRevision) &&
            (snapshot.currentFrame || (w->hasRestoreFrame && NSEqualRects(w->restoreFrame, savedFrame) &&
                NSEqualSizes(w->restoreContentSize, savedContent))); };
        snapshot.frame = snapshot.currentFrame ? nativeWindow.frame : savedFrame;
        if (!current()) return false;
        snapshot.content = snapshot.currentFrame ? view.bounds.size : savedContent;
        if (!current()) return false;
        snapshot.screen = nativeWindow.screen;
        if (!current()) return false;
        snapshot.origin = FrameworkScreenPoint(NSMakePoint(NSMinX(snapshot.frame), NSMaxY(snapshot.frame)), snapshot.screen);
        return current();
    };
    for (int attempt = 0; attempt < 8; ++attempt) {
        Snapshot first{}, second{};
        if (!live()) break;
        if (!read(first) || !read(second)) continue;
        if (!NSEqualRects(first.frame, second.frame) || !NSEqualSizes(first.content, second.content) ||
            !NSEqualPoints(first.origin, second.origin) || first.screen != second.screen ||
            first.state != second.state || first.geometry != second.geometry || first.request != second.request ||
            first.scale != second.scale || first.currentFrame != second.currentFrame || first.viewRevision != second.viewRevision) continue;
        *x = lround(second.origin.x); *y = lround(second.origin.y);
        *width = lround(second.content.width * second.scale); *height = lround(second.content.height * second.scale);
        return JALIUM_OK;
    }
    return JALIUM_ERROR_INVALID_STATE;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_get_client_origin(JaliumPlatformWindow* w, int32_t* x, int32_t* y)
{
    if (!w || !x || !y) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || w->destroying) return JALIUM_ERROR_INVALID_STATE;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    NSView* __attribute__((objc_precise_lifetime)) view = (NSView*)w->view;
    struct Snapshot { NSPoint local, screenPoint, origin; NSScreen* screen; uint64_t geometry, request, viewRevision; float scale; };
    auto live = [&] { return IsLiveWindow(w, nativeWindow) && !w->destroying && (NSView*)w->view == view; };
    auto read = [&](Snapshot& snapshot) {
        if (!live()) return false;
        snapshot.geometry = w->geometrySequence; snapshot.request = w->stateRequestSequence; snapshot.scale = w->scale;
        snapshot.viewRevision = w->view.geometryRevision;
        auto current = [&] { return live() && w->geometrySequence == snapshot.geometry &&
            w->stateRequestSequence == snapshot.request && w->scale == snapshot.scale &&
            w->view.geometryRevision == snapshot.viewRevision; };
        snapshot.local = [view convertPoint:NSZeroPoint toView:nil];
        if (!current()) return false;
        snapshot.screenPoint = [nativeWindow convertPointToScreen:snapshot.local];
        if (!current()) return false;
        snapshot.screen = nativeWindow.screen;
        if (!current()) return false;
        snapshot.origin = FrameworkScreenPoint(snapshot.screenPoint, snapshot.screen);
        return current();
    };
    for (int attempt = 0; attempt < 8; ++attempt) {
        Snapshot first{}, second{};
        if (!live()) break;
        if (!read(first) || !read(second)) continue;
        if (!NSEqualPoints(first.local, second.local) || !NSEqualPoints(first.screenPoint, second.screenPoint) ||
            !NSEqualPoints(first.origin, second.origin) || first.screen != second.screen ||
            first.geometry != second.geometry || first.request != second.request || first.scale != second.scale ||
            first.viewRevision != second.viewRevision) continue;
        *x = lround(second.origin.x); *y = lround(second.origin.y);
        return JALIUM_OK;
    }
    return JALIUM_ERROR_INVALID_STATE;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

#if TARGET_OS_OSX
static NSScreen* ScreenAtPoint(NSPoint point, bool requireWorkArea = true)
{
    NSArray<NSScreen*>* screens = NSScreen.screens;
    std::vector<NSRect> frames;
    for (NSScreen* screen in screens)
        frames.push_back(requireWorkArea && NSIsEmptyRect(screen.visibleFrame) ? NSZeroRect : screen.frame);
    size_t index = jalium::platform::apple::NearestStartupScreen(point, frames);
    return index < screens.count ? screens[index] : nil;
}
#endif

int32_t jalium_apple_window_apply_startup_location(JaliumPlatformWindow* w, int32_t location, intptr_t owner)
{
    if (!w || location < 0 || location > 2) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w)) return JALIUM_ERROR_INVALID_STATE;
    if (location == 0 || (location == 2 && !owner)) return JALIUM_OK;
    NSWindow* nativeWindow = w->window;
    NSWindow* ownerWindow = nil;
    if (owner) {
        id object = (__bridge id)(void*)owner;
        if ([object isKindOfClass:NSWindow.class]) ownerWindow = object;
        else if ([object isKindOfClass:NSView.class]) ownerWindow = [(NSView*)object window];
        if (!ownerWindow || ownerWindow == nativeWindow) return JALIUM_ERROR_INVALID_ARGUMENT;
    }
    auto* ownerState = [ownerWindow isKindOfClass:JaliumAppleWindow.class]
        ? ((JaliumAppleWindow*)ownerWindow).jaliumOwner : nullptr;
    if ([ownerWindow isKindOfClass:JaliumAppleWindow.class] &&
        (!ownerState || !IsLiveWindow(ownerState, ownerWindow))) return JALIUM_ERROR_INVALID_STATE;
    NSScreen* screen = ownerWindow.screen;
    if (!screen && ownerWindow) {
        NSRect frame = ownerWindow.frame;
        screen = ScreenAtPoint(NSMakePoint(NSMidX(frame), NSMidY(frame)));
    }
    if (!screen) screen = ScreenAtPoint(NSEvent.mouseLocation);
    if (!screen || NSIsEmptyRect(screen.visibleFrame)) return JALIUM_ERROR_INVALID_STATE;

    bool useRestore = w->state != JALIUM_WINDOW_STATE_NORMAL || w->fullScreenTransition ||
        w->applyingWindowState || w->miniaturizing || w->deminiaturizing;
    if (useRestore && !w->hasRestoreFrame) return JALIUM_ERROR_INVALID_STATE;
    if (w->applyingAppleStyle) {
        SynchronizeRestoreStyle(w);
        if (!IsLiveWindow(w, nativeWindow)) return JALIUM_ERROR_INVALID_STATE;
    }
    NSRect frame = useRestore ? w->restoreFrame : nativeWindow.frame;
    NSRect work = screen.visibleFrame;
    NSRect reference = work;
    bool normalOwner = ownerWindow && !ownerWindow.miniaturized &&
        !(ownerWindow.styleMask & NSWindowStyleMaskFullScreen) &&
        (ownerState ? ownerState->state == JALIUM_WINDOW_STATE_NORMAL : !ownerWindow.zoomed);
    if (location == 2 && normalOwner) reference = ownerWindow.frame;
    // Keep the entire frame accessible when it fits; oversized frames retain
    // an accessible top-left edge instead of placing chrome off screen.
    frame = jalium::platform::apple::CenterStartupFrame(frame, reference, work);
    if (useRestore) {
        w->restoreFrame = frame;
        w->pendingStartupPlacement = true;
        if (w->state != JALIUM_WINDOW_STATE_MAXIMIZED || w->fullScreenTransition ||
            w->applyingWindowState || w->miniaturizing || w->deminiaturizing)
            return JALIUM_OK;
        frame = MaximizedFrameForScreen(nativeWindow, screen);
    }
    bool wasApplyingState = w->applyingState;
    w->applyingState = true;
    [nativeWindow setFrame:frame display:NO];
    if (!IsLiveWindow(w, nativeWindow)) return JALIUM_ERROR_INVALID_STATE;
    w->applyingState = wasApplyingState;
    if (useRestore) w->maximizedFrame = nativeWindow.frame;
    return UpdateWindowGeometry(w) ? JALIUM_OK : JALIUM_ERROR_INVALID_STATE;
#else
    (void)owner;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

int32_t jalium_apple_window_titlebar_double_click(JaliumPlatformWindow* w)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || w->destroying) return JALIUM_ERROR_INVALID_STATE;
    if (!w->enabled) return JALIUM_ERROR_INVALID_STATE;
    if (w->fullScreenTransition || w->appKitZooming) return JALIUM_OK;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    uint64_t request = w->stateRequestSequence;
    bool wasVisible = w->visible;
    auto live = [&] { return IsLiveWindow(w, nativeWindow) && !w->destroying; };
    auto current = [&] { return live() && w->stateRequestSequence == request &&
        w->enabled && w->visible == wasVisible && !w->fullScreenTransition && !w->appKitZooming; };
    bool minimized = nativeWindow.miniaturized;
    if (!live()) return JALIUM_ERROR_INVALID_STATE;
    if (!current() || minimized) return JALIUM_OK;
    NSUInteger mask = nativeWindow.styleMask;
    if (!live()) return JALIUM_ERROR_INVALID_STATE;
    if (!current() || (mask & NSWindowStyleMaskFullScreen)) return JALIUM_OK;
    // Read on each gesture so changing Desktop & Dock preferences takes effect
    // without restarting the application. Never write the user's preference.
    id action = [NSUserDefaults.standardUserDefaults objectForKey:@"AppleActionOnDoubleClick"];
    if (!live()) return JALIUM_ERROR_INVALID_STATE;
    if (!current()) return JALIUM_OK;
    if (action && ![action isKindOfClass:NSString.class]) return JALIUM_OK;
    if ([action isEqualToString:@"Minimize"]) {
        if (w->style & JALIUM_WINDOW_STYLE_MINIMIZABLE)
            ApplyWindowState(w, JALIUM_WINDOW_STATE_MINIMIZED);
    } else if ([action isEqualToString:@"Fill"]) {
        if (w->style & JALIUM_WINDOW_STYLE_MAXIMIZABLE)
            ApplyWindowState(w, w->state == JALIUM_WINDOW_STATE_MAXIMIZED
                ? JALIUM_WINDOW_STATE_NORMAL : JALIUM_WINDOW_STATE_MAXIMIZED);
    } else if (!action || [action isEqualToString:@"Maximize"]) {
        [nativeWindow zoom:nil];
    }
    // "None" and unknown future settings deliberately do not resize the window.
    return live() ? JALIUM_OK : JALIUM_ERROR_INVALID_STATE;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_set_system_backdrop(JaliumPlatformWindow* w, int32_t backdrop)
{
    if (!w || backdrop < 0 || backdrop > 4) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (backdrop == 0) {
        [w->backdropView removeFromSuperview];
        w->backdropView = nil;
    } else {
        if (!w->backdropView) {
            w->backdropView = [[NSVisualEffectView alloc] initWithFrame:w->window.contentView.bounds];
            w->backdropView.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
            w->backdropView.blendingMode = NSVisualEffectBlendingModeBehindWindow;
            w->backdropView.state = NSVisualEffectStateFollowsWindowActiveState;
            w->backdropView.accessibilityElement = NO;
            [w->window.contentView addSubview:w->backdropView positioned:NSWindowBelow
                relativeTo:(NSView*)w->view];
        }
        switch (backdrop) {
            case 3: w->backdropView.material = NSVisualEffectMaterialPopover; break;
            case 4: w->backdropView.material = NSVisualEffectMaterialUnderWindowBackground; break;
            default: w->backdropView.material = NSVisualEffectMaterialWindowBackground; break;
        }
    }
    ApplyAppleSurfaceAppearance(w);
    return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_enable_text_services(JaliumPlatformWindow* w, int32_t enabled)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || w->destroying)
        return JALIUM_ERROR_INVALID_STATE;
    w->view.textServicesEnabled = enabled != 0;
    if (enabled) RefreshAppleWritingTools(w->view);
    else InvalidateAppleWritingTools(w->view);
    return JALIUM_OK;
#else
    (void)enabled;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
void jalium_window_hide(JaliumPlatformWindow* w){if(!w)return;w->visible=false;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    JaliumAppleView* __attribute__((objc_precise_lifetime)) view = w->view;
    auto current = [&] { return IsLiveWindow(w, nativeWindow) && !w->visible; };
    InvalidateAppleWritingTools(view);
    if (!current()) return;
    CancelAppleDrag(w);
    if (!current()) return;
    CancelPendingWindowSelection(w);
    if (!current()) return;
    [w->systemMenu cancelTrackingWithoutAnimation];
    if (!current()) return;
    RefreshWindowMenuItem(w);
    if (!current()) return;
    [view cancelCursorTracking];
    if (!current()) return;
    [nativeWindow orderOut:nil];
#else
    w->view.hidden=YES;
#endif
}

void jalium_window_set_title(JaliumPlatformWindow* w,const JaliumUtf16Char* title){if(!w)return;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    w->requestedTitle = StringFromUtf16(title);
    ++w->titleRequestVersion;
    for (;;) {
        auto version = w->titleRequestVersion;
        NSString* __attribute__((objc_precise_lifetime)) requested = w->requestedTitle;
        nativeWindow.title = requested;
        if (!IsLiveWindow(w, nativeWindow)) return;
        if (w->titleRequestVersion == version) break;
        auto latestVersion = w->titleRequestVersion;
        NSString* __attribute__((objc_precise_lifetime)) latest = w->requestedTitle;
        NSString* __attribute__((objc_precise_lifetime)) actual = nativeWindow.title;
        if (!IsLiveWindow(w, nativeWindow)) return;
        bool satisfied = [actual isEqualToString:latest];
        if (!IsLiveWindow(w, nativeWindow)) return;
        if (w->titleRequestVersion == latestVersion && satisfied) break;
    }
    RefreshWindowMenuItem(w);
#else
    (void)title;
#endif
}
void jalium_window_resize(JaliumPlatformWindow* w,int32_t width,int32_t height){if(!w||width<=0||height<=0)return;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    NSSize contentSize = NSMakeSize(width/w->scale,height/w->scale);
    if (w->applyingAppleStyle && w->hasRestoreFrame) {
        SynchronizeRestoreStyle(w);
        if (!IsLiveWindow(w, nativeWindow)) return;
        w->pendingStartupPlacement = true;
    }
    if (w->pendingStartupPlacement && w->hasRestoreFrame) {
        // A later explicit size belongs to the queued normal frame. Match
        // AppKit's top-left anchor for titled windows and bottom-left anchor
        // for borderless windows when it applies the content size.
        NSRect content = [nativeWindow contentRectForFrameRect:w->restoreFrame];
        content.size = contentSize;
        NSRect resized = [nativeWindow frameRectForContentRect:content];
        resized.origin = NSMakePoint(NSMinX(w->restoreFrame),
            (nativeWindow.styleMask & NSWindowStyleMaskTitled)
                ? NSMaxY(w->restoreFrame) - resized.size.height : NSMinY(w->restoreFrame));
        w->restoreFrame = resized;
        w->restoreContentSize = contentSize;
    }
    if (w->applyingAppleStyle) return;
    bool wasApplyingState = w->applyingState;
    w->applyingState = true;
    [nativeWindow setContentSize:contentSize];
    if (IsLiveWindow(w, nativeWindow)) {
        w->applyingState = wasApplyingState;
        if (w->state == JALIUM_WINDOW_STATE_NORMAL && w->pendingMiniaturizationRequest)
            CaptureNormalFrame(w);
    }
#else
    CGRect f=w->view.frame;f.size=CGSizeMake(width/w->scale,height/w->scale);w->view.frame=f;
#endif
}
void jalium_window_move(JaliumPlatformWindow* w,int32_t x,int32_t y){if(!w)return;w->x=x;w->y=y;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    if (w->applyingAppleStyle && w->hasRestoreFrame) {
        SynchronizeRestoreStyle(w);
        if (!IsLiveWindow(w, nativeWindow)) return;
        w->pendingStartupPlacement = true;
    }
    bool wasApplyingState = w->applyingState;
    w->applyingState = true;
    NSScreen* destination = ScreenForFrameworkPoint(NSMakePoint(x, y), nativeWindow.screen);
    NSPoint topLeft = NativeScreenPoint(NSMakePoint(x, y), destination);
    if (w->pendingStartupPlacement && w->hasRestoreFrame)
        w->restoreFrame.origin = NSMakePoint(topLeft.x, topLeft.y - w->restoreFrame.size.height);
    if (w->applyingAppleStyle) { w->applyingState = wasApplyingState; return; }
    [nativeWindow setFrameTopLeftPoint:topLeft];
    if (IsLiveWindow(w, nativeWindow)) {
        w->applyingState = wasApplyingState;
        if (w->state == JALIUM_WINDOW_STATE_NORMAL && w->pendingMiniaturizationRequest)
            CaptureNormalFrame(w);
    }
#endif
}
void jalium_window_set_state(JaliumPlatformWindow* w,JaliumWindowState state){if(!w)return;
#if TARGET_OS_OSX
    if (state < JALIUM_WINDOW_STATE_NORMAL || state > JALIUM_WINDOW_STATE_FULLSCREEN) return;
    ApplyWindowState(w, state);
#else
    w->state=state;JaliumPlatformEvent e{};e.type=JALIUM_EVENT_STATE_CHANGED;e.stateChanged.newState=state;DispatchWindowEvent(w,e);
#endif
}
JaliumWindowState jalium_window_get_state(JaliumPlatformWindow* w){return w?w->state:JALIUM_WINDOW_STATE_NORMAL;}
intptr_t jalium_window_get_native_handle(JaliumPlatformWindow* w){return w?(intptr_t)(__bridge void*)w->view:0;}
JaliumSurfaceDescriptor jalium_window_get_surface(JaliumPlatformWindow* w){JaliumSurfaceDescriptor d{};if(!w)return d;d.platform=jalium_platform_get_current_impl();bool composition=(w->style&JALIUM_WINDOW_STYLE_TRANSPARENT)!=0;
#if TARGET_OS_OSX
    composition = composition || w->backdropView != nil;
#endif
    d.kind=composition?JALIUM_SURFACE_KIND_COMPOSITION_TARGET:JALIUM_SURFACE_KIND_NATIVE_WINDOW;d.handle0=jalium_window_get_native_handle(w);return d;}
uint32_t jalium_window_get_portal_parent_handle(JaliumPlatformWindow*,char*,uint32_t){return 0;}
uint32_t jalium_window_get_portal_parent_handle_for_native_handle(intptr_t,char*,uint32_t){return 0;}
int32_t jalium_wayland_surface_is_ready(intptr_t surface){return surface?1:0;}
void jalium_window_set_event_callback(JaliumPlatformWindow* w,JaliumEventCallback cb,void* data){if(w){w->callback=cb;w->userData=data;}}
void jalium_window_invalidate(JaliumPlatformWindow* w){if(!w)return;
#if TARGET_OS_OSX
    [w->view setNeedsDisplay:YES];
#else
    [w->view setNeedsDisplay];
#endif
    DispatchSimple(w,JALIUM_EVENT_PAINT);
}
void jalium_window_set_cursor(JaliumPlatformWindow* window,JaliumCursorShape cursor){
#if TARGET_OS_OSX
    if (!window) return;
    if (window->view.cursorShape != cursor) {
        window->view.cursorShape = cursor;
        window->view.shapeCursor = CursorForShape(cursor);
        [window->window invalidateCursorRectsForView:window->view];
    }
    [window->view applyCursor];
#else
    (void)window;(void)cursor;
#endif
}
void jalium_window_get_client_size(JaliumPlatformWindow* w,int32_t* width,int32_t* height){if(width)*width=w?w->width:0;if(height)*height=w?w->height:0;}
void jalium_window_get_position(JaliumPlatformWindow* w,int32_t* x,int32_t* y){if(x)*x=w?w->x:0;if(y)*y=w?w->y:0;}

int32_t jalium_platform_run_message_loop(void){
#if TARGET_OS_OSX
    g_quit.store(false);[NSApp run];return g_exitCode.load();
#else
    return JALIUM_ERROR_INVALID_STATE;
#endif
}
int32_t jalium_platform_poll_events(void){
#if TARGET_OS_OSX
    if (!NSThread.isMainThread) return JALIUM_ERROR_INVALID_STATE;
    int count=0;for(;;){NSEvent* e=[NSApp nextEventMatchingMask:NSEventMaskAny untilDate:NSDate.date inMode:NSDefaultRunLoopMode dequeue:YES];if(!e)break;[NSApp sendEvent:e];++count;}return count;
#else
    return CFRunLoopRunInMode(kCFRunLoopDefaultMode,0,true)==kCFRunLoopRunHandledSource?1:0;
#endif
}
void jalium_platform_quit(int32_t code){g_exitCode.store(code);g_quit.store(true);
#if TARGET_OS_OSX
    dispatch_async(dispatch_get_main_queue(),^{[NSApp stop:nil];NSEvent* e=[NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:0 context:nil subtype:0 data1:0 data2:0];[NSApp postEvent:e atStart:NO];});
#endif
}

JaliumResult jalium_dispatcher_create(JaliumDispatcher** out){if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out=new JaliumDispatcher();return JALIUM_OK;}
void jalium_dispatcher_destroy(JaliumDispatcher* d){if(!d)return;d->alive.store(false);ReleaseDispatcher(d);}
void jalium_dispatcher_set_callback(JaliumDispatcher* d,JaliumDispatcherCallback cb,void* data){if(!d)return;std::scoped_lock lock(d->mutex);d->callback=cb;d->userData=data;}
void jalium_dispatcher_wake(JaliumDispatcher* d){if(!d||!d->alive.load()||d->queued.exchange(true))return;RetainDispatcher(d);dispatch_async(dispatch_get_main_queue(),^{if(d->alive.load()){d->queued.store(false);JaliumDispatcherCallback cb=nullptr;void* data=nullptr;{std::scoped_lock lock(d->mutex);cb=d->callback;data=d->userData;}if(cb)cb(data);}ReleaseDispatcher(d);});}

#if TARGET_OS_OSX
static int32_t MacScreenRefreshRate(NSScreen* screen)
{
    NSNumber* number = screen.deviceDescription[@"NSScreenNumber"];
    CGDisplayModeRef mode = number ? CGDisplayCopyDisplayMode(number.unsignedIntValue) : nullptr;
    double hz = mode ? CGDisplayModeGetRefreshRate(mode) : 0;
    if (mode) CGDisplayModeRelease(mode);
    if (hz > 1) return static_cast<int32_t>(llround(hz));

    // Variable-rate displays can report no nominal mode rate. Do not cap
    // ProMotion to the 60 Hz fallback when AppKit reports its supported rate.
    NSInteger maximum = screen.maximumFramesPerSecond;
    return maximum > 1 ? static_cast<int32_t>(maximum) : 60;
}

static NSScreen* MacFrameTimerScreen()
{
    // CompositionTarget shares one clock across visible windows. mainScreen
    // follows the key window, which can be on a slower display than another
    // animated window. Match the fastest visible destination, retaining the
    // key window's screen only as the tie breaker and headless fallback.
    NSScreen* preferred = NSScreen.mainScreen;
    NSScreen* selected = nil;
    int32_t selectedRate = 0;
    for (const auto& target : CaptureAppleDisplayChangeTargets()) {
        NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = target.nativeWindow;
        auto eligible = [&] {
            return nativeWindow && IsLiveWindow(target.window, nativeWindow) &&
                !target.window->destroying && target.window->visible &&
                target.window->state != JALIUM_WINDOW_STATE_MINIMIZED &&
                target.window->width > 0 && target.window->height > 0;
        };
        if (!eligible()) continue;
        bool visible = nativeWindow.visible && !nativeWindow.miniaturized;
        if (!eligible() || !visible) continue;
        NSScreen* screen = nativeWindow.screen;
        if (!eligible() || !screen) continue;
        int32_t rate = MacScreenRefreshRate(screen);
        if (!eligible()) continue;
        if (rate > selectedRate || (rate == selectedRate && screen == preferred)) {
            selected = screen;
            selectedRate = rate;
        }
    }
    return selected ?: preferred;
}
#endif

JaliumResult jalium_timer_create(JaliumTimer** out){if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;auto* t=new JaliumTimer();t->fired=dispatch_semaphore_create(0);t->source=dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER,0,0,dispatch_get_global_queue(QOS_CLASS_USER_INTERACTIVE,0));if(!t->source){delete t;return JALIUM_ERROR_RESOURCE_CREATION_FAILED;}dispatch_source_set_event_handler(t->source,^{FireTimer(t);});dispatch_source_set_cancel_handler(t->source,^{delete t;});dispatch_resume(t->source);*out=t;return JALIUM_OK;}
static void StopDisplayLink(JaliumTimer* t){if(!t||(!t->displayLink&&!t->displayLinkTarget))return;auto stop=^{[t->displayLink invalidate];t->displayLink=nil;((JaliumDisplayLinkTarget*)t->displayLinkTarget).timer=nullptr;t->displayLinkTarget=nil;};if(pthread_main_np())stop();else dispatch_sync(dispatch_get_main_queue(),stop);}
void jalium_timer_destroy(JaliumTimer* t){if(!t)return;t->alive.store(false);StopDisplayLink(t);dispatch_source_cancel(t->source);}
static void ArmTimer(JaliumTimer* t, int64_t us, bool repeat)
{
    if (!t || us < 0) return;

    // Keep repeating frame timers aligned to the display, including a reduced
    // cadence under power/thermal limits. A headless AppKit session can have no
    // screen or display link, so keep a timed fallback.
    if (repeat && us > 0 && us <= 100000) {
        dispatch_source_set_timer(t->source, DISPATCH_TIME_FOREVER, DISPATCH_TIME_FOREVER, 0);
        __block bool displayLinked = false;
        auto start = ^{
            StopDisplayLink(t);
            auto* target = [JaliumDisplayLinkTarget new];
            target.timer = t;
#if TARGET_OS_OSX
            NSScreen* screen = MacFrameTimerScreen();
            CADisplayLink* link = [screen displayLinkWithTarget:target selector:@selector(displayLinkTick:)];
#else
            CADisplayLink* link = [CADisplayLink displayLinkWithTarget:target selector:@selector(displayLinkTick:)];
#endif
            if (!link) return;

            float hz = std::max(1.0f, std::round(1000000.0f / static_cast<float>(us)));
#if TARGET_OS_OSX
            hz = std::min(hz, static_cast<float>(MacScreenRefreshRate(screen)));
#elif !TARGET_OS_VISION
            NSInteger maximum = UIScreen.mainScreen.maximumFramesPerSecond;
            if (maximum > 0) hz = std::min(hz, static_cast<float>(maximum));
#endif
            link.preferredFrameRateRange = CAFrameRateRangeMake(std::min(30.0f, hz), hz, hz);
            [link addToRunLoop:NSRunLoop.mainRunLoop forMode:NSRunLoopCommonModes];
            t->displayLinkTarget = target;
            t->displayLink = link;
            displayLinked = true;
        };
        if (pthread_main_np()) start(); else dispatch_sync(dispatch_get_main_queue(), start);
        if (displayLinked) return;
    }

    StopDisplayLink(t);
    uint64_t ns = static_cast<uint64_t>(us) * 1000;
    dispatch_source_set_timer(t->source, dispatch_time(DISPATCH_TIME_NOW, ns),
        repeat ? ns : DISPATCH_TIME_FOREVER, std::min<uint64_t>(ns / 20, 1000000));
}
void jalium_timer_arm(JaliumTimer* t,int64_t us){ArmTimer(t,us,false);}
void jalium_timer_arm_repeating(JaliumTimer* t,int64_t us){ArmTimer(t,us,true);}
void jalium_timer_disarm(JaliumTimer* t){if(t){StopDisplayLink(t);dispatch_source_set_timer(t->source,DISPATCH_TIME_FOREVER,DISPATCH_TIME_FOREVER,0);t->signalPending.store(false);}}
void jalium_timer_set_callback(JaliumTimer* t,JaliumTimerCallback cb,void* data){if(!t)return;std::scoped_lock lock(t->mutex);t->callback=cb;t->userData=data;}
int32_t jalium_timer_wait(JaliumTimer* t,uint32_t ms){if(!t)return 0;dispatch_time_t timeout=ms?dispatch_time(DISPATCH_TIME_NOW,(int64_t)ms*NSEC_PER_MSEC):DISPATCH_TIME_FOREVER;int success=dispatch_semaphore_wait(t->fired,timeout)==0?1:0;if(success)t->signalPending.store(false,std::memory_order_release);return success;}

float jalium_platform_get_system_dpi_scale(void){
#if TARGET_OS_OSX
    return NSScreen.mainScreen.backingScaleFactor;
#elif TARGET_OS_VISION
    return 1.0f; // No system-wide display scale; windows use their scene scale.
#else
    return UIScreen.mainScreen.scale;
#endif
}
float jalium_window_get_dpi_scale(JaliumPlatformWindow* w){return w?w->scale:jalium_platform_get_system_dpi_scale();}

int32_t jalium_window_get_monitor_refresh_rate(JaliumPlatformWindow* w){
#if TARGET_OS_OSX
    NSScreen* screen = w && w->window.screen ? w->window.screen : NSScreen.mainScreen;
    return MacScreenRefreshRate(screen);
#elif TARGET_OS_VISION
    return 0; // Unknown: retain the managed scheduling fallback.
#else
    return (int32_t)UIScreen.mainScreen.maximumFramesPerSecond;
#endif
}
int32_t jalium_platform_get_monitor_count(void){
#if TARGET_OS_OSX
    return (int32_t)NSScreen.screens.count;
#elif TARGET_OS_VISION
    return 0; // Spatial windows have no enumerable desktop monitors.
#else
    return 1;
#endif
}
int32_t jalium_platform_get_monitor_info(int32_t index,JaliumMonitorInfo* info){if(!info||index<0||index>=jalium_platform_get_monitor_count())return JALIUM_ERROR_INVALID_ARGUMENT;*info={};
#if TARGET_OS_OSX
    NSScreen* s=NSScreen.screens[index];NSRect f=s.frame,v=s.visibleFrame;CGFloat scale=s.backingScaleFactor;NSPoint origin=FrameworkScreenPoint(NSMakePoint(NSMinX(f),NSMaxY(f)),s);info->x=lround(origin.x);info->y=lround(origin.y);info->width=lround(f.size.width*scale);info->height=lround(f.size.height*scale);NSPoint work=FrameworkScreenPoint(NSMakePoint(NSMinX(v),NSMaxY(v)),s);info->workX=lround(work.x);info->workY=lround(work.y);info->workWidth=lround(v.size.width*scale);info->workHeight=lround(v.size.height*scale);info->scale=scale;info->refreshRate=MacScreenRefreshRate(s);info->isPrimary=index==0;
#elif TARGET_OS_VISION
    return JALIUM_ERROR_INVALID_ARGUMENT; // Every index is outside the empty monitor set.
#else
    UIScreen* s=UIScreen.mainScreen;CGFloat scale=s.scale;CGRect f=s.bounds;info->width=lround(f.size.width*scale);info->height=lround(f.size.height*scale);info->workWidth=info->width;info->workHeight=info->height;info->scale=scale;info->refreshRate=(int32_t)s.maximumFramesPerSecond;info->isPrimary=1;
#endif
    return JALIUM_OK;}

int32_t jalium_window_set_min_max_size(JaliumPlatformWindow* w,int32_t minW,int32_t minH,int32_t maxW,int32_t maxH){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    minW = std::max(0, minW); minH = std::max(0, minH);
    if (maxW > 0) maxW = std::max(minW, maxW);
    if (maxH > 0) maxH = std::max(minH, maxH);
    w->requestedMinWidth = minW; w->requestedMinHeight = minH;
    w->requestedMaxWidth = maxW; w->requestedMaxHeight = maxH;
    ++w->sizeLimitsRequestVersion;
    bool wasApplyingState = w->applyingState;
    w->applyingState = true;
    auto latestSatisfied = [&]() {
        auto version = w->sizeLimitsRequestVersion;
        NSSize minimum = NSMakeSize(w->requestedMinWidth / w->scale, w->requestedMinHeight / w->scale);
        NSSize maximum = NSMakeSize(w->requestedMaxWidth > 0 ? w->requestedMaxWidth / w->scale : CGFLOAT_MAX,
            w->requestedMaxHeight > 0 ? w->requestedMaxHeight / w->scale : CGFLOAT_MAX);
        NSSize actualMinimum = nativeWindow.contentMinSize;
        if (!IsLiveWindow(w, nativeWindow)) return -1;
        NSSize actualMaximum = nativeWindow.contentMaxSize;
        if (!IsLiveWindow(w, nativeWindow)) return -1;
        return w->sizeLimitsRequestVersion == version && NSEqualSizes(actualMinimum, minimum) &&
            NSEqualSizes(actualMaximum, maximum) ? 1 : 0;
    };
    for (;;) {
        auto version = w->sizeLimitsRequestVersion;
        NSSize minimum = NSMakeSize(w->requestedMinWidth / w->scale, w->requestedMinHeight / w->scale);
        NSSize maximum = NSMakeSize(w->requestedMaxWidth > 0 ? w->requestedMaxWidth / w->scale : CGFLOAT_MAX,
            w->requestedMaxHeight > 0 ? w->requestedMaxHeight / w->scale : CGFLOAT_MAX);
        nativeWindow.contentMinSize = minimum;
        if (!IsLiveWindow(w, nativeWindow)) return JALIUM_ERROR_INVALID_STATE;
        if (w->sizeLimitsRequestVersion != version) {
            int satisfied = latestSatisfied();
            if (satisfied < 0) return JALIUM_ERROR_INVALID_STATE;
            if (satisfied) break;
            continue;
        }
        nativeWindow.contentMaxSize = maximum;
        if (!IsLiveWindow(w, nativeWindow)) return JALIUM_OK;
        if (w->sizeLimitsRequestVersion == version) break;
        int satisfied = latestSatisfied();
        if (satisfied < 0) return JALIUM_OK;
        if (satisfied) break;
    }
    w->applyingState = wasApplyingState;
    return JALIUM_OK;
#else
    (void)minW;(void)minH;(void)maxW;(void)maxH;return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_begin_move_drag(JaliumPlatformWindow* w){
#if TARGET_OS_OSX
    NSEvent* event = NSApp.currentEvent;
    if(!w||!w->enabled||!event||event.window!=w->window||
       (event.type!=NSEventTypeLeftMouseDown&&event.type!=NSEventTypeLeftMouseDragged))
        return JALIUM_ERROR_INVALID_STATE;
    [w->window performWindowDragWithEvent:event];return JALIUM_OK;
#else
    (void)w;return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
#if TARGET_OS_OSX
static NSPoint ResizeEventScreenPoint(NSEvent* event, NSWindow* window)
{
    if (CGEventRef core = event.CGEvent) {
        // The event retains its global point even if the application moved
        // the window before this queued sample was dequeued. A fresh window
        // transform must not add that move to the pointer displacement.
        CGPoint point = CGEventGetLocation(core);
        return NSMakePoint(point.x, NSMaxY(NSScreen.screens.firstObject.frame) - point.y);
    }
    return event.window ? [window convertPointToScreen:event.locationInWindow] : event.locationInWindow;
}
#endif

int32_t jalium_window_begin_resize_drag(JaliumPlatformWindow* w,int32_t edge)
{
#if TARGET_OS_OSX
    if (!w || (edge != 1 && edge != 2 && edge != 4 && edge != 5 &&
               edge != 6 && edge != 8 && edge != 9 && edge != 10))
        return JALIUM_ERROR_INVALID_ARGUMENT;
    NSEvent* press = NSApp.currentEvent;
    if (!w->enabled || !(w->style & JALIUM_WINDOW_STYLE_RESIZABLE) ||
        w->state != JALIUM_WINDOW_STATE_NORMAL || !press || press.window != w->window ||
        press.type != NSEventTypeLeftMouseDown) return JALIUM_ERROR_INVALID_STATE;
    NSWindow* nativeWindow = w->window;
    NSRect start = nativeWindow.frame;
    NSPoint origin = ResizeEventScreenPoint(press, nativeWindow);
    NSRect lastFrame = start;
    NSPoint lastPoint = origin;
    bool left = (edge & 4) != 0, right = (edge & 8) != 0;
    bool top = (edge & 1) != 0, bottom = (edge & 2) != 0;
    auto canContinue = [&] {
        return IsLiveWindow(w, nativeWindow) && w->enabled && w->visible && nativeWindow.visible &&
            (w->style & JALIUM_WINDOW_STYLE_RESIZABLE) && w->state == JALIUM_WINDOW_STATE_NORMAL &&
            w->requestedState == JALIUM_WINDOW_STATE_NORMAL &&
            !w->fullScreenTransition && !nativeWindow.miniaturized &&
            !(nativeWindow.styleMask & NSWindowStyleMaskFullScreen);
    };
    if (!canContinue()) return JALIUM_ERROR_INVALID_STATE;
    w->interactiveResize = true;
    [nativeWindow disableCursorRects];
    while (canContinue() && w->interactiveResize) {
        // A tracking-mode timer can hide, disable or close the window without
        // producing a mouse event. Bound the wait so those changes can end the
        // gesture; an idle timeout alone must keep a held press in tracking.
        NSEvent* event = [NSApp nextEventMatchingMask:NSEventMaskLeftMouseDragged | NSEventMaskLeftMouseUp
            untilDate:[NSDate dateWithTimeIntervalSinceNow:1.0 / 60.0] inMode:NSEventTrackingRunLoopMode dequeue:YES];
        if (!canContinue() || !w->interactiveResize || event.type == NSEventTypeLeftMouseUp) break;
        if (!event) continue;
        NSRect current = nativeWindow.frame;
        if (!NSEqualRects(current, lastFrame)) {
            // Preserve geometry changed by the application between samples.
            // Subsequent pointer motion continues from its latest frame.
            start = current;
            origin = lastPoint;
        }
        NSPoint point = ResizeEventScreenPoint(event, nativeWindow);
        CGFloat dx = point.x - origin.x, dy = point.y - origin.y;
        NSRect content = [nativeWindow contentRectForFrameRect:start];
        CGFloat frameWidth = start.size.width - content.size.width;
        CGFloat frameHeight = start.size.height - content.size.height;
        // A timer or resize callback can update the bounds during this
        // gesture. Apply the current constraints to every subsequent sample.
        NSSize minimum = nativeWindow.contentMinSize;
        NSSize maximum = nativeWindow.contentMaxSize;
        NSRect frame = start;
        if (left || right) {
            frame.size.width = std::clamp(start.size.width + (left ? -dx : dx),
                std::max(1.0, minimum.width + frameWidth), maximum.width + frameWidth);
            if (left) frame.origin.x = NSMaxX(start) - frame.size.width;
        }
        if (top || bottom) {
            frame.size.height = std::clamp(start.size.height + (bottom ? -dy : dy),
                std::max(1.0, minimum.height + frameHeight), maximum.height + frameHeight);
            if (bottom) frame.origin.y = NSMaxY(start) - frame.size.height;
        }
        [nativeWindow setFrame:frame display:YES];
        if (!canContinue() || !w->interactiveResize) break;
        lastFrame = nativeWindow.frame;
        lastPoint = point;
        if (!NSEqualRects(lastFrame, frame)) {
            // Resize callbacks may synchronously replace this sample's frame.
            start = lastFrame;
            origin = point;
        }
    }
    [nativeWindow enableCursorRects];
    if (IsLiveWindow(w, nativeWindow)) w->interactiveResize = false;
    return JALIUM_OK;
#else
    (void)w; (void)edge; return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_icon(JaliumPlatformWindow* w,const uint32_t* pixels,int32_t width,int32_t height)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!pixels) { w->window.miniwindowImage = nil; return JALIUM_OK; }
    if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return JALIUM_ERROR_INVALID_ARGUMENT;
    auto* rep = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:nullptr pixelsWide:width
        pixelsHigh:height bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO
        colorSpaceName:NSDeviceRGBColorSpace bitmapFormat:NSBitmapFormatAlphaNonpremultiplied
        bytesPerRow:width * 4 bitsPerPixel:32];
    if (!rep) return JALIUM_ERROR_RESOURCE_CREATION_FAILED;
    for (size_t i = 0; i < static_cast<size_t>(width) * height; ++i) {
        uint32_t pixel = pixels[i];
        rep.bitmapData[i * 4] = (pixel >> 16) & 0xff;
        rep.bitmapData[i * 4 + 1] = (pixel >> 8) & 0xff;
        rep.bitmapData[i * 4 + 2] = pixel & 0xff;
        rep.bitmapData[i * 4 + 3] = pixel >> 24;
    }
    NSImage* image = [[NSImage alloc] initWithSize:NSMakeSize(width, height)];
    [image addRepresentation:rep]; w->window.miniwindowImage = image;
    return JALIUM_OK;
#else
    (void)pixels; (void)width; (void)height; return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_topmost(JaliumPlatformWindow* w,int32_t top){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (top) w->style |= JALIUM_WINDOW_STYLE_TOPMOST;
    else w->style &= ~JALIUM_WINDOW_STYLE_TOPMOST;
    ApplyAppleWindowLevel(w);return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_enabled(JaliumPlatformWindow* w,int32_t enabled){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;w->enabled=enabled!=0;
#if TARGET_OS_OSX
    JaliumAppleWindow* nativeWindow = (JaliumAppleWindow*)w->window;
    if (!w->enabled) {
        InvalidateAppleWritingTools(w->view);
        if (!IsLiveWindow(w, nativeWindow) || w->enabled) return JALIUM_OK;
        CancelAppleDrag(w);
        CancelPendingWindowSelection(w);
        [w->systemMenu cancelTrackingWithoutAnimation];
        [w->view cancelCursorTracking];
        [nativeWindow makeFirstResponder:nil];
        if (nativeWindow.jaliumOwner != w) return JALIUM_OK;
    }
    // Input and canBecomeKeyWindow already reject disabled windows. Let AppKit
    // transfer key selection when another window becomes key; calling its
    // resign notification directly leaves NSApplication.keyWindow stale.
    ApplyAppleStyle(w);
    if (nativeWindow.jaliumOwner != w) return JALIUM_OK;
    if (w->enabled && nativeWindow.keyWindow &&
        (!nativeWindow.firstResponder || nativeWindow.firstResponder == nativeWindow))
        [nativeWindow makeFirstResponder:w->view];
#else
    w->view.userInteractionEnabled=enabled!=0;
#endif
    return JALIUM_OK;}
int32_t jalium_window_set_opacity(JaliumPlatformWindow* w,double opacity){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;opacity=std::clamp(opacity,0.0,1.0);
#if TARGET_OS_OSX
    if (!std::isfinite(opacity)) return JALIUM_ERROR_INVALID_ARGUMENT;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    w->requestedOpacity = opacity;
    ++w->opacityRequestVersion;
    for (;;) {
        auto version = w->opacityRequestVersion;
        double requested = w->requestedOpacity;
        nativeWindow.alphaValue = requested;
        if (!IsLiveWindow(w, nativeWindow)) return JALIUM_OK;
        if (w->opacityRequestVersion == version) break;
        auto latestVersion = w->opacityRequestVersion;
        double latest = w->requestedOpacity;
        double actual = nativeWindow.alphaValue;
        if (!IsLiveWindow(w, nativeWindow)) return JALIUM_OK;
        if (w->opacityRequestVersion == latestVersion && actual == latest) break;
    }
#else
    w->view.alpha=opacity;
#endif
    return JALIUM_OK;
}
int32_t jalium_window_set_show_in_taskbar(JaliumPlatformWindow* w,int32_t show)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    // The Dock belongs to the application. Per-window visibility controls
    // Window-menu, cycling and Mission Control participation instead.
    w->showInTaskbar = show != 0;
    // This setter also runs during fullscreen transitions. Updating the menu
    // must not depend on the style-mask guard or resize the current frame.
    ApplyAppleWindowParticipation(w);
    return JALIUM_OK;
#else
    (void)show; return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_resizable(JaliumPlatformWindow* w,int32_t value){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if(value)w->style|=JALIUM_WINDOW_STYLE_RESIZABLE;else w->style&=~JALIUM_WINDOW_STYLE_RESIZABLE;
    ApplyAppleStyle(w);return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_decorated(JaliumPlatformWindow* w,int32_t value){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if(value)w->style&=~JALIUM_WINDOW_STYLE_BORDERLESS;else w->style|=JALIUM_WINDOW_STYLE_BORDERLESS;
    ApplyAppleStyle(w);return JALIUM_OK;
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_set_owner(JaliumPlatformWindow* w,intptr_t owner){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    bool registered = IsLiveWindow(w);
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    id __attribute__((objc_precise_lifetime)) object = (__bridge id)(void*)owner;
    uint64_t request = w->ownerRequestSequence;
    bool nested = w->applyingOwner;
    w->applyingOwner = true;
    auto current = [&] {
        return (!registered || IsLiveWindow(w, nativeWindow)) && !w->destroying &&
            w->window == nativeWindow && w->ownerRequestSequence == request;
    };
    auto registeredOwner = [](id native) -> JaliumPlatformWindow* {
        if (!native) return nullptr;
        std::scoped_lock lock(g_windowsMutex);
        for (auto* candidate : g_windows)
            if (candidate->window == native || candidate->view == native) return candidate;
        return nullptr;
    };
    auto* ownerIdentity = registeredOwner(object);
    NSWindow* __attribute__((objc_precise_lifetime)) knownOwnerWindow = ownerIdentity ? ownerIdentity->window : nil;
    auto managedOwnerAlive = [](NSWindow* native) {
        if (![native isKindOfClass:JaliumAppleWindow.class]) return true;
        auto* owner = ((JaliumAppleWindow*)native).jaliumOwner;
        return owner && IsLiveWindow(owner, native) && !owner->destroying;
    };
    auto queue = [&](id target, NSWindow* targetWindow, JaliumPlatformWindow* targetOwner) {
        JaliumPlatformWindow* expected = w;
        NSWindow* expectedWindow = nativeWindow;
        __weak JaliumAppleView* weakView = w->view;
        __weak id weakTarget = target;
        bool required = target != nil;
        uint64_t queuedRequest = w->ownerRequestSequence;
        w->pendingOwnerChange = ^{
            JaliumPlatformWindow* owner = weakView.jaliumOwner;
            id target = weakTarget;
            if (owner != expected || !IsLiveWindow(owner, expectedWindow) || owner->destroying ||
                owner->ownerRequestSequence != queuedRequest || (required && !target) ||
                (targetOwner && (!IsLiveWindow(targetOwner, targetWindow) || targetOwner->destroying))) return;
            jalium_window_set_owner(owner, (intptr_t)(__bridge void*)target);
        };
    };
    int32_t result = [&]() -> int32_t {
        NSWindow* __attribute__((objc_precise_lifetime)) ownerWindow = nil;
        NSView* __attribute__((objc_precise_lifetime)) ownerView = nil;
        if (object) {
            if ([object isKindOfClass:NSWindow.class]) ownerWindow = object;
            else if ([object isKindOfClass:NSView.class]) {
                ownerView = object;
                ownerWindow = ownerView.window;
            }
            if (!current()) return JALIUM_OK;
            if (!ownerWindow || ownerWindow == nativeWindow) return JALIUM_ERROR_INVALID_ARGUMENT;
            NSWindow* ancestor = ownerWindow;
            for (int depth = 0; ancestor; ++depth) {
                if (ancestor == nativeWindow || depth == 4096) return JALIUM_ERROR_INVALID_ARGUMENT;
                ancestor = ancestor.parentWindow;
                if (!current()) return JALIUM_OK;
            }
        }
        if (ownerIdentity && (!IsLiveWindow(ownerIdentity, knownOwnerWindow) || ownerIdentity->destroying ||
            ownerWindow != knownOwnerWindow)) return JALIUM_ERROR_INVALID_STATE;
        bool available = managedOwnerAlive(ownerWindow);
        if (!current()) return JALIUM_OK;
        if (!available) return JALIUM_ERROR_INVALID_STATE;
        // An invalid nested request never retires a valid outer assignment.
        // A valid one waits until all AppKit calls on that assignment unwind.
        request = ++w->ownerRequestSequence;
        if (nested) { queue(object, ownerWindow, ownerIdentity); return JALIUM_OK; }
        NSWindow* __attribute__((objc_precise_lifetime)) previous = nativeWindow.parentWindow;
        if (!current()) return JALIUM_OK;
        auto* previousIdentity = registeredOwner(previous);
        auto ownerValid = [&] {
            if (!managedOwnerAlive(ownerWindow)) return false;
            if (ownerIdentity && (!IsLiveWindow(ownerIdentity, ownerWindow) || ownerIdentity->destroying)) return false;
            NSWindow* actual = ownerView ? ownerView.window : ownerWindow;
            return current() && actual == ownerWindow;
        };
        auto recoverPrevious = [&] {
            // A target can close in remove/add callbacks. Keep a failed call's
            // old logical owner, but never resurrect a closed native parent.
            bool available = managedOwnerAlive(previous);
            if (!current()) return JALIUM_OK;
            if (!available || (previousIdentity && (!IsLiveWindow(previousIdentity, previous) || previousIdentity->destroying))) previous = nil;
            ++w->ownerRequestSequence;
            queue(previous, previous, previous ? previousIdentity : nullptr);
            return JALIUM_ERROR_INVALID_STATE;
        };
        [previous removeChildWindow:nativeWindow];
        if (!current()) return JALIUM_OK;
        bool valid = ownerValid();
        if (!current()) return JALIUM_OK;
        if (!valid) return recoverPrevious();
        if (ownerWindow) [ownerWindow addChildWindow:nativeWindow ordered:NSWindowAbove];
        if (!current()) return JALIUM_OK;
        valid = ownerValid();
        if (!current()) return JALIUM_OK;
        return valid ? JALIUM_OK : recoverPrevious();
    }();
    if (!nested && (!registered || IsLiveWindow(w, nativeWindow))) {
        w->applyingOwner = false;
        dispatch_block_t pending = w->pendingOwnerChange;
        w->pendingOwnerChange = nil;
        if (pending) dispatch_async(dispatch_get_main_queue(), pending);
    }
    if ((registered && !IsLiveWindow(w, nativeWindow)) || (!registered && w->destroying)) {
        // This also covers an unpublished child still held by its factory.
        // An embedding addChildWindow: override can close this child before
        // calling super. Detach that retained, retired NSWindow after unwind;
        // a replacement has a different native identity and is never touched.
        [nativeWindow.parentWindow removeChildWindow:nativeWindow];
    }
    return result;
#else
    (void)owner;return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_apple_window_set_keyboard_focus(JaliumPlatformWindow* w)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || w->destroying || !w->enabled || !w->visible)
        return JALIUM_ERROR_INVALID_STATE;
    NSWindow* __attribute__((objc_precise_lifetime)) nativeWindow = w->window;
    NSView* __attribute__((objc_precise_lifetime)) view = w->view;
    static uint64_t sequence = 0;
    const auto request = ++sequence;
    auto generation = w->selectionGeneration;
    const auto style = w->style;
    auto current = [&] {
        NSWindow* actualWindow = view.window;
        return sequence == request && IsLiveWindow(w, nativeWindow) && !w->destroying &&
            w->enabled && w->visible && w->view == view && w->style == style &&
            w->selectionGeneration == generation && actualWindow == nativeWindow;
    };
    auto ready = [&] {
        NSWindow* modal = NSApp.modalWindow;
        bool available = nativeWindow.visible && !nativeWindow.miniaturized && !nativeWindow.attachedSheet &&
            (!modal || modal == nativeWindow);
        // AppKit getters and responder/key callbacks may run application code.
        // Revalidate the retained objects before reading the platform owner.
        return current() && available && !w->miniaturizing && !w->deminiaturizing &&
            !w->fullScreenTransition && !w->appKitZooming && !w->applyingWindowState &&
            w->requestedState == w->state;
    };
    @try {
        if (!ready()) return JALIUM_ERROR_INVALID_STATE;
        // A pen press can focus a managed control through this same content
        // responder. Replacing a pending keyboard request does not terminate
        // the physical contact; actual key loss still retires tablet input.
        CancelPendingWindowSelection(w, false);
        generation = w->selectionGeneration;
        bool eligible = nativeWindow.canBecomeKeyWindow;
        if (!ready() || !eligible) return JALIUM_ERROR_INVALID_STATE;
        NSWindow* previousKey = NSApp.keyWindow;
        // A native editor may refuse to end editing. Obtain its responder
        // acknowledgement before changing which window receives keyboard input.
        bool accepted = [nativeWindow makeFirstResponder:view];
        if (!ready() || !accepted) return JALIUM_ERROR_INVALID_STATE;
        NSWindow* afterResponder = NSApp.keyWindow;
        if (afterResponder != previousKey && afterResponder != nativeWindow) return JALIUM_ERROR_INVALID_STATE;
        bool alreadyKey = nativeWindow.keyWindow;
        if (!ready()) return JALIUM_ERROR_INVALID_STATE;
        if (!alreadyKey) [nativeWindow makeKeyWindow];
        if (!ready()) return JALIUM_ERROR_INVALID_STATE;
        NSWindow* key = NSApp.keyWindow;
        if (key != nativeWindow && (NSApp.active || key != previousKey)) return JALIUM_ERROR_INVALID_STATE;
        NSResponder* responder = nativeWindow.firstResponder;
        if (!ready() || responder != view) return JALIUM_ERROR_INVALID_STATE;
        // CancelPendingWindowSelection retired the previous selection generation.
        // AppKit does not call becomeFirstResponder again when this view already
        // owns it, so explicitly replace any text-service adapter from that generation.
        RefreshAppleWritingTools((JaliumAppleView*)view);
        if (!ready()) return JALIUM_ERROR_INVALID_STATE;
        key = NSApp.keyWindow;
        if (key != nativeWindow && (NSApp.active || key != previousKey)) return JALIUM_ERROR_INVALID_STATE;
        if (!ready()) return JALIUM_ERROR_INVALID_STATE;
        responder = nativeWindow.firstResponder;
        return ready() && responder == view ? JALIUM_OK : JALIUM_ERROR_INVALID_STATE;
    } @catch (NSException*) { return JALIUM_ERROR_INVALID_STATE; }
#else
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_activate(JaliumPlatformWindow* w){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w)) return JALIUM_ERROR_INVALID_STATE;
    NSWindow* nativeWindow = w->window;
    if (!w->enabled) return JALIUM_ERROR_INVALID_STATE;
    if (!w->visible) jalium_apple_window_show(w, 0);
    if (!IsLiveWindow(w, nativeWindow)) return JALIUM_ERROR_INVALID_STATE;
    RequestWindowSelection(w, true);
    if (!IsLiveWindow(w, nativeWindow) || !w->enabled || !w->visible) return JALIUM_ERROR_INVALID_STATE;
#else
    [w->view becomeFirstResponder];
#endif
    return JALIUM_OK;}
int32_t jalium_window_show_system_menu(JaliumPlatformWindow* w,int32_t x,int32_t y)
{
    if (!w) return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!NSThread.isMainThread || !IsLiveWindow(w) || !w->enabled || !w->visible ||
        !w->window.visible || w->window.miniaturized || w->fullScreenTransition || w->systemMenu)
        return JALIUM_ERROR_INVALID_STATE;
    JaliumAppleWindow* nativeWindow = (JaliumAppleWindow*)w->window;
    NSView* view = w->view;
    __attribute__((objc_precise_lifetime)) JaliumAppleWindowMenuTarget* target = [JaliumAppleWindowMenuTarget new];
    target.window = nativeWindow;
    NSMenu* menu = CreateAppleWindowMenu(target);
    w->systemMenu = menu;
    @try {
        [menu popUpMenuPositioningItem:nil atLocation:NSMakePoint(x / w->scale, y / w->scale) inView:view];
    } @finally {
        // Selection can synchronously close and replace the C++ owner. Keep
        // the original native identity and never clear a replacement's menu.
        if (IsLiveWindow(w, nativeWindow) && w->systemMenu == menu) w->systemMenu = nil;
    }
    return JALIUM_OK; // Native cancellation still handled the menu request.
#else
    (void)x; (void)y;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
int32_t jalium_window_update_ime_context(JaliumPlatformWindow* w,int32_t enabled,const char* surrounding,int32_t cursor,int32_t anchor,int32_t x,int32_t y,int32_t width,int32_t height){if(!w)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    NSWindow* nativeWindow = w->window;
    auto* context = w->view.inputContext;
    if (!IsLiveWindow(w, nativeWindow)) return JALIUM_OK;
    w->view.imeEnabled = enabled && w->enabled;
    w->view.surroundingText = w->view.imeEnabled && surrounding ? [NSString stringWithUTF8String:surrounding] : nil;
    if (w->view.surroundingText) {
        NSUInteger active = Utf16IndexFromUtf8Offset(w->view.surroundingText, cursor);
        NSUInteger opposite = Utf16IndexFromUtf8Offset(w->view.surroundingText, anchor);
        w->view.selectionRange = NSMakeRange(std::min(active, opposite),
            active > opposite ? active - opposite : opposite - active);
    } else w->view.selectionRange = NSMakeRange(NSNotFound, 0);
    w->view.imeRect = NSMakeRect(x / w->scale, y / w->scale,
        std::max(1, width) / w->scale, std::max(1, height) / w->scale);
    AppleTextInputContext update(w->view);
    if (!w->view.imeEnabled && w->view.markedText) {
        // The previously enabled context is needed after inputContext becomes
        // nil; clear its conversion session without changing first responder.
        w->view.markedText = nil;
        w->view.markedReplacementRange = NSMakeRange(NSNotFound, 0);
        w->view.markedSelectionRange = NSMakeRange(0, 0);
        uint64_t markedRevision = w->view.markedTextRevision;
        [context discardMarkedText];
        if (!update.IsSameContext() || markedRevision != update.view.markedTextRevision) return JALIUM_OK;
        DispatchSimple(w, JALIUM_EVENT_COMPOSITION_END);
        if (!update.IsSameContext()) return JALIUM_OK;
    }
    [w->view.inputContext invalidateCharacterCoordinates];
    if (update.IsSameContext()) RefreshAppleWritingTools(w->view);
#else
    if(enabled)[w->view becomeFirstResponder];else [w->view resignFirstResponder];
#endif
    return JALIUM_OK;}
int16_t jalium_input_get_key_state(int32_t keyCode){
#if TARGET_OS_OSX
    if (keyCode <= 0 || keyCode > 0xfe) return 0;
    // Mouse buttons share the normalized VK namespace with keyboard queries.
    int button = keyCode == 0x01 ? 0 : keyCode == 0x02 ? 1 : keyCode == 0x04 ? 2 :
        keyCode == 0x05 ? 3 : keyCode == 0x06 ? 4 : -1;
    if (button >= 0)
        return (NSEvent.pressedMouseButtons & (NSUInteger(1) << button)) ? static_cast<int16_t>(0x8000) : 0;
    NSEventModifierFlags flags=NSEvent.modifierFlags;
    bool down=(keyCode==0x10&&(flags&NSEventModifierFlagShift))||
        (keyCode==0x11&&(flags&NSEventModifierFlagControl))||
        (keyCode==0x12&&(flags&NSEventModifierFlagOption))||
        (keyCode==0xa0&&(flags&NX_DEVICELSHIFTKEYMASK))||
        (keyCode==0xa1&&(flags&NX_DEVICERSHIFTKEYMASK))||
        (keyCode==0xa2&&(flags&NX_DEVICELCTLKEYMASK))||
        (keyCode==0xa3&&(flags&NX_DEVICERCTLKEYMASK))||
        (keyCode==0xa4&&(flags&NX_DEVICELALTKEYMASK))||
        (keyCode==0xa5&&(flags&NX_DEVICERALTKEYMASK))||
        (keyCode==0x5b&&(flags&NX_DEVICELCMDKEYMASK))||
        (keyCode==0x5c&&(flags&NX_DEVICERCMDKEYMASK));
    if(keyCode==0x14)return static_cast<int16_t>(
        (CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState, 0x39) ? 0x8000 : 0) |
        ((flags&NSEventModifierFlagCapsLock)?1:0));
    if (keyCode == 0x10 || keyCode == 0x11 || keyCode == 0x12 ||
        (keyCode >= 0xa0 && keyCode <= 0xa5) || keyCode == 0x5b || keyCode == 0x5c)
        return down?static_cast<int16_t>(0x8000):0;
    @autoreleasepool {
        // Read the login session's current snapshot rather than latching key
        // events: Command shortcuts, IME and focus changes can consume key-up.
        // The UI thread publishes the same normalized layout used by delivered
        // events. Worker queries read that complete immutable map; they never
        // invoke AppKit translation or TextInputSources. No event is posted.
        std::shared_ptr<const AppleKeyboardMap> map;
        for (CGKeyCode scan = 0; scan < 128; ++scan) {
            if (!CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState, scan)) continue;
            if (!map) map = AppleKeyboardMapSnapshot();
            if (map && ((flags & NSEventModifierFlagCommand) ? map->command : map->plain)[scan] == keyCode)
                return static_cast<int16_t>(0x8000);
        }
    }
    return 0;
#else
    (void)keyCode;return 0;
#endif
}
JaliumResult jalium_input_get_touch_capabilities(int32_t* present,int32_t* contacts){if(!present||!contacts)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    *present=0;*contacts=0;
#else
    *present=1;*contacts=10;
#endif
    return JALIUM_OK;}
JaliumResult jalium_input_get_pointing_capabilities(int32_t* capabilities){if(!capabilities)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    *capabilities=JALIUM_POINTING_FINE|JALIUM_POINTING_HOVER;
#elif TARGET_OS_IOS
    // UIKit touch is known; optional mice/pencils are not enumerable here yet.
    *capabilities=JALIUM_POINTING_COARSE;
#else
    *capabilities=0;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
    return JALIUM_OK;}
JaliumResult jalium_platform_set_double_click_settings(uint32_t,float){return JALIUM_OK;}
JaliumResult jalium_input_get_cursor_pos(float* x,float* y){if(!x||!y)return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    NSPoint point = NSEvent.mouseLocation;
    // Cursor and window geometry must share the same desktop origin and
    // pixel mapping. AppKit reports points with an upward Y axis.
    NSScreen* screen = ScreenAtPoint(point, false);
    if (!screen) { *x = *y = 0; return JALIUM_ERROR_INVALID_STATE; }
    NSPoint converted = FrameworkScreenPoint(point, screen);
    *x = converted.x; *y = converted.y;
    return JALIUM_OK;
#else
    *x=*y=0;return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
void jalium_drag_set_effect(JaliumPlatformWindow* w,uint64_t id,uint32_t effect){
#if TARGET_OS_OSX
    if (CanReceiveAppleDrag(w) && w->dragTargetActive && w->dragSession == id)
        w->dragEffect = effect;
#else
    if(w&&w->dragSession==id)w->dragEffect=effect;
#endif
}
JaliumResult jalium_apple_drag_get_data(JaliumPlatformWindow* window, uint64_t sessionId,
    const char* mime, uint8_t** out, uint32_t* size)
{
    if (!out || !size || !mime) return JALIUM_ERROR_INVALID_ARGUMENT;
    *out = nullptr; *size = 0;
#if TARGET_OS_OSX
    if (!CanReceiveAppleDrag(window) || !window->dragTargetActive || window->dragSession != sessionId)
        return JALIUM_ERROR_INVALID_STATE;
    NSPasteboard* board = window->dragTargetPasteboard;
    uint64_t generation = window->dragTargetGeneration;
    NSData* data = ReadApplePasteboardData(board, mime);
    // A promised representation can run arbitrary source application code.
    if (!CanReceiveAppleDrag(window) || !window->dragTargetActive ||
        window->dragTargetGeneration != generation || window->dragSession != sessionId ||
        window->dragTargetPasteboard != board) return JALIUM_ERROR_INVALID_STATE;
    JaliumResult result = CopyApplePasteboardData(data, out, size);
    if (!CanReceiveAppleDrag(window) || !window->dragTargetActive ||
        window->dragTargetGeneration != generation || window->dragSession != sessionId ||
        window->dragTargetPasteboard != board) {
        free(*out); *out = nullptr; *size = 0;
        return JALIUM_ERROR_INVALID_STATE;
    }
    return result;
#else
    (void)window; (void)sessionId; return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}
intptr_t jalium_apple_drag_get_source(JaliumPlatformWindow* window, uint64_t sessionId)
{
#if TARGET_OS_OSX
    if (!CanReceiveAppleDrag(window) || !window->dragTargetActive || window->dragSession != sessionId) return 0;
    id candidate = window->dragTargetSource;
    if (![candidate isKindOfClass:JaliumAppleView.class]) return 0;
    auto* source = ((JaliumAppleView*)candidate).jaliumOwner;
    return CanReceiveAppleDrag(source) && source->dragSource && source->dragSource->running
        ? reinterpret_cast<intptr_t>((__bridge void*)candidate) : 0;
#else
    (void)window; (void)sessionId; return 0;
#endif
}
JaliumResult jalium_drag_begin(JaliumPlatformWindow* w,const JaliumDragDataItem* i,uint32_t c,uint32_t a,uint32_t* p){return jalium_drag_begin_with_image(w,i,c,a,nullptr,nullptr,nullptr,nullptr,p);}
JaliumResult jalium_drag_begin_ex(JaliumPlatformWindow* w,const JaliumDragDataItem* i,uint32_t c,uint32_t a,JaliumDragFeedbackCallback f,JaliumDragQueryContinueCallback q,void* u,uint32_t* p){return jalium_drag_begin_with_image(w,i,c,a,f,q,u,nullptr,p);}
JaliumResult jalium_drag_begin_with_image(JaliumPlatformWindow* window,
    const JaliumDragDataItem* items,uint32_t count,uint32_t allowed,
    JaliumDragFeedbackCallback feedback,JaliumDragQueryContinueCallback query,
    void* user,const JaliumDragImage* dragImage,uint32_t* performed)
{
    if(performed)*performed=JALIUM_DRAG_EFFECT_NONE;
    if(!window||!items||count==0||allowed==JALIUM_DRAG_EFFECT_NONE)
        return JALIUM_ERROR_INVALID_ARGUMENT;
#if TARGET_OS_OSX
    if (!pthread_main_np() || !CanReceiveAppleDrag(window) || window->dragSource)
        return JALIUM_ERROR_INVALID_STATE;
    NSEvent* dragEvent = NSApp.currentEvent;
    if (!dragEvent || dragEvent.windowNumber != window->window.windowNumber ||
        (dragEvent.type != NSEventTypeLeftMouseDown && dragEvent.type != NSEventTypeLeftMouseDragged))
        return JALIUM_ERROR_INVALID_STATE;
    NSArray<NSPasteboardItem*>* boards = nil;
    JaliumResult build = jalium::platform::apple::BuildPasteboardItems(items, count, PasteboardTypeFromMime, &boards);
    if (build != JALIUM_OK) return build;
    NSMutableArray<NSDraggingItem*>* draggingItems = [NSMutableArray array];
    for (NSPasteboardItem* board in boards)
        [draggingItems addObject:[[NSDraggingItem alloc] initWithPasteboardWriter:board]];
    NSImage* image=nil;NSSize imageSize=NSMakeSize(32,32);NSPoint hotspot=NSMakePoint(0,0);
    if(dragImage&&dragImage->bgraPixels&&dragImage->width&&dragImage->height&&
       dragImage->stride>=dragImage->width*4){
        NSBitmapImageRep* representation=[[NSBitmapImageRep alloc]
            initWithBitmapDataPlanes:nil pixelsWide:dragImage->width pixelsHigh:dragImage->height
            bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO
            colorSpaceName:NSDeviceRGBColorSpace
            bitmapFormat:NSBitmapFormatAlphaFirst|NSBitmapFormatThirtyTwoBitLittleEndian
            bytesPerRow:dragImage->width*4 bitsPerPixel:32];
        for(uint32_t y=0;y<dragImage->height;++y)std::memcpy(
            representation.bitmapData+static_cast<size_t>(y)*representation.bytesPerRow,
            dragImage->bgraPixels+static_cast<size_t>(y)*dragImage->stride,
            static_cast<size_t>(dragImage->width)*4);
        image=[[NSImage alloc]initWithSize:NSMakeSize(dragImage->width,dragImage->height)];
        [image addRepresentation:representation];imageSize=image.size;
        hotspot=NSMakePoint(dragImage->hotspotX,dragImage->hotspotY);
    }else image=[NSImage imageWithSystemSymbolName:@"doc" accessibilityDescription:nil];
    NSView* view = (NSView*)window->view;
    NSWindow* nativeWindow = window->window;
    NSPoint point=[view convertPoint:dragEvent.locationInWindow fromView:nil];
    for (NSDraggingItem* draggingItem in draggingItems)
        [draggingItem setDraggingFrame:NSMakeRect(point.x-hotspot.x,point.y-hotspot.y,
            imageSize.width,imageSize.height) contents:image];
    // The nested AppKit loop and every application callback can destroy the
    // platform window. Keep the operation result alive independently of it.
    auto source = std::make_shared<JaliumAppleDragSource>();
    source->window = nativeWindow;
    source->allowedEffects = allowed;
    source->feedback = feedback; source->query = query; source->userData = user;
    if (!window->retiredDragSources)
        window->retiredDragSources = [NSHashTable hashTableWithOptions:
            NSPointerFunctionsWeakMemory | NSPointerFunctionsObjectPointerPersonality];
    window->dragSource = source;
    [window->view cancelCursorTracking];
    // Movement alone does not cover stationary Escape, modifier changes or
    // button release. Install before entering AppKit: startup can synchronously
    // dispatch terminal events before returning its NSDraggingSession.
    id monitor = query ? [NSEvent addLocalMonitorForEventsMatchingMask:
        NSEventMaskKeyDown | NSEventMaskFlagsChanged | NSEventMaskLeftMouseUp
        handler:^NSEvent*(NSEvent* event) {
            if (!IsLiveWindow(window, nativeWindow) || window->dragSource != source || !source->running) return event;
            auto action = QueryAppleDragSource(window, source, event, NSEvent.mouseLocation);
            bool release = event.type == NSEventTypeLeftMouseUp;
            bool escape = event.type == NSEventTypeKeyDown && event.keyCode == 53;
            // A replacement terminal event must win over the one currently
            // being monitored; forwarding MouseUp would commit before Cancel's
            // posted Escape, and forwarding Escape would cancel before Drop.
            bool suppress = ((release || escape) && action == JALIUM_DRAG_CONTINUE) ||
                (release && action == JALIUM_DRAG_CANCEL) || (escape && action == JALIUM_DRAG_DROP);
            return suppress ? nil : event;
        }] : nil;
    NSDraggingSession* session = nil;
    JaliumResult result = JALIUM_OK;
    @try {
        if (query && !monitor) {
            result = JALIUM_ERROR_INVALID_STATE;
            source->running = false;
        } else {
            session = [view beginDraggingSessionWithItems:draggingItems
                event:dragEvent source:(id<NSDraggingSource>)view];
            source->session = session;
            if (!session) source->running = false;
            else session.draggingFormation = NSDraggingFormationNone;
            while (source->running)
                [NSRunLoop.currentRunLoop runMode:NSDefaultRunLoopMode
                    beforeDate:[NSDate dateWithTimeIntervalSinceNow:0.01]];
        }
    } @catch (NSException*) {
        // An AppKit startup refusal must not unwind across the managed C ABI.
        result = JALIUM_ERROR_INVALID_STATE;
        source->performedEffect = JALIUM_DRAG_EFFECT_NONE;
    } @finally {
        // A source startup failure does not own an incoming target visit.
        CancelAppleDragSource(source);
        if (monitor) [NSEvent removeMonitor:monitor];
        source->feedback = nullptr; source->query = nullptr; source->userData = nullptr;
        if (IsLiveWindow(window, nativeWindow) && window->dragSource == source) {
            if (session) [window->retiredDragSources addObject:session];
            window->dragSource.reset();
            [window->view applyCursor];
        }
    }
    if (performed) *performed = source->performedEffect;
    return result != JALIUM_OK ? result : session ? JALIUM_OK : JALIUM_ERROR_INVALID_STATE;
#else
    (void)feedback;(void)query;(void)user;(void)dragImage;
    return JALIUM_ERROR_NOT_SUPPORTED;
#endif
}

JaliumResult jalium_clipboard_get_formats(char** out){if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out=nullptr;
#if TARGET_OS_OSX
    std::string formats=PasteboardTypesUtf8(NSPasteboard.generalPasteboard);
    const char* utf8=formats.c_str();
#elif TARGET_OS_TV
    return JALIUM_ERROR_NOT_SUPPORTED;
#else
    NSArray<NSString*>* types=UIPasteboard.generalPasteboard.pasteboardTypes;
    NSMutableString* joined=[NSMutableString string];for(NSString* type in types){if(joined.length)[joined appendString:@"\n"];[joined appendString:type];}
    const char* utf8=joined.UTF8String?:"";
#endif
#if !TARGET_OS_TV
    size_t n=strlen(utf8)+1;*out=(char*)malloc(n);if(!*out)return JALIUM_ERROR_OUT_OF_MEMORY;memcpy(*out,utf8,n);return JALIUM_OK;
#endif
}
JaliumResult jalium_clipboard_get_data(const char* mime,uint8_t** out,uint32_t* size){if(!mime||!out||!size)return JALIUM_ERROR_INVALID_ARGUMENT;*out=nullptr;*size=0;
#if TARGET_OS_OSX
    return CopyApplePasteboardData(ReadApplePasteboardData(NSPasteboard.generalPasteboard,mime), out, size);
#elif TARGET_OS_TV
    return JALIUM_ERROR_NOT_SUPPORTED;
#else
    NSString* type=[NSString stringWithUTF8String:mime];
    NSData* data=[UIPasteboard.generalPasteboard dataForPasteboardType:type];
    if(!data)return JALIUM_OK;*size=(uint32_t)data.length;*out=(uint8_t*)malloc(std::max<NSUInteger>(data.length,1));if(!*out)return JALIUM_ERROR_OUT_OF_MEMORY;if(data.length)memcpy(*out,data.bytes,data.length);return JALIUM_OK;
#endif
}
JaliumResult jalium_clipboard_set_data(const JaliumClipboardDataItem* items,uint32_t count){
#if TARGET_OS_OSX
    return jalium::platform::apple::WritePasteboardData(NSPasteboard.generalPasteboard, items, count, PasteboardTypeFromMime);
#elif TARGET_OS_TV
    return JALIUM_ERROR_NOT_SUPPORTED;
#else
    UIPasteboard* pb=UIPasteboard.generalPasteboard;NSMutableDictionary* entry=[NSMutableDictionary dictionary];for(uint32_t i=0;i<count;++i){if(!items[i].mimeType)continue;entry[[NSString stringWithUTF8String:items[i].mimeType]]=[NSData dataWithBytes:items[i].data length:items[i].dataSize];}pb.items=count?@[entry]:@[];return JALIUM_OK;
#endif
}
JaliumResult jalium_clipboard_clear(void){return jalium_clipboard_set_data(nullptr,0);}
JaliumResult jalium_clipboard_get_text(JaliumUtf16Char** out){if(!out)return JALIUM_ERROR_INVALID_ARGUMENT;*out=nullptr;
#if TARGET_OS_OSX
    NSString* text=[NSPasteboard.generalPasteboard stringForType:NSPasteboardTypeString];
#elif TARGET_OS_TV
    return JALIUM_ERROR_NOT_SUPPORTED;
#else
    NSString* text=UIPasteboard.generalPasteboard.string;
#endif
#if !TARGET_OS_TV
    if(!text)return JALIUM_OK;NSUInteger length=text.length;auto* result=(JaliumUtf16Char*)malloc((length+1)*sizeof(JaliumUtf16Char));if(!result)return JALIUM_ERROR_OUT_OF_MEMORY;[text getCharacters:(unichar*)result range:NSMakeRange(0,length)];result[length]=0;*out=result;return JALIUM_OK;
#endif
}
JaliumResult jalium_clipboard_set_text(const JaliumUtf16Char* text){if(!text)return jalium_clipboard_clear();NSString* value=StringFromUtf16(text);
#if TARGET_OS_OSX
    NSPasteboard* pb=NSPasteboard.generalPasteboard;[pb clearContents];return [pb setString:value forType:NSPasteboardTypeString]?JALIUM_OK:JALIUM_ERROR_INVALID_STATE;
#elif TARGET_OS_TV
    return JALIUM_ERROR_NOT_SUPPORTED;
#else
    UIPasteboard.generalPasteboard.string=value;return JALIUM_OK;
#endif
}
