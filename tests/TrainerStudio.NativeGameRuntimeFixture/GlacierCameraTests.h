// Owned x64 callbacks reproduce the confirmed player visibility decision and
// the manager's virtual getter call. Both sides are driven through Maker's
// native SetProperty request; the game process is never opened.
bool FixtureCameraVisible(uintptr_t view) { return Read<unsigned char>(view + 0xE0) != 0; }
void TestCameraCheat()
{
    Scene scene(2); scene.AddPlayerCheats();
    const unsigned char playerDecision[]{
        0x8B,0xC1, 0x85,0xC0, 0x74,12,                   // test input; normal visibility when zero
        0x80,0x3A,0, 0x74,6, 0xC6,0x02,0, 0xFF,0x42,4, 0xC3, // existing negative state transition and lost event
        0x80,0x3A,0, 0x75,6, 0xC6,0x02,1, 0xFF,0x42,8, 0xC3  // positive visible state and entered event
    };
    const unsigned char managerQuery[]{0x48,0x83,0xEC,0x28, 0x48,0x8B,1, 0xFF,0x50,0x28, 0x48,0x83,0xC4,0x28, 0xC3};
    auto release = [](unsigned char* p) { if (p) VirtualFree(p, 0, MEM_RELEASE); };
    std::unique_ptr<unsigned char, decltype(release)> memory(
        static_cast<unsigned char*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)), release);
    Check(memory != nullptr, "allocate owned surveillance tests");
    auto code = memory.get();
    std::copy(std::begin(playerDecision), std::end(playerDecision), code);
    std::copy(std::begin(managerQuery), std::end(managerQuery), code + 64);
    DWORD old = 0;
    Check(VirtualProtect(code, 4096, PAGE_EXECUTE_READ, &old) != FALSE && FlushInstructionCache(GetCurrentProcess(), code, 4096),
        "publish aligned owned camera callback targets");
    cameraPlayerGate = {}; cameraPlayerGate.start = reinterpret_cast<uintptr_t>(code + 2);
    cameraPlayerGate.length = sizeof(playerDecision) - 2; cameraPlayerGate.opcode = 2;
    cameraPlayerGate.disabledOpcode = 0x74; cameraPlayerGate.enabledOpcode = 0x70;
    std::copy(code + 2, code + sizeof(playerDecision), cameraPlayerGate.original.begin());
    std::array<uintptr_t, 6> cameraTable{};
    std::array<unsigned char, 0xF0> view{};
    originalCameraGetter = &FixtureCameraVisible; cameraTable[5] = reinterpret_cast<uintptr_t>(originalCameraGetter);
    cameraGetterSlot = Address(cameraTable) + 0x28; cameraManagerCaller = reinterpret_cast<uintptr_t>(code + 64 + 10);
    Put(view, 0, Address(cameraTable));
    auto sight = reinterpret_cast<void(*)(uint32_t, void*)>(code);
    auto cached = reinterpret_cast<CameraVisibilityGetter>(code + 64);
    int recordings = 0;
    auto step = [&](uint32_t excluded)
    {
        uint32_t priorEntered = Read<uint32_t>(Address(view) + 0xE8);
        sight(excluded, view.data() + 0xE0);
        if (cached(Address(view)) && Read<uint32_t>(Address(view) + 0xE8) != priorEntered) ++recordings;
    };
    auto set = [](bool value) { return Invoke(PlayerCheat(CameraUndetectedProperty, Boolean(value))); };
    step(0); Check(recordings == 1 && cached(Address(view)), "a normal positive observation reaches the owned recording fixture");
    set(true);
    Check(!cached(Address(view)) && cameraChecks.load() == 1, "the camera manager cannot consume an old positive observation during activation");
    auto foreign = reinterpret_cast<CameraVisibilityGetter>(cameraTable[5]);
    Check(foreign(Address(view)), "untargeted getter callers keep their original return value");
    step(0); step(1); step(0);
    Check(view[0xE0] == 0 && Read<uint32_t>(Address(view) + 0xE4) == 1 && Read<uint32_t>(Address(view) + 0xE8) == 1 && recordings == 1,
        "new observations are suppressed, one ordinary lost-sight transition occurs and old recordings survive");
    set(true); Check(cameraChecks.load() == 4, "re-enabling does not reset existing query diagnostics");
    set(false); step(0);
    Check(cached(Address(view)) && recordings == 2 && cameraTable[5] == reinterpret_cast<uintptr_t>(originalCameraGetter),
        "Off restores normal recording and the original manager getter");
    step(1); Check(!cached(Address(view)), "normal exclusions still produce a miss after restoration");
    for (int interruptAt : {2, 3})
    {
        int count = 0;
        Reject([&] { ChangeCameraShield(true, [&] { if (++count == interruptAt) Fail("fixture interruption"); }); }, "fixture interruption");
        Check(!cameraPlayerGate.owned && !cameraSlotOwned && cameraTable[5] == reinterpret_cast<uintptr_t>(originalCameraGetter),
            "an interrupted activation restores every component it changed");
    }
    set(true); int count = 0;
    Reject([&] { ChangeCameraShield(false, [&] { if (++count == 3) Fail("fixture interruption"); }); }, "fixture interruption");
    Check(cameraPlayerGate.owned && cameraSlotOwned && !cached(Address(view)), "an interrupted removal preserves the previous full active state");
    Put(scene.context, 0x60, uint64_t{55321}); Frame(nullptr);
    Check(!cameraSlotOwned && !cameraPlayerGate.owned && !cameraQueryFilter.load(), "mission changes release the camera decision and getter");
    auto other = Snapshot(ResolveReference(Address(scene.objects[1]) + 8), true);
    Reject([&] { Invoke(ForSnapshot(PlayerCheat(CameraUndetectedProperty, Boolean(true)), other)); }, "current local");
    authorized = false; Reject([&] { set(true); }, "authorization expired"); authorized = true;
    FixtureEditNpcByte(cameraPlayerGate.start + cameraPlayerGate.opcode + 1, 11);
    Reject([&] { set(true); }, "Another component");
    Check(code[5] == 11 && !cameraSlotOwned, "a changed sight branch operand is preserved");
    FixtureEditNpcByte(cameraPlayerGate.start + cameraPlayerGate.opcode + 1, 12);
    set(true); cameraTable[5] = reinterpret_cast<uintptr_t>(&FixtureGetter);
    Put(scene.context, 0x60, uint64_t{55322}); Frame(nullptr);
    Check(!cameraQueryFilter.load() && !cameraPlayerGate.owned && cameraCleanupFailed && cameraTable[5] == reinterpret_cast<uintptr_t>(&FixtureGetter),
        "scene cleanup releases the owned decision and preserves an externally replaced getter");
    cameraPlayerGate = {}; originalCameraGetter = nullptr; cameraGetterSlot = cameraManagerCaller = cameraCheatScene = 0;
    cameraSlotOwned = cameraCleanupFailed = false; cameraQueryFilter.store(false); cameraChecks.store(0); cameraBindingError.clear();
}
