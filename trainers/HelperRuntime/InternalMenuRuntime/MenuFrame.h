#pragma once
#include <windows.h>
#include <cstdint>
#include "MenuProtocol.h"

// Tight, opaque BGRA pixels, captured after the shared frame's sequence stabilized.
struct MenuFrame {
    UINT w;
    UINT h;
    LONG sequence;
    std::uint64_t generation;
    const std::uint8_t* bgra;
};

struct DrawingFrameView {
    double width, height;
    UINT count;
    LONG sequence;
    std::uint64_t generation;
    const DrawingCommand* commands;
    LONG64 expires;
    DrawingHeader* source;
    LONG runEpoch;
};

struct OverlayLayers {
    const MenuFrame* menu{};
    const DrawingFrameView* script{};
    int menuResult{}, scriptResult{};
    LONG paintedSequence{};
    LONG64 paintedExpires{};
};
