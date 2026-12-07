#pragma once
#include <dxgi1_2.h>
#include <d3d9.h>
#include <cstdint>

struct MenuSubmission {
    std::uint64_t generation{};
    HWND window{};
    LONG sequence{};
    LONG backend{};
    LONG drawingSequence{};
    LONG drawingEpoch{};
    LONG64 drawingExpires{};
};

MenuSubmission DrawMenuBeforePresent(IDXGISwapChain* chain, bool fullFrame) noexcept;
MenuSubmission DrawMenuBeforeSwap(HDC dc) noexcept;
MenuSubmission DrawMenuBeforeD3D9Present(IDirect3DSwapChain9* chain, HWND overrideWindow) noexcept;
bool IsForegroundDrawingWindow(HWND window) noexcept;
void ConfirmMenuPresent(const MenuSubmission& submission, HRESULT result) noexcept;
void EnableMenuPresents(bool enable) noexcept;
