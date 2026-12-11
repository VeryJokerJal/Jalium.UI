#include "vulkan_runtime_loader.h"
#include "vulkan_capabilities.h"

#include <array>
#include <atomic>
#include <cstring>
#include <iostream>
#include <thread>
#include <type_traits>
#include <vector>

namespace {
int failures = 0;

void Check(bool condition, const char* message)
{
    if (!condition) {
        std::cerr << "FAILED: " << message << '\n';
        ++failures;
    }
}

VKAPI_ATTR void VKAPI_CALL UnusedCreateInstance() {}

VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL FakeGetInstanceProcAddr(VkInstance, const char* name)
{
    // Model a Vulkan 1.0 loader: vkCreateInstance exists, but the later
    // vkEnumerateInstanceVersion entry point is absent.
    return std::strcmp(name, "vkCreateInstance") == 0 ? &UnusedCreateInstance : nullptr;
}

VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL FakeGetDeviceProcAddr(VkDevice, const char*)
{
    return nullptr;
}

enum class Scenario { Unqueried, Success, MissingLibrary, MissingInstance, MissingDevice, Concurrent };

template <Scenario Mode>
struct FakeLibrary {
    inline static int moduleAnchor = 0;
    inline static std::atomic<unsigned> loads{0};
    inline static std::atomic<unsigned> lookups{0};
    inline static std::atomic<unsigned> unloads{0};
    inline static bool libraryPresent = Mode != Scenario::MissingLibrary;
    inline static bool instancePresent = Mode != Scenario::MissingInstance;
    inline static bool devicePresent = Mode != Scenario::MissingDevice;

    static void* Load() noexcept
    {
        ++loads;
        return libraryPresent ? &moduleAnchor : nullptr;
    }

    static PFN_vkVoidFunction GetProc(void*, const char* name) noexcept
    {
        ++lookups;
        if constexpr (Mode == Scenario::Concurrent) {
            // Let simultaneous readers contend while the entry-point pair is
            // still being resolved; none may observe the intermediate result.
            for (unsigned attempt = 0; attempt < 32; ++attempt) std::this_thread::yield();
        }
        if (instancePresent && std::strcmp(name, "vkGetInstanceProcAddr") == 0)
            return reinterpret_cast<PFN_vkVoidFunction>(&FakeGetInstanceProcAddr);
        if (devicePresent && std::strcmp(name, "vkGetDeviceProcAddr") == 0)
            return reinterpret_cast<PFN_vkVoidFunction>(&FakeGetDeviceProcAddr);
        return nullptr;
    }

    static void Unload(void*) noexcept
    {
        ++unloads;
    }
};

template <Scenario Mode>
void CheckIncompleteRuntime()
{
    using Library = FakeLibrary<Mode>;
    const auto& state = jalium::vulkan_runtime_detail::GetLoaderState<Library>();
    Check(!state.module && !state.getInstanceProcAddr && !state.getDeviceProcAddr,
          "an incomplete loader publishes neither entry point");
    Check(!jalium::vulkan_capabilities::RuntimeAvailable(state.getInstanceProcAddr),
          "an incomplete loader reports unavailable");
    Check(Library::loads == 1 && Library::lookups == 2 && Library::unloads == 1,
          "an incomplete module is resolved once and released once");

    Library::instancePresent = true;
    Library::devicePresent = true;
    const auto& again = jalium::vulkan_runtime_detail::GetLoaderState<Library>();
    Check(&again == &state && !again.module && !again.getInstanceProcAddr && !again.getDeviceProcAddr,
          "an incomplete loader keeps its cached empty result");
    Check(Library::loads == 1 && Library::lookups == 2 && Library::unloads == 1,
          "failure-cache reads neither reload nor release twice");
}

void CheckConcurrentInitialization()
{
    using Library = FakeLibrary<Scenario::Concurrent>;
    using jalium::vulkan_runtime_detail::GetLoaderState;
    using jalium::vulkan_runtime_detail::LoaderState;
    constexpr size_t readerCount = 16;
    std::array<const LoaderState*, readerCount> states{};
    std::array<bool, readerCount> complete{};
    std::atomic<size_t> ready{0};
    std::atomic<bool> start{false};
    std::vector<std::thread> readers;
    readers.reserve(readerCount);
    for (size_t index = 0; index < readerCount; ++index) {
        readers.emplace_back([&, index] {
            ++ready;
            while (!start.load(std::memory_order_acquire)) std::this_thread::yield();
            const auto& state = GetLoaderState<Library>();
            states[index] = &state;
            complete[index] = state.module == &Library::moduleAnchor &&
                state.getInstanceProcAddr == &FakeGetInstanceProcAddr &&
                state.getDeviceProcAddr == &FakeGetDeviceProcAddr;
        });
    }
    while (ready.load(std::memory_order_acquire) != readerCount) std::this_thread::yield();
    start.store(true, std::memory_order_release);
    for (auto& reader : readers) reader.join();

    for (size_t index = 0; index < readerCount; ++index) {
        Check(complete[index] && states[index] == states[0],
              "concurrent readers observe one complete immutable loader state");
    }
    Check(Library::loads == 1 && Library::lookups == 2 && Library::unloads == 0,
          "concurrent first use loads once and retains the successful module");
}
} // namespace

int main()
{
    using namespace jalium::vulkan_runtime_detail;
    static_assert(std::is_trivially_destructible_v<LoaderState>,
                  "successful loader state must not unload cached entry points during static teardown");

    // Keep the production accessors linked without invoking them. This process
    // must start with no PE import or static initialization of the real loader.
    auto volatile getInstance = &jalium::GetVulkanGetInstanceProcAddr;
    auto volatile getDevice = &jalium::GetVulkanGetDeviceProcAddr;
    auto volatile isAvailable = &jalium::IsVulkanRuntimeAvailable;
    Check(getInstance && getDevice && isAvailable, "the production accessors are linked");
    Check(::GetModuleHandleW(L"vulkan-1.dll") == nullptr,
          "the Vulkan runtime is not loaded before the first production query");
    Check(FakeLibrary<Scenario::Unqueried>::loads == 0 &&
              FakeLibrary<Scenario::Unqueried>::lookups == 0,
          "declaring a loader specialization does not eagerly load it");

    using Success = FakeLibrary<Scenario::Success>;
    const auto& success = GetLoaderState<Success>();
    Check(success.module == &Success::moduleAnchor &&
              success.getInstanceProcAddr == &FakeGetInstanceProcAddr &&
              success.getDeviceProcAddr == &FakeGetDeviceProcAddr,
          "success publishes both matching entry points and the retained module");
    Check(jalium::vulkan_capabilities::RuntimeAvailable(success.getInstanceProcAddr),
          "a Vulkan 1.0 loader remains available without vkEnumerateInstanceVersion");
    Check(&GetLoaderState<Success>() == &success && Success::loads == 1 &&
              Success::lookups == 2 && Success::unloads == 0,
          "successful lookups reuse their state without unloading the module");

    using Missing = FakeLibrary<Scenario::MissingLibrary>;
    const auto& missing = GetLoaderState<Missing>();
    Check(!missing.module && !missing.getInstanceProcAddr && !missing.getDeviceProcAddr,
          "a missing runtime returns empty entry points");
    Missing::libraryPresent = true;
    Check(&GetLoaderState<Missing>() == &missing && !missing.module && Missing::loads == 1 &&
              Missing::lookups == 0 && Missing::unloads == 0,
          "missing-library failure is cached without export lookups or invalid unloads");

    CheckIncompleteRuntime<Scenario::MissingInstance>();
    CheckIncompleteRuntime<Scenario::MissingDevice>();
    CheckConcurrentInitialization();
    Check(::GetModuleHandleW(L"vulkan-1.dll") == nullptr,
          "private resolver tests never load or alter the installed Vulkan runtime");

    if (failures == 0) std::cout << "Vulkan runtime loader tests passed.\n";
    return failures == 0 ? 0 : 1;
}
