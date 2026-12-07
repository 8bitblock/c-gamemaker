struct ObjectiveFixture;
ObjectiveFixture* currentObjectiveFixture = nullptr;
std::array<uintptr_t,52> fixtureUnlistedObjectiveTable{};
bool FixtureObjectiveOriginal(uintptr_t, NativeValue*, bool);
bool FixtureCompetingObjectiveEvent(uintptr_t, NativeValue*, bool) { return true; }
int FixtureObjectiveState(uintptr_t);
void FixtureContractEvent(uintptr_t, NativeValue*, bool);
void FixtureMachineTransition(uintptr_t, const ObjectiveTransition*, NativeValue*, void*, void*);
void FixtureLegacySuccess(uintptr_t, const NativeString*);
void FixturePublishObjectiveActions(uintptr_t, void*);
void FixtureDestroyObjectiveActions(void*);
void FixtureDestroyObjectiveValue(void*);
void FixtureFreeObjectiveNode(void*);

struct ObjectiveFixture
{
    Scene scene;
    alignas(8) std::array<unsigned char, 0x950> manager{};
    alignas(8) std::array<unsigned char, 0x300> legacy{}, machine{};
    alignas(8) std::array<unsigned char, 0x100> node{}, initial{};
    std::array<uintptr_t, 52> lt{}, mt{};
    std::vector<uintptr_t> objectives;
    uintptr_t mgrTable{}, emptyType{}, normalType{};
    int publications{}, exits{}, realEvents{}, suppressedMarkerLeaks{}, transitions{}, legacyEvents{};
    bool ignoreTransition{}, skipTarget{}, changeContractBefore{}, changeContractAfter{}, replaceHandlerAfter{};
    bool withOutputs{}, failOnExit{};
    ObjectiveContextNode actionRoot{}, actionLeaf{};
    int publishedActions{}, cleanedArrays{}, destroyedValues{}, freedNodes{};
    static NativeString Literal(const char* s)
    { return {0x80000000u | static_cast<uint32_t>(std::strlen(s)), 0, reinterpret_cast<uintptr_t>(s)}; }
    void SetContract(const char* id) { Put(manager, 0x8C0, Literal(id)); }
    void SetObjectives(std::initializer_list<uintptr_t> rows)
    {
        objectives = rows;
        const auto start = reinterpret_cast<uintptr_t>(objectives.data());
        Put(manager, 0x900, start); Put(manager, 0x908, start + objectives.size() * sizeof(uintptr_t));
    }
    ObjectiveFixture()
    {
        scene.AddPlayerCheats();
        objectiveBindingError.clear(); completedObjectiveKey.clear(); currentObjectiveFixture = this;
        lt[45] = mt[45] = reinterpret_cast<uintptr_t>(&FixtureObjectiveOriginal);
        objectiveBinding = {Address(manager), Address(mgrTable), Address(lt), Address(mt), Address(emptyType),
            FixtureObjectiveOriginal, FixtureObjectiveOriginal, FixtureObjectiveState, FixtureContractEvent, FixtureMachineTransition, FixtureLegacySuccess,
            FixturePublishObjectiveActions, FixtureDestroyObjectiveActions, FixtureDestroyObjectiveValue, FixtureFreeObjectiveNode};
        Put(manager, 0, Address(mgrTable)); SetContract("7261c782-24f7-4d50-a311-90b4332c8110");
        SetObjectives({Address(legacy), Address(machine)});
        Put(legacy, 0, Address(lt)); Put(machine, 0, Address(mt));
        Put(legacy, 0x10, uint8_t{1}); Put(machine, 0x10, uint8_t{1});
        Put(legacy, 0xD0, InventoryGuid{0x12345678, 0x1ab2, 0x3cd4, {0x80,1,2,3,4,5,6,7}});
        Put(machine, 0xD0, InventoryGuid{0x90abcdef, 0x1ab2, 0x3cd4, {0x90,1,2,3,4,5,6,7}});
        Put(legacy, 0xB0, Literal("Recover the \"file\"")); Put(legacy, 0x1D8, 3); Put(legacy, 0x1E0, 1);
        Put(machine, 0xF0, 1); Put(machine, 0x1F8, Address(initial)); Put(machine, 0x178 + 0xA0, Address(node));
        Put(node, 0x20, Literal("Success")); Put(node, 0x30 + 0x20, Literal("Success")); Put(node, 0x30 + 0x18, uint8_t{1});
    }
    ~ObjectiveFixture() { ForgetHeldObjectives(); currentObjectiveFixture = nullptr; objectiveBinding = {}; completedObjectiveKey.clear(); }
    static std::string Property(const Value& result, const char* property)
    { return Text(Field(Field(Field(Field(result, "entity"), "properties"), property), "data")); }
    Value Rows()
    {
        Value request = Request();
        request.members.emplace_back("property", String(MissionObjectivesProperty));
        return json::Parse(Property(Invoke(request), MissionObjectivesProperty));
    }
    Value Complete(const std::string& id) { return Invoke(PlayerCheat(CompleteMissionObjectiveProperty, String(id))); }
};
int FixtureObjectiveState(uintptr_t objective)
{
    auto& f = *currentObjectiveFixture;
    uintptr_t flags = objective == Address(f.machine) ? Read<uintptr_t>(objective + 0x1F8) + 0x18 : objective + 0x128;
    return Read<uint8_t>(flags) ? 1 : Read<uint8_t>(flags + 1) ? 2 : 0;
}
bool FixtureObjectiveOriginal(uintptr_t objective, NativeValue* event, bool)
{
    auto& f = *currentObjectiveFixture;
    if (f.failOnExit && event->type == Address(f.normalType) && Read<uintptr_t>(objective) == Address(f.mt))
    {
        Put(f.initial, 0x19, uint8_t{1});
        *reinterpret_cast<uintptr_t*>(objective + 0x1F8) = Address(f.initial);
        return true;
    }
    if (event->type == Address(f.emptyType)) ++f.suppressedMarkerLeaks;
    else ++f.realEvents;
    return false;
}
void FixtureMachineTransition(uintptr_t machine, const ObjectiveTransition* target, NativeValue* event, void* actions, void* context)
{
    auto& f = *currentObjectiveFixture;
    Check(machine == Address(f.machine) + 0x178 && StringData(target->state) == "Success" && !target->repeat,
        "the selected machine receives its native Success transition");
    Check(event->type == Address(f.emptyType) && !event->data && Read<uint64_t>(reinterpret_cast<uintptr_t>(actions) + 16) == (1ULL << 62) &&
        !Read<uint64_t>(reinterpret_cast<uintptr_t>(context) + 24), "machine transition receives native empty input/output containers");
    ++f.transitions;
    if (f.withOutputs)
    {
        auto& output = *static_cast<std::array<uint64_t,3>*>(actions);
        output = {Address(f.normalType), Address(f.normalType), (1ULL << 62) | 1};
        auto* tree = static_cast<ObjectiveContext*>(context);
        f.actionRoot.right = &f.actionLeaf;
        tree->root = &f.actionRoot;
        tree->count = 2;
    }
    if (!f.ignoreTransition) Put(f.machine, 0x1F8, Address(f.node) + 0x30);
}
void FixturePublishObjectiveActions(uintptr_t instance, void* actions)
{
    auto& f = *currentObjectiveFixture;
    Check(instance == Address(f.machine) && ArrayView(reinterpret_cast<uintptr_t>(actions), 16, 8).count == (f.withOutputs ? 1u : 0u),
        "the game receives the selected machine's output list");
    ++f.publishedActions;
}
void FixtureDestroyObjectiveActions(void*) { ++currentObjectiveFixture->cleanedArrays; }
void FixtureDestroyObjectiveValue(void* value)
{
    auto& f = *currentObjectiveFixture;
    Check(value == &f.actionLeaf.value || value == &f.actionRoot.value, "only owned transition values are destroyed");
    ++f.destroyedValues;
}
void FixtureFreeObjectiveNode(void* slot)
{
    auto& f = *currentObjectiveFixture;
    auto* node = *static_cast<ObjectiveContextNode**>(slot);
    Check(node == (f.freedNodes ? &f.actionRoot : &f.actionLeaf), "owned transition nodes are released children first");
    ++f.freedNodes;
}
void FixtureLegacySuccess(uintptr_t instance, const NativeString* event)
{
    auto& f = *currentObjectiveFixture;
    Check(instance == Address(f.legacy) && Read<int>(instance + 0x1E0) == 3 && Read<uint8_t>(instance + 0x128) == 1 &&
        StringData(*event) == "ObjectiveSuccess", "legacy counter, committed state and native success event agree");
    ++f.legacyEvents;
}
void FixtureContractEvent(uintptr_t manager, NativeValue* event, bool filter)
{
    auto& f = *currentObjectiveFixture;
    Check(manager == Address(f.manager) && !filter, "objective completion evaluates with the active manager");
    bool readyBefore = FixtureObjectiveState(f.objectives[0]) == 1 && FixtureObjectiveState(f.objectives[1]) == 1;
    if (f.changeContractBefore) f.SetContract("bb61c782-24f7-4d50-a311-90b4332c8110");
    for (uintptr_t objective : f.objectives)
    {
        auto process = reinterpret_cast<ObjectiveEvent>(Read<uintptr_t>(Read<uintptr_t>(objective) + 45 * 8));
        NativeValue real{Address(f.normalType), &f}, copy = *event;
        process(objective, &real, true); // A nested real event still uses the original handler.
        if (f.skipTarget || !process(objective, &copy, true)) continue;
        Check(FixtureObjectiveState(objective) == 1, "the manager publishes its independently read completed state");
        ++f.publications;
    }
    bool readyAfter = FixtureObjectiveState(f.objectives[0]) == 1 && FixtureObjectiveState(f.objectives[1]) == 1;
    if (!readyBefore && readyAfter) ++f.exits;
    if (f.changeContractAfter) f.SetContract("bb61c782-24f7-4d50-a311-90b4332c8110");
    if (f.replaceHandlerAfter) f.mt[45] = reinterpret_cast<uintptr_t>(&FixtureCompetingObjectiveEvent);
}
struct FixtureObjectiveRepoRecord { InventoryGuid id; JournalValue value; };
void* FindFixtureObjectiveRecord(uintptr_t repo, uintptr_t* result, const InventoryGuid* id)
{
    auto& records = *reinterpret_cast<std::array<FixtureObjectiveRepoRecord,2>*>(repo);
    for (auto& record : records)
        if (!std::memcmp(id, &record.id, sizeof(*id))) result[0] = Address(record);
    return result;
}
void RunGlacierObjectiveTests()
{
    {
        ObjectiveFixture f;
        FixtureChallengeTree doc;
        constexpr char duck[] = "1bfa04db-6d53-4979-9e3a-eeb45925e4bf";
        constexpr char target[] = "cf92555c-364b-4e94-a96c-77852e677c0e";
        constexpr char exit[] = "07a71270-12ce-43a6-bd89-ff46cd196c6b";
        std::array<FixtureObjectiveRepoRecord,2> repo{{
            {ParseRepositoryGuid(duck), doc.Object({{"Title", doc.Text("Explosive Rubber Duck")}})},
            {ParseRepositoryGuid(target), doc.Object({{"Name", doc.Text("Selected target")}})}
        }};
        alignas(8) std::array<unsigned char,64> container{}, resource{};
        int index = 0;
        Put(container, 0, uint32_t{1}); Put(container, 8, Address(resource));
        Put(resource, 0x20, int{4}); Put(resource, 8, Address(repo));
        uintptr_t containerPointer = Address(container);
        objectiveRepoIndex = Address(index); objectiveResourceContainer = Address(containerPointer); objectiveRepoFind = FindFixtureObjectiveRecord;
        auto parent = f.legacy;
        Put(parent, 0xD0, ParseRepositoryGuid("2eb26071-b95d-48ea-a544-140315c51f07"));
        Put(parent, 0xB0, ObjectiveFixture::Literal(""));
        auto method = doc.Object({{"Type", doc.Text("killmethod_specificitem")}, {"RepositoryId", doc.Text(duck)},
            {"KillMethod", doc.Text("explosive")}, {"ObjectiveId", doc.Text("90ABCDEF-1AB2-3CD4-9001-020304050607")}});
        auto context = doc.Object({{"Targets", doc.Array({doc.Text(target)})}});
        const auto targetExpression = std::string("$($repository ") + target + ").Name";
        const auto templateText = doc.Object({{"$loc", doc.Object({{"key", doc.Text("UI_CONTRACT_GENERAL_OBJ_KILL")},
            {"data", doc.Text(targetExpression.c_str())}})}});
        Put(parent, 0x80, doc.Object({{"Definition", doc.Object({{"Context", context}})},
            {"HUDTemplate", doc.Object({{"display", templateText}})}, {"TargetConditions", doc.Array({method})}}));
        Put(f.legacy, 0x80, doc.Object({{"Exits", doc.Array({doc.Text(exit)})},
            {"HUDTemplate", doc.Object({{"display", doc.Text("Leave through the front door")}})}}));
        f.SetObjectives({Address(f.machine), Address(parent), Address(f.legacy)});
        auto list = f.Rows();
        const auto duckKey = Text(Field(list.items[0], "id")), exitKey = Text(Field(list.items[2], "id"));
        Check(Text(Field(list.items[0], "label")) == "Kill with Explosive Rubber Duck (Selected target)" &&
            Text(Field(list.items[2], "label")) == "Leave through the front door" &&
            Text(Field(list.items[2], "detail")) == exit, "real objective shapes link the exact kill condition and keep the required exit name and ID");
        Check(f.Property(f.Complete(exitKey), CompleteMissionObjectiveProperty) == exitKey &&
            FixtureObjectiveState(Address(f.machine)) == 0 && FixtureObjectiveState(Address(parent)) == 0,
            "marking the front-door objective does not complete a kill or the parent target");
        Check(f.Property(f.Complete(duckKey), CompleteMissionObjectiveProperty) == duckKey &&
            FixtureObjectiveState(Address(parent)) == 0 && f.publications == 2,
            "marking the rubber-duck condition confirms its own ID and leaves the target active");
        objectiveRepoIndex = objectiveResourceContainer = 0; objectiveRepoFind = nullptr;
    }
    {
        ObjectiveFixture f;
        FixtureChallengeTree doc;
        constexpr char parisGate[] = "757442c5-ce14-412e-aa56-d40e9bfad07e";
        constexpr char bankEntrance[] = "07a71270-12ce-43a6-bd89-ff46cd196c6b";
        const auto details = [&](uint32_t sceneHigh, uint32_t sceneLow, const char* exit)
        {
            Put(f.scene.context, 0x60, std::array<uint32_t, 2>{sceneHigh, sceneLow});
            Put(f.legacy, 0x80, doc.Object({{"Exits", doc.Array({doc.Text(exit)})},
                {"HUDTemplate", doc.Object({{"display", doc.Text("Only one exit is active for the mission.")}})}}));
            f.SetObjectives({Address(f.legacy)});
            const auto list = f.Rows();
            return Text(Field(list.items[0], "detail"));
        };
        Check(details(0x00A29AD0, 0xB46C7795, parisGate) == std::string("Paris Main Gate / front door - ") + parisGate,
            "the real Paris main gate has a searchable front-door name and keeps its authored UUID");
        Check(details(0x00CBAACE, 0xE868D00C, bankEntrance) == std::string("New York Bank Main Entrance / front door - ") + bankEntrance,
            "the real New York bank entrance has a searchable front-door name and keeps its authored UUID");
        Check(details(0x00A29AD0, 0xB46C7795, bankEntrance) == bankEntrance &&
            details(0x00CBAACE, 0xE868D00C, parisGate) == parisGate,
            "another scene reusing a known exit ID does not borrow its name");
        constexpr char alternate[] = "33032ec4-e2c9-4e98-837a-0347fdc3faf7";
        Check(details(0x00A29AD0, 0xB46C7795, alternate) == alternate,
            "an unmapped placement in a known map keeps its actual exit ID");
    }
    {
        ObjectiveFixture f;
        FixtureChallengeTree doc;
        const auto ongoing = doc.Object({{"ExitDisabled", doc.Object({{"Transition", doc.Text("Failure")}})}});
        const auto record = doc.Object({{"Definition", doc.Object({{"States", doc.Object({{"Success", ongoing}})}})}});
        Put(f.machine, 0x80, record);
        Put(f.machine, 0x1F8, Address(f.node) + 0x30);
        auto other = f.machine;
        Put(other, 0xD0, ParseRepositoryGuid("23db36fb-904e-42ec-bfea-a1c6b2e26e7c"));
        f.SetObjectives({Address(f.legacy), Address(f.machine), Address(other)});
        auto rows = f.Rows();
        const auto key = Text(Field(rows.items[1], "id"));
        Check(Field(rows.items[1], "canRetain").boolean && !rows.items[1].Find("retained") &&
            Text(Field(rows.items[1], "state")) == "Completed", "a provisional Success can be explicitly selected");
        f.Complete(key); f.Complete(key);
        rows = f.Rows();
        Check(Field(rows.items[1], "retained").boolean && !rows.items[2].Find("retained") &&
            f.publications == 0 && f.transitions == 0, "retaining an already achieved condition cannot replay its completion");
        auto event = reinterpret_cast<ObjectiveEvent>(f.mt[45]);
        NativeValue wrongExit{Address(f.normalType), &f};
        f.failOnExit = true;
        Check(!event(Address(f.machine), &wrongExit, true) && FixtureObjectiveState(Address(f.machine)) == 1 &&
            event(Address(other), &wrongExit, true) && Read<uintptr_t>(Address(other) + 0x1F8) == Address(f.initial),
            "mission-finalization event leaves the selected required exit at native Success and can fail a sibling of the same class");
        f.failOnExit = false;
        f.Complete(Text(Field(rows.items[0], "id")));
        Check(f.mt[45] == reinterpret_cast<uintptr_t>(RetainedMachineEvent), "another completion restores the retained handler");
        f.failOnExit = true;
        f.SetContract("bb61c782-24f7-4d50-a311-90b4332c8110");
        Check(event(Address(f.machine), &wrongExit, true) && FixtureObjectiveState(Address(f.machine)) == 2,
            "another contract can reuse the exact objective pointer and GUID without inheriting the selection");
        f.SetContract("7261c782-24f7-4d50-a311-90b4332c8110");
        Put(f.machine, 0x1F8, Address(f.node) + 0x30);
        Put(f.scene.context, 0x178, int{7}); SampleScene();
        bool heldDuringExit = !event(Address(f.machine), &wrongExit, true) && FixtureObjectiveState(Address(f.machine)) == 1;
        Put(f.scene.context, 0x178, int{8}); SampleScene();
        Check(heldDuringExit && f.mt[45] == reinterpret_cast<uintptr_t>(FixtureObjectiveOriginal) && heldObjectives.empty(),
            "finalization holds through scene teardown and the next playable scene releases the original handler");
    }
    {
        ObjectiveFixture f;
        auto list = f.Rows();
        Check(list.items.size() == 2 && Text(Field(list.items[0], "label")) == "Recover the \"file\"" &&
            Text(Field(list.items[1], "label")) == "Secondary objective 2", "objective list escapes authored labels and names unnamed tasks");
        auto first = Text(Field(list.items[0], "id")), second = Text(Field(list.items[1], "id"));
        Check(first.find("12345678-1ab2-3cd4-8001-020304050607") != std::string::npos &&
            Text(Field(list.items[1], "state")) == "Active", "selection uses mission identity and canonical objective GUID");
        Check(f.Property(f.Complete(second), CompleteMissionObjectiveProperty) == second && f.publications == 1 &&
            f.transitions == 1 && !f.legacyEvents && !f.exits, "selected machine completes once and other objectives stay active");
        Check(f.Property(f.Complete(second), CompleteMissionObjectiveProperty) == second && f.publications == 1,
            "an already completed selected task is idempotent");
        Check(f.Property(f.Complete(first), CompleteMissionObjectiveProperty) == first && f.publications == 2 && f.exits == 1 &&
            f.legacyEvents == 1 && f.realEvents == 4 && f.suppressedMarkerLeaks == 0, "normal manager publishes final exit change and only real events pass through");
        Check(f.lt[45] == reinterpret_cast<uintptr_t>(FixtureObjectiveOriginal) && f.mt[45] == f.lt[45] && currentObjectiveEvaluation == nullptr,
            "both normal game handlers restored after the command");
        Reject([&] { Invoke(PlayerCheat(MissionObjectivesProperty, String("[]"))); }, "read-only");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[1], "id"));
        Put(f.node, 0x30 + 0x1A, uint8_t{1});
        f.withOutputs = true;
        Check(f.Property(f.Complete(key), CompleteMissionObjectiveProperty) == key &&
            f.publishedActions == 1 && f.cleanedArrays == 1 && f.destroyedValues == 2 && f.freedNodes == 2,
            "timed Success publishes its engine-owned actions and releases every expression value and allocation");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[1], "id"));
        Put(f.node, 0x30 + 0x1A, uint8_t{0});
        f.ignoreTransition = true;
        Reject([&] { f.Complete(key); }, "did not confirm");
        Check(!f.publications && f.transitions == 1 && f.mt[45] == reinterpret_cast<uintptr_t>(FixtureObjectiveOriginal),
            "no successful receipt or publication for an ignored transition");
        f.ignoreTransition = false; f.changeContractBefore = true;
        Reject([&] { f.Complete(key); }, "did not confirm");
        Check(f.transitions == 1, "in-flight contract replacement is refused inside the native evaluation");
        Reject([&] { f.Complete(key); }, "another scene or contract");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[0], "id"));
        f.skipTarget = true; Reject([&] { f.Complete(key); }, "did not confirm");
        Check(f.publications == 0 && f.legacyEvents == 0, "filtered objectives cannot produce false receipts");
        f.skipTarget = false; f.changeContractAfter = true;
        Reject([&] { f.Complete(key); }, "another scene or contract");
        Check(f.publications == 1 && completedObjectiveKey.empty(), "post-event scene/contract changes suppress the receipt without replay");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[1], "id"));
        Put(f.initial, 0x19, uint8_t{1});
        Check(Text(Field(f.Rows().items[1], "state")) == "Failed" &&
            f.Property(f.Complete(key), CompleteMissionObjectiveProperty) == key, "a failed condition still loaded by the game can be achieved");
        Put(f.legacy, 0x129, uint8_t{1});
        auto legacyKey = Text(Field(f.Rows().items[0], "id"));
        Check(f.Property(f.Complete(legacyKey), CompleteMissionObjectiveProperty) == legacyKey && !Read<uint8_t>(Address(f.legacy) + 0x129),
            "recovering a legacy counter clears its failure flag and emits its native success");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[1], "id"));
        Put(f.machine, 0x178 + 0xA0, uintptr_t{0});
        Reject([&] { f.Complete(key); }, "no completable state");
        Put(f.legacy, 0xD0, Read<InventoryGuid>(Address(f.machine) + 0xD0));
        Reject([&] { f.Complete(key); }, "duplicated");
        Check(f.publications == 0, "unsupported and duplicate selections invoke no game transition");
    }
    {
        ObjectiveFixture f;
        fixtureUnlistedObjectiveTable[45] = reinterpret_cast<uintptr_t>(&FixtureObjectiveOriginal);
        Put(f.machine, 0, Address(fixtureUnlistedObjectiveTable));
        Put(f.legacy, 0xB0, NativeString{0x80000004u, 0, 1});
        auto rows = f.Rows();
        Check(Text(Field(rows.items[0], "label")) == "Primary objective 1" && Text(Field(rows.items[0], "state")) == "Active" &&
            Text(Field(rows.items[1], "state")) == "Unavailable" && Text(Field(rows.items[1], "id")).empty(),
            "bad briefing metadata and an unknown sibling preserve the healthy selection");
        auto key = Text(Field(rows.items[0], "id"));
        Check(f.Property(f.Complete(key), CompleteMissionObjectiveProperty) == key && f.publications == 1 &&
            f.suppressedMarkerLeaks == 0 && f.realEvents == 2 && fixtureUnlistedObjectiveTable[45] == reinterpret_cast<uintptr_t>(&FixtureObjectiveOriginal),
            "quarantined sibling receives real events and retains its original interface handler");
        Put(f.legacy, 0, Address(fixtureUnlistedObjectiveTable));
        rows = f.Rows();
        Check(rows.items.size() == 2 && Text(Field(rows.items[0], "label")).find("unsupported") != std::string::npos,
            "a wholly unsupported contract explains its rows");
    }
    {
        ObjectiveFixture f;
        auto key = Text(Field(f.Rows().items[1], "id"));
        f.replaceHandlerAfter = true;
        Reject([&] { f.Complete(key); }, "Another component changed");
        Check(f.lt[45] == reinterpret_cast<uintptr_t>(&FixtureObjectiveOriginal) &&
            f.mt[45] == reinterpret_cast<uintptr_t>(&FixtureCompetingObjectiveEvent) && !currentObjectiveEvaluation,
            "cleanup attempts every slot and preserves a competing hook after a restoration failure");
    }
}
