#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>

constexpr DWORD MenuMagic = 0x31554e4d;
constexpr LONG MenuOpenGL = 1;
constexpr UINT MenuMaxSide = 640;
constexpr ULONGLONG MenuLifetimeMs = 2500;
constexpr wchar_t MenuMapPrefix[] = L"Local\\TrainerStudio.Menu.";

// Written by the owning Launcher Host, except status and lastDrawn. All
// cross-process counters have their natural alignment for interlocked access.
struct MenuHeader {
    DWORD magic;
    DWORD ownerPid;
    LONG64 window;
    LONG64 heartbeat;
    LONG visible;
    LONG sequence;
    DWORD width;
    DWORD height;
    LONG status;
    DWORD version; // 0 in legacy menu-only mappings, 2 with a script drawing section.
    LONG64 lastDrawn;
    LONG renderer; // 0 = automatic, 1 = OpenGL, 9/11/12 = Direct3D. Previously reserved.
    DWORD glacierLayout; // 1 only after the host hashes a qualified WOA executable.
};
static_assert(sizeof(MenuHeader) == 64 && offsetof(MenuHeader, heartbeat) == 16 &&
              offsetof(MenuHeader, sequence) == 28 && offsetof(MenuHeader, status) == 40 &&
              offsetof(MenuHeader, lastDrawn) == 48 && offsetof(MenuHeader, renderer) == 56 && offsetof(MenuHeader, glacierLayout) == 60);
constexpr size_t MenuMappingSize = sizeof(MenuHeader) + MenuMaxSide * MenuMaxSide * 4;

constexpr DWORD DrawingProtocolVersion = 2;
constexpr UINT DrawingMaxCommands = 512;
constexpr UINT DrawingMaxText = 256;
struct DrawingHeader {
    LONG sequence;
    UINT count;
    double width, height;
    LONG64 expires;
    LONG status;
    LONG runEpoch;
    LONG64 lastDrawn;
    DWORD padding[4];
};
enum class DrawingKind : UINT { Line = 1, Box, Circle, Text };
struct DrawingCommand {
    DrawingKind kind;
    UINT rgba; // 0xRRGGBBAA
    float x, y, x2, y2, width, height, radius, thickness, fontSize;
    UINT filled, textLength;
    WCHAR text[DrawingMaxText];
    DWORD padding[3];
};
static_assert(sizeof(DrawingHeader) == 64 && offsetof(DrawingHeader, expires) == 24 &&
              offsetof(DrawingHeader, status) == 32 && offsetof(DrawingHeader, lastDrawn) == 40);
static_assert(sizeof(DrawingCommand) == 576 && offsetof(DrawingCommand, text) == 52);
constexpr size_t DrawingMappingSize = MenuMappingSize + sizeof(DrawingHeader) + DrawingMaxCommands * sizeof(DrawingCommand);
