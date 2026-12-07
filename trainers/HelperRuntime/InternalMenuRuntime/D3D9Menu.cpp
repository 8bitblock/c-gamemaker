#include "D3D9Menu.h"
#include "DrawingRaster.h"
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cstring>
#include <utility>

using Microsoft::WRL::ComPtr;

namespace {
// D3D9 devices need not be multithreaded. Every GPU object is created and
// released on the presentation thread; neither Reset nor the watchdog needs
// to release a retained back buffer or default-pool texture.
class RestoreState {
    IDirect3DDevice9* device;
    ComPtr<IDirect3DStateBlock9> state;
    std::array<ComPtr<IDirect3DSurface9>, 4> targets;
    ComPtr<IDirect3DSurface9> depth;
    UINT count{};
    bool captured{}, scene{};
public:
    explicit RestoreState(IDirect3DDevice9* owner) : device(owner) {}
    bool Capture() {
        D3DCAPS9 caps{};
        if (FAILED(device->GetDeviceCaps(&caps))) return false;
        count = (std::min)(caps.NumSimultaneousRTs, static_cast<DWORD>(targets.size()));
        if (!count || FAILED(device->CreateStateBlock(D3DSBT_ALL, &state)) || FAILED(state->Capture())) return false;
        for (UINT i = 0; i < count; ++i) {
            const auto result = device->GetRenderTarget(i, &targets[i]);
            if (FAILED(result) && result != D3DERR_NOTFOUND) return false;
        }
        const auto result = device->GetDepthStencilSurface(&depth);
        if (FAILED(result) && result != D3DERR_NOTFOUND) return false;
        captured = true;
        return true;
    }
    bool Begin(IDirect3DSurface9* buffer, UINT width, UINT height) {
        if (FAILED(device->BeginScene())) return false;
        scene = true;
        for (UINT i = 1; i < count; ++i) if (FAILED(device->SetRenderTarget(i, nullptr))) return false;
        if (FAILED(device->SetDepthStencilSurface(nullptr)) || FAILED(device->SetRenderTarget(0, buffer))) return false;
        const D3DVIEWPORT9 viewport{0, 0, width, height, 0, 1};
        return SUCCEEDED(device->SetViewport(&viewport));
    }
    ~RestoreState() {
        if (!captured) return;
        // State blocks do not include render targets or the depth surface.
        // Restore those first: SetRenderTarget also changes the viewport.
        for (UINT i = 0; i < count; ++i) device->SetRenderTarget(i, targets[i].Get());
        device->SetDepthStencilSurface(depth.Get());
        state->Apply();
        if (scene) device->EndScene();
    }
};

bool Paint(IDirect3DDevice9* device, const BYTE* pixels, UINT width, UINT height,
    float targetWidth, float targetHeight, bool blend) {
    ComPtr<IDirect3DTexture9> texture;
    if (FAILED(device->CreateTexture(width, height, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8,
            D3DPOOL_DEFAULT, &texture, nullptr))) return false;
    D3DLOCKED_RECT locked{};
    if (FAILED(texture->LockRect(0, &locked, nullptr, D3DLOCK_DISCARD))) return false;
    for (UINT y = 0; y < height; ++y)
        std::memcpy(static_cast<BYTE*>(locked.pBits) + static_cast<size_t>(y) * locked.Pitch,
            pixels + static_cast<size_t>(y) * width * 4, static_cast<size_t>(width) * 4);
    if (FAILED(texture->UnlockRect(0))) return false;
    struct Vertex { float x, y, z, rhw, u, v; };
    // D3D9 addresses pixel centers at integer coordinates.
    const Vertex vertices[] = {{-.5f,-.5f,0,1,0,0}, {targetWidth-.5f,-.5f,0,1,1,0},
        {-.5f,targetHeight-.5f,0,1,0,1}, {targetWidth-.5f,targetHeight-.5f,0,1,1,1}};
    if (FAILED(device->SetTexture(0, texture.Get())) ||
        FAILED(device->SetRenderState(D3DRS_ALPHABLENDENABLE, blend)) ||
        FAILED(device->DrawPrimitiveUP(D3DPT_TRIANGLESTRIP, 2, vertices, sizeof(Vertex)))) return false;
    return true;
}

bool Configure(IDirect3DDevice9* device) {
    if (FAILED(device->SetVertexShader(nullptr)) || FAILED(device->SetPixelShader(nullptr)) ||
        FAILED(device->SetFVF(D3DFVF_XYZRHW | D3DFVF_TEX1))) return false;
    const std::pair<D3DRENDERSTATETYPE, DWORD> states[] = {
        {D3DRS_ZENABLE, FALSE}, {D3DRS_ZWRITEENABLE, FALSE}, {D3DRS_STENCILENABLE, FALSE},
        {D3DRS_ALPHATESTENABLE, FALSE}, {D3DRS_CULLMODE, D3DCULL_NONE}, {D3DRS_FILLMODE, D3DFILL_SOLID},
        {D3DRS_FOGENABLE, FALSE}, {D3DRS_LIGHTING, FALSE}, {D3DRS_SCISSORTESTENABLE, FALSE},
        {D3DRS_CLIPPLANEENABLE, 0}, {D3DRS_SRGBWRITEENABLE, FALSE}, {D3DRS_SEPARATEALPHABLENDENABLE, FALSE},
        {D3DRS_SRCBLEND, D3DBLEND_ONE}, {D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA}, {D3DRS_BLENDOP, D3DBLENDOP_ADD},
        {D3DRS_COLORWRITEENABLE, 15}, {D3DRS_MULTISAMPLEMASK, 0xffffffff}, {D3DRS_WRAP0, 0}
    };
    for (const auto& state : states) if (FAILED(device->SetRenderState(state.first, state.second))) return false;
    for (const auto type : {D3DTSS_COLOROP, D3DTSS_ALPHAOP})
        if (FAILED(device->SetTextureStageState(0, type, D3DTOP_SELECTARG1))) return false;
    for (const auto type : {D3DTSS_COLORARG1, D3DTSS_ALPHAARG1})
        if (FAILED(device->SetTextureStageState(0, type, D3DTA_TEXTURE))) return false;
    if (FAILED(device->SetTextureStageState(0, D3DTSS_TEXCOORDINDEX, 0)) ||
        FAILED(device->SetTextureStageState(0, D3DTSS_TEXTURETRANSFORMFLAGS, D3DTTFF_DISABLE)) ||
        FAILED(device->SetTextureStageState(1, D3DTSS_COLOROP, D3DTOP_DISABLE))) return false;
    const std::pair<D3DSAMPLERSTATETYPE, DWORD> samplers[] = {
        {D3DSAMP_MINFILTER, D3DTEXF_LINEAR}, {D3DSAMP_MAGFILTER, D3DTEXF_LINEAR}, {D3DSAMP_MIPFILTER, D3DTEXF_NONE},
        {D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP}, {D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP}, {D3DSAMP_SRGBTEXTURE, FALSE}
    };
    for (const auto& state : samplers) if (FAILED(device->SetSamplerState(0, state.first, state.second))) return false;
    return SUCCEEDED(device->SetStreamSourceFreq(0, 1));
}
}

int DrawD3D9Menu(IDirect3DDevice9* device, IDirect3DSurface9* buffer, OverlayLayers& layers) {
    D3DSURFACE_DESC desc{};
    D3DDEVICE_CREATION_PARAMETERS creation{};
    if (!device || !buffer || FAILED(device->GetCreationParameters(&creation)) ||
        (creation.BehaviorFlags & D3DCREATE_PUREDEVICE) || FAILED(buffer->GetDesc(&desc)) ||
        (desc.Format != D3DFMT_A8R8G8B8 && desc.Format != D3DFMT_X8R8G8B8) || !desc.Width || !desc.Height) return -1;
    std::shared_ptr<const DrawingRaster> raster;
    if (layers.script) raster = LatestDrawingRaster(*layers.script, desc.Width, desc.Height);
    if (raster && raster->failed) { layers.scriptResult = -1; raster.reset(); }
    if (!raster && !layers.menu) return 9;
    RestoreState restore(device);
    if (!restore.Capture() || !restore.Begin(buffer, desc.Width, desc.Height) || !Configure(device)) return -1;
    if (raster) {
        const auto& frame = *layers.script;
        const auto now = static_cast<LONG64>(GetTickCount64());
        if (now < raster->expires && InterlockedCompareExchange64(&frame.source->expires, 0, 0) > now &&
            (frame.runEpoch ? InterlockedCompareExchange(&frame.source->runEpoch, 0, 0) == frame.runEpoch :
                InterlockedCompareExchange(&frame.source->sequence, 0, 0) == frame.sequence)) {
            layers.scriptResult = Paint(device, raster->pixels.data(), raster->width, raster->height,
                static_cast<float>(desc.Width), static_cast<float>(desc.Height), true) ? 9 : -1;
            layers.paintedSequence = raster->sequence;
            layers.paintedExpires = raster->expires;
        }
    }
    if (layers.menu) {
        const auto& menu = *layers.menu;
        const float scale = (std::min)({1.f, static_cast<float>(desc.Width) / menu.w, static_cast<float>(desc.Height) / menu.h});
        layers.menuResult = Paint(device, menu.bgra, menu.w, menu.h, menu.w * scale, menu.h * scale, false) ? 9 : -1;
    }
    return 9;
}
