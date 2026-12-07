# Internal drawing runtime

Maker, Launcher and exported players share the same in-game menu and script drawing surface. Select **Auto detect**, **DirectX 9 / 9Ex**, **DirectX 11**, **DirectX 12**, or **OpenGL (WGL)** in the drawing settings. The script's `Draw` calls do not change when selecting another renderer.

The native hook runs in Windows x64 games. Automatic drawing uses the desktop overlay while a supported game presentation is unavailable. In-game-only mode reports the unsupported or waiting condition. A successful menu or drawing receipt requires an actual painted frame followed by a successful presentation. The desktop overlay works with a windowed or borderless game; it cannot supply an exclusive fullscreen surface.

## Backend coverage

- Direct3D 9 and 9Ex: device `Present`, `PresentEx`, and swap-chain `Present`; attach after device creation, software/hardware vertex processing, multithreaded devices, script alpha and text, layer ordering, and device reset. GPU objects are released on the presentation thread so `Reset` and `ResetEx` do not wait on retained default-pool resources. State blocks plus explicit target/depth restoration preserve the game's pipeline and viewport.
- Direct3D 11: DXGI `Present` and full-frame `Present1`, hardware and WARP probe tables, resize, script alpha and text, and single-threaded devices.
- Direct3D 12: exact command-queue registration from swap-chain creation or `ResizeBuffers1`, with the existing qualified Glacier/Streamline queue recovery. A preexisting generic DX12 chain can remain on desktop fallback until its exact queue is observed.
- OpenGL: WGL/GDI main-plane swaps with a private rendering context and preserved game state.

Direct3D 9 pure devices, unsupported color formats, protected surfaces, partial presentations, and nonblocking (`DONOTWAIT`) presentations use the waiting/error or desktop fallback path. Skipping nonblocking presents prevents repeated alpha blending when a busy device asks the game to retry the same back buffer. Direct3D 10, Vulkan, and 32-bit in-process rendering are not native backends in this build. No graphics wrapper's private device table is retained or modified.

## Build and validation

Run `./Build.ps1 -TestBackground` from this folder to build with MSVC and run owned hidden-device GPU readback tests. No installed game is used and no fixture window takes foreground focus. `-TestOpenGLMemory` validates WGL compositing and context restoration; `-TestGlacierMemory` validates the existing Glacier/Streamline queue path. Default output is `.cache/internal-menu-runtime` at the repository root, and packaging copies `TrainerStudio.InternalMenu.dll` into the player.

The Direct3D 9 implementation follows Microsoft's [state-block contract](https://learn.microsoft.com/en-us/windows/win32/direct3d9/saving-all-device-states-with-a-stateblock) and [swap-chain presentation contract](https://learn.microsoft.com/en-us/windows/win32/api/d3d9/nf-d3d9-idirect3dswapchain9-present).

## Additions and fixes — 16 November 2026

- Added Direct3D 9/9Ex drawing and menus, renderer selection, reset handling and presentation receipts.
- Expanded late-attachment DXGI probing to both hardware and WARP tables.
- Added GPU readback and host validation for state restoration, unsupported targets, frame expiry, renderer selection and detach.
- Kept nonblocking Direct3D 9 presentations on desktop fallback so retries cannot accumulate translucent drawing pixels.
