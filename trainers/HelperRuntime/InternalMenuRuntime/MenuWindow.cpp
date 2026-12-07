#include "MenuPresent.h"

bool IsForegroundDrawingWindow(HWND window) noexcept {
    DWORD windowPid{}, foregroundPid{};
    const HWND foreground = GetForegroundWindow();
    return window && foreground && GetWindowThreadProcessId(window, &windowPid) && windowPid == GetCurrentProcessId() &&
        !IsIconic(window) && IsWindowVisible(window) && GetWindowThreadProcessId(foreground, &foregroundPid) &&
        foregroundPid == windowPid && (foreground == window || GetAncestor(foreground, GA_ROOTOWNER) == window);
}
