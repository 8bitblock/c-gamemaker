// Current-contract objectives. The contract manager owns the completion event,
// dependency updates, HUD and exit listeners. A selection is valid for one scene.
constexpr char MissionObjectivesProperty[] = "trainer.MissionObjectives";
constexpr char CompleteMissionObjectiveProperty[] = "trainer.CompleteMissionObjective";
using ObjectiveEvent = bool(*)(uintptr_t, NativeValue*, bool);
using ContractEvent = void(*)(uintptr_t, NativeValue*, bool);
using ObjectiveState = int(*)(uintptr_t);
struct ObjectiveTransition { NativeString state; uint8_t repeat = 0; uint8_t padding[7]{}; };
static_assert(sizeof(ObjectiveTransition) == 24);
using MachineTransition = void(*)(uintptr_t, const ObjectiveTransition*, NativeValue*, void*, void*);
using LegacySuccess = void(*)(uintptr_t, const NativeString*);
using PublishObjectiveActions = void(*)(uintptr_t, void*);
using DestroyObjectiveValue = void(*)(void*);
struct ObjectiveBinding
{
    uintptr_t manager{}, managerTable{}, legacyTable{}, machineTable{}, voidType{};
    ObjectiveEvent legacyEvent{}, machineEvent{};
    ObjectiveState publicState{};
    ContractEvent evaluate{};
    MachineTransition transition{};
    LegacySuccess legacySuccess{};
    PublishObjectiveActions publishActions{};
    DestroyObjectiveValue destroyActions{}, destroyValue{}, freeAllocation{};
};
ObjectiveBinding objectiveBinding;
std::string objectiveBindingError, completedObjectiveKey;

bool ObjectiveGuidText(const std::string& id)
{
    if (id.size() != 36) return false;
    bool nonzero = false;
    for (size_t i = 0; i < id.size(); ++i)
    {
        const char c = id[i];
        if (i == 8 || i == 13 || i == 18 || i == 23) { if (c != '-') return false; continue; }
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        nonzero |= c != '0';
    }
    return nonzero;
}
std::string MissionObjectiveGuid(uintptr_t address)
{
    auto id = Read<InventoryGuid>(address);
    std::string text = Hex(id.first, 8) + "-" + Hex(id.second, 4) + "-" + Hex(id.third, 4) + "-";
    for (size_t i = 0; i < id.tail.size(); ++i) { if (i == 2) text += '-'; text += Hex(id.tail[i], 2); }
    return text;
}
int ReadObjectiveState(uintptr_t instance) noexcept
{
    __try { return objectiveBinding.publicState(instance); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return -1; }
}
// Native map lookup at 0x99A3C0. Looking up a missing key through the engine
// would insert a state. Traverse read-only and reject a missing terminal.
uintptr_t FindObjectiveSuccess(uintptr_t instance)
{
    uintptr_t machine = Offset(instance, 0x178);
    if (Read<uint8_t>(Offset(machine, 0xD6))) return 0; // A repeatable machine can restart on Success.
    uintptr_t node = Read<uintptr_t>(Offset(machine, 0xA0));
    for (size_t depth = 0; node && depth < 64; ++depth)
    {
        const auto key = Read<NativeString>(Offset(node, 0x20));
        if ((key.length & 0x3fffffffu) > 256) return 0;
        int comparison = StringData(key).compare("Success");
        if (comparison) { node = Read<uintptr_t>(Offset(node, comparison < 0 ? 0x18 : 0x10)); continue; }
        uintptr_t state = Offset(node, 0x30);
        if (StringData(Read<NativeString>(Offset(state, 0x20))) != "Success" ||
            Read<uint8_t>(Offset(state, 0x18)) != 1 || Read<uint8_t>(Offset(state, 0x19))) return 0;
        return state;
    }
    return 0;
}
struct MissionObjective
{
    std::string key, label, state, fallback, detail;
    uintptr_t instance{}, table{}, terminal{};
    int threshold{}, priorState{-1};
    bool canComplete{};
};
#include "GlacierObjectiveNames.h"
bool MayRevokeSuccess(const MissionObjective& row)
{
    // An authored Success with ordinary event handlers can subsequently fail
    // a required exit or another ongoing condition. Timers have a separate
    // engine update path and cannot be retained by the contract event handler.
    if (row.table != objectiveBinding.machineTable || row.key.empty()) return false;
    try
    {
        auto state = FindObjectiveSuccess(row.instance);
        if (!state || Read<uint8_t>(Offset(state, 0x1A))) return false;
        auto def = JournalField(Read<JournalValue>(Offset(row.instance, 0x80)), "Definition");
        auto success = JournalField(JournalField(def, "States"), "Success");
        if (success.type != imageBase + 0x4627408 || !success.data || JournalField(success, "$timer").type) return false;
        auto handlers = ArrayView(success.data, sizeof(JournalMember), 256);
        return handlers.count != 0;
    }
    catch (const std::exception&) { return false; }
}
struct HeldObjective { std::string key; uintptr_t terminal; };
std::mutex heldObjectiveGate;
std::map<uintptr_t, HeldObjective> heldObjectives;
bool HasHeldObjective(const MissionObjective& row)
{
    std::lock_guard<std::mutex> lock(heldObjectiveGate);
    auto found = heldObjectives.find(row.instance);
    return found != heldObjectives.end() && found->second.key == row.key;
}
bool RetainedMachineEvent(uintptr_t objective, NativeValue* event, bool mode)
{
    bool retain = false;
    try
    {
        std::lock_guard<std::mutex> lock(heldObjectiveGate);
        auto held = heldObjectives.find(objective);
        if (held != heldObjectives.end() &&
            Read<uintptr_t>(objective) == objectiveBinding.machineTable &&
            Read<uintptr_t>(Offset(objective, 0x1F8)) == held->second.terminal)
        {
            auto& key = held->second.key;
            // Native callbacks can arrive during finalization. Compare the
            // objective's own UUID and the manager's still-current contract.
            auto contract = Lower(StringData(Read<NativeString>(Offset(objectiveBinding.manager, 0x8C0))));
            retain = contract.size() == 36 && key.compare(17, 36, contract) == 0 &&
                key.compare(54, 36, MissionObjectiveGuid(Offset(objective, 0xD0))) == 0;
        }
    }
    catch (const std::exception&) { }
    return retain ? false : objectiveBinding.machineEvent(objective, event, mode);
}
void ForgetHeldObjectives()
{
    std::lock_guard<std::mutex> lock(heldObjectiveGate);
    if (heldObjectives.empty()) return;
    heldObjectives.clear();
    const auto& b = objectiveBinding;
    auto slot = b.machineTable + 45 * sizeof(uintptr_t);
    auto hook = reinterpret_cast<uintptr_t>(&RetainedMachineEvent);
    try
    {
        if (b.machineTable && Read<uintptr_t>(slot) == hook)
            ExchangeHookSlot(slot, hook, reinterpret_cast<uintptr_t>(b.machineEvent));
    }
    catch (const std::exception&) { } // With no retained rows the handler forwards every event.
}
void RetainObjective(const MissionObjective& row)
{
    const auto& b = objectiveBinding;
    const auto terminal = FindObjectiveSuccess(row.instance);
    if (!terminal || Read<uintptr_t>(Offset(row.instance, 0x1F8)) != terminal || ReadObjectiveState(row.instance) != 1)
        Fail("The selected objective did not remain at its native Success state.");
    std::lock_guard<std::mutex> lock(heldObjectiveGate);
    auto slot = b.machineTable + 45 * sizeof(uintptr_t);
    auto original = reinterpret_cast<uintptr_t>(b.machineEvent), hook = reinterpret_cast<uintptr_t>(&RetainedMachineEvent);
    const auto previous = Read<uintptr_t>(slot);
    if (previous != original && previous != hook) Fail("Another component changed the selected condition's event handler.");
    heldObjectives.insert_or_assign(row.instance, HeldObjective{row.key, terminal});
    try { ExchangeHookSlot(slot, original, hook); }
    catch (...) { heldObjectives.erase(row.instance); throw; }
}
MissionObjective ReadMissionObjective(uintptr_t entry, size_t ordinal, const std::string& prefix)
{
    const auto& b = objectiveBinding;
    MissionObjective row;
    row.label = "Mission objective " + std::to_string(ordinal);
    row.state = "Unavailable";
    try
    {
        row.instance = Read<uintptr_t>(entry);
        row.table = Read<uintptr_t>(row.instance);
        if (row.table != b.legacyTable && row.table != b.machineTable)
        {
            row.label += " (unsupported type)";
            return row;
        }
        std::string id = MissionObjectiveGuid(Offset(row.instance, 0xD0));
        if (!ObjectiveGuidText(id)) Fail("Missing objective identity.");
        row.key = prefix + id;
        const int category = Read<int>(Offset(row.instance, 0xF0));
        row.label = std::string(category == 0 ? "Primary" : category == 1 ? "Secondary" : "Mission") + " objective " + std::to_string(ordinal);
        row.fallback = row.label;
        try
        {
            auto name = Read<NativeString>(Offset(row.instance, 0xB0)); // BriefingName
            if ((name.length & 0x3fffffffu) > 0 && (name.length & 0x3fffffffu) <= 160) row.label = StringData(name);
        }
        catch (const std::exception&) { } // A missing label cannot hide a valid task.
        int state = row.priorState = ReadObjectiveState(row.instance);
        if (state == 1) row.state = "Completed";
        else if (state == 2) row.state = "Failed";
        if ((state == 0 || state == 2) && Read<uint8_t>(Offset(row.instance, 0x10)) == 1)
        {
            if (row.table == b.machineTable)
            {
                uintptr_t active = Read<uintptr_t>(Offset(row.instance, 0x1F8));
                if (active && !Read<uint8_t>(Offset(active, 0x18))) row.terminal = FindObjectiveSuccess(row.instance);
                row.canComplete = row.terminal != 0;
            }
            else
            {
                row.threshold = Read<int>(Offset(row.instance, 0x1D8));
                int count = Read<int>(Offset(row.instance, 0x1E0));
                row.canComplete = !Read<uint8_t>(Offset(row.instance, 0x128)) && row.threshold > 0 &&
                    count >= 0 && count <= row.threshold;
            }
            if (row.canComplete && state == 0) row.state = "Active";
        }
    }
    catch (const std::exception&) { row.canComplete = false; row.state = "Unavailable"; row.label += " (unavailable)"; }
    return row;
}
std::vector<MissionObjective> ReadMissionObjectives()
{
    const auto& b = objectiveBinding;
    std::vector<MissionObjective> result;
    if (!b.evaluate) { if (!objectiveBindingError.empty()) Fail(objectiveBindingError); return result; }
    if (Read<uintptr_t>(b.manager) != b.managerTable) return result;
    std::string contract = Lower(StringData(Read<NativeString>(Offset(b.manager, 0x8C0))));
    if (!ObjectiveGuidText(contract)) return result;
    const std::string prefix = sceneGeneration + "|" + contract + "|";
    auto list = ArrayView(Offset(b.manager, 0x900), sizeof(uintptr_t), 128);
    std::map<std::string,size_t> identities;
    for (size_t i = 0; i < list.count; ++i)
    {
        auto row = ReadMissionObjective(Offset(list.data, i * sizeof(uintptr_t)), i + 1, prefix);
        if (!row.key.empty())
        {
            auto [previous, inserted] = identities.emplace(row.key, result.size());
            if (!inserted)
            {
                auto& first = result[previous->second];
                first.state = row.state = "Unavailable";
                first.canComplete = row.canComplete = false;
                first.key.clear(); row.key.clear();
            }
        }
        result.push_back(std::move(row));
    }
    return result;
}
void AddObjectiveProperties(Value& properties, const Entity&, bool names)
{
    if (!properties.Find(InfiniteAmmoProperty) || (!objectiveBinding.evaluate && objectiveBindingError.empty())) return;
    if (properties.Find(MissionObjectivesProperty) || properties.Find(CompleteMissionObjectiveProperty))
        Fail("A reflected property conflicts with the mission objective controls.");
    std::string list = "[", receipt;
    try
    {
        auto objectives = ReadMissionObjectives();
        if (names) NameMissionObjectives(objectives);
        for (const auto& row : objectives)
        {
            if (list.size() > 1) list += ',';
            list += "{\"id\":"; json::AppendString(list, row.key);
            list += ",\"label\":"; json::AppendString(list, row.label);
            if (!row.detail.empty()) { list += ",\"detail\":"; json::AppendString(list, row.detail); }
            list += ",\"state\":"; json::AppendString(list, row.state);
            if (names && MayRevokeSuccess(row))
            {
                list += ",\"canRetain\":true";
                if (row.state == "Completed" && HasHeldObjective(row)) list += ",\"retained\":true";
            }
            list += row.canComplete ? ",\"canComplete\":true}" : ",\"canComplete\":false}";
            if (row.key == completedObjectiveKey && row.state == "Completed") receipt = row.key;
        }
        list += ']';
    }
    catch (const std::exception&) { list = "[{\"id\":\"\",\"label\":\"Objective data unavailable. Reload the mission and refresh.\",\"state\":\"Unavailable\"}]"; receipt.clear(); }
    properties.members.emplace_back(MissionObjectivesProperty, Object({{"type", String("ZString")}, {"data", String(std::move(list))}}));
    properties.members.emplace_back(CompleteMissionObjectiveProperty, Object({{"type", String("ZString")}, {"data", String(std::move(receipt))}}));
}

// Keep the original manager's before/after exit check and its selected-objective
// publication in one normal invocation. Redirect only this thread's empty local
// evaluation. Real events, including nested ObjectiveCompleted events, pass on.
struct ObjectiveEvaluation
{
    const MissionObjective* selected{};
    Job* job{};
    const Entity* local{};
    const std::string* generation{};
    bool entered{}, applied{};
};
thread_local ObjectiveEvaluation* currentObjectiveEvaluation = nullptr;
// The evaluator owns a TArray of actions and a red-black tree of temporary
// expression values. Its normal path at 952EA0 publishes the actions before
// destroying the tree nodes and array. A timed/OnEnter terminal can fill both.
struct ObjectiveContextNode
{
    uintptr_t balance, parent;
    ObjectiveContextNode *left, *right;
    uint64_t key;
    NativeValue value;
};
static_assert(offsetof(ObjectiveContextNode, value) == 0x28);
struct ObjectiveContext
{
    uintptr_t tree[3]{};
    ObjectiveContextNode* root{};
    int count{};
};
void ReleaseObjectiveNode(ObjectiveContextNode* node)
{
    if (!node) return;
    ReleaseObjectiveNode(node->left);
    ReleaseObjectiveNode(node->right);
    objectiveBinding.destroyValue(&node->value);
    objectiveBinding.freeAllocation(&node);
}
bool ApplyMachineSuccess(const MissionObjective& row)
{
    const auto& b = objectiveBinding;
    ObjectiveTransition target{{0x80000007u, 0, reinterpret_cast<uintptr_t>("Success")}};
    NativeValue event{b.voidType, nullptr};
    std::array<uint64_t,3> events{0, 0, 1ULL << 62};
    ObjectiveContext context{};
    __try
    {
        b.transition(row.instance + 0x178, &target, &event, &events, &context);
        b.publishActions(row.instance, &events);
    }
    __finally
    {
        if (context.count > 0) ReleaseObjectiveNode(context.root);
        b.destroyActions(&events);
    }
    return *reinterpret_cast<uintptr_t*>(row.instance + 0x1F8) == row.terminal;
}
bool ApplyObjectiveSuccess(const MissionObjective& row) noexcept
{
    const auto& b = objectiveBinding;
    __try
    {
        if (*reinterpret_cast<uintptr_t*>(row.instance) != row.table || !row.canComplete ||
            b.publicState(row.instance) != row.priorState) return false;
        if (row.table == b.machineTable)
        {
            if (!ApplyMachineSuccess(row)) return false;
        }
        else
        {
            // Same counter clamp, success flag and engine callback as the
            // normal legacy success branch at 0x94EFD4..0x94EFFA.
            *reinterpret_cast<int*>(row.instance + 0x1E0) = row.threshold;
            *reinterpret_cast<uint8_t*>(row.instance + 0x129) = 0;
            *reinterpret_cast<uint8_t*>(row.instance + 0x128) = 1;
            NativeString event{0x80000010u, 0, reinterpret_cast<uintptr_t>("ObjectiveSuccess")};
            b.legacySuccess(row.instance, &event);
        }
        return b.publicState(row.instance) == 1;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool DispatchObjectiveSelection(ObjectiveEvent original, uintptr_t objective, NativeValue* event, bool mode)
{
    auto* pending = currentObjectiveEvaluation;
    if (!pending || !event || event->type != objectiveBinding.voidType || event->data || !mode)
        return original(objective, event, mode);
    if (pending->entered || pending->selected->instance != objective) return false;
    pending->entered = true;
    currentObjectiveEvaluation = nullptr; // Native callbacks can re-enter the manager.
    try
    {
        BeforeMutation(*pending->job, *pending->local, *pending->generation);
        if (QualifiedCurrentHitman(*pending->local, Interfaces(*pending->local)))
        {
            for (const auto& current : ReadMissionObjectives())
                if (current.instance == objective && current.key == pending->selected->key && current.canComplete &&
                    current.priorState == pending->selected->priorState &&
                    current.table == pending->selected->table && current.terminal == pending->selected->terminal &&
                    current.threshold == pending->selected->threshold) { pending->applied = ApplyObjectiveSuccess(current); break; }
        }
    }
    catch (const std::exception&) { pending->applied = false; }
    currentObjectiveEvaluation = pending;
    return pending->applied;
}
__declspec(noinline) bool LegacyObjectiveSelection(uintptr_t objective, NativeValue* event, bool mode)
{ return DispatchObjectiveSelection(objectiveBinding.legacyEvent, objective, event, mode); }
__declspec(noinline) bool MachineObjectiveSelection(uintptr_t objective, NativeValue* event, bool mode)
{ return DispatchObjectiveSelection(&RetainedMachineEvent, objective, event, mode); }
// Concrete fields of unfamiliar siblings are never inspected. A sibling can
// share one of the qualified IContractObjective event handlers. Mask only the
// thread-local empty evaluation at that handler; real callbacks pass through.
struct ObjectiveSlot { uintptr_t address, original, hook; };
std::vector<ObjectiveSlot> MissionObjectiveSlots()
{
    const auto& b = objectiveBinding;
    std::vector<ObjectiveSlot> slots;
    NativeArray list = ArrayView(Offset(b.manager, 0x900), sizeof(uintptr_t), 128);
    for (size_t i = 0; i < list.count; ++i)
    {
        uintptr_t table = Read<uintptr_t>(Read<uintptr_t>(Offset(list.data, i * sizeof(uintptr_t))));
        uintptr_t slot = Offset(table, 45 * sizeof(uintptr_t));
        if (std::any_of(slots.begin(), slots.end(), [slot](const auto& entry) { return entry.address == slot; })) continue;
        uintptr_t original = Read<uintptr_t>(slot), hook = 0;
        if (table == b.legacyTable && original == reinterpret_cast<uintptr_t>(b.legacyEvent))
            hook = reinterpret_cast<uintptr_t>(&LegacyObjectiveSelection);
        else if (table == b.machineTable && (original == reinterpret_cast<uintptr_t>(b.machineEvent) ||
            original == reinterpret_cast<uintptr_t>(&RetainedMachineEvent)))
            hook = reinterpret_cast<uintptr_t>(&MachineObjectiveSelection);
        else if (table != b.legacyTable && table != b.machineTable && table >= imageBase &&
            imageSize >= sizeof(uintptr_t) && slot - imageBase <= imageSize - sizeof(uintptr_t))
        {
            if (original == reinterpret_cast<uintptr_t>(b.legacyEvent)) hook = reinterpret_cast<uintptr_t>(&LegacyObjectiveSelection);
            else if (original == reinterpret_cast<uintptr_t>(b.machineEvent)) hook = reinterpret_cast<uintptr_t>(&MachineObjectiveSelection);
        }
        if (!hook) Fail("A mission objective uses an unqualified event handler. No objective was changed.");
        slots.push_back({slot, original, hook});
    }
    return slots;
}
bool EvaluateObjectiveSelection(NativeValue* event) noexcept
{
    __try { objectiveBinding.evaluate(objectiveBinding.manager, event, false); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void CompleteMissionObjective(Job& job, const Entity& local, const std::string& generation, const Value& value)
{
    const auto& b = objectiveBinding;
    if (!b.evaluate) Fail(objectiveBindingError.empty() ? "Mission objective completion is unavailable." : objectiveBindingError);
    if (!QualifiedCurrentHitman(local, Interfaces(local))) Fail("Mission objectives require the current local Agent 47.");
    const std::string selected = Text(value);
    if (selected.size() > 128 || selected.empty()) Fail("Choose an objective from the current mission.");
    auto resolve = [&] {
        for (auto& row : ReadMissionObjectives()) if (row.key == selected) return row;
        Fail("The selected objective belongs to another scene or contract, or its identity is missing or duplicated. Refresh the list.");
    };
    MissionObjective row = resolve();
    auto retain = [&](const MissionObjective& completed) {
        if (!MayRevokeSuccess(completed)) return;
        BeforeMutation(job, local, generation);
        auto current = resolve();
        if (current.instance != completed.instance || current.state != "Completed" || !MayRevokeSuccess(current))
            Fail("The selected ongoing condition changed before it could be retained.");
        RetainObjective(current);
        if (resolve().state != "Completed") Fail("The game did not confirm the retained condition.");
    };
    if (row.state == "Completed") { retain(row); completedObjectiveKey = selected; return; }
    if (!row.canComplete) Fail("This objective has no completable state in the loaded contract.");
    if (currentObjectiveEvaluation) Fail("The objective handler is already in use.");
    CheckJob(job);
    MissionObjective now = resolve();
    if (now.instance != row.instance || now.table != row.table || now.terminal != row.terminal ||
        now.threshold != row.threshold || !now.canComplete || now.priorState != row.priorState || !QualifiedCurrentHitman(local, Interfaces(local)))
        Fail("The selected mission objective changed before completion.");
    ObjectiveEvaluation pending{&now, &job, &local, &generation};
    NativeValue event{b.voidType, nullptr};
    auto slots = MissionObjectiveSlots();
    BeforeMutation(job, local, generation);
    bool ran = false;
    size_t attempted = 0;
    std::exception_ptr failure;
    try
    {
        for (const auto& slot : slots) { ++attempted; ExchangeHookSlot(slot.address, slot.original, slot.hook); }
        currentObjectiveEvaluation = &pending;
        ran = EvaluateObjectiveSelection(&event);
    }
    catch (...) { failure = std::current_exception(); }
    currentObjectiveEvaluation = nullptr;
    // Always attempt every restoration. Never replace a competing hook.
    while (attempted)
    {
        const auto& slot = slots[--attempted];
        try { ExchangeHookSlot(slot.address, slot.hook, slot.original); }
        catch (...)
        {
            if (!failure) failure = std::current_exception();
            try { if (Read<uintptr_t>(slot.address) == slot.hook) ExchangeHookSlot(slot.address, slot.hook, slot.original); }
            catch (...) { }
        }
    }
    if (failure) std::rethrow_exception(failure);
    CheckJob(job); RequireScene();
    if (!ran || !pending.entered || !pending.applied || generation != sceneGeneration ||
        resolve().state != "Completed") Fail("The game did not confirm completion for the selected mission objective.");
    retain(resolve());
    completedObjectiveKey = selected;
}
void InitializeObjectives()
{
    try
    {
        Anchor(0x96E69D, "488D3D5CB27E02488BCFE8E469FEFF");
        Anchor(0x9550B7, "488D05C2735201488901");
        Anchor(0x93F880, "0F1081D0000000488BC20F1102C3");
        Anchor(0x950FC3, "FF90980100008BD041BF0200000083F801");
        Anchor(0x953AA0, "488B81F8010000807818007406B801000000C3");
        Anchor(0x950360, "80B928010000007406B801000000C3");
        Anchor(0x94EFD4, "8983E0010000488D55AF488D053BAE5201C6832801000001488BCB488945B7C745AF10000080E891030000");
        Anchor(0x952BD5, "4881C1780100004C8D4DD84C8D45C0E887520300");
        Anchor(0x987EC2, "488BCDE8F6000000");
        Anchor(0x988415, "488D542430488BCFE89E1F0100488D0DA7124F0149898580000000");
        Anchor(0x988443, "4C8D4020E8A43172FF");
        Anchor(0x952EA0, "488D55C0488BCFE8B413000044397DF8");
        Anchor(0x952EE2, "488B7B08488D4B28E8911F72FFE81C5F6EFF488BD3488B4810488B01FF5048");
        Anchor(0x58D20, "488BCBE858C101004883C310483BDE");
        Anchor(0x52D20, "40534883EC20488BD9E8E260FEFF488B13488B4810488B014883C4205B48FF6048");
        Anchor(0x9504FB, "488D8B800000004C8979084889394C8B4608488B16E86B4772FF");
        Anchor(0xE2E82C, "8B05B650B8020F1144242085C0");
        Anchor(0xE2E83F, "4C8B052A0033028BD08BC848C1E206498B4008");
        Anchor(0xE2E86C, "488B4C01084C8D442420488D542430E830B8B4FF");
        Anchor(0xE2E88E, "4883C1100F84F7000000488D5528E8FFD922FF");
        Anchor(0x99A446, "498D4020498D7620483BC674114883C010");
        Anchor(0x96042E, "FF906801000084C07514");
        Anchor(0x960456, "FF5058488BD7498BCE448BC08BF0E8E704000083FE01");
        Anchor(0x9606CC, "B201498BCEE88A030000");
        uintptr_t lt = imageBase + 0x1E7B878, mt = imageBase + 0x1E7BA20;
        const auto check = [&](uintptr_t table, size_t slot, unsigned rva) {
            if (Read<uintptr_t>(table + slot * 8) != imageBase + rva) Fail("The mission objective vtable differs from this build.");
            RequireCode(imageBase + rva);
        };
        check(lt, 4, 0x93F880); check(mt, 4, 0x93F880); check(lt, 11, 0x950FB0); check(mt, 11, 0x950FB0);
        check(lt, 45, 0x94EA00); check(mt, 45, 0x952B80); check(lt, 51, 0x950360); check(mt, 51, 0x953AA0);
        if (CString(imageBase + 0x1E79F18, 32) != "BriefingName" || CString(imageBase + 0x1E79E20, 32) != "ObjectiveSuccess" ||
            CString(imageBase + 0x1E7A538, 32) != "ObjectiveCompleted" || CString(imageBase + 0x1E796D0, 32) != "CurrentState" ||
            StringData(Read<NativeString>(imageBase + 0x2363E10)) != "Success") Fail("The contract state machine's names changed.");
        objectiveBinding = {imageBase + 0x3159900, imageBase + 0x1E7C480, lt, mt, imageBase + 0x2379910,
            reinterpret_cast<ObjectiveEvent>(imageBase + 0x94EA00), reinterpret_cast<ObjectiveEvent>(imageBase + 0x952B80),
            reinterpret_cast<ObjectiveState>(imageBase + 0x950FB0), reinterpret_cast<ContractEvent>(imageBase + 0x960140),
            reinterpret_cast<MachineTransition>(imageBase + 0x987FC0), reinterpret_cast<LegacySuccess>(imageBase + 0x94F390),
            reinterpret_cast<PublishObjectiveActions>(imageBase + 0x954260), reinterpret_cast<DestroyObjectiveValue>(imageBase + 0x58CE0),
            reinterpret_cast<DestroyObjectiveValue>(imageBase + 0x74E80), reinterpret_cast<DestroyObjectiveValue>(imageBase + 0x52D20)};
        objectiveRepoIndex = imageBase + 0x39B38E8;
        objectiveResourceContainer = imageBase + 0x315E870;
        objectiveRepoFind = reinterpret_cast<ObjectiveRepoFind>(imageBase + 0x97A0B0);
        objectiveBindingError.clear();
    }
    catch (const std::exception& error) { objectiveBinding = {}; objectiveBindingError = error.what(); }
}
