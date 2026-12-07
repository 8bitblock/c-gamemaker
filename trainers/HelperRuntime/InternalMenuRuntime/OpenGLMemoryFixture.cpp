#include "OpenGLMenu.h"
#include "DrawingRaster.h"
#include <GL/gl.h>
#include <array>
#include <stdexcept>
#include <cstdio>
#include <cstring>

namespace {
void Require(bool result, const char* message) { if (!result) throw std::runtime_error(message); }
constexpr int side = 64;
struct BitmapSurface {
    HDC dc = CreateCompatibleDC(nullptr);
    HBITMAP bitmap{};
    HGDIOBJ previous{};
    HGLRC game{};
    void Initialize() {
        BITMAPINFO info{};
        info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = info.bmiHeader.biHeight = side;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        void* pixels{};
        Require(dc != nullptr, "Could not create a memory DC.");
        bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
        Require(bitmap && pixels, "Could not create a bitmap framebuffer.");
        previous = SelectObject(dc, bitmap);
        PIXELFORMATDESCRIPTOR request{};
        request.nSize = sizeof(request); request.nVersion = 1;
        request.dwFlags = PFD_DRAW_TO_BITMAP | PFD_SUPPORT_OPENGL | PFD_SUPPORT_GDI;
        request.iPixelType = PFD_TYPE_RGBA; request.cColorBits = 32;
        const int format = ChoosePixelFormat(dc, &request);
        Require(format > 0 && SetPixelFormat(dc, format, &request), "No WGL bitmap pixel format.");
        game = wglCreateContext(dc);
        Require(game && wglMakeCurrent(dc, game), "Could not make bitmap WGL context current.");
    }
    ~BitmapSurface() {
        ResetOpenGLMenu(); ResetDrawingRaster();
        wglMakeCurrent(nullptr, nullptr);
        if (game) wglDeleteContext(game);
        if (previous) SelectObject(dc, previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
    }
};
std::array<BYTE, 4> Pixel(int x, int top) {
    std::array<BYTE, 4> pixel{};
    glReadPixels(x, side - 1 - top, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel.data());
    return pixel;
}
}

void TestOpenGLMemory() {
    const auto gl = LoadLibraryExW(L"opengl32.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    Require(gl != nullptr, "System WGL is unavailable.");
    BitmapSurface surface;
    surface.Initialize();
    const int bitmapFormat = GetPixelFormat(surface.dc);
    Require(SupportedOpenGLFormat(surface.dc, bitmapFormat, false) && !SupportedOpenGLFormat(surface.dc, bitmapFormat, true),
        "The test bitmap was incorrectly accepted as a double-buffered game window.");
    // A single-buffer memory DC lets us exercise both presentation entry points
    // and compare their original results without creating a game or test window.
    using Swap = BOOL(WINAPI*)(HDC);
    const auto gdiSwap = reinterpret_cast<Swap>(reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"gdi32.dll"), "SwapBuffers")));
    const auto glSwap = reinterpret_cast<Swap>(reinterpret_cast<void*>(GetProcAddress(gl, "wglSwapBuffers")));
    Require(gdiSwap && glSwap, "WGL swap entry points unavailable.");
    using Prologue = std::array<BYTE, 5>;
    auto prologue = [](Swap entry) { Prologue bytes{}; std::memcpy(bytes.data(), reinterpret_cast<void*>(entry), bytes.size()); return bytes; };
    const auto gdiBytes = prologue(gdiSwap), glBytes = prologue(glSwap);
    const BOOL gdiResult = gdiSwap(surface.dc), glResult = glSwap(surface.dc);
    for (int attach = 0; attach < 2; ++attach) {
        Require(EnableOpenGLSwapHooks() && (prologue(gdiSwap) != gdiBytes || prologue(glSwap) != glBytes), "WGL swap hooks were not installed.");
        Require(gdiSwap(surface.dc) == gdiResult && glSwap(surface.dc) == glResult, "A hooked WGL swap changed the original result.");
        DeactivateOpenGLMenuHooks();
        Require(gdiBytes == prologue(gdiSwap) && glBytes == prologue(glSwap), "WGL swap hooks were not restored on detach.");
    }
    glDrawBuffer(GL_FRONT);
    glReadBuffer(GL_FRONT);
    glClearColor(0, 0, 1, 1);
    glClear(GL_COLOR_BUFFER_BIT);
    glViewport(4, 6, 12, 16);
    glScissor(10, 10, 1, 1);
    glEnable(GL_SCISSOR_TEST);
    glEnable(0xdead); // A pending game error must survive rendering.

    const DWORD colors[]{0xffdd1144u, 0xffabcdefu, 0xff00ff88u, 0xffcc6600u};
    const MenuFrame menu{2, 2, 2, 1, reinterpret_cast<const BYTE*>(colors)};
    OverlayLayers layers{&menu};
    Require(DrawOpenGLMenu(surface.dc, side, side, false, layers) == MenuOpenGL && layers.menuResult == MenuOpenGL,
        "Menu bitmap was not drawn.");
    GLint viewport[4]{};
    glGetIntegerv(GL_VIEWPORT, viewport);
    Require(wglGetCurrentContext() == surface.game && wglGetCurrentDC() == surface.dc && glIsEnabled(GL_SCISSOR_TEST) &&
        viewport[0] == 4 && viewport[1] == 6 && viewport[2] == 12 && viewport[3] == 16 && glGetError() == GL_INVALID_ENUM,
        "OpenGL game context or error state changed.");
    const auto top = Pixel(0, 0), corner = Pixel(1, 1), outside = Pixel(2, 2);
    Require(top[0] == 0xdd && top[1] == 0x11 && top[2] == 0x44 && corner[0] == 0xcc && corner[1] == 0x66 && corner[2] == 0,
        "Menu colors or top-down bitmap coordinates are incorrect.");
    Require(outside[0] == 0 && outside[1] == 0 && outside[2] == 255, "A pixel outside the menu changed.");

    DrawingHeader header{};
    header.sequence = 2; header.runEpoch = 1; header.expires = GetTickCount64() + 1900;
    DrawingCommand box{};
    box.kind = DrawingKind::Box; box.width = box.height = 50; box.rgba = 0x00ff0080; box.filled = 1; box.thickness = 1;
    DrawingFrameView frame{100, 100, 1, 2, 1, &box, header.expires, &header, 1};
    layers.script = &frame;
    do {
        Require(DrawOpenGLMenu(surface.dc, side, side, false, layers) == MenuOpenGL, "Script drawing failed.");
        if (layers.scriptResult == MenuOpenGL) break;
        Sleep(2);
    } while (static_cast<LONG64>(GetTickCount64()) < header.expires);
    const auto blended = Pixel(8, 8), covered = Pixel(0, 0), clear = Pixel(55, 55);
    Require(layers.scriptResult == MenuOpenGL && layers.paintedSequence == frame.sequence &&
        blended[0] == 0 && blended[1] == 128 && blended[2] >= 126 && blended[2] <= 128,
        "Premultiplied script pixels did not blend over the game framebuffer.");
    Require(covered == top && clear[0] == 0 && clear[1] == 0 && clear[2] == 255, "Menu layering or transparent script pixels changed.");
    header.expires = 0;
    layers = {}; layers.script = &frame;
    DrawOpenGLMenu(surface.dc, side, side, false, layers);
    Require(layers.scriptResult == 0 && Pixel(8, 8) == blended, "An expired script frame drew again.");
    std::puts("PASS OpenGL swap hooks and restoration, memory bitmap, colors, untouched game pixels, context and error preservation, alpha blending, layer order and expiry");
}
