#include "ScriptDrawing.h"
#include "DrawingRaster.h"
#include <d3d11_1.h>
#include <wrl/client.h>
#include <cmath>
#include "DrawingVertexMain.h"
#include "DrawingPixelMain.h"
#include "DrawingPixelSRGB.h"

using Microsoft::WRL::ComPtr;

namespace {
bool InRange(double value, double minimum, double maximum) noexcept {
    return std::isfinite(value) && value >= minimum && value <= maximum;
}

struct Pipeline {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3DDeviceContextState> state;
    ComPtr<ID3D11VertexShader> vertex;
    ComPtr<ID3D11PixelShader> pixel, pixelSRGB;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11BlendState> blend;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11ShaderResourceView> image;
    std::uint64_t generation{};
    LONG sequence{};
    UINT width{}, height{};

    bool Initialize(ID3D11Device* owner) {
        ComPtr<ID3D11Device1> extended;
        if (FAILED(owner->QueryInterface(IID_PPV_ARGS(&extended)))) return false;
        const auto level = owner->GetFeatureLevel();
        const UINT flags = (owner->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED)
            ? D3D11_1_CREATE_DEVICE_CONTEXT_STATE_SINGLETHREADED : 0;
        if (level < D3D_FEATURE_LEVEL_10_0 ||
            FAILED(extended->CreateDeviceContextState(flags, &level, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device), nullptr, &state)) ||
            FAILED(owner->CreateVertexShader(DrawingVertexMain, sizeof(DrawingVertexMain), nullptr, &vertex)) ||
            FAILED(owner->CreatePixelShader(DrawingPixelMain, sizeof(DrawingPixelMain), nullptr, &pixel)) ||
            FAILED(owner->CreatePixelShader(DrawingPixelSRGB, sizeof(DrawingPixelSRGB), nullptr, &pixelSRGB))) return false;
        D3D11_SAMPLER_DESC sd{};
        sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
        if (FAILED(owner->CreateSamplerState(&sd, &sampler))) return false;
        D3D11_BLEND_DESC bd{};
        auto& rt = bd.RenderTarget[0];
        rt.BlendEnable = TRUE;
        rt.SrcBlend = rt.SrcBlendAlpha = D3D11_BLEND_ONE;
        rt.DestBlend = rt.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
        rt.BlendOp = rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
        rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        if (FAILED(owner->CreateBlendState(&bd, &blend))) return false;
        device = owner;
        return true;
    }

    bool Upload(ID3D11DeviceContext* context, const DrawingRaster& source) {
        if (image && sequence == source.sequence && generation == source.generation &&
            width == source.width && height == source.height) return true;
        if (texture && width == source.width && height == source.height) {
            context->UpdateSubresource(texture.Get(), 0, nullptr, source.pixels.data(), source.width * 4, 0);
        } else {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = source.width; desc.Height = source.height;
            desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            D3D11_SUBRESOURCE_DATA data{source.pixels.data(), desc.Width * 4, 0};
            ComPtr<ID3D11Texture2D> next;
            ComPtr<ID3D11ShaderResourceView> nextImage;
            if (FAILED(device->CreateTexture2D(&desc, &data, &next)) ||
                FAILED(device->CreateShaderResourceView(next.Get(), nullptr, &nextImage))) return false;
            texture = std::move(next); image = std::move(nextImage);
        }
        sequence = source.sequence; generation = source.generation; width = source.width; height = source.height;
        return true;
    }
};
Pipeline sharedPipeline;
}

bool ValidDrawingCommand(const DrawingCommand& c) noexcept {
    if (c.kind < DrawingKind::Line || c.kind > DrawingKind::Text || c.textLength > DrawingMaxText || c.filled > 1 ||
        !InRange(c.thickness, .25, 64) || !InRange(c.fontSize, 6, 128)) return false;
    return InRange(c.x, -1e6, 1e6) && InRange(c.y, -1e6, 1e6) && InRange(c.x2, -1e6, 1e6) &&
        InRange(c.y2, -1e6, 1e6) && InRange(c.width, 0, 1e6) && InRange(c.height, 0, 1e6) && InRange(c.radius, 0, 1e6);
}

int PaintScriptDrawing(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* buffer, OverlayLayers& layers) noexcept {
    D3D11_TEXTURE2D_DESC desc{};
    buffer->GetDesc(&desc);
    const bool srgb = desc.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB || desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ||
        desc.Format == DXGI_FORMAT_B8G8R8X8_UNORM_SRGB;
    if ((!srgb && desc.Format != DXGI_FORMAT_R8G8B8A8_UNORM && desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM &&
        desc.Format != DXGI_FORMAT_B8G8R8X8_UNORM) || desc.ArraySize != 1 || desc.SampleDesc.Count != 1) return -1;
    const auto& frame = *layers.script;
    auto raster = LatestDrawingRaster(frame, desc.Width, desc.Height);
    if (!raster) return 0;
    if (raster->failed) return -1;
    // The watchdog can release cached objects from a different thread. Devices created
    // SINGLETHREADED must create and release every GPU object on the presentation thread.
    Pipeline local;
    auto& gpu = (device->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) ? local : sharedPipeline;
    if (gpu.device.Get() != device) {
        Pipeline replacement;
        if (!replacement.Initialize(device)) return -1;
        gpu = std::move(replacement);
    }
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11DeviceContext1> ctx;
    if (!gpu.Upload(context, *raster) || FAILED(device->CreateRenderTargetView(buffer, nullptr, &target)) ||
        FAILED(context->QueryInterface(IID_PPV_ARGS(&ctx)))) return -1;
    const LONG64 now = static_cast<LONG64>(GetTickCount64());
    if (now >= raster->expires || InterlockedCompareExchange64(&frame.source->expires, 0, 0) <= now ||
        (frame.runEpoch ? InterlockedCompareExchange(&frame.source->runEpoch, 0, 0) != frame.runEpoch :
        InterlockedCompareExchange(&frame.source->sequence, 0, 0) != frame.sequence)) return 0;

    // Swap out the entire game pipeline, including predication, UAVs and all shader stages.
    // Unbind the game buffer from our state before restoring the caller so ResizeBuffers can proceed.
    ComPtr<ID3DDeviceContextState> previous;
    ctx->SwapDeviceContextState(gpu.state.Get(), &previous);
    const D3D11_VIEWPORT vp{0, 0, static_cast<float>(desc.Width), static_cast<float>(desc.Height), 0, 1};
    ctx->RSSetViewports(1, &vp);
    ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ctx->VSSetShader(gpu.vertex.Get(), nullptr, 0);
    ctx->PSSetShader(srgb ? gpu.pixelSRGB.Get() : gpu.pixel.Get(), nullptr, 0);
    ctx->PSSetShaderResources(0, 1, gpu.image.GetAddressOf());
    ctx->PSSetSamplers(0, 1, gpu.sampler.GetAddressOf());
    ctx->OMSetRenderTargets(1, target.GetAddressOf(), nullptr);
    ctx->OMSetBlendState(gpu.blend.Get(), nullptr, UINT_MAX);
    ctx->Draw(3, 0);
    ctx->OMSetRenderTargets(0, nullptr, nullptr);
    ID3D11ShaderResourceView* noImage = nullptr;
    ctx->PSSetShaderResources(0, 1, &noImage);
    ctx->SwapDeviceContextState(previous.Get(), nullptr);
    layers.paintedSequence = raster->sequence;
    layers.paintedExpires = raster->expires;
    return 11;
}

void ResetScriptDrawing() noexcept {
    ResetDrawingRaster();
    sharedPipeline = {};
}
