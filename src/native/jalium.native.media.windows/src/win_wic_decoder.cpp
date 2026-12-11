#include "win_wic_decoder.h"
#include "win_media_init.h"
#include "jalium_media_internal.h"

#include <Windows.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <atomic>
#include <cstring>
#include <mutex>
#include <string>

using Microsoft::WRL::ComPtr;

namespace jalium::media::win {

namespace {

std::mutex                     g_factoryMutex;
ComPtr<IWICImagingFactory>     g_factory;

jalium_media_status_t EnsureFactory(IWICImagingFactory** out_factory)
{
    std::lock_guard<std::mutex> lock(g_factoryMutex);
    if (!g_factory) {
        ComPtr<IWICImagingFactory> factory;
        HRESULT hr = CoCreateInstance(
            CLSID_WICImagingFactory,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(factory.GetAddressOf()));
        if (FAILED(hr)) {
            return JALIUM_MEDIA_E_PLATFORM;
        }
        g_factory = std::move(factory);
    }
    *out_factory = g_factory.Get();
    (*out_factory)->AddRef();
    return JALIUM_MEDIA_OK;
}

const GUID& PickWicGuid(jalium_pixel_format_t fmt)
{
    return (fmt == JALIUM_PF_RGBA8) ? GUID_WICPixelFormat32bppRGBA
                                    : GUID_WICPixelFormat32bppBGRA;
}

// UTF-8 -> wide string for CreateDecoderFromFilename.
std::wstring Utf8ToWide(const char* utf8)
{
    if (!utf8) return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    if (len <= 0) return {};
    std::wstring w(static_cast<size_t>(len - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, w.data(), len);
    return w;
}

jalium_media_status_t DecodeFromBitmapSource(
    IWICImagingFactory*    factory,
    IWICBitmapSource*      source,
    jalium_pixel_format_t  requested_format,
    jalium_image_t*        out_image)
{
    if (!jalium_media_is_valid_pixel_format(requested_format)) {
        return JALIUM_MEDIA_E_INVALID_ARG;
    }

    UINT width = 0, height = 0;
    HRESULT hr = source->GetSize(&width, &height);
    if (FAILED(hr) || width == 0 || height == 0) {
        return JALIUM_MEDIA_E_DECODE_FAILED;
    }

    ComPtr<IWICFormatConverter> converter;
    hr = factory->CreateFormatConverter(converter.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    hr = converter->Initialize(
        source,
        PickWicGuid(requested_format),
        WICBitmapDitherTypeNone,
        nullptr,
        0.0,
        WICBitmapPaletteTypeMedianCut);
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    uint32_t stride = 0;
    size_t buffer_size = 0;
    if (!jalium_media_compute_bgra_layout(
            width, height, &stride, &buffer_size) ||
        buffer_size > static_cast<size_t>(UINT32_MAX)) {
        // IWICBitmapSource::CopyPixels accepts the destination size as UINT.
        return JALIUM_MEDIA_E_DECODE_FAILED;
    }

    auto* pixels = static_cast<uint8_t*>(jalium_media_aligned_alloc(buffer_size));
    if (!pixels) return JALIUM_MEDIA_E_OUT_OF_MEMORY;

    hr = converter->CopyPixels(nullptr, stride, static_cast<UINT>(buffer_size), pixels);
    if (FAILED(hr)) {
        jalium_media_aligned_free(pixels);
        return JALIUM_MEDIA_E_DECODE_FAILED;
    }

    out_image->width        = width;
    out_image->height       = height;
    out_image->stride_bytes = stride;
    out_image->format       = requested_format;
    out_image->pixels       = pixels;
    out_image->_reserved    = nullptr;
    return JALIUM_MEDIA_OK;
}

// The image's intrinsic dimensions and coordinate system are the oriented
// image, not the encoded raster. Apply EXIF orientation before format
// conversion so CSS media fragments, cropping and every decoder caller agree.
jalium_media_status_t DecodeOrientedFrame(
    IWICImagingFactory* factory, IWICBitmapFrameDecode* frame,
    jalium_pixel_format_t requested_format, jalium_image_t* out_image)
{
    ComPtr<IWICMetadataQueryReader> reader;
    UINT orientation = 1;
    if (SUCCEEDED(frame->GetMetadataQueryReader(reader.GetAddressOf()))) {
        const wchar_t* queries[] = { L"/app1/ifd/{ushort=274}", L"/ifd/{ushort=274}" };
        for (const auto* query : queries) {
            PROPVARIANT value{};
            const auto hr = reader->GetMetadataByName(query, &value);
            if (SUCCEEDED(hr)) {
                if (value.vt == VT_UI2) orientation = value.uiVal;
                else if (value.vt == VT_UI4) orientation = value.ulVal;
            }
            PropVariantClear(&value);
            if (SUCCEEDED(hr)) break;
        }
    }
    WICBitmapTransformOptions transform = WICBitmapTransformRotate0;
    switch (orientation) {
    case 2: transform = WICBitmapTransformFlipHorizontal; break;
    case 3: transform = WICBitmapTransformRotate180; break;
    case 4: transform = WICBitmapTransformFlipVertical; break;
    case 5: transform = static_cast<WICBitmapTransformOptions>(WICBitmapTransformRotate90 | WICBitmapTransformFlipHorizontal); break;
    case 6: transform = WICBitmapTransformRotate90; break;
    case 7: transform = static_cast<WICBitmapTransformOptions>(WICBitmapTransformRotate270 | WICBitmapTransformFlipHorizontal); break;
    case 8: transform = WICBitmapTransformRotate270; break;
    default: break;
    }
    if (transform == WICBitmapTransformRotate0)
        return DecodeFromBitmapSource(factory, frame, requested_format, out_image);
    ComPtr<IWICBitmapFlipRotator> oriented;
    if (FAILED(factory->CreateBitmapFlipRotator(oriented.GetAddressOf())) ||
        FAILED(oriented->Initialize(frame, transform)))
        return JALIUM_MEDIA_E_DECODE_FAILED;
    return DecodeFromBitmapSource(factory, oriented.Get(), requested_format, out_image);
}

} // anonymous

jalium_media_status_t WicDecodeMemory(
    const uint8_t*        data,
    size_t                size,
    jalium_pixel_format_t requested_format,
    jalium_image_t*       out_image)
{
    if (!IsInitialized()) return JALIUM_MEDIA_E_NOT_INITIALIZED;
    if (!data || size == 0 || !out_image) return JALIUM_MEDIA_E_INVALID_ARG;
    if (size > static_cast<size_t>(UINT32_MAX)) return JALIUM_MEDIA_E_INVALID_ARG;

    *out_image = {};

    ComPtr<IWICImagingFactory> factory;
    {
        IWICImagingFactory* raw = nullptr;
        auto status = EnsureFactory(&raw);
        if (status != JALIUM_MEDIA_OK) return status;
        factory.Attach(raw);
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = factory->CreateStream(stream.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    // WIC takes a non-const pointer but documents not modifying the buffer when
    // initialized read-only via InitializeFromMemory.
    hr = stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size));
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    ComPtr<IWICBitmapDecoder> decoder;
    hr = factory->CreateDecoderFromStream(
        stream.Get(),
        nullptr,
        WICDecodeMetadataCacheOnDemand,
        decoder.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_UNSUPPORTED_FORMAT;

    UINT frameCount = 0;
    decoder->GetFrameCount(&frameCount);
    if (frameCount == 0) return JALIUM_MEDIA_E_DECODE_FAILED;

    ComPtr<IWICBitmapFrameDecode> frame;
    hr = decoder->GetFrame(0, frame.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    return DecodeOrientedFrame(factory.Get(), frame.Get(), requested_format, out_image);
}

jalium_media_status_t WicDecodeFile(
    const char*           utf8_path,
    jalium_pixel_format_t requested_format,
    jalium_image_t*       out_image)
{
    if (!IsInitialized()) return JALIUM_MEDIA_E_NOT_INITIALIZED;
    if (!utf8_path || !out_image) return JALIUM_MEDIA_E_INVALID_ARG;

    *out_image = {};

    auto wpath = Utf8ToWide(utf8_path);
    if (wpath.empty()) return JALIUM_MEDIA_E_INVALID_ARG;

    ComPtr<IWICImagingFactory> factory;
    {
        IWICImagingFactory* raw = nullptr;
        auto status = EnsureFactory(&raw);
        if (status != JALIUM_MEDIA_OK) return status;
        factory.Attach(raw);
    }

    ComPtr<IWICBitmapDecoder> decoder;
    HRESULT hr = factory->CreateDecoderFromFilename(
        wpath.c_str(),
        nullptr,
        GENERIC_READ,
        WICDecodeMetadataCacheOnDemand,
        decoder.GetAddressOf());
    if (hr == HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) ||
        hr == HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND)) {
        return JALIUM_MEDIA_E_IO;
    }
    if (FAILED(hr)) return JALIUM_MEDIA_E_UNSUPPORTED_FORMAT;

    ComPtr<IWICBitmapFrameDecode> frame;
    hr = decoder->GetFrame(0, frame.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    return DecodeOrientedFrame(factory.Get(), frame.Get(), requested_format, out_image);
}

jalium_media_status_t WicReadFrameCount(
    const uint8_t* data,
    size_t         size,
    uint32_t*      out_frame_count)
{
    if (!IsInitialized()) return JALIUM_MEDIA_E_NOT_INITIALIZED;
    if (!data || size == 0 || !out_frame_count) return JALIUM_MEDIA_E_INVALID_ARG;
    if (size > static_cast<size_t>(UINT32_MAX)) return JALIUM_MEDIA_E_INVALID_ARG;

    *out_frame_count = 0;

    ComPtr<IWICImagingFactory> factory;
    {
        IWICImagingFactory* raw = nullptr;
        auto status = EnsureFactory(&raw);
        if (status != JALIUM_MEDIA_OK) return status;
        factory.Attach(raw);
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = factory->CreateStream(stream.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    hr = stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size));
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    ComPtr<IWICBitmapDecoder> decoder;
    hr = factory->CreateDecoderFromStream(
        stream.Get(),
        nullptr,
        WICDecodeMetadataCacheOnDemand,
        decoder.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_UNSUPPORTED_FORMAT;

    UINT count = 0;
    hr = decoder->GetFrameCount(&count);
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    *out_frame_count = count;
    return JALIUM_MEDIA_OK;
}

// Read the per-frame delay (centiseconds) from the GIF Graphic Control
// Extension metadata block. Returns 0 when no metadata is present (static
// formats, APNG without a fcTL, etc.). The GIF spec stores delay in 1/100 s;
// browsers clamp values <= 1cs to a sane 100ms default — we mirror that so
// pathological GIFs with 0cs delays don't burn 100% CPU.
static uint32_t ReadGifFrameDelayMs(IWICBitmapFrameDecode* frame)
{
    if (!frame) return 0;

    ComPtr<IWICMetadataQueryReader> reader;
    if (FAILED(frame->GetMetadataQueryReader(reader.GetAddressOf())) || !reader) {
        return 0;
    }

    PROPVARIANT pv;
    PropVariantInit(&pv);

    // GIF GCE: "/grctlext/Delay" in centiseconds (UINT16).
    HRESULT hr = reader->GetMetadataByName(L"/grctlext/Delay", &pv);
    uint32_t delayMs = 0;
    if (SUCCEEDED(hr) && pv.vt == VT_UI2) {
        delayMs = static_cast<uint32_t>(pv.uiVal) * 10u;  // cs → ms
    }
    PropVariantClear(&pv);

    // APNG fcTL stores delay as fraction num/den seconds.
    if (delayMs == 0) {
        PROPVARIANT num, den;
        PropVariantInit(&num);
        PropVariantInit(&den);
        if (SUCCEEDED(reader->GetMetadataByName(L"/fcTL/DelayNum", &num)) &&
            SUCCEEDED(reader->GetMetadataByName(L"/fcTL/DelayDen", &den)) &&
            num.vt == VT_UI2 && den.vt == VT_UI2 && den.uiVal != 0)
        {
            // ms = (num / den) * 1000
            delayMs = static_cast<uint32_t>(
                (static_cast<uint64_t>(num.uiVal) * 1000ull) / den.uiVal);
        }
        PropVariantClear(&num);
        PropVariantClear(&den);
    }

    // Mirror browser behaviour: clamp absurdly short delays so animated GIFs
    // with a 0cs / 1cs delay don't spin the dispatcher at full speed.
    if (delayMs > 0 && delayMs < 20) {
        delayMs = 100;
    }
    return delayMs;
}

jalium_media_status_t WicDecodeFrame(
    const uint8_t*        data,
    size_t                size,
    uint32_t              frame_index,
    jalium_pixel_format_t requested_format,
    jalium_image_t*       out_image,
    uint32_t*             out_delay_ms)
{
    if (!IsInitialized()) return JALIUM_MEDIA_E_NOT_INITIALIZED;
    if (!data || size == 0 || !out_image) return JALIUM_MEDIA_E_INVALID_ARG;
    if (size > static_cast<size_t>(UINT32_MAX)) return JALIUM_MEDIA_E_INVALID_ARG;

    *out_image = {};
    if (out_delay_ms) *out_delay_ms = 0;

    ComPtr<IWICImagingFactory> factory;
    {
        IWICImagingFactory* raw = nullptr;
        auto status = EnsureFactory(&raw);
        if (status != JALIUM_MEDIA_OK) return status;
        factory.Attach(raw);
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = factory->CreateStream(stream.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    hr = stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size));
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    ComPtr<IWICBitmapDecoder> decoder;
    hr = factory->CreateDecoderFromStream(
        stream.Get(),
        nullptr,
        WICDecodeMetadataCacheOnDemand,
        decoder.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_UNSUPPORTED_FORMAT;

    UINT count = 0;
    decoder->GetFrameCount(&count);
    if (frame_index >= count) return JALIUM_MEDIA_E_INVALID_ARG;

    ComPtr<IWICBitmapFrameDecode> frame;
    hr = decoder->GetFrame(frame_index, frame.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    if (out_delay_ms) {
        *out_delay_ms = ReadGifFrameDelayMs(frame.Get());
    }

    return DecodeOrientedFrame(factory.Get(), frame.Get(), requested_format, out_image);
}

jalium_media_status_t WicReadDimensions(
    const uint8_t* data,
    size_t         size,
    uint32_t*      out_width,
    uint32_t*      out_height)
{
    if (!IsInitialized()) return JALIUM_MEDIA_E_NOT_INITIALIZED;
    if (!data || size == 0 || !out_width || !out_height) return JALIUM_MEDIA_E_INVALID_ARG;
    if (size > static_cast<size_t>(UINT32_MAX)) return JALIUM_MEDIA_E_INVALID_ARG;

    *out_width = 0;
    *out_height = 0;

    ComPtr<IWICImagingFactory> factory;
    {
        IWICImagingFactory* raw = nullptr;
        auto status = EnsureFactory(&raw);
        if (status != JALIUM_MEDIA_OK) return status;
        factory.Attach(raw);
    }

    ComPtr<IWICStream> stream;
    HRESULT hr = factory->CreateStream(stream.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    hr = stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size));
    if (FAILED(hr)) return JALIUM_MEDIA_E_PLATFORM;

    ComPtr<IWICBitmapDecoder> decoder;
    hr = factory->CreateDecoderFromStream(
        stream.Get(),
        nullptr,
        WICDecodeMetadataCacheOnDemand,
        decoder.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_UNSUPPORTED_FORMAT;

    ComPtr<IWICBitmapFrameDecode> frame;
    hr = decoder->GetFrame(0, frame.GetAddressOf());
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    UINT w = 0, h = 0;
    hr = frame->GetSize(&w, &h);
    if (FAILED(hr)) return JALIUM_MEDIA_E_DECODE_FAILED;

    *out_width = w;
    *out_height = h;
    return JALIUM_MEDIA_OK;
}

} // namespace jalium::media::win
