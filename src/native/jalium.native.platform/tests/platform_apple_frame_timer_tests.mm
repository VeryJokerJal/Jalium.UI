#include "jalium_platform.h"

#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#import <objc/message.h>
#import <objc/runtime.h>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <initializer_list>

static void Check(bool condition, const char* message)
{
    if (!condition) { std::fprintf(stderr, "FAIL: %s\n", message); std::abort(); }
}

// Exercise the public timer API against simulated displays, so coverage of
// high and mixed refresh rates does not depend on the machine running CTest.
@interface FrameTimerTestLink : NSObject
@property(nonatomic) CAFrameRateRange preferredFrameRateRange;
@property(nonatomic, strong) id target;
@property(nonatomic) SEL selector;
@property(nonatomic, strong) NSRunLoop* runLoop;
@property(nonatomic, copy) NSString* mode;
@property(nonatomic) BOOL invalidated;
- (void)addToRunLoop:(NSRunLoop*)runLoop forMode:(NSRunLoopMode)mode;
- (void)invalidate;
- (void)fire;
@end

@implementation FrameTimerTestLink
- (void)addToRunLoop:(NSRunLoop*)runLoop forMode:(NSRunLoopMode)mode
{ _runLoop = runLoop; _mode = mode; }
- (void)invalidate { _invalidated = YES; _target = nil; }
- (void)fire
{
    if (!_invalidated && _target)
        reinterpret_cast<void (*)(id, SEL, id)>(objc_msgSend)(_target, _selector, self);
}
@end

@interface FrameTimerTestScreen : NSObject
@property(nonatomic) NSInteger maximumFramesPerSecond;
- (NSDictionary*)deviceDescription;
- (CADisplayLink*)displayLinkWithTarget:(id)target selector:(SEL)selector;
@end

static NSMutableArray<FrameTimerTestLink*>* g_links;
static FrameTimerTestScreen* g_lastScreen;
static FrameTimerTestScreen* g_mainScreen;
static NSMapTable<NSWindow*, FrameTimerTestScreen*>* g_windowScreens;
static NSHashTable<NSWindow*>* g_minimized;
static IMP g_originalScreen;
static IMP g_originalMiniaturized;

@implementation FrameTimerTestScreen
- (NSDictionary*)deviceDescription { return @{}; }
- (CADisplayLink*)displayLinkWithTarget:(id)target selector:(SEL)selector
{
    auto* link = [FrameTimerTestLink new];
    link.target = target;
    link.selector = selector;
    [g_links addObject:link];
    g_lastScreen = self;
    return (CADisplayLink*)link;
}
@end

static NSScreen* MainScreen(id, SEL)
{ return (NSScreen*)g_mainScreen; }

static NSScreen* WindowScreen(id window, SEL selector)
{
    if (auto* screen = [g_windowScreens objectForKey:window]) return (NSScreen*)screen;
    return reinterpret_cast<NSScreen* (*)(id, SEL)>(g_originalScreen)(window, selector);
}

static BOOL WindowMiniaturized(id window, SEL selector)
{
    return [g_minimized containsObject:window] ||
        reinterpret_cast<BOOL (*)(id, SEL)>(g_originalMiniaturized)(window, selector);
}

struct ScreenScope {
    Method mainMethod = class_getClassMethod(NSScreen.class, @selector(mainScreen));
    Method screenMethod = class_getInstanceMethod(NSWindow.class, @selector(screen));
    Method miniMethod = class_getInstanceMethod(NSWindow.class, @selector(isMiniaturized));
    IMP originalMain;
    ScreenScope()
    {
        originalMain = method_setImplementation(mainMethod, reinterpret_cast<IMP>(MainScreen));
        g_originalScreen = method_setImplementation(screenMethod, reinterpret_cast<IMP>(WindowScreen));
        g_originalMiniaturized = method_setImplementation(miniMethod, reinterpret_cast<IMP>(WindowMiniaturized));
    }
    ~ScreenScope()
    {
        method_setImplementation(mainMethod, originalMain);
        method_setImplementation(screenMethod, g_originalScreen);
        method_setImplementation(miniMethod, g_originalMiniaturized);
    }
};

static JaliumPlatformWindow* CreateWindow()
{
    JaliumWindowParams params{};
    params.title = reinterpret_cast<const JaliumUtf16Char*>(u"Frame timer validation");
    params.x = 40; params.y = 40; params.width = 96; params.height = 64;
    auto* window = jalium_window_create(&params);
    Check(window != nullptr, "create test window");
    jalium_apple_window_show(window, 0);
    return window;
}

static NSWindow* NativeWindow(JaliumPlatformWindow* window)
{
    NSView* view = (__bridge NSView*)reinterpret_cast<void*>(jalium_window_get_native_handle(window));
    return view.window;
}

static FrameTimerTestLink* Arm(JaliumTimer* timer, int requestedHz,
    FrameTimerTestScreen* expectedScreen, int expectedHz)
{
    NSUInteger previousCount = g_links.count;
    {
        ScreenScope scope;
        jalium_timer_arm_repeating(timer, (1000000LL + requestedHz / 2) / requestedHz);
    }
    Check(g_links.count == previousCount + 1, "arm creates one display link");
    Check(g_lastScreen == expectedScreen, "clock uses the fastest visible window display");
    auto* link = g_links.lastObject;
    auto range = link.preferredFrameRateRange;
    Check(std::abs(range.maximum - expectedHz) < 0.01f, "maximum rate follows the requested/display rate");
    Check(std::abs(range.preferred - expectedHz) < 0.01f, "preferred rate has no 60/240 Hz cap");
    Check(range.minimum > 0 && range.minimum <= range.preferred &&
        range.preferred <= range.maximum, "low frame rates have a valid range");
    Check(link.runLoop == NSRunLoop.mainRunLoop && [link.mode isEqualToString:NSRunLoopCommonModes],
        "display callbacks run in common modes, including window tracking");
    return link;
}

static std::atomic<int> g_callbacks{0};
static void CountCallback(void*) { ++g_callbacks; }

int main()
{
    @autoreleasepool {
        Check(jalium_platform_init() == JALIUM_OK, "initialize platform");
        auto* slowWindow = CreateWindow();
        auto* fastWindow = CreateWindow();
        NSWindow* slowNative = NativeWindow(slowWindow);
        NSWindow* fastNative = NativeWindow(fastWindow);
        auto* slowScreen = [FrameTimerTestScreen new];
        slowScreen.maximumFramesPerSecond = 60;
        auto* fastScreen = [FrameTimerTestScreen new];
        fastScreen.maximumFramesPerSecond = 144;
        g_mainScreen = slowScreen;
        g_links = [NSMutableArray array];
        g_windowScreens = [NSMapTable strongToStrongObjectsMapTable];
        g_minimized = [NSHashTable hashTableWithOptions:NSPointerFunctionsStrongMemory];
        [g_windowScreens setObject:slowScreen forKey:slowNative];
        [g_windowScreens setObject:fastScreen forKey:fastNative];

        JaliumTimer* timer = nullptr;
        Check(jalium_timer_create(&timer) == JALIUM_OK && timer, "create frame timer");
        jalium_timer_set_callback(timer, CountCallback, nullptr);
        for (int rate : {60, 90, 120, 144, 165, 240, 360, 480, 1000}) {
            fastScreen.maximumFramesPerSecond = rate;
            Arm(timer, rate, rate == 60 ? slowScreen : fastScreen, rate);
        }

        fastScreen.maximumFramesPerSecond = 165;
        Arm(timer, 1000, fastScreen, 165);
        Arm(timer, 30, fastScreen, 30);
        Arm(timer, 24, fastScreen, 24);
        auto* tenHzLink = Arm(timer, 10, fastScreen, 10);
        [tenHzLink fire];
        [tenHzLink fire];
        Check(g_callbacks.load() == 2, "each display tick invokes the registered callback");
        Check(jalium_timer_wait(timer, 10) == 1, "display tick also wakes timer waiters");
        Check(jalium_timer_wait(timer, 1) == 0, "display notifications coalesce without a semaphore backlog");

        [g_minimized addObject:fastNative];
        Arm(timer, 165, slowScreen, 60);
        [g_minimized removeObject:fastNative];
        jalium_window_hide(fastWindow);
        Arm(timer, 165, slowScreen, 60);
        jalium_apple_window_show(fastWindow, 0);
        auto* previousLink = Arm(timer, 165, fastScreen, 165);

        // Moving to another display with the same rate must still rebind.
        auto* secondFastScreen = [FrameTimerTestScreen new];
        secondFastScreen.maximumFramesPerSecond = 165;
        [g_windowScreens setObject:secondFastScreen forKey:fastNative];
        auto* reboundLink = Arm(timer, 165, secondFastScreen, 165);
        Check(previousLink.invalidated, "rearming retires the old display link");
        jalium_timer_disarm(timer);
        Check(reboundLink.invalidated, "disarm stops display notifications");
        [reboundLink fire];
        Check(g_callbacks.load() == 2, "a retired display link cannot invoke callbacks");

        jalium_window_destroy(fastWindow);
        Arm(timer, 165, slowScreen, 60);
        jalium_window_hide(slowWindow);
        g_mainScreen = nil;
        NSUInteger previousCount = g_links.count;
        {
            ScreenScope scope;
            jalium_timer_arm_repeating(timer, 10000);
        }
        Check(g_links.count == previousCount, "headless operation does not create a display link");
        Check(jalium_timer_wait(timer, 250) == 1, "headless operation retains the timed fallback");
        jalium_timer_destroy(timer);
        jalium_window_destroy(slowWindow);
        jalium_platform_shutdown();
        std::puts("PASS: frame timer rates, mixed displays, visibility, lifecycle and fallback");
    }
    return 0;
}
