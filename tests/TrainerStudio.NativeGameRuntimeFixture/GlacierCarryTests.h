void TestUnrestrictedCarry()
{
    Scene scene(2);
    scene.AddPlayerCheats();
    auto release = [](unsigned char* memory) { if (memory) VirtualFree(memory, 0, MEM_RELEASE); };
    std::unique_ptr<unsigned char, decltype(release)> memory(
        static_cast<unsigned char*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)), release);
    Check(memory != nullptr, "allocate owned outfit classification sample");

    // These two executable predicate samples have the installed load, TEST and
    // near branch. Each evaluates a different restriction on the non-null path.
    constexpr unsigned char sample[] = {0x48,0x8B,0x4A,0x08, 0x48,0x85,0xC9, 0x0F,0x84,6,0,0,0,
        0x0F,0xB6,0x41,0, 0xC3,0x90, 0x33,0xC0,0xC3};
    for (size_t i = 0; i < carryPredicates.size(); ++i)
    {
        auto code = memory.get() + i * 32;
        std::copy(std::begin(sample), std::end(sample), code);
        code[16] = static_cast<unsigned char>(i);
        auto& gate = carryPredicates[i];
        gate = {}; gate.start = reinterpret_cast<uintptr_t>(code);
        gate.opcode = CarryOpcodeIndex; gate.length = CarryWindowSize;
        gate.disabledOpcode = CarryTestOpcode; gate.enabledOpcode = CarryCompareOpcode;
        std::copy_n(code, CarryWindowSize, gate.original.begin());
    }
    DWORD previous = 0;
    Check(VirtualProtect(memory.get(), 4096, PAGE_EXECUTE_READ, &previous) != FALSE, "prepare owned item policy fixture");
    Check(FlushInstructionCache(GetCurrentProcess(), memory.get(), 64) != FALSE, "publish fixture instructions");
    auto restricted = [](unsigned char first, unsigned char second)
    {
        unsigned char item[]{first, second};
        const void* itemRef[]{nullptr, item};
        using Predicate = int(*)(const void*, const void*);
        for (const auto& site : carryPredicates)
            if (reinterpret_cast<Predicate>(site.start)(nullptr, itemRef)) return true;
        return false;
    };
    auto change = [](bool enable) { return Invoke(PlayerCheat(UnrestrictedCarryProperty, Boolean(enable))); };

    Check(restricted(1,0) && restricted(0,1) && restricted(1,1) && !restricted(0,0), "both original outfit restrictions can classify an item");
    auto status = change(true);
    Check(Field(Field(Field(Field(status, "entity"), "properties"), UnrestrictedCarryProperty), "data").boolean,
        "carry switch is reported only after both predicates are installed");
    Check(!restricted(1,0) && !restricted(0,1) && !restricted(1,1), "the old and alternate item policy both take their unrestricted exit");
    change(true); change(false);
    Check(restricted(1,0) && restricted(0,1), "Off restores the original item policy decisions");

    int beforeSecond = 0;
    Reject([&] { ChangePerceptionGates(carryPredicates, true, [&] { if (++beforeSecond == 2) Fail("carry fixture cancellation"); }); }, "fixture cancellation");
    Check(!CarryEnabled() && restricted(1,0) && restricted(0,1), "an interrupted activation restores the first predicate");
    const uintptr_t displacement = carryPredicates[1].start + 9;
    FixtureEditNpcByte(displacement, 5);
    Reject([&] { change(true); }, "another component");
    Check(Read<unsigned char>(displacement) == 5 && !carryPredicates.front().owned, "a third-party branch displacement is preserved");
    FixtureEditNpcByte(displacement, 6);
    auto other = Snapshot(ResolveReference(Address(scene.objects[1]) + 8), true);
    Reject([&] { Invoke(ForSnapshot(PlayerCheat(UnrestrictedCarryProperty, Boolean(true)), other)); }, "local player");
    change(true);
    Put(scene.context, 0x60, uint64_t{34567}); Frame(nullptr);
    Check(restricted(1,0) && restricted(0,1) && !CarryEnabled(), "mission changes restore item legality");
    change(true);
    FixtureEditNpcByte(displacement, 5);
    Put(scene.context, 0x60, uint64_t{34568}); Frame(nullptr);
    Check(!carryPredicates[0].owned && carryPredicates[1].owned && Read<unsigned char>(displacement) == 5 && carryCleanupFailed,
        "mission cleanup releases independent sites while preserving and reporting a foreign edit");
    FixtureEditNpcByte(displacement, 6); change(false);
    Check(!carryCleanupFailed && restricted(0,1), "explicit Off completes recovery after the owner restores its code");
    MEMORY_BASIC_INFORMATION page{};
    VirtualQuery(memory.get(), &page, sizeof(page));
    Check(page.Protect == PAGE_EXECUTE_READ, "item policy code page protection restored");
    carryPredicates = {}; carryScene = 0; carryCleanupFailed = false;
}
