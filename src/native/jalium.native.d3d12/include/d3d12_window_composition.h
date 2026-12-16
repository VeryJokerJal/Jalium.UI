#pragma once
#include <windows.h>
#include <dxgi1_2.h>
#include <d3d12.h>
#include <memory>
namespace jalium {
class D3D12WindowComposition {
public:
    static std::unique_ptr<D3D12WindowComposition> Create(HWND window, IDXGISwapChain1* swapChain, UINT width, UINT height);
    ~D3D12WindowComposition();
    void CopyResizeFrame(ID3D12CommandQueue* queue, ID3D12Resource* buffer, UINT width, UINT height);
    bool UpdatePresentedFrame(UINT width, UINT height, UINT capacityWidth, UINT capacityHeight);
private:
    struct State;
    explicit D3D12WindowComposition(std::shared_ptr<State> state);
    std::shared_ptr<State> state_;
};
}
