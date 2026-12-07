#pragma once
#include "MenuFrame.h"

bool InstallOpenGLMenuHooks(HWND window) noexcept;
bool SupportedOpenGLFormat(HDC dc, int format, bool doubleBuffered) noexcept;
bool EnableOpenGLSwapHooks() noexcept;
void DeactivateOpenGLMenuHooks() noexcept;
void ResetOpenGLMenu() noexcept;
int DrawOpenGLMenu(HDC dc, UINT width, UINT height, bool doubleBuffered, OverlayLayers& layers);
