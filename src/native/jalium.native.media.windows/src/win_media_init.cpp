#include "win_media_init.h"
#include "win_mf_aac_decoder.h"
#include "../../jalium.native.media.core/src/audio/audio_internal.h"

#include <atomic>
#include <mutex>

#include <Windows.h>
#include <objbase.h>
#include <mfapi.h>

namespace jalium::media::win {

namespace {
    std::mutex g_initMutex;
    int        g_initCount        = 0;
    bool       g_comInitialized   = false;
    bool       g_mfStarted        = false;
    uint32_t   g_supportedCodecs  = 0;

    class ScopedComInitialization {
    public:
        ScopedComInitialization()
            : result_(CoInitializeEx(nullptr, COINIT_MULTITHREADED | COINIT_DISABLE_OLE1DDE))
        {
        }

        ~ScopedComInitialization()
        {
            if (result_ == S_OK || result_ == S_FALSE) CoUninitialize();
        }

        bool IsAvailable() const
        {
            // An existing STA is also usable; do not change or release its apartment.
            return result_ == S_OK || result_ == S_FALSE || result_ == RPC_E_CHANGED_MODE;
        }

        ScopedComInitialization(const ScopedComInitialization&) = delete;
        ScopedComInitialization& operator=(const ScopedComInitialization&) = delete;

    private:
        HRESULT result_;
    };
}

jalium_media_status_t Initialize()
{
    std::lock_guard<std::mutex> lock(g_initMutex);
    if (g_initCount > 0) {
        ++g_initCount;
        return JALIUM_MEDIA_OK;
    }

    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED | COINIT_DISABLE_OLE1DDE);
    if (hr == RPC_E_CHANGED_MODE) {
        hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    }
    if (FAILED(hr) && hr != S_FALSE && hr != RPC_E_CHANGED_MODE) {
        return JALIUM_MEDIA_E_PLATFORM;
    }
    g_comInitialized = (hr == S_OK || hr == S_FALSE);

    hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hr)) {
        if (g_comInitialized) {
            CoUninitialize();
            g_comInitialized = false;
        }
        return JALIUM_MEDIA_E_PLATFORM;
    }
    g_mfStarted = true;

    // Register the MF-backed AAC decoder into the cross-platform audio dispatch
    // table. Memory-based AAC is deferred — pass nullptr so that path keeps
    // surfacing NOT_IMPLEMENTED until MFCreateMFByteStreamOnStream support is
    // added (Step 4 follow-up).
    jalium::audio::RegisterAacDecoderHooks(&MfAacDecoderOpenFile, nullptr);

    g_initCount = 1;
    return JALIUM_MEDIA_OK;
}

void Shutdown()
{
    std::lock_guard<std::mutex> lock(g_initMutex);
    if (g_initCount == 0) {
        return;
    }
    --g_initCount;
    if (g_initCount > 0) {
        return;
    }

    // Unregister our AAC hook so subsequent dispatch falls back to NOT_IMPLEMENTED
    // rather than calling a possibly-stale function pointer.
    jalium::audio::RegisterAacDecoderHooks(nullptr, nullptr);

    if (g_mfStarted) {
        MFShutdown();
        g_mfStarted = false;
    }
    if (g_comInitialized) {
        CoUninitialize();
        g_comInitialized = false;
    }
    g_supportedCodecs = 0;
}

bool IsInitialized()
{
    std::lock_guard<std::mutex> lock(g_initMutex);
    return g_initCount > 0;
}

uint32_t GetSupportedVideoCodecs()
{
    std::lock_guard<std::mutex> lock(g_initMutex);
    if (g_initCount == 0) {
        return 0;
    }

    // Images and audio need media initialization without enumerating video
    // decoders. Discover capabilities only when requested, once per initialized
    // lifetime. The H.264 fallback makes zero an unambiguous "not probed" value.
    if (g_supportedCodecs == 0) {
        // The first query may run on a different thread from Initialize(). MFT
        // activation objects require COM on this thread, even when MF is started.
        ScopedComInitialization com;
        if (!com.IsAvailable()) return 0; // Leave the cache empty so a later query can retry.

        g_supportedCodecs = ProbeSupportedCodecs();
        if (g_supportedCodecs == 0) {
            // No decoders found — at minimum H.264 should always be present on Win10+.
            g_supportedCodecs = JALIUM_CODEC_H264;
        }
    }
    return g_supportedCodecs;
}

} // namespace jalium::media::win
