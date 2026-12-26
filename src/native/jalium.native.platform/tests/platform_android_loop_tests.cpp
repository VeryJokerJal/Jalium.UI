#include "jalium_platform.h"

#include <media/NdkImageReader.h>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <thread>
#include <unistd.h>

extern "C" void jalium_android_set_native_window(ANativeWindow*, int, int);

namespace {

enum class Stop { Quit, Destroy, DestroyInCallback, Shutdown };

struct State {
    JaliumDispatcher* dispatcher = nullptr;
    std::mutex mutex;
    std::condition_variable ready;
    int callbacks = 0;
    bool disposeInCallback = false;
};

void Check(bool ok, const char* message)
{
    if (!ok)
    {
        std::fprintf(stderr, "FAIL: %s\n", message);
        std::exit(1);
    }
}

void TestSurfaceSize()
{
    // Keep the underlying buffer dimensions deliberately different from
    // SurfaceChanged. This reproduces a lagging producer without an Activity.
    Check(jalium_platform_init() == JALIUM_OK, "platform init");
    AImageReader* reader = nullptr;
    // This test uses the window's dimensions only. Android 7.0's image
    // reader rejects RGBA_8888 even though a real SurfaceView supports it.
    Check(AImageReader_new(64, 32, AIMAGE_FORMAT_YUV_420_888, 2, &reader) == AMEDIA_OK, "image reader");
    ANativeWindow* surface = nullptr;
    Check(AImageReader_getWindow(reader, &surface) == AMEDIA_OK, "reader window");
    jalium_android_set_native_window(surface, 720, 1360);
    jalium_android_set_native_window(surface, 1360, 720);
    JaliumWindowParams params {};
    params.width = 800;
    params.height = 600;
    auto* window = jalium_window_create(&params);
    Check(window != nullptr, "window create");
    int32_t w = 0, h = 0;
    jalium_window_get_client_size(window, &w, &h);
    Check(w == 1360 && h == 720, "latest pending size before first Show");
    jalium_android_set_native_window(surface, 720, 1360);
    jalium_window_get_client_size(window, &w, &h);
    Check(w == 720 && h == 1360, "rotation size after Show");
    jalium_android_set_native_window(nullptr, 0, 0);
    jalium_window_destroy(window);
    AImageReader_delete(reader);
    jalium_platform_shutdown();
    std::puts("PASS Android surface dimensions before and after first Show");
}

void OnWake(void* data)
{
    auto& state = *static_cast<State*>(data);
    std::lock_guard<std::mutex> lock(state.mutex);
    if (++state.callbacks == 2 && state.disposeInCallback)
        jalium_dispatcher_destroy(state.dispatcher);
    state.ready.notify_one();
}

void TestLoop(Stop stop)
{
    using namespace std::chrono_literals;
    State state;
    state.disposeInCallback = stop == Stop::DestroyInCallback;
    Check(jalium_platform_init() == JALIUM_OK, "platform init");
    Check(jalium_dispatcher_create(&state.dispatcher) == JALIUM_OK, "dispatcher create");
    jalium_dispatcher_set_callback(state.dispatcher, OnWake, &state);
    // Work posted before registration must not be lost.
    jalium_dispatcher_wake(state.dispatcher);
    std::thread worker([&] {
        std::unique_lock<std::mutex> lock(state.mutex);
        state.ready.wait(lock, [&] { return state.callbacks >= 1; });
        lock.unlock();
        std::this_thread::sleep_for(20ms);
        jalium_dispatcher_wake(state.dispatcher);
        lock.lock();
        state.ready.wait(lock, [&] { return state.callbacks >= 2; });
        lock.unlock();
        std::this_thread::sleep_for(20ms);
        switch (stop)
        {
            case Stop::Quit: jalium_platform_quit(73); break;
            case Stop::Destroy: jalium_dispatcher_destroy(state.dispatcher); break;
            case Stop::Shutdown: jalium_platform_shutdown(); break;
            case Stop::DestroyInCallback: break;
        }
    });
    const auto result = jalium_platform_run_message_loop();
    worker.join();
    Check(result == (stop == Stop::Quit ? 73 : 0), "wrong or stale exit code");
    Check(state.callbacks == 2, "dispatcher lost a wake or delivered extra work");
    if (stop != Stop::Destroy && stop != Stop::DestroyInCallback)
        jalium_dispatcher_destroy(state.dispatcher);
    if (stop != Stop::Shutdown)
        jalium_platform_shutdown();
}

} // namespace

int main()
{
    alarm(15);
    TestSurfaceSize();
    for (int i = 0; i < 10; ++i)
    {
        TestLoop(Stop::Quit);
        TestLoop(Stop::Destroy);
        TestLoop(Stop::DestroyInCallback);
        TestLoop(Stop::Shutdown);
    }
    std::puts("PASS: 40 dispatcher lifetimes, queued and cross-thread wakes, quit, disposal and shutdown");
    return 0;
}
