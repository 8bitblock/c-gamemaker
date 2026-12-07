#pragma once
#include "MenuFrame.h"
#include <memory>
#include <vector>

struct DrawingRaster {
    std::uint64_t generation{};
    LONG sequence{}, epoch{};
    UINT width{}, height{};
    LONG64 expires{};
    bool failed{};
    std::vector<BYTE> pixels;
};

std::shared_ptr<const DrawingRaster> LatestDrawingRaster(const DrawingFrameView& frame, UINT targetWidth, UINT targetHeight) noexcept;
void ResetDrawingRaster() noexcept;
