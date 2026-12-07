#include "OpenGLMenu.h"
#include "DrawingRaster.h"
#include <GL/gl.h>
#include <algorithm>
#include <vector>

namespace {
HGLRC overlay{}, gameContext{};
HWND drawWindow{};
HDC drawDC{};
int pixelFormat{};
bool bgra = true;
std::vector<BYTE> rgba;

// Do all GL work in a private compatibility context on the game's drawable.
// Its default framebuffer is the same window, while all GL state (including
// errors, FBOs, shaders and pixel unpack buffers) stays separate from the game.
class RestoreContext {
    HDC dc;
    HGLRC context;
public:
    RestoreContext(HDC priorDC, HGLRC priorContext) noexcept : dc(priorDC), context(priorContext) {}
    bool Restore() noexcept {
        if (!context) return true;
        glFinish(); // Complete writes from our context before the game swaps.
        if (!wglMakeCurrent(dc, context)) return false;
        context = nullptr;
        return true;
    }
    ~RestoreContext() { Restore(); }
};

bool HasSeparateReadDC(HDC draw) noexcept {
    using ReadDC = HDC(WINAPI*)();
    for (const char* name : {"wglGetCurrentReadDCARB", "wglGetCurrentReadDCEXT"}) {
        auto proc = wglGetProcAddress(name);
        const auto address = reinterpret_cast<UINT_PTR>(proc);
        if (address > 3 && address != static_cast<UINT_PTR>(-1)) {
            HDC read = reinterpret_cast<ReadDC>(reinterpret_cast<void*>(proc))();
            return read && read != draw;
        }
    }
    return false;
}

bool Blit(const BYTE* pixels, UINT width, UINT height, float scaleX, float scaleY) {
    constexpr GLenum blueFirst = 0x80e1; // GL_BGRA, core since OpenGL 1.2.
    glRasterPos2i(0, 0);
    glPixelZoom(scaleX, -scaleY);
    if (bgra) {
        glDrawPixels(width, height, blueFirst, GL_UNSIGNED_BYTE, pixels);
        const auto error = glGetError(); // Only our private context's error state.
        if (!error) return true;
        if (error != GL_INVALID_ENUM) return false;
        bgra = false;
    }
    // Microsoft software OpenGL 1.1 can expose only the original RGBA format.
    const size_t size = static_cast<size_t>(width) * height * 4;
    rgba.resize(size);
    for (size_t i = 0; i < size; i += 4) {
        rgba[i] = pixels[i + 2]; rgba[i + 1] = pixels[i + 1]; rgba[i + 2] = pixels[i]; rgba[i + 3] = pixels[i + 3];
    }
    glDrawPixels(width, height, GL_RGBA, GL_UNSIGNED_BYTE, rgba.data());
    return glGetError() == GL_NO_ERROR;
}
}

bool SupportedOpenGLFormat(HDC dc, int index, bool doubleBuffered) noexcept {
    PIXELFORMATDESCRIPTOR format{};
    return index > 0 && DescribePixelFormat(dc, index, sizeof(format), &format) &&
        (format.dwFlags & (doubleBuffered ? PFD_DRAW_TO_WINDOW : PFD_DRAW_TO_BITMAP)) &&
        (format.dwFlags & PFD_SUPPORT_OPENGL) && bool(format.dwFlags & PFD_DOUBLEBUFFER) == doubleBuffered &&
        !(format.dwFlags & PFD_STEREO) && format.iPixelType == PFD_TYPE_RGBA && format.iLayerType == PFD_MAIN_PLANE &&
        format.cRedBits == 8 && format.cGreenBits == 8 && format.cBlueBits == 8;
}

void ResetOpenGLMenu() noexcept {
    if (overlay) wglDeleteContext(overlay);
    overlay = gameContext = nullptr;
    drawWindow = nullptr;
    drawDC = nullptr;
    pixelFormat = 0;
    bgra = true;
    std::vector<BYTE>().swap(rgba);
}

int DrawOpenGLMenu(HDC dc, UINT width, UINT height, bool doubleBuffered, OverlayLayers& layers) {
    HGLRC game = wglGetCurrentContext();
    HDC priorDC = wglGetCurrentDC();
    if (!game || !dc || !priorDC || !width || !height || HasSeparateReadDC(priorDC)) return -1;
    const HWND window = WindowFromDC(dc);
    const int format = GetPixelFormat(dc);
    if (!format || (dc != priorDC && (!window || WindowFromDC(priorDC) != window || GetPixelFormat(priorDC) != format))) return -1;
    std::shared_ptr<const DrawingRaster> raster;
    if (layers.script) raster = LatestDrawingRaster(*layers.script, width, height);
    if (raster && raster->failed) { layers.scriptResult = -1; raster.reset(); }
    if (!raster && !layers.menu) return MenuOpenGL;

    if (game != gameContext || dc != drawDC || window != drawWindow || format != pixelFormat || !overlay) {
        ResetOpenGLMenu();
        if (!SupportedOpenGLFormat(dc, format, doubleBuffered)) return -1;
        overlay = wglCreateContext(dc);
        if (!overlay) return -1;
        gameContext = game; drawDC = dc; drawWindow = window; pixelFormat = format;
    }
    glFinish(); // Complete the game's frame before another context writes over it.
    if (!wglMakeCurrent(dc, overlay)) {
        // WGL can release the caller's current context on a failed switch.
        wglMakeCurrent(priorDC, game);
        ResetOpenGLMenu();
        return -1;
    }
    RestoreContext restore(priorDC, game);
    glDrawBuffer(doubleBuffered ? GL_BACK : GL_FRONT);
    glViewport(0, 0, width, height);
    glMatrixMode(GL_PROJECTION);
    glLoadIdentity();
    glOrtho(0, width, height, 0, -1, 1);
    glMatrixMode(GL_MODELVIEW);
    glLoadIdentity();
    if (raster) {
        const auto& frame = *layers.script;
        const auto now = static_cast<LONG64>(GetTickCount64());
        if (now < raster->expires && InterlockedCompareExchange64(&frame.source->expires, 0, 0) > now &&
                (frame.runEpoch ? InterlockedCompareExchange(&frame.source->runEpoch, 0, 0) == frame.runEpoch :
                InterlockedCompareExchange(&frame.source->sequence, 0, 0) == frame.sequence)) {
            glEnable(GL_BLEND);
            glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
            layers.scriptResult = Blit(raster->pixels.data(), raster->width, raster->height,
                static_cast<float>(width) / raster->width, static_cast<float>(height) / raster->height) ? MenuOpenGL : -1;
            layers.paintedSequence = raster->sequence;
            layers.paintedExpires = raster->expires;
        }
    }
    if (layers.menu) {
        const auto& menu = *layers.menu;
        glDisable(GL_BLEND);
        const float scale = (std::min)({1.f, static_cast<float>(width) / menu.w, static_cast<float>(height) / menu.h});
        layers.menuResult = Blit(menu.bgra, menu.w, menu.h, scale, scale) ? MenuOpenGL : -1;
    }
    return restore.Restore() ? MenuOpenGL : -1;
}
