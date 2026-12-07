#pragma once
#include <dxgi1_2.h>
#include "MenuFrame.h"

bool InstallD3D12MenuHooks(IDXGIFactory1* factory) noexcept;
void SetGlacierDeviceSlot(uintptr_t slot) noexcept;
bool ObserveGlacierPresentation() noexcept;
void DeactivateD3D12MenuHooks() noexcept;
void ResetD3D12Menu() noexcept;
int DrawD3D12Menu(IDXGISwapChain* chain, OverlayLayers& layers, IDXGISwapChain* presentingChain = nullptr) noexcept;
