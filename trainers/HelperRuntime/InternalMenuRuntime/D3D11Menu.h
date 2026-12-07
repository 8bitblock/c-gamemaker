#pragma once
#include "MenuFrame.h"
#include <d3d11.h>

// Called on the presenter thread with the render session lock held.
int DrawD3D11Menu(IDXGISwapChain* chain, ID3D11Device* device, OverlayLayers& layers);
int PaintOverlayLayers(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, OverlayLayers& layers) noexcept;
int PaintMenuTexture(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, const MenuFrame& frame) noexcept;
void ResetD3D11Menu() noexcept;
