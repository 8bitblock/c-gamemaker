#pragma once
#include "MenuFrame.h"
#include <d3d9.h>

bool InstallD3D9MenuHooks() noexcept;
void DeactivateD3D9MenuHooks() noexcept;
int DrawD3D9Menu(IDirect3DDevice9* device, IDirect3DSurface9* buffer, OverlayLayers& layers);
