#pragma once
#include "MenuFrame.h"
#include <d3d11.h>

bool ValidDrawingCommand(const DrawingCommand& command) noexcept;
int PaintScriptDrawing(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, OverlayLayers& layers) noexcept;
void ResetScriptDrawing() noexcept;
