#pragma once
#include <dxgi1_2.h>

// Stores the original before publishing the replacement. A later hook in the
// chain is never overwritten on removal or reinstallation. Keep original alive.
bool PatchMenuSlot(void** slot, void* replacement, void** original) noexcept;
void RestoreMenuSlot(void** slot, void* replacement, void* original) noexcept;
bool InstallMenuPresents(IDXGISwapChain* chain) noexcept;
bool InstallMenuPresentTable(void** swapChain3Table) noexcept;
bool IsMenuTargetWindow(HWND window) noexcept;
bool IsGameDrawable(HWND gameWindow, HWND drawable) noexcept;
