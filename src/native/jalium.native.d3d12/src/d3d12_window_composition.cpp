#include "d3d12_window_composition.h"
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Numerics.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.UI.Composition.h>
#include <winrt/Windows.UI.Composition.Desktop.h>
#include <winrt/Windows.UI.Composition.Core.h>
#include <windows.ui.composition.interop.h>
#include <d3d11on12.h>
#include <roapi.h>
#include <commctrl.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <mutex>
#include <span>
#pragma comment(lib, "windowsapp.lib")
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "d3d11.lib")

namespace jalium {
namespace composition = winrt::Windows::UI::Composition;

struct D3D12WindowComposition::State : std::enable_shared_from_this<State> {
    HWND window = nullptr;
    UINT_PTR subscription = 0;
    bool sizing = false;
    UINT_PTR resizeEdge = 0;
    UINT captionHeight = 0;
    UINT frameWidth = 0, frameHeight = 0;
    UINT bufferWidth = 0, bufferHeight = 0;
    UINT flipWidth = 0, flipHeight = 0, matchingFlips = 0, bufferCount = 0;
    bool showingResizeSurface = false;
    bool resizeCopyFailed = false;
    composition::Core::CompositorController commits{ nullptr };
    composition::Compositor compositor{ nullptr };
    composition::Desktop::DesktopWindowTarget target{ nullptr };
    composition::ContainerVisual root{ nullptr };
    composition::ContainerVisual body{ nullptr }, caption{ nullptr };
    composition::InsetClip bodyClip{ nullptr };
    composition::SpriteVisual captionImage{ nullptr };
    composition::SpriteVisual image{ nullptr };
    composition::CompositionSurfaceBrush surfaceBrush{ nullptr };
    composition::CompositionNineGridBrush edgeBrush{ nullptr };
    composition::ICompositionSurface flipSurface{ nullptr };
    composition::CompositionGraphicsDevice graphics{ nullptr };
    composition::CompositionVirtualDrawingSurface resizeSurface{ nullptr };
    winrt::com_ptr<ID3D11On12Device> on12;
    winrt::com_ptr<ID3D11DeviceContext> context11;
    std::shared_ptr<std::recursive_mutex> commitMutex = std::make_shared<std::recursive_mutex>();
    winrt::event_token commitNeeded{};
    DWORD apartmentThread = 0;
    bool uninitializeApartment = false;

    void UpdatePlacement() {
        const bool right = resizeEdge == WMSZ_LEFT || resizeEdge == WMSZ_TOPLEFT || resizeEdge == WMSZ_BOTTOMLEFT;
        const bool bottom = resizeEdge == WMSZ_TOP || resizeEdge == WMSZ_TOPLEFT || resizeEdge == WMSZ_TOPRIGHT;
        const float anchorX = right ? 1.0f : 0.0f;
        const float anchorY = bottom ? 1.0f : 0.0f;
        const float pinnedHeight = bottom ? static_cast<float>((std::min)(captionHeight, frameHeight)) : 0.0f;
        bodyClip.TopInset(pinnedHeight);
        caption.IsVisible(pinnedHeight > 0.0f);
        image.AnchorPoint({ anchorX, anchorY });
        image.RelativeOffsetAdjustment({ anchorX, anchorY, 0.0f });
        if (!resizeEdge && !showingResizeSurface) {
            image.Size({ 0.0f, 0.0f });
            image.Offset({ 0.0f, 0.0f, 0.0f });
            surfaceBrush.BitmapInterpolationMode(composition::CompositionBitmapInterpolationMode::Linear);
            surfaceBrush.Stretch(composition::CompositionStretch::None);
            image.Brush(surfaceBrush);
            return;
        }

        const float width = static_cast<float>(frameWidth);
        const float height = static_cast<float>(frameHeight);
        const float padding = showingResizeSurface ? 1.0f : 0.0f;
        const float capacityWidth = static_cast<float>(bufferWidth) + 2.0f * padding;
        const float capacityHeight = static_cast<float>(bufferHeight) + 2.0f * padding;
        const float edgeX = right ? 0.0f : width - 1.0f + 2.0f * padding;
        const float edgeY = bottom
            ? (pinnedHeight > 0.0f ? padding + (std::min)(pinnedHeight, height - 1.0f) : 0.0f)
            : height - 1.0f + 2.0f * padding;
        // Leave just the outermost rendered texel stretchable on each axis.
        // The fixed insets keep the frame at 1:1, including during a shrink.
        // Adding the source extent to the relative client size leaves room for
        // those insets. The root clip hides the unused swap-chain padding.
        image.Size({ capacityWidth, capacityHeight });
        const float offsetX = right ? capacityWidth - width - padding : -padding;
        image.Offset({ offsetX, bottom ? capacityHeight - height - padding : -padding, 0.0f });
        edgeBrush.SetInsets(edgeX, edgeY, capacityWidth - edgeX - 1.0f, capacityHeight - edgeY - 1.0f);
        surfaceBrush.BitmapInterpolationMode(composition::CompositionBitmapInterpolationMode::NearestNeighbor);
        surfaceBrush.Stretch(composition::CompositionStretch::Fill);
        image.Brush(edgeBrush);
        if (pinnedHeight > 0.0f) {
            // The managed caption follows the moving top edge. Its body keeps
            // the fixed bottom edge, extending only the first content row.
            caption.Size({ 0.0f, pinnedHeight });
            captionImage.AnchorPoint({ anchorX, 0.0f });
            captionImage.RelativeOffsetAdjustment({ anchorX, 0.0f, 0.0f });
            captionImage.Size({ capacityWidth, capacityHeight });
            captionImage.Offset({ offsetX, -padding, 0.0f });
        }
    }

    bool SetDisplayedFrame(UINT width, UINT height, UINT capacityWidth, UINT capacityHeight, bool surfaceChanged = false) {
        const bool place = surfaceChanged || ((resizeEdge || showingResizeSurface) &&
            (frameWidth != width || frameHeight != height || bufferWidth != capacityWidth || bufferHeight != capacityHeight));
        frameWidth = width;
        frameHeight = height;
        bufferWidth = capacityWidth;
        bufferHeight = capacityHeight;
        if (place) UpdatePlacement();
        return place;
    }

    void SetResizeEdge(UINT_PTR edge) {
        const UINT height = edge ? static_cast<UINT>(reinterpret_cast<UINT_PTR>(
            GetPropW(window, L"Jalium.UI.LiveResizeCaptionHeight"))) : 0;
        if (resizeEdge == edge && captionHeight == height) return;
        resizeEdge = edge;
        captionHeight = height;
        UpdatePlacement();
        commits.Commit();
    }

    static UINT_PTR GetResizeEdge(HWND hwnd) {
        return reinterpret_cast<UINT_PTR>(GetPropW(hwnd, L"Jalium.UI.LiveResizeEdge"));
    }

    static LRESULT CALLBACK ParentProc(HWND hwnd, UINT message, WPARAM wp, LPARAM lp, UINT_PTR, DWORD_PTR data) {
        const auto command = wp & 0xFFF0;
        const bool changingWindowState = message == WM_SYSCOMMAND &&
            (command == SC_MAXIMIZE || command == SC_MINIMIZE || command == SC_RESTORE);
        const bool endSizing = message == WM_EXITSIZEMOVE || message == WM_CANCELMODE;
        const auto position = message == WM_WINDOWPOSCHANGING ? reinterpret_cast<const WINDOWPOS*>(lp) : nullptr;
        const bool sizeProposed = position && !(position->flags & SWP_NOSIZE);
        if (message != WM_ENTERSIZEMOVE && message != WM_SIZING && !endSizing && !changingWindowState && !sizeProposed)
            return DefSubclassProc(hwnd, message, wp, lp);

        auto state = reinterpret_cast<State*>(data)->shared_from_this();
        try {
            std::lock_guard guard(*state->commitMutex);
            if (message == WM_ENTERSIZEMOVE) {
                state->sizing = true;
                state->resizeCopyFailed = false;
                const auto edge = GetResizeEdge(hwnd);
                if (edge) state->SetResizeEdge(edge);
            } else if (message == WM_SIZING) {
                if (state->sizing) state->SetResizeEdge(wp);
            } else if (endSizing) {
                // The final-size flip may still be queued when the mouse is
                // released. Its predecessor must keep the same stationary edge.
                state->sizing = false;
            } else if (changingWindowState) {
                state->sizing = false;
                state->SetResizeEdge(0);
            } else if (!state->sizing && state->resizeEdge) {
                RECT bounds{};
                if (GetWindowRect(hwnd, &bounds) &&
                    (position->cx != bounds.right - bounds.left || position->cy != bounds.bottom - bounds.top))
                    state->SetResizeEdge(0);
            }
        } catch (...) {
            // The window procedure must still dispatch the native message if
            // the composition device disconnects.
        }
        return DefSubclassProc(hwnd, message, wp, lp);
    }

    void EnsureResizeSurface(ID3D12CommandQueue* queue, winrt::Windows::Graphics::SizeInt32 capacity) {
        if (!graphics) {
            winrt::com_ptr<ID3D12Device> device;
            winrt::check_hresult(queue->GetDevice(__uuidof(ID3D12Device), device.put_void()));
            winrt::com_ptr<ID3D11Device> device11;
            winrt::com_ptr<ID3D11DeviceContext> context;
            IUnknown* queues[] = { queue };
            winrt::check_hresult(D3D11On12CreateDevice(device.get(), D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nullptr, 0, queues, 1, 0, device11.put(), context.put(), nullptr));
            auto wrapper = device11.as<ID3D11On12Device>();
            auto interop = compositor.as<ABI::Windows::UI::Composition::ICompositorInterop>();
            winrt::check_hresult(interop->CreateGraphicsDevice(device11.get(),
                reinterpret_cast<ABI::Windows::UI::Composition::ICompositionGraphicsDevice**>(winrt::put_abi(graphics))));
            on12 = std::move(wrapper);
            context11 = std::move(context);
        }

        if (!resizeSurface) {
            using namespace winrt::Windows::Graphics::DirectX;
            resizeSurface = graphics.CreateVirtualDrawingSurface(capacity, DirectXPixelFormat::R8G8B8A8UIntNormalized,
                DirectXAlphaMode::Premultiplied);
        } else if (resizeSurface.SizeInt32() != capacity) {
            resizeSurface.Resize(capacity);
        }
    }

    ~State() {
        if (window && subscription) RemoveWindowSubclass(window, ParentProc, subscription);
        try {
            if (commits) commits.CommitNeeded(commitNeeded);
            if (target) target.Root(nullptr);
            if (image) image.Brush(nullptr);
            if (captionImage) captionImage.Brush(nullptr);
            if (root) root.Children().RemoveAll();
            if (target) target.Close();
            if (compositor) compositor.Close();
        } catch (...) {}
        edgeBrush = nullptr;
        surfaceBrush = nullptr;
        resizeSurface = nullptr;
        graphics = nullptr;
        flipSurface = nullptr;
        context11 = nullptr;
        on12 = nullptr;
        image = nullptr;
        captionImage = nullptr;
        bodyClip = nullptr;
        body = nullptr;
        caption = nullptr;
        root = nullptr;
        target = nullptr;
        compositor = nullptr;
        commits = nullptr;
        if (uninitializeApartment && apartmentThread == GetCurrentThreadId())
            RoUninitialize();
    }
};

D3D12WindowComposition::D3D12WindowComposition(std::shared_ptr<State> state) : state_(std::move(state)) {}
D3D12WindowComposition::~D3D12WindowComposition() = default;

void D3D12WindowComposition::CopyResizeFrame(ID3D12CommandQueue* queue, ID3D12Resource* buffer,
    UINT width, UINT height) {
    auto& state = *state_;
    try {
        {
            std::lock_guard guard(*state.commitMutex);
            if (!state.resizeEdge && !state.showingResizeSurface) return;

            // DXGI keeps flipping for pacing while the drawing surface is visible.
            // Once all queued frames fit the final client, switching back cannot
            // expose a frame from an earlier step of the drag.
            if (!state.sizing && state.flipWidth == width && state.flipHeight == height &&
                state.matchingFlips >= state.bufferCount) {
                RECT client{};
                if (GetClientRect(state.window, &client) && client.right == static_cast<LONG>(width) &&
                    client.bottom == static_cast<LONG>(height)) {
                    state.surfaceBrush.Surface(state.flipSurface);
                    state.showingResizeSurface = false;
                    state.resizeEdge = 0;
                    state.UpdatePlacement();
                    state.commits.Commit();
                    state.resizeSurface = nullptr;
                    return;
                }
            }
            if (state.resizeCopyFailed) return;
        }

        // Only the renderer accesses these graphics resources. Keep GPU work
        // outside the compositor lock so the UI can continue processing WM_SIZING.
        const auto desc = buffer->GetDesc();
        const winrt::Windows::Graphics::SizeInt32 capacity{ static_cast<int>(desc.Width) + 2,
            static_cast<int>(desc.Height) + 2 };
        state.EnsureResizeSurface(queue, capacity);
        D3D11_RESOURCE_FLAGS flags{};
        winrt::com_ptr<ID3D11Resource> source;
        winrt::check_hresult(state.on12->CreateWrappedResource(buffer, &flags,
            D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_PRESENT,
            __uuidof(ID3D11Resource), source.put_void()));
        auto drawing = state.resizeSurface.as<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>();
        // Duplicate one texel around the frame. A virtual drawing surface is
        // tiled, and filtering a stretched edge can otherwise mix in a neighbor.
        // The perimeter and corners retain the source's premultiplied alpha.
        struct Span { UINT source, length, destination; };
        const auto spans = [](UINT length) {
            return std::array{ Span{0, 1, 0}, Span{0, length, 1}, Span{length - 1, 1, length + 1} };
        };
        const auto columns = spans(width);
        const auto rows = spans(height);
        std::unique_lock guard(*state.commitMutex, std::defer_lock);
        const auto draw = [&](std::span<const Span> xs, std::span<const Span> ys) {
            const RECT update{ static_cast<LONG>(xs.front().destination), static_cast<LONG>(ys.front().destination),
                static_cast<LONG>(xs.back().destination + xs.back().length),
                static_cast<LONG>(ys.back().destination + ys.back().length) };
            POINT offset{};
            winrt::com_ptr<ID3D11Texture2D> destination;
            winrt::check_hresult(drawing->BeginDraw(&update, __uuidof(ID3D11Texture2D), destination.put_void(), &offset));
            ID3D11Resource* wrapped[] = { source.get() };
            state.on12->AcquireWrappedResources(wrapped, 1);
            for (const auto& row : ys) {
                for (const auto& column : xs) {
                    const D3D11_BOX region{ column.source, row.source, 0,
                        column.source + column.length, row.source + row.length, 1 };
                    state.context11->CopySubresourceRegion(destination.get(), 0, offset.x + (column.destination - xs.front().destination),
                        offset.y + (row.destination - ys.front().destination), 0, source.get(), 0, &region);
                }
            }
            state.on12->ReleaseWrappedResources(wrapped, 1);
            destination = nullptr;
            // Flush the final release so a later ResizeBuffers can reclaim the back buffer.
            if (update.right == static_cast<LONG>(width + 2) && update.bottom == static_cast<LONG>(height + 2))
                source = nullptr;
            state.context11->Flush();
            // Publish all updated regions and their placement in one commit.
            if (!guard.owns_lock()) guard.lock();
            winrt::check_hresult(drawing->EndDraw());
        };
        if (width + 2 <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION && height + 2 <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION) {
            draw(columns, rows);
        } else {
            // At the hardware texture limit, the frame and its perimeter still
            // fit in the virtual surface but need separate BeginDraw textures.
            for (const auto& row : rows) {
                for (const auto& column : columns) draw({ &column, 1 }, { &row, 1 });
            }
        }
        const bool switchSurface = !state.showingResizeSurface;
        if (switchSurface) state.surfaceBrush.Surface(state.resizeSurface);
        state.showingResizeSurface = true;
        state.SetDisplayedFrame(width, height, static_cast<UINT>(desc.Width), desc.Height, switchSurface);
        state.commits.Commit();
    } catch (...) {
        const HRESULT hr = winrt::to_hresult();
        wchar_t error[96]{};
        swprintf_s(error, L"[Jalium.D3D12] Resize drawing surface failed (0x%08X).\n", static_cast<UINT>(hr));
        OutputDebugStringW(error);
        // The flip path remains usable if drawing surface interop is unavailable.
        // A subsequent gesture can retry a transient failure.
        std::lock_guard guard(*state.commitMutex);
        state.resizeCopyFailed = true;
        try {
            state.surfaceBrush.Surface(state.flipSurface);
            state.showingResizeSurface = false;
            state.UpdatePlacement();
            state.commits.Commit();
        } catch (...) {}
        state.resizeSurface = nullptr;
    }
}

std::unique_ptr<D3D12WindowComposition> D3D12WindowComposition::Create(HWND window, IDXGISwapChain1* swapChain,
                                                                    UINT width, UINT height) {
    try {
        auto state = std::make_shared<State>();
        state->window = window;
        std::lock_guard guard(*state->commitMutex);
        HRESULT initialized = RoInitialize(RO_INIT_SINGLETHREADED);
        if (FAILED(initialized) && initialized != RPC_E_CHANGED_MODE) return nullptr;
        state->apartmentThread = GetCurrentThreadId();
        state->uninitializeApartment = SUCCEEDED(initialized);
        // The host owns the dispatcher queue. Standalone native callers without
        // a queue continue to use their DirectComposition target.
        if (!winrt::Windows::System::DispatcherQueue::GetForCurrentThread())
            return nullptr;

        state->commits = composition::Core::CompositorController();
        state->commitNeeded = state->commits.CommitNeeded(
            [gate = state->commitMutex](composition::Core::CompositorController const& controller,
                winrt::Windows::Foundation::IInspectable const&) {
                std::lock_guard guard(*gate);
                try { controller.Commit(); } catch (...) {}
            });
        state->compositor = state->commits.Compositor();
        auto desktop = state->compositor.as<ABI::Windows::UI::Composition::Desktop::ICompositorDesktopInterop>();
        winrt::check_hresult(desktop->CreateDesktopWindowTarget(window, FALSE,
            reinterpret_cast<ABI::Windows::UI::Composition::Desktop::IDesktopWindowTarget**>(winrt::put_abi(state->target))));
        state->root = state->compositor.CreateContainerVisual();
        state->root.RelativeSizeAdjustment({ 1.0f, 1.0f });
        state->root.Clip(state->compositor.CreateInsetClip());
        state->target.Root(state->root);

        composition::ICompositionSurface surface{ nullptr };
        auto interop = state->compositor.as<ABI::Windows::UI::Composition::ICompositorInterop>();
        winrt::check_hresult(interop->CreateCompositionSurfaceForSwapChain(swapChain,
            reinterpret_cast<ABI::Windows::UI::Composition::ICompositionSurface**>(winrt::put_abi(surface))));
        state->surfaceBrush = state->compositor.CreateSurfaceBrush(surface);
        state->flipSurface = surface;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        winrt::check_hresult(swapChain->GetDesc1(&desc));
        state->bufferCount = desc.BufferCount;
        state->bufferWidth = desc.Width;
        state->bufferHeight = desc.Height;
        state->edgeBrush = state->compositor.CreateNineGridBrush();
        state->edgeBrush.Source(state->surfaceBrush);
        state->surfaceBrush.HorizontalAlignmentRatio(0.0f);
        state->surfaceBrush.VerticalAlignmentRatio(0.0f);
        state->image = state->compositor.CreateSpriteVisual();
        state->image.RelativeSizeAdjustment({ 1.0f, 1.0f });
        state->body = state->compositor.CreateContainerVisual();
        state->body.RelativeSizeAdjustment({ 1.0f, 1.0f });
        state->bodyClip = state->compositor.CreateInsetClip();
        state->body.Clip(state->bodyClip);
        state->body.Children().InsertAtTop(state->image);
        state->root.Children().InsertAtTop(state->body);
        state->caption = state->compositor.CreateContainerVisual();
        state->caption.RelativeSizeAdjustment({ 1.0f, 0.0f });
        state->caption.Clip(state->compositor.CreateInsetClip());
        state->captionImage = state->compositor.CreateSpriteVisual();
        state->captionImage.RelativeSizeAdjustment({ 1.0f, 0.0f });
        state->captionImage.Brush(state->edgeBrush);
        state->caption.Children().InsertAtTop(state->captionImage);
        state->root.Children().InsertAtTop(state->caption);

        state->frameWidth = width;
        state->frameHeight = height;
        state->UpdatePlacement();
        const UINT_PTR edge = State::GetResizeEdge(window);
        state->sizing = edge >= WMSZ_LEFT && edge <= WMSZ_BOTTOMRIGHT;
        if (state->sizing) state->SetResizeEdge(edge);
        state->commits.Commit();

        static std::atomic<UINT_PTR> nextSubscription{ 1 };
        state->subscription = nextSubscription.fetch_add(1);
        if (!SetWindowSubclass(window, State::ParentProc, state->subscription, reinterpret_cast<DWORD_PTR>(state.get())))
            return nullptr;
        return std::unique_ptr<D3D12WindowComposition>(new D3D12WindowComposition(std::move(state)));
    } catch (...) { return nullptr; }
}

bool D3D12WindowComposition::UpdatePresentedFrame(UINT width, UINT height, UINT capacityWidth, UINT capacityHeight) {
    try {
        auto& state = *state_;
        std::lock_guard guard(*state.commitMutex);
        state.matchingFlips = state.flipWidth == width && state.flipHeight == height
            ? (std::min)(state.matchingFlips + 1, state.bufferCount) : 1;
        state.flipWidth = width;
        state.flipHeight = height;
        if (!state.showingResizeSurface && state.SetDisplayedFrame(width, height, capacityWidth, capacityHeight))
            state.commits.Commit();
        return true;
    } catch (...) { return false; }
}
}
