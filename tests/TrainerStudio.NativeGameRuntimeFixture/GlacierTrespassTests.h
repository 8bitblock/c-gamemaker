// Owned executable copy of the game's local-player zone accumulator, bracketed
// by a Windows x64 fixture call wrapper. ordinary/deep are classifier outputs.
struct FixtureTrespass
{
    std::array<unsigned char, 0x90> controller{};
    using Accumulate = void(*)(void*, unsigned, unsigned);
    using Clear = void(*)(void*);
    Accumulate accumulate = nullptr;
    Clear clear = nullptr;

    void Bind(unsigned char* page)
    {
        constexpr unsigned char prologue[] = {
            0x41,0x56, 0x48,0x81,0xEC,0x80,0,0,0, 0x4C,0x8B,0xF1, 0x8B,0xC2, 0x44,0x88,0x44,0x24,0x78 };
        constexpr unsigned char publication[] = { // unmodified 0x5AE923..0x5AE94C
            0x84,0xC0,0x74,0x26,0x41,0x80,0xBE,0x8A,0,0,0,0,0x41,0xC6,0x86,0x89,0,0,0,1,0x75,0x0B,
            0x80,0x7C,0x24,0x78,0,0x75,4,0x32,0xC0,0xEB,2,0xB0,1,0x41,0x88,0x86,0x8A,0,0,0 };
        constexpr unsigned char epilogue[] = {0x48,0x81,0xC4,0x80,0,0,0,0x41,0x5E,0xC3};
        constexpr unsigned char clearFlags[] = {
            0x41,0x56,0x4C,0x8B,0xF1,
            0x66,0x41,0xC7,0x86,0x89,0,0,0,0,0, // unmodified reset at 0x5AE6D4
            0x41,0x5E,0xC3 };
        std::copy(std::begin(prologue), std::end(prologue), page);
        auto code = page + sizeof(prologue);
        std::copy(std::begin(publication), std::end(publication), code);
        std::copy(std::begin(epilogue), std::end(epilogue), code + sizeof(publication));
        std::copy(std::begin(clearFlags), std::end(clearFlags), page + 128);
        auto& gate = npcGates.back();
        gate = {}; gate.start = reinterpret_cast<uintptr_t>(code); gate.opcode = 2; gate.length = sizeof(publication);
        gate.disabledOpcode = 0x74; gate.enabledOpcode = 0xEB;
        std::copy(std::begin(publication), std::end(publication), gate.original.begin());
        accumulate = reinterpret_cast<Accumulate>(page);
        clear = reinterpret_cast<Clear>(page + 128);
    }

    void ApplyQueued(std::initializer_list<int> levels)
    {
        Check(controller[0x88] != 0, "the game has a pending zone refresh");
        clear(controller.data());
        for (const auto level : levels) accumulate(controller.data(), level > 0, level == 2);
        --controller[0x88];
    }
    bool Is(int level) const { return controller[0x89] == (level > 0) && controller[0x8A] == (level == 2); }
};
