#include "D3D11Menu.h"
#include "ScriptDrawing.h"
#include <wrl/client.h>
#include <algorithm>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {
struct BitmapKey {
    UINT width{}, height{};
    LONG sequence{};
    std::uint64_t generation{};
    bool operator==(const BitmapKey& other) const noexcept {
        return width == other.width && height == other.height && sequence == other.sequence && generation == other.generation;
    }
};
ComPtr<ID3D11Texture2D> menuTexture;
ID3D11Device* textureDevice{}; // Kept alive by menuTexture.
DXGI_FORMAT textureFormat{};
BitmapKey textureKey{}, pixelKey{};
std::vector<std::uint8_t> converted;
bool pixelsAreRgba{};

BitmapKey Fit(const MenuFrame& frame, const D3D11_TEXTURE2D_DESC& target) noexcept {
    UINT w = (std::min)(frame.w, target.Width), h = (std::min)(frame.h, target.Height);
    // Width/height are bounded to 640. Round to the nearest whole pixel.
    if (w * frame.h <= h * frame.w) h = (std::max)(1u, (w * frame.h + frame.w / 2) / frame.w);
    else w = (std::max)(1u, (h * frame.w + frame.h / 2) / frame.h);
    return {w, h, frame.sequence, frame.generation};
}

void Downsample(const MenuFrame& frame, const BitmapKey& size, std::uint8_t* output) noexcept {
    // Average the source pixels in each box so narrow glyphs survive shrinking.
    for (UINT y = 0; y < size.height; ++y) {
        const UINT top = y * frame.h / size.height, bottom = (y + 1) * frame.h / size.height;
        for (UINT x = 0; x < size.width; ++x) {
            const UINT left = x * frame.w / size.width, right = (x + 1) * frame.w / size.width;
            UINT total[4]{};
            for (UINT sy = top; sy < bottom; ++sy) {
                const auto* source = frame.bgra + (sy * frame.w + left) * 4;
                for (UINT sx = left; sx < right; ++sx, source += 4)
                    for (UINT c = 0; c < 4; ++c) total[c] += source[c];
            }
            const UINT count = (bottom - top) * (right - left);
            for (UINT channel : total) *output++ = static_cast<std::uint8_t>((channel + count / 2) / count);
        }
    }
}

const std::uint8_t* Pixels(const MenuFrame& frame, const BitmapKey& key, bool rgba) noexcept {
    const bool fullSize = key.width == frame.w && key.height == frame.h;
    if (fullSize && !rgba) return frame.bgra;
    if (!(pixelKey == key) || rgba != pixelsAreRgba) {
        try { converted.resize(static_cast<size_t>(key.width) * key.height * 4); }
        catch (const std::bad_alloc&) { return nullptr; }
        if (fullSize) std::copy_n(frame.bgra, converted.size(), converted.data());
        else Downsample(frame, key, converted.data());
        if (rgba) for (size_t i = 0; i < converted.size(); i += 4) std::swap(converted[i], converted[i + 2]);
        pixelKey = key;
        pixelsAreRgba = rgba;
    }
    return converted.data();
}
}

void ResetD3D11Menu() noexcept {
    ResetScriptDrawing();
    menuTexture.Reset();
    textureDevice = nullptr;
    std::vector<std::uint8_t>().swap(converted);
    pixelKey = {};
}

int DrawD3D11Menu(IDXGISwapChain* chain, ID3D11Device* device, OverlayLayers& layers) {
    // Never retain the game's back buffer; ResizeBuffers requires zero outstanding references.
    ComPtr<ID3D11Texture2D> buffer;
    if (FAILED(chain->GetBuffer(0, IID_PPV_ARGS(&buffer)))) return 0;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    return PaintOverlayLayers(device, context.Get(), buffer.Get(), layers);
}

int PaintOverlayLayers(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, OverlayLayers& layers) noexcept {
    if (layers.script) layers.scriptResult = PaintScriptDrawing(device, context, buffer, layers);
    if (layers.menu) layers.menuResult = PaintMenuTexture(device, context, buffer, *layers.menu);
    return 11;
}

int PaintMenuTexture(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, const MenuFrame& frame) noexcept {
    D3D11_TEXTURE2D_DESC target{};
    buffer->GetDesc(&target);
    const bool rgba = target.Format == DXGI_FORMAT_R8G8B8A8_UNORM || target.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
    const bool bgra = target.Format == DXGI_FORMAT_B8G8R8A8_UNORM || target.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ||
                      target.Format == DXGI_FORMAT_B8G8R8X8_UNORM || target.Format == DXGI_FORMAT_B8G8R8X8_UNORM_SRGB;
    if ((!rgba && !bgra) || target.SampleDesc.Count != 1 || target.ArraySize != 1) return -1;
    const auto key = Fit(frame, target);
    const D3D11_BOX region{0, 0, 0, key.width, key.height, 1};
    if (device->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) {
        // With a single-threaded device the owner watchdog cannot safely release
        // a cached resource. Keep only CPU pixels and issue the upload on Present.
        const auto* pixels = Pixels(frame, key, rgba);
        if (!pixels) return -1;
        context->UpdateSubresource(buffer, 0, &region, pixels, key.width * 4, 0);
        return 11;
    }

    if (!menuTexture || textureDevice != device || textureFormat != target.Format || !(textureKey == key)) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = key.width;
        desc.Height = key.height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = target.Format;
        desc.Usage = D3D11_USAGE_DEFAULT;
        // No pipeline bindings are needed. This texture is strictly a copy source.
        D3D11_SUBRESOURCE_DATA data{Pixels(frame, key, rgba), key.width * 4, 0};
        if (!data.pSysMem) return -1;
        ComPtr<ID3D11Texture2D> next;
        if (FAILED(device->CreateTexture2D(&desc, &data, &next))) return -1;
        menuTexture = std::move(next);
        textureDevice = device;
        textureFormat = target.Format;
        textureKey = key;
    }
    context->CopySubresourceRegion(buffer, 0, 0, 0, 0, menuTexture.Get(), 0, &region);
    return 11;
}
