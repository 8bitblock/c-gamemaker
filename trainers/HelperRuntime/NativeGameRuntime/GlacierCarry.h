// The outfit classifies a carried item with two predicates. Its ordinary-item
// result requires both to return false (see the classifier at RVA 3FE8B0).
// Both predicates have a null-item exit before either outfit policy runs.
// TEST RCX,RCX -> CMP RCX,RCX selects that exit without changing the item,
// outfit data or register contents. The existing instruction length is kept.
constexpr char UnrestrictedCarryProperty[] = "trainer.UnrestrictedCarry";
constexpr char CarryRecoveryProperty[] = "trainer.CarryRecoveryNeeded";
constexpr unsigned char CarryTestOpcode = 0x85;
constexpr unsigned char CarryCompareOpcode = 0x39;
constexpr size_t CarryOpcodeIndex = 5;
constexpr size_t CarryWindowSize = 13;
std::array<NpcPerceptionGate, 2> carryPredicates{};
uint64_t carryScene = 0;
bool carryCleanupFailed = false;

bool CarryEnabled()
{
    return std::all_of(carryPredicates.begin(), carryPredicates.end(), [](const auto& predicate)
    {
        return predicate.owned && NpcGateMatches(predicate, true);
    });
}

void AddCarryProperties(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if (!carryPredicates.front().start || !QualifiedCurrentHitman(entity, interfaces)) return;
    if (values.Find(UnrestrictedCarryProperty) || values.Find(CarryRecoveryProperty))
        Fail("A native property conflicts with the trainer's item carry switch.");
    bool active = false;
    try { active = CarryEnabled(); }
    catch (const std::exception&) { return; }
    values.members.emplace_back(UnrestrictedCarryProperty, Object({{"type", String("bool")}, {"data", Boolean(active)}}));
    const bool partiallyActive = !active && std::any_of(carryPredicates.begin(), carryPredicates.end(), [](const auto& site) { return site.owned; });
    values.members.emplace_back(CarryRecoveryProperty, Object({{"type", String("bool")}, {"data", Boolean(carryCleanupFailed || partiallyActive)}}));
}

void SetUnrestrictedCarry(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    if (value.kind != Kind::Bool) Fail("Unrestricted item carry accepts a bool value.");
    if (!carryPredicates.front().start || !QualifiedCurrentHitman(entity, Interfaces(entity)))
        Fail("Unrestricted item carry requires the qualified local player in a mission.");
    BeforeMutation(job, entity, generation);
    try { ChangePerceptionGates(carryPredicates, value.boolean, [&] { CheckJob(job); }); }
    catch (...)
    {
        if (std::any_of(carryPredicates.begin(), carryPredicates.end(), [](const auto& site) { return site.owned; }))
            carryScene = sceneSerial;
        throw;
    }
    carryScene = value.boolean ? sceneSerial : 0;
    carryCleanupFailed = false;
}

void CarryFrame(bool sceneError) noexcept
{
    if (!carryScene || (!sceneError && carryScene == sceneSerial && sceneStage == 8)) return;
    carryScene = 0;
    // Release the unmodified site even if another module has changed the other.
    for (auto& site : carryPredicates) if (site.owned || site.protectionToRestore)
    {
        try { ChangeNpcGate(site, false); }
        catch (const std::exception&) { carryCleanupFailed = true; }
    }
}

void InitializeCarry()
{
    // Each complete load/test/jump sequence and the real false exit are bound
    // to this executable. The second predicate covers the alternate policy.
    Anchor(0x3FDF7A, "488B4A084885C90F847A070000803D7EEBD502000F854C060000");
    Anchor(0x3FE701, "32C04C8D9C2490000000");
    Anchor(0x3FE740, "488B4A084885C90F844A010000803DB8E3D502000F843D010000");
    Anchor(0x3FE897, "488B74246832C04883C4505FC3");
    Anchor(0x3FDFA5, "4180BD9C010000000F8420030000498D8DD0010000");
    Anchor(0x3FE2D3, "498D8DA0010000");
    Anchor(0x3FE8C8, "E883F6FFFF84C07524448BC3488BD7488BCEE851FEFFFF84C07512B001");
    Anchor(0x6F676A, "E8E177D0FF84C07407BB02000000EB17488B4D08448BC7488BD6E8A77FD0FF33DB84C0490F45DC");
    BindPerceptionGate(carryPredicates[0], imageBase + 0x3FDF7A, CarryOpcodeIndex, CarryWindowSize, CarryTestOpcode, CarryCompareOpcode);
    BindPerceptionGate(carryPredicates[1], imageBase + 0x3FE740, CarryOpcodeIndex, CarryWindowSize, CarryTestOpcode, CarryCompareOpcode);
}
