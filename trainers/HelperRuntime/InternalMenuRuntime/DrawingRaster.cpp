#include "DrawingRaster.h"
#include <d2d1.h>
#include <dwrite.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <condition_variable>
#include <mutex>

using Microsoft::WRL::ComPtr;

namespace {
struct RasterSize {
    UINT width, height;
};
RasterSize SizeFor(UINT width, UINT height) noexcept {
    // Keep uploads bounded for 4K, ultrawide and supersampling back buffers.
    const double scale = (std::min)({1.0, 4096.0 / (std::max)(width, height),
        std::sqrt(4194304.0 / (static_cast<double>(width) * height))});
    return {(std::max)(1u, static_cast<UINT>(width * scale)), (std::max)(1u, static_cast<UINT>(height * scale))};
}

struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};

struct Canvas {
    ComPtr<IWICImagingFactory> imaging;
    ComPtr<ID2D1Factory> graphics;
    ComPtr<IDWriteFactory> type;
    ComPtr<IWICBitmap> bitmap;
    ComPtr<ID2D1RenderTarget> target;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<IDWriteTextFormat> format;
    float fontSize{};
    RasterSize allocated{};

    bool Prepare(RasterSize size) {
        if (!imaging && FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&imaging)))) return false;
        if (!graphics && FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, graphics.GetAddressOf()))) return false;
        if (!type && FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(type.GetAddressOf())))) return false;
        if (brush && allocated.width == size.width && allocated.height == size.height) return true;
        brush.Reset(); target.Reset(); bitmap.Reset();
        if (FAILED(imaging->CreateBitmap(size.width, size.height, GUID_WICPixelFormat32bppPBGRA, WICBitmapCacheOnLoad, &bitmap))) return false;
        auto properties = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96);
        if (FAILED(graphics->CreateWicBitmapRenderTarget(bitmap.Get(), properties, &target)) ||
            FAILED(target->CreateSolidColorBrush(D2D1::ColorF(0u), &brush))) return false;
        allocated = size;
        return true;
    }

    bool Rasterize(const DrawingFrameView& frame, RasterSize size, std::vector<BYTE>& pixels);
};

bool Canvas::Rasterize(const DrawingFrameView& frame, RasterSize size, std::vector<BYTE>& pixels) {
    if (!Prepare(size)) return false;
    const float sx = static_cast<float>(size.width / frame.width);
    const float sy = static_cast<float>(size.height / frame.height);
    target->SetTransform(D2D1::Matrix3x2F::Scale(sx, sy));
    target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    target->BeginDraw();
    target->Clear(D2D1::ColorF(0.f, 0.f, 0.f, 0.f));
    bool complete = true;
    for (UINT i = 0; i < frame.count; ++i) {
        const auto& c = frame.commands[i];
        brush->SetColor(D2D1::ColorF(c.rgba >> 8, (c.rgba & 255) / 255.f));
        switch (c.kind) {
        case DrawingKind::Line:
            target->DrawLine(D2D1::Point2F(c.x, c.y), D2D1::Point2F(c.x2, c.y2), brush.Get(), c.thickness);
            break;
        case DrawingKind::Box: {
            const auto rect = D2D1::RectF(c.x, c.y, c.x + c.width, c.y + c.height);
            if (c.filled) target->FillRectangle(rect, brush.Get());
            else target->DrawRectangle(rect, brush.Get(), c.thickness);
            break;
        }
        case DrawingKind::Circle: {
            const auto shape = D2D1::Ellipse(D2D1::Point2F(c.x, c.y), c.radius, c.radius);
            if (c.filled) target->FillEllipse(shape, brush.Get());
            else target->DrawEllipse(shape, brush.Get(), c.thickness);
            break;
        }
        case DrawingKind::Text:
            if (!c.textLength) break;
            if (!format || fontSize != c.fontSize) {
                format.Reset();
                if (FAILED(type->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL,
                        DWRITE_FONT_STRETCH_NORMAL, c.fontSize, L"", &format)) ||
                    FAILED(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP))) { complete = false; break; }
                fontSize = c.fontSize;
            }
            target->DrawText(c.text, c.textLength, format.Get(), D2D1::RectF(c.x, c.y, c.x + 65536, c.y + 65536), brush.Get());
            break;
        }
        if (!complete) break;
    }
    if (FAILED(target->EndDraw()) || !complete) { brush.Reset(); return false; }
    const UINT pitch = size.width * 4, bytes = pitch * size.height;
    pixels.resize(bytes);
    return SUCCEEDED(bitmap->CopyPixels(nullptr, pitch, bytes, pixels.data()));
}

struct Request {
    DrawingFrameView frame;
    RasterSize size;
    std::vector<DrawingCommand> commands;
    Request(const DrawingFrameView& source, RasterSize dimensions)
        : frame(source), size(dimensions), commands(source.commands, source.commands + source.count) {
        frame.commands = commands.data();
        frame.source = nullptr; // A detached mapping can disappear while this request is being rasterized.
    }
};

std::mutex gate;
std::condition_variable wake;
bool running{};
std::shared_ptr<const Request> newest, pending;
std::shared_ptr<DrawingRaster> ready;

bool SameRun(const DrawingFrameView& a, const DrawingFrameView& b) noexcept {
    return a.generation == b.generation && (a.runEpoch ? a.runEpoch == b.runEpoch : a.sequence == b.sequence);
}

DWORD WINAPI RasterWorker(void*) noexcept {
    Apartment apartment;
    Canvas canvas;
    std::shared_ptr<DrawingRaster> spare;
    try {
        for (;;) {
            std::shared_ptr<const Request> work;
            {
                std::unique_lock lock(gate);
                wake.wait_for(lock, std::chrono::seconds(2), [] { return pending || !newest; });
                if (!pending) { running = false; return 0; }
                work = std::move(pending);
            }
            const auto& frame = work->frame;
            if (static_cast<LONG64>(GetTickCount64()) >= frame.expires) continue;
            if (!spare || spare.use_count() != 1) spare = std::make_shared<DrawingRaster>();
            spare->generation = frame.generation; spare->sequence = frame.sequence; spare->epoch = frame.runEpoch;
            spare->width = work->size.width; spare->height = work->size.height; spare->expires = frame.expires;
            spare->failed = FAILED(apartment.result) || !canvas.Rasterize(frame, work->size, spare->pixels);
            std::lock_guard lock(gate);
            if (newest && SameRun(newest->frame, frame) && newest->size.width == work->size.width &&
                newest->size.height == work->size.height && static_cast<LONG64>(GetTickCount64()) < frame.expires) {
                ready.swap(spare); // Recycle the previous pixel buffer only after its last GPU upload finishes.
            }
        }
    } catch (...) {
        std::lock_guard lock(gate);
        running = false; pending.reset(); newest.reset();
        return 0;
    }
}
}

std::shared_ptr<const DrawingRaster> LatestDrawingRaster(const DrawingFrameView& frame, UINT targetWidth, UINT targetHeight) noexcept {
    const auto size = SizeFor(targetWidth, targetHeight);
    try {
        std::lock_guard lock(gate);
        if (!newest || !SameRun(newest->frame, frame) || newest->frame.sequence != frame.sequence ||
            newest->size.width != size.width || newest->size.height != size.height) {
            newest = std::make_shared<Request>(frame, size);
            pending = newest; // At most one waiting frame; new script output supersedes older unpublished work.
        }
        if (!running) {
            HANDLE thread = CreateThread(nullptr, 0, RasterWorker, nullptr, 0, nullptr);
            if (!thread) return {};
            CloseHandle(thread);
            running = true;
        }
        if (pending) wake.notify_one();
        const auto now = static_cast<LONG64>(GetTickCount64());
        if (ready && ready->expires > now && ready->generation == frame.generation && ready->width == size.width &&
            ready->height == size.height && (ready->sequence == frame.sequence ||
                (frame.runEpoch && ready->epoch == frame.runEpoch && !ready->failed))) return ready;
    } catch (const std::bad_alloc&) { /* Drop this frame under memory pressure. */ }
    return {};
}

void ResetDrawingRaster() noexcept {
    std::lock_guard lock(gate);
    newest.reset(); pending.reset(); ready.reset();
    wake.notify_one();
}

