// Included inside Glacier.cpp's private namespace. All operations run on the game frame.
// Three branches enter the ZAIModifierActor.m_bDeafAndBlind path. A fourth
// selects the authorized-disguise path for the local player's area classification.
constexpr char NoDetectionProperty[] = "trainer.NoDetection";
constexpr char FreezeNpcAiProperty[] = "trainer.FreezeNpcAi";
constexpr char FreezeNpcAiAppliedProperty[] = "trainer.FreezeNpcAiApplied";
constexpr char NpcPerceptionGatesProperty[] = "trainer.NpcPerceptionGates";
constexpr char NpcCleanupStatusProperty[] = "trainer.NpcCleanupStatus";
constexpr unsigned char NpcConditionalJump = 0x75;
constexpr unsigned char NpcUnconditionalJump = 0xEB;

struct NpcPerceptionGate
{
    uintptr_t start = 0;
    size_t opcode = 0, length = 0;
    std::array<unsigned char, 80> original{};
    unsigned char disabledOpcode = NpcConditionalJump, enabledOpcode = NpcUnconditionalJump;
    bool owned = false;
    DWORD protectionToRestore = 0;
};
std::array<NpcPerceptionGate, 4> npcGates{};
uintptr_t npcManager = 0, npcManagerVtable = 0;
uint64_t detectionScene = 0, frozenNpcScene = 0;
bool ownsNpcFreeze = false;
bool detectionCleanupFailed = false, freezeCleanupFailed = false;

void BindPerceptionGate(NpcPerceptionGate& gate, uintptr_t start, size_t opcode, size_t length,
    unsigned char disabledOpcode = NpcConditionalJump, unsigned char enabledOpcode = NpcUnconditionalJump)
{
    if (!start || length > gate.original.size() || opcode + 1 >= length || disabledOpcode == enabledOpcode) Fail("Invalid internal game instruction gate.");
    RequireCode(start); RequireCode(start + length - 1);
    gate = {}; gate.start = start; gate.opcode = opcode; gate.length = length;
    gate.disabledOpcode = disabledOpcode; gate.enabledOpcode = enabledOpcode;
    ReadMemory(start, gate.original.data(), length);
    if (gate.original[opcode] != disabledOpcode) Fail("The qualified game instruction is already modified.");
}
bool NpcGateMatches(const NpcPerceptionGate& gate, bool enabled)
{
    if (!gate.start || !gate.length) return false;
    std::array<unsigned char, 80> actual{};
    ReadMemory(gate.start, actual.data(), gate.length);
    if (actual[gate.opcode] != (enabled ? gate.enabledOpcode : gate.disabledOpcode)) return false;
    actual[gate.opcode] = gate.disabledOpcode;
    return std::equal(actual.begin(), actual.begin() + gate.length, gate.original.begin());
}
void RestoreNpcProtection(NpcPerceptionGate& gate)
{
    if (!gate.protectionToRestore) return;
    DWORD ignored = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(gate.start + gate.opcode), 1, gate.protectionToRestore, &ignored))
        Fail("The game code page could not be returned to its original protection.");
    gate.protectionToRestore = 0;
}
void ChangeNpcGate(NpcPerceptionGate& gate, bool enable)
{
    RestoreNpcProtection(gate);
    if (!NpcGateMatches(gate, gate.owned)) Fail("Another component changed a qualified game instruction. Its code was preserved.");
    if (gate.owned == enable) return;
    uintptr_t address = gate.start + gate.opcode;
    DWORD previous = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(address), 1, PAGE_EXECUTE_READWRITE, &previous))
        Fail("The qualified game instruction could not be prepared.");
    gate.protectionToRestore = previous;
    try
    {
        if (!NpcGateMatches(gate, gate.owned)) Fail("The qualified game instruction changed before dispatch.");
        unsigned char before = gate.owned ? gate.enabledOpcode : gate.disabledOpcode;
        unsigned char after = enable ? gate.enabledOpcode : gate.disabledOpcode;
        unsigned char observed = 0;
        if (!ComparePlayerHiding(address, before, after, &observed) || observed != before)
            Fail("The qualified game instruction changed during dispatch.");
        gate.owned = enable; // Record ownership before any following operation that could fail.
        if (!FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(address), 1))
            Fail("The game instruction cache could not be synchronized.");
        RestoreNpcProtection(gate);
        if (!NpcGateMatches(gate, enable)) Fail("The qualified game instruction did not verify after dispatch.");
    }
    catch (...)
    {
        RestoreNpcProtection(gate);
        throw;
    }
}
template<size_t N> void ChangePerceptionGates(std::array<NpcPerceptionGate, N>& gates, bool enable,
    const std::function<void()>& check, const std::function<void()>& afterChange = {})
{
    std::array<bool, N> before{};
    for (size_t i = 0; i < gates.size(); ++i)
    {
        auto& gate = gates[i]; before[i] = gate.owned;
        if ((enable || gate.owned) && !NpcGateMatches(gate, gate.owned))
            Fail("A qualified game instruction belongs to another component. No instruction was changed.");
    }
    try
    {
        for (auto& gate : gates)
        {
            check();
            if (enable || gate.owned) ChangeNpcGate(gate, enable);
        }
        check();
        if (afterChange) afterChange();
    }
    catch (...)
    {
        bool restored = true;
        for (size_t i = gates.size(); i-- > 0;)
        {
            auto& gate = gates[i];
            try
            {
                RestoreNpcProtection(gate);
                if (gate.owned != before[i]) ChangeNpcGate(gate, before[i]);
            }
            catch (...) { restored = false; }
        }
        if (!restored) Fail("Game instruction recovery was incomplete. Conflicting code was preserved. Restart HITMAN to reset the trainer.");
        throw;
    }
}
#include "GlacierTrespass.h"

// No detection also applies the game's own NPC ignore modifiers. 0x597610 maps the
// ZAIModifierActor bools to bits and 0x437040 combines them per actor into knowledge+0xE4,
// where every engine consumer reads them. The three gates above cover only the
// deaf-and-blind tests that look for 47. These bits also cover gunshots, bodies, accidents
// and weapons, as for a scripted NPC that is deaf and blind and ignores them.
constexpr char NpcIgnoreMaskProperty[] = "trainer.NpcIgnoreMasks";
constexpr uint32_t NpcIgnoreBits =
    0x08000000u | // m_bDeafAndBlind
    0x04000000u | // m_bDisableDeadBodySensor
    0x01000000u | // m_bIgnoreDeadBodies
    0x00004000u | // m_bIgnoreLockdown
    0x00002000u | // m_bIgnoreWeapons
    0x00001000u | // m_bIgnoreTrespassing
    0x00000040u | // m_bIgnoreAccidents
    0x0000001Eu;  // m_bIgnoreSillyHitman (includes m_bIgnoreAnnoyingHitman's 0x4)
constexpr int64_t NpcKnowledgeMaskOffset = 0xE4;
struct NpcMaskTrack { uintptr_t knowledge = 0; uint32_t written = 0, added = 0; };
std::unordered_map<uintptr_t, NpcMaskTrack> npcMaskTracks; // keyed by ZActor
uintptr_t npcActorTable = 0, npcKnowledgeTable = 0;
bool npcMasksOwned = false;
uint32_t npcMaskFrames = 0;
size_t npcMaskedActors = 0;

std::vector<std::array<uintptr_t, 2>> NpcActorRefs()
{
    if (!npcManager || Read<uintptr_t>(npcManager) != npcManagerVtable) Fail("The active NPC list is unavailable.");
    uint32_t count = Read<uint32_t>(Offset(npcManager, 0x3EA8));
    if (count > 500) Fail("The active NPC list has an invalid count.");
    std::vector<std::array<uintptr_t, 2>> actors(count);
    if (count) ReadMemory(Offset(npcManager, 0x1F68), actors.data(), count * sizeof(actors[0]));
    return actors;
}
// Direct reads keep the per-frame pass cheap. A fault or mismatch skips only that actor.
bool ReadNpcKnowledgeMask(uintptr_t reference, uintptr_t actor, uintptr_t* knowledge, uint32_t* mask) noexcept
{
    __try
    {
        for (int depth = 0; reference && depth < 4; ++depth)
        {
            const auto encoded = *reinterpret_cast<const volatile int64_t*>(reference);
            if (!(encoded & 1)) break;
            reference += encoded >> 1;
        }
        // Mirror the modifier combine: a ZActor with its knowledge interface and flag +0x1178 bit 1.
        if (!reference || !actor || reference != actor + 8 || (*reinterpret_cast<const volatile uint32_t*>(reference + 12) & 8u) ||
            *reinterpret_cast<const volatile uintptr_t*>(actor) != npcActorTable ||
            *reinterpret_cast<const volatile uintptr_t*>(actor + 0x2E8) != npcKnowledgeTable ||
            !(*reinterpret_cast<const volatile uint8_t*>(actor + 0x1178) & 2)) return false;
        const auto value = *reinterpret_cast<const volatile uintptr_t*>(actor + 0x508); // knowledge getter: [+0x2E8 + 0x220]
        if (value < 0x10000) return false;
        *mask = *reinterpret_cast<const volatile uint32_t*>(value + NpcKnowledgeMaskOffset);
        *knowledge = value;
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool ReadNpcMaskValue(uintptr_t knowledge, uint32_t* mask) noexcept
{
    __try { *mask = *reinterpret_cast<const volatile uint32_t*>(knowledge + NpcKnowledgeMaskOffset); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CompareNpcMask(uintptr_t knowledge, uint32_t expected, uint32_t desired, uint32_t* observed) noexcept
{
    __try
    {
        *observed = static_cast<uint32_t>(_InterlockedCompareExchange(reinterpret_cast<volatile long*>(knowledge + NpcKnowledgeMaskOffset),
            static_cast<long>(desired), static_cast<long>(expected)));
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
// The engine's recombination replaces the whole dword. If a trainer bit disappeared,
// every bit that is now present belongs to the game's own modifiers.
void ObserveNpcMask(NpcMaskTrack& track, uint32_t current)
{
    if (current != track.written && (current & track.added) != track.added) track.added = 0;
}
size_t ApplyNpcIgnoreMasks()
{
    if (!npcActorTable || !npcKnowledgeTable) return 0;
    size_t masked = 0;
    for (const auto& ref : NpcActorRefs())
    {
        uintptr_t knowledge = 0; uint32_t current = 0;
        if (!ReadNpcKnowledgeMask(ref[0], ref[1], &knowledge, &current)) continue;
        auto& track = npcMaskTracks[ref[1]];
        if (track.knowledge != knowledge) track = {knowledge, current, 0};
        ObserveNpcMask(track, current);
        if (const uint32_t missing = NpcIgnoreBits & ~current)
        {
            uint32_t observed = 0;
            if (!CompareNpcMask(knowledge, current, current | missing, &observed)) continue;
            if (observed != current) { track.written = observed; ObserveNpcMask(track, observed); continue; } // retried next pass
            track.added |= missing; current |= missing;
        }
        track.written = current; ++masked;
    }
    return masked;
}
// Clears only bits this runtime added. Call only while the masks' scene is still loaded.
void RestoreNpcIgnoreMasks() noexcept
{
    for (auto& [actor, track] : npcMaskTracks)
    {
        uint32_t current = 0, observed = 0;
        if (!ReadNpcMaskValue(track.knowledge, &current)) continue;
        ObserveNpcMask(track, current);
        if (const uint32_t clear = track.added & current) CompareNpcMask(track.knowledge, current, current & ~clear, &observed);
    }
    npcMaskTracks.clear(); npcMaskedActors = 0; npcMaskFrames = 0;
}
void ChangeNpcPerception(bool enable, const std::function<void()>& check)
{
    const bool areaChanged = npcGates.back().owned != enable;
    if (!enable && npcMasksOwned) { RestoreNpcIgnoreMasks(); npcMasksOwned = false; }
    ChangePerceptionGates(npcGates, enable, check, [areaChanged, enable]
    {
        if (areaChanged) QueuePlayerTrespassRefresh();
        if (enable)
        {
            // The actor list is read before any mask write, so a failure here leaves no masks.
            npcMaskedActors = ApplyNpcIgnoreMasks();
            npcMasksOwned = true;
        }
    });
}
bool NpcManagerFlag(size_t offset)
{
    if (!npcManager || !npcManagerVtable || Read<uintptr_t>(npcManager) != npcManagerVtable)
        Fail("The qualified NPC manager is unavailable.");
    auto value = Read<unsigned char>(Offset(npcManager, offset));
    if (value > 1) Fail("The NPC manager returned an invalid bool.");
    return value != 0;
}
void ChangeNpcFreeze(bool enabled)
{
    bool before = NpcManagerFlag(0xED08);
    if (!enabled && !ownsNpcFreeze && before) Fail("NPC AI was already frozen by the game or another component.");
    if (before != enabled)
    {
        unsigned char observed = 0;
        const auto expected = static_cast<unsigned char>(before);
        if (!ComparePlayerHiding(Offset(npcManager, 0xED08), expected, static_cast<unsigned char>(enabled), &observed) || observed != expected)
            Fail("NPC AI state changed during the request. No retry was made.");
        ownsNpcFreeze = enabled;
        if (NpcManagerFlag(0xED08) != enabled) Fail("The NPC AI request did not read back.");
    }
    if (!enabled) ownsNpcFreeze = false;
}
bool IsNpcCheatProperty(const std::string& name)
{
    return name == NoDetectionProperty || name == FreezeNpcAiProperty || name == FreezeNpcAiAppliedProperty ||
        name == NpcPerceptionGatesProperty || name == NpcCleanupStatusProperty || name == NpcIgnoreMaskProperty;
}
void AddNpcCheatProperties(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if (!npcGates[0].start || !QualifiedCurrentHitman(entity, interfaces)) return;
    auto append = [&](const char* name, const char* type, const Value& data)
    {
        if (values.Find(name)) Fail("A native property conflicts with a reserved NPC trainer property.");
        values.members.emplace_back(name, Object({{"type", String(type)}, {"data", data}}));
    };
    int count = 0;
    bool missingGate = false;
    for (const auto& gate : npcGates) if (gate.owned)
    {
        try { if (NpcGateMatches(gate, true)) ++count; else missingGate = true; }
        catch (const std::exception&) { missingGate = true; }
    }
    append(NoDetectionProperty, "bool", Boolean(count == static_cast<int>(npcGates.size()) && npcMasksOwned));
    append(NpcPerceptionGatesProperty, "int32", Numeric(count));
    append(NpcIgnoreMaskProperty, "int32", Numeric(static_cast<int>(npcMasksOwned ? npcMaskedActors : 0)));
    append(NpcCleanupStatusProperty, "ZString", String(detectionCleanupFailed || freezeCleanupFailed || missingGate
        ? "Mission cleanup encountered a conflicting change. Restart HITMAN to reset the trainer." : "Ready"));
    bool requested = false, applied = false;
    try { requested = NpcManagerFlag(0xED08); applied = NpcManagerFlag(0xED09); }
    catch (const std::exception&) { return; } // Freeze is optional. Player inspection and perception remain available.
    append(FreezeNpcAiProperty, "bool", Boolean(requested));
    append(FreezeNpcAiAppliedProperty, "bool", Boolean(applied));
}
void SetNpcCheat(Job& job, const Entity& entity, const std::string& generation, const std::string& name, const Value& value)
{
    if (name == FreezeNpcAiAppliedProperty || name == NpcPerceptionGatesProperty || name == NpcCleanupStatusProperty || name == NpcIgnoreMaskProperty)
        Fail("NPC status properties are read-only.");
    if (value.kind != Kind::Bool || !IsNpcCheatProperty(name)) Fail("NPC cheats accept a named bool.");
    if (!npcGates[0].start || !QualifiedCurrentHitman(entity, Interfaces(entity))) Fail("NPC cheats require the current local player in a mission.");
    BeforeMutation(job, entity, generation);
    if (name == NoDetectionProperty)
    {
        ChangeNpcPerception(value.boolean, [&] { CheckJob(job); });
        detectionScene = value.boolean ? sceneSerial : 0;
        detectionCleanupFailed = false;
    }
    else
    {
        ChangeNpcFreeze(value.boolean);
        frozenNpcScene = ownsNpcFreeze ? sceneSerial : 0;
        freezeCleanupFailed = false;
    }
}
void DetectionFrame(bool sceneError) noexcept
{
    // A scene exit releases only changes successfully installed by this runtime.
    // An unexpected external edit is never clobbered or retried on every frame.
    if (detectionScene && (sceneError || sceneSerial != detectionScene || sceneStage != 8))
    {
        // Another mission's knowledge records are never written; that scene reset its own AI.
        if (!sceneError && sceneSerial == detectionScene) RestoreNpcIgnoreMasks();
        else { npcMaskTracks.clear(); npcMaskedActors = 0; }
        npcMasksOwned = false;
        detectionScene = 0;
        for (auto& gate : npcGates) if (gate.owned)
        {
            try { ChangeNpcGate(gate, false); } catch (...) { detectionCleanupFailed = true; }
        }
    }
    else if (detectionScene && npcMasksOwned && ++npcMaskFrames % 8 == 0)
    {
        // A modifier change makes the engine recombine that actor's dword; reapply ours.
        try { npcMaskedActors = ApplyNpcIgnoreMasks(); } catch (...) { /* The next pass retries after the NPC list settles. */ }
    }
    if (frozenNpcScene && (sceneError || sceneSerial != frozenNpcScene || sceneStage != 8))
    {
        frozenNpcScene = 0;
        try { if (ownsNpcFreeze) ChangeNpcFreeze(false); } catch (...) { freezeCleanupFailed = true; }
    }
}
void InitializeNpcCheats()
{
    Anchor(0x597748, "410FB64138F6D8410FB6413E1BD281E200000008");
    Anchor(0x43717A, "4881C1E8020000488B01FF90A0000000F780E40000000000200074140FBAE615720E488B0DFD567E03488988A000000089B0E4000000");
    Anchor(0x420382, "8B87E4000000C1E81B44897C24784184C6751C488D8AE8020000488B01FF50284488A424280200003D701101007C084488B42428020000");
    Anchor(0x422901, "8B88E40000004889B42498000000C1E91B4C89AC24900000000F29B42480000000F6C1017517498B4C24084881C1E8020000488B01FF5028488B5C24304D8B6C2408");
    Anchor(0x424668, "418B8424E4000000C1E81BA801751C498B4F084881C1E8020000488B01FF50283D701101007D0432D2EB02B201");
    Anchor(0x9656C, "4C8D152D8903034889B42440060000");
    Anchor(0x16D455, "E83622000080BF08ED000000755B");
    Anchor(0x16F696, "0FB68108ED00004C8BF93A8109ED00000F849C020000");
    Anchor(0x16F92A, "410FB68708ED0000488B7C2458488B6C2448488B5C244041888709ED0000");
    // Per-actor modifier dword: the bool-to-bit map, the combine's actor test and store,
    // and ZActor's knowledge getter (+0x2E8 interface slot 0xA0 returns [this+0x220]).
    Anchor(0x597610, "0FB641354C8BC9F6D80FB64133451BD24181E200400000F6D80FB641341BD281E200200000440BD2F6D80FB6412F1BD281E200100000440BD2F6D8410FB641321BC981E100080000440BD1F6D8410FB641371BC981E100000004440BD1F6D8410FB641311BC981E100000002440BD1F6D8410FB641301BC981E100000001440BD1F6D8410FB6412D1BC983E140440BD1F6D8410FB6413A1BC983E11E440BD1F6D8410FB641361BC981E100000800440BD1F6D8410FB6412E1BC981E100800000440BD1F6D81BC94533DB83E104418BC3440BD14138412C0F95C0");
    Anchor(0x437168, "488B4F084885C9743FF681781100000274364881C1E8020000488B01FF90A0000000");
    Anchor(0x12EAF0, "488B8120020000C3");
    npcActorTable = imageBase + 0x1D680C8; npcKnowledgeTable = imageBase + 0x1D67ED0;
    if (Read<uintptr_t>(npcKnowledgeTable + 0xA0) != imageBase + 0x12EAF0)
        Fail("The NPC knowledge interface differs from the supported game build.");
    BindPerceptionGate(npcGates[0], imageBase + 0x420382, 0x11, 0x37);
    BindPerceptionGate(npcGates[1], imageBase + 0x422901, 0x24, 0x42);
    BindPerceptionGate(npcGates[2], imageBase + 0x424668, 0x0D, 0x2D);
    BindPlayerTrespassGate(npcGates.back());
    npcManager = imageBase + 0x30CEEA0;
    npcManagerVtable = imageBase + 0x1D663C8;
}
