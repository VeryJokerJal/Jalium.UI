#include "win_media_init.h"
#include "win_mf_aac_decoder.h"

#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <stdexcept>
#include <thread>

#include <Windows.h>
#include <objbase.h>

namespace {
std::atomic<int> g_probeCount{0};
std::atomic<int> g_probeWithComCount{0};
uint32_t g_probeResult = JALIUM_CODEC_H264 | JALIUM_CODEC_VP9;
int g_hookInstallCount = 0;
int g_hookClearCount = 0;
jalium::audio::AacOpenFileFn g_aacFileHook = nullptr;
jalium::audio::AacOpenMemoryFn g_aacMemoryHook = nullptr;

void Require(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}

class MediaLease {
public:
    MediaLease()
    {
        Require(jalium::media::win::Initialize() == JALIUM_MEDIA_OK,
                "Media Foundation initialization failed.");
    }
    ~MediaLease() { jalium::media::win::Shutdown(); }
    MediaLease(const MediaLease&) = delete;
    MediaLease& operator=(const MediaLease&) = delete;
};
}

namespace jalium::media::win {
uint32_t ProbeSupportedCodecs()
{
    ++g_probeCount;
    APTTYPE apartment;
    APTTYPEQUALIFIER qualifier;
    if (SUCCEEDED(CoGetApartmentType(&apartment, &qualifier)) &&
        qualifier != APTTYPEQUALIFIER_IMPLICIT_MTA) {
        ++g_probeWithComCount;
    }
    // Keep simultaneous first queries overlapping even with a fast test CPU.
    std::this_thread::sleep_for(std::chrono::milliseconds(1));
    return g_probeResult;
}

jalium::audio::audio_decoder_impl* MfAacDecoderOpenFile(
    const char*, jalium_media_status_t& outStatus) noexcept
{
    outStatus = JALIUM_MEDIA_E_NOT_IMPLEMENTED;
    return nullptr;
}
}

namespace jalium::audio {
void RegisterAacDecoderHooks(AacOpenFileFn openFile, AacOpenMemoryFn openMemory) noexcept
{
    g_aacFileHook = openFile;
    g_aacMemoryHook = openMemory;
    if (openFile || openMemory) ++g_hookInstallCount;
    else ++g_hookClearCount;
}
}

int main()
{
    using namespace jalium::media::win;
    try {
        Require(!IsInitialized(), "Test must start without a media lifetime.");
        Require(GetSupportedVideoCodecs() == 0 && g_probeCount == 0,
                "An uninitialized capability query must not probe codecs.");

        {
            MediaLease first;
            Require(IsInitialized() && g_probeCount == 0,
                    "Media initialization must not enumerate video decoders.");
            Require(g_hookInstallCount == 1 && g_aacFileHook == &MfAacDecoderOpenFile &&
                        g_aacMemoryHook == nullptr,
                    "Deferring the codec probe must preserve AAC hook registration.");
            {
                MediaLease second;
                Require(g_probeCount == 0 && g_hookInstallCount == 1,
                        "Repeated initialization must not probe or register hooks again.");
                Require(GetSupportedVideoCodecs() == (JALIUM_CODEC_H264 | JALIUM_CODEC_VP9) &&
                            g_probeCount == 1,
                        "The first capability query must probe once.");
                g_probeResult = JALIUM_CODEC_HEVC;
                Require(GetSupportedVideoCodecs() == (JALIUM_CODEC_H264 | JALIUM_CODEC_VP9) &&
                            g_probeCount == 1,
                        "Later capability queries must return the cached result.");
                {
                    MediaLease third;
                    Require(GetSupportedVideoCodecs() == (JALIUM_CODEC_H264 | JALIUM_CODEC_VP9) &&
                                g_probeCount == 1 && g_hookInstallCount == 1,
                            "Initialization after a query must preserve its cache.");
                }
            }
            Require(IsInitialized() && g_hookClearCount == 0 &&
                        GetSupportedVideoCodecs() == (JALIUM_CODEC_H264 | JALIUM_CODEC_VP9) &&
                        g_probeCount == 1,
                    "A non-final shutdown must retain the cache and AAC hooks.");
        }
        Require(!IsInitialized() && GetSupportedVideoCodecs() == 0 && g_probeCount == 1 &&
                    g_hookClearCount == 1 && g_aacFileHook == nullptr && g_aacMemoryHook == nullptr,
                "The final shutdown must clear capabilities and AAC hooks without probing.");

        {
            MediaLease restarted;
            Require(g_probeCount == 1, "A new lifetime must remain lazy until queried.");
            Require(GetSupportedVideoCodecs() == JALIUM_CODEC_HEVC && g_probeCount == 2,
                    "The first query of a new lifetime must discover capabilities again.");
        }
        Require(GetSupportedVideoCodecs() == 0 && g_probeCount == 2,
                "A query after shutdown must not reuse or refresh a stale cache.");

        g_probeResult = 0;
        {
            MediaLease noDecoders;
            Require(g_probeCount == 2, "Fallback handling must not make initialization eager.");
            Require(GetSupportedVideoCodecs() == JALIUM_CODEC_H264 && g_probeCount == 3,
                    "An empty probe result must retain the existing H.264 fallback.");
            Require(GetSupportedVideoCodecs() == JALIUM_CODEC_H264 && g_probeCount == 3,
                    "The H.264 fallback must itself be cached.");
        }

        g_probeResult = JALIUM_CODEC_AV1;
        {
            MediaLease concurrent;
            std::atomic<bool> start{false};
            std::array<uint32_t, 8> results{};
            std::array<HRESULT, 8> comBefore{};
            std::array<HRESULT, 8> comAfter{};
            std::array<std::thread, 8> threads;
            for (size_t index = 0; index < threads.size(); ++index) {
                threads[index] = std::thread([&, index] {
                    while (!start.load(std::memory_order_acquire)) std::this_thread::yield();
                    // S_OK establishes that this worker has no explicit COM
                    // initialization, even if Windows gives it an implicit MTA.
                    comBefore[index] = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
                    if (SUCCEEDED(comBefore[index])) CoUninitialize();
                    results[index] = GetSupportedVideoCodecs();
                    comAfter[index] = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
                    if (SUCCEEDED(comAfter[index])) CoUninitialize();
                });
            }
            start.store(true, std::memory_order_release);
            for (auto& thread : threads) thread.join();
            for (uint32_t value : results)
                Require(value == JALIUM_CODEC_AV1, "Concurrent queries returned inconsistent capabilities.");
            for (size_t index = 0; index < threads.size(); ++index) {
                Require(comBefore[index] == S_OK && comAfter[index] == S_OK,
                        "A capability query must not leave a worker's COM initialization behind.");
            }
            Require(g_probeCount == 4, "Concurrent first queries must share exactly one probe.");
        }

        {
            MediaLease staQuery;
            HRESULT staInitialization = E_FAIL;
            HRESULT apartmentBefore = E_FAIL;
            HRESULT apartmentAfter = E_FAIL;
            HRESULT staAfterRelease = E_FAIL;
            APTTYPE typeBefore = APTTYPE_CURRENT;
            APTTYPE typeAfter = APTTYPE_CURRENT;
            APTTYPEQUALIFIER qualifierBefore = APTTYPEQUALIFIER_NONE;
            APTTYPEQUALIFIER qualifierAfter = APTTYPEQUALIFIER_NONE;
            uint32_t result = 0;
            std::thread staThread([&] {
                staInitialization = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
                if (FAILED(staInitialization)) return;
                apartmentBefore = CoGetApartmentType(&typeBefore, &qualifierBefore);
                result = GetSupportedVideoCodecs();
                apartmentAfter = CoGetApartmentType(&typeAfter, &qualifierAfter);
                CoUninitialize();
                staAfterRelease = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
                if (SUCCEEDED(staAfterRelease)) CoUninitialize();
            });
            staThread.join();
            Require(staInitialization == S_OK && SUCCEEDED(apartmentBefore) &&
                        SUCCEEDED(apartmentAfter) &&
                        (typeBefore == APTTYPE_STA || typeBefore == APTTYPE_MAINSTA) &&
                        typeBefore == typeAfter && qualifierBefore == qualifierAfter,
                    "The first capability query must preserve an existing STA apartment.");
            Require(staAfterRelease == S_OK,
                    "The capability query must not add a reference to the caller's STA.");
            Require(result == JALIUM_CODEC_AV1 && g_probeCount == 5,
                    "The STA query must populate the cache exactly once.");
        }
        Shutdown();
        Require(!IsInitialized() && GetSupportedVideoCodecs() == 0 && g_probeCount == 5 &&
                    g_hookInstallCount == 5 && g_hookClearCount == 5,
                "An extra shutdown must remain harmless and every lifetime must release its hooks.");
        Require(g_probeWithComCount == g_probeCount,
                "Every codec probe must run with an explicitly initialized COM apartment.");
        const HRESULT mainAfterRelease = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (SUCCEEDED(mainAfterRelease)) CoUninitialize();
        Require(mainAfterRelease == S_OK,
                "Queries on an initialized MTA must balance the extra COM initialization reference.");
        std::puts("Windows media startup: lazy probes, caching, refcounts, fallback, concurrency, and COM apartments passed.");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "Windows media startup test failed: %s\n", error.what());
        return 1;
    }
}
