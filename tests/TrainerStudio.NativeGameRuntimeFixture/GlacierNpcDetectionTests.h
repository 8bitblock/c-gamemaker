// Executable, owned x64 sensor samples. Each reads the actual modifier dword
// at knowledge+E4, tests bit 27, and returns whether this sample detects its target.
#include "GlacierTrespassTests.h"
constexpr unsigned char fixtureSensorBytes[] = {
    0x8B,0x81,0xE4,0,0,0, 0xC1,0xE8,0x1B, 0xA8,1, 0x75,6, 0xB8,1,0,0,0,0xC3, 0x33,0xC0,0xC3 };
void FixtureEditNpcByte(uintptr_t at, unsigned char byte)
{
    DWORD protection = 0, ignored = 0;
    Check(VirtualProtect(reinterpret_cast<void*>(at), 1, PAGE_EXECUTE_READWRITE, &protection) != FALSE, "prepare owned sensor byte");
    *reinterpret_cast<volatile unsigned char*>(at) = byte;
    Check(FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(at), 1) != FALSE, "flush fixture instruction");
    Check(VirtualProtect(reinterpret_cast<void*>(at), 1, protection, &ignored) != FALSE, "restore owned sensor page");
}
void TestNpcCheats()
{
    Scene scene; scene.AddPlayerCheats();
    std::vector<unsigned char> manager(0x10740, 0); uintptr_t table = 0;
    npcManagerVtable = Address(table); npcManager = reinterpret_cast<uintptr_t>(manager.data());
    std::memcpy(manager.data(), &npcManagerVtable, sizeof(npcManagerVtable));
    FixtureTrespass area;
    uintptr_t controller = Address(area.controller);
    std::memcpy(manager.data() + 0x10738, &controller, sizeof(controller));
    auto release = [](unsigned char* p) { if (p) VirtualFree(p, 0, MEM_RELEASE); };
    std::unique_ptr<unsigned char, decltype(release)> sensorMemory(
        static_cast<unsigned char*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)), release);
    Check(sensorMemory != nullptr, "owned sensor sample allocation");
    for (size_t i = 0; i < 3; ++i)
    {
        // A private executable page supplies ordinary aligned CFG call targets.
        // Real initialization instead binds the three authenticated game-image RVAs.
        auto code = sensorMemory.get() + i * 32;
        std::copy(std::begin(fixtureSensorBytes), std::end(fixtureSensorBytes), code);
        auto& gate = npcGates[i]; gate = {}; gate.start = reinterpret_cast<uintptr_t>(code);
        gate.opcode = 11; gate.length = sizeof(fixtureSensorBytes);
        std::copy(std::begin(fixtureSensorBytes), std::end(fixtureSensorBytes), gate.original.begin());
    }
    area.Bind(sensorMemory.get() + 128);
    DWORD original = 0;
    Check(VirtualProtect(sensorMemory.get(), 4096, PAGE_EXECUTE_READ, &original) != FALSE, "publish fixture sensor code");
    Check(FlushInstructionCache(GetCurrentProcess(), sensorMemory.get(), 4096) != FALSE, "publish fixture instructions");
    auto change = [](const char* name, bool enabled)
    {
        auto request = Request("SetProperty"); request.members.emplace_back("property", String(name));
        request.members.emplace_back("value", Boolean(enabled)); return Invoke(request);
    };
    auto detect = [](uint32_t modifier)
    {
        std::array<unsigned char, 0x100> knowledge{}; Put(knowledge, 0xE4, modifier);
        size_t count = 0;
        for (size_t i = 0; i < 3; ++i) { using Perceives = int(*)(void*); count += reinterpret_cast<Perceives>(npcGates[i].start)(knowledge.data()) != 0; }
        return count;
    };
    auto pageProtection = [&]
    {
        MEMORY_BASIC_INFORMATION memory{}; VirtualQuery(sensorMemory.get(), &memory, sizeof(memory)); return memory.Protect;
    };
    DWORD initialProtection = pageProtection();
    uintptr_t managerAddress = npcManager; npcManager = 0;
    auto withoutManager = Invoke(Request());
    const auto& readable = Field(Field(withoutManager, "entity"), "properties");
    Check(readable.Find("fixtureValue") && readable.Find(NoDetectionProperty) && !readable.Find(FreezeNpcAiProperty),
        "an unavailable optional NPC manager leaves ordinary player and detection properties readable");
    npcManager = managerAddress;
    Check(detect(0) == 3 && detect(0x08000000) == 0, "normal NPCs detect and naturally blind NPCs suppress fixture queries");
    area.controller[0x88] = 1;
    area.ApplyQueued({0, 1}); Check(area.Is(1), "the original branch publishes ordinary trespass");
    area.accumulate(area.controller.data(), 1, 1);
    Check(area.Is(2), "an overlapping hostile area raises ordinary and deep trespass");
    change(NoDetectionProperty, true);
    Check(detect(0) == 0 && detect(0x08000000) == 0, "all three real branch decisions suppress positive NPC queries");
    area.ApplyQueued({2, 1, 0});
    Check(area.Is(0), "enabling inside a hostile area clears both flags on the queued traversal");
    auto areaStatus = Invoke(Request());
    const auto& areaProperties = Field(Field(areaStatus, "entity"), "properties");
    Check(Field(Field(areaProperties, NoDetectionProperty), "data").boolean &&
        Field(Field(areaProperties, NpcPerceptionGatesProperty), "data").text == "4",
        "No Detection is active only with all three sensors and the local-player zone branch");
    area.controller[0x88] = 255;
    change(NoDetectionProperty, true); change(NoDetectionProperty, false);
    Check(area.controller[0x88] == 255, "an already queued area traversal is preserved without overflow");
    area.ApplyQueued({0, 2, 1}); Check(area.Is(2), "disabling inside an overlapping hostile area restores both game classifications");
    area.ApplyQueued({1}); Check(area.Is(1), "leaving a hostile area restores ordinary trespass after disabling");
    area.ApplyQueued({0}); Check(area.Is(0), "an authorized area stays authorized");
    area.controller[0x88] = 0;
    Check(detect(0) == 3 && detect(0x08000000) == 0, "off restores original, actor-dependent perception");
    Check(pageProtection() == initialProtection, "normal toggles restore executable page protection");

    int checksBeforeGate = 0;
    Reject([&] { ChangeNpcPerception(true, [&] { if (++checksBeforeGate == 2) Fail("fixture interruption"); }); }, "fixture interruption");
    Check(detect(0) == 3 && pageProtection() == initialProtection, "partial installation rolls back owned opcode and page protection");
    change(NoDetectionProperty, true); checksBeforeGate = 0;
    Reject([&] { ChangeNpcPerception(false, [&] { if (++checksBeforeGate == 3) Fail("fixture interruption"); }); }, "fixture interruption");
    Check(detect(0) == 0 && pageProtection() == initialProtection, "partial removal restores every previously enabled gate");
    change(NoDetectionProperty, false);
    area.ApplyQueued({0});

    uintptr_t foreign = npcGates[1].start + npcGates[1].opcode + 1;
    FixtureEditNpcByte(foreign, 5);
    Reject([&] { change(NoDetectionProperty, true); }, "another component");
    Check(Read<unsigned char>(foreign) == 5 && !npcGates[0].owned && !npcGates[2].owned, "changed jump displacement is preserved, with no partial install");
    FixtureEditNpcByte(foreign, 6);
    uintptr_t areaDisplacement = npcGates.back().start + npcGates.back().opcode + 1;
    FixtureEditNpcByte(areaDisplacement, 0x25);
    Reject([&] { change(NoDetectionProperty, true); }, "another component");
    Check(detect(0) == 3 && area.controller[0x88] == 0 && Read<unsigned char>(areaDisplacement) == 0x25,
        "an externally changed area branch prevents all four changes and leaves the refresh queue alone");
    FixtureEditNpcByte(areaDisplacement, 0x26);
    area.controller[0x8A] = 2;
    Reject([&] { change(NoDetectionProperty, true); }, "invalid trespassing state");
    Check(detect(0) == 3 && !npcGates.back().owned && area.controller[0x88] == 0,
        "failed refresh validation rolls back the area and sensor instructions together");
    area.controller[0x8A] = 0;

    // Every active NPC receives the game's own ignore modifiers in its knowledge dword.
    uintptr_t actorTable = 0, knowledgeTable = 0, actorType = 0;
    npcActorTable = Address(actorTable); npcKnowledgeTable = Address(knowledgeTable);
    struct FixtureNpc { std::array<unsigned char, 0x1200> actor{}; std::array<unsigned char, 0x100> knowledge{}; };
    std::vector<FixtureNpc> npcs(4);
    std::vector<std::array<uintptr_t, 2>> actorList;
    for (size_t i = 0; i < npcs.size(); ++i)
    {
        auto& npc = npcs[i];
        Put(npc.actor, 0, Address(actorTable)); Put(npc.actor, 8, Address(actorType));
        Put(npc.actor, 0x2E8, i == 3 ? Address(actorType) : Address(knowledgeTable)); // 3: a different interface
        npc.actor[0x1178] = i == 2 ? 0 : 2; // 2: not eligible for modifiers
        Put(npc.actor, 0x508, Address(npc.knowledge));
        actorList.push_back({Address(npc.actor) + 8, Address(npc.actor)});
    }
    auto mask = [&](size_t i) { return Read<uint32_t>(Address(npcs[i].knowledge) + 0xE4); };
    auto setMask = [&](size_t i, uint32_t value) { Put(npcs[i].knowledge, 0xE4, value); };
    setMask(1, 0x02000800); // a scripted NPC that never spectates and ignores distractions
    const uint32_t count = static_cast<uint32_t>(actorList.size());
    std::memcpy(manager.data() + 0x3EA8, &count, sizeof(count));
    std::memcpy(manager.data() + 0x1F68, actorList.data(), actorList.size() * sizeof(actorList[0]));
    change(NoDetectionProperty, true);
    Check(mask(0) == NpcIgnoreBits && mask(1) == (0x02000800u | NpcIgnoreBits) && mask(2) == 0 && mask(3) == 0,
        "eligible NPCs carry the game's ignore modifiers alongside their scripted ones");
    const auto maskSnapshot = Invoke(Request());
    const auto& maskStatus = Field(Field(maskSnapshot, "entity"), "properties");
    Check(Field(Field(maskStatus, NoDetectionProperty), "data").boolean && Field(Field(maskStatus, NpcIgnoreMaskProperty), "data").text == "2",
        "No Detection reports the NPCs carrying ignore modifiers");
    setMask(0, 0x41); // the engine recombined this NPC with its own accident and low-noise modifiers
    npcs[1].knowledge[0xE6] |= 1; // another component set m_bWantsPrivacy (0x10000)
    for (int i = 0; i < 8; ++i) Frame(nullptr);
    Check(mask(0) == (0x41u | NpcIgnoreBits) && mask(1) == (0x02010800u | NpcIgnoreBits), "the frame pass reapplies masks after a recombination");
    change(NoDetectionProperty, false);
    Check(mask(0) == 0x41 && mask(1) == 0x02010800 && mask(2) == 0 && mask(3) == 0,
        "Off removes only trainer-added bits and keeps the game's own modifiers");
    const auto clearedSnapshot = Invoke(Request());
    const auto& clearedStatus = Field(Field(clearedSnapshot, "entity"), "properties");
    Check(!Field(Field(clearedStatus, NoDetectionProperty), "data").boolean && Field(Field(clearedStatus, NpcIgnoreMaskProperty), "data").text == "0",
        "No Detection Off reports no masked NPCs");
    change(NoDetectionProperty, true);
    Check(mask(0) == (0x41u | NpcIgnoreBits), "reenabling applies the masks again");
    change(NoDetectionProperty, false);
    Check(mask(0) == 0x41, "a second cycle restores the same game state");
    const uint32_t none = 0;
    std::memcpy(manager.data() + 0x3EA8, &none, sizeof(none));

    change(NoDetectionProperty, true); change(FreezeNpcAiProperty, true);
    Check(NpcManagerFlag(0xED08) && !NpcManagerFlag(0xED09), "NPC freeze request is distinct from the next game-frame application");
    manager[0xED09] = 1;
    Check(NpcManagerFlag(0xED09), "applied NPC AI state follows the engine's acknowledgment field");
    Reject([&] { change(FreezeNpcAiAppliedProperty, false); }, "read-only");
    Put(scene.context, 0x60, uint64_t{34567}); Frame(nullptr);
    Check(detect(0) == 3 && !NpcManagerFlag(0xED08), "mission change restores owned NPC perception and AI behavior");
    area.ApplyQueued({2}); Check(area.Is(2), "mission change also restores the local player's hostile-area branch");
    manager[0xED08] = 1; change(FreezeNpcAiProperty, true);
    Reject([&] { change(FreezeNpcAiProperty, false); }, "already frozen");
    Check(NpcManagerFlag(0xED08) && !ownsNpcFreeze, "pre-existing freeze state is never claimed");
    npcManager = npcManagerVtable = 0; npcGates = {}; detectionScene = frozenNpcScene = 0;
    npcActorTable = npcKnowledgeTable = 0; npcMaskTracks.clear(); npcMasksOwned = false; npcMaskedActors = 0;
}
