// The recorder's registered no-argument Erase member emits the game's erased
// event. Its manager consumes that event and clears the evidence flag on +0x20.
constexpr char RecordedEvidenceProperty[] = "trainer.CameraEvidence";
uintptr_t evidenceManager = 0, evidenceManagerTable = 0, evidenceRecorderTable = 0;
uintptr_t recorderEraseBinding = 0, recorderEraseMethod = 0;

bool ManagerHasFootage()
{
    if (!evidenceManager || Read<uintptr_t>(evidenceManager) != evidenceManagerTable)
        Fail("The current mission's security recorder manager is unavailable.");
    auto recorded = Read<unsigned char>(Offset(evidenceManager, 0x20));
    if (recorded > 1) Fail("The recorder manager returned an invalid evidence state.");
    return recorded != 0;
}

struct EvidenceRecorder { Entity entity; uintptr_t instance; bool recorded; };
std::vector<EvidenceRecorder> RegisteredRecorders()
{
    std::vector<EvidenceRecorder> result;
    NativeArray registered = ArrayView(Offset(evidenceManager, 8), 16, 128);
    for (size_t i = 0; i < registered.count; ++i)
    {
        auto record = Read<std::array<uintptr_t, 2>>(Offset(registered.data, static_cast<int64_t>(i * 16)));
        if (!record[0] && !record[1]) continue;
        if (!record[0] || !record[1] || Read<uintptr_t>(record[1]) != evidenceRecorderTable)
            Fail("A registered security recorder has an unsupported layout.");
        Entity entity = ResolveReference(record[0]);
        if (NormalizeReference(Offset(record[1], 8)) != entity.reference) Fail("The security recorder changed during selection.");
        const auto recorded = Read<unsigned char>(Offset(record[1], 0x50));
        if (recorded > 1) Fail("A security recorder returned an invalid footage flag.");
        result.push_back({entity, record[1], recorded != 0});
    }
    return result;
}
bool HasRecordedEvidence()
{
    if (ManagerHasFootage()) return true;
    for (const auto& recorder : RegisteredRecorders()) if (recorder.recorded) return true;
    return false;
}
void AddEvidenceProperty(Value& values)
{
    if (!evidenceManager || !values.Find(InfiniteAmmoProperty)) return;
    if (values.Find(RecordedEvidenceProperty)) Fail("A reflected property conflicts with the recorder status.");
    bool recorded = false;
    try { recorded = HasRecordedEvidence(); }
    catch (const std::exception&) { return; } // Other controls work in scenes without a recorder manager.
    values.members.emplace_back(RecordedEvidenceProperty, Object({{"type", String("bool")}, {"data", Boolean(recorded)}}));
}

void EraseRecordedEvidence(Job& job, const Entity& player, const std::string& generation, const Value& value)
{
    if (value.kind != Kind::Bool || value.boolean) Fail("Erase evidence accepts only false.");
    if (!QualifiedCurrentHitman(player, Interfaces(player))) Fail("Erase evidence requires the current local player.");
    const bool global = ManagerHasFootage();
    const auto registered = RegisteredRecorders();
    std::vector<EvidenceRecorder> pending;
    for (const auto& recorder : registered) if (recorder.recorded) pending.push_back(recorder);
    if (pending.empty())
    {
        if (!global) return;
        if (registered.empty()) Fail("There is no registered security recorder available in this mission.");
        pending.push_back(registered.front()); // The normal Erase handler also clears the manager's evidence event.
    }
    if (Read<uint32_t>(recorderEraseBinding) != PinId("Erase") || Read<uintptr_t>(recorderEraseBinding + 8) != noPayloadInvoker ||
        Read<uintptr_t>(recorderEraseBinding + 16) != recorderEraseMethod || Read<int32_t>(recorderEraseBinding + 24) != 0)
        Fail("The security recorder's Erase action differs from the qualified build.");
    RequireCode(recorderEraseMethod);
    for (const auto& recorder : pending)
    {
        BeforeMutation(job, player, generation);
        const bool globalNow = ManagerHasFootage();
        auto current = RegisteredRecorders();
        auto found = std::find_if(current.begin(), current.end(), [&](const EvidenceRecorder& entry) {
            return entry.instance == recorder.instance && entry.entity.reference == recorder.entity.reference &&
                entry.entity.id == recorder.entity.id && entry.entity.type == recorder.entity.type;
        });
        if (found == current.end()) Fail("The active security recorder changed during the request.");
        if (!found->recorded && !globalNow) continue;
        BeforeMutation(job, found->entity, generation);
        if (!CallNoArgMember(recorderEraseMethod, found->instance)) Fail("The game's recorder Erase action faulted.");
        // Erase dispatches mission events. Resolve surviving devices anew.
        CheckJob(job); RequireScene();
        if (sceneGeneration != generation) Fail("The mission changed after the Erase action.");
    }
    if (HasRecordedEvidence()) Fail("The recorder still reports footage after the Erase action.");
}

void InitializeEvidence()
{
    Anchor(0x462B03, "488D15C6DCC2FF897C2428488D055B0A0000");
    Anchor(0x462B4E, "0F290DEBA3F701");
    Anchor(0x46357F, "488D058EE59801C745B706000080");
    Anchor(0x463749, "488D0D5094C602E81B110000");
    Anchor(0x46459E, "0FB64730488B5C243088020FB64731884201");
    Anchor(0x4636B7, "807B50007453488B03488D5577488BCBC6435000");
    Anchor(0x4648BC, "483BC17411488B12483910741E4883C010483BC175F2");
    Anchor(0x464948, "807E20007407C64620008D79FAE8A601000083FF010F856D010000488D05DED19801");
    evidenceManager = imageBase + 0x30CCBA0; evidenceManagerTable = imageBase + 0x1DF3998;
    evidenceRecorderTable = imageBase + 0x1DF38B0;
    recorderEraseBinding = imageBase + 0x23DCF30; recorderEraseMethod = imageBase + 0x463570;
}
