// Owned movement controller and pre-collision proposals for the qualified hook.
unsigned fixtureLocomotionCalls = 0;
Matrix fixtureLocomotionOutput{};
void FixtureLocomotionStep(uintptr_t, const Matrix*, Matrix* proposed, const int64_t*)
{
    ++fixtureLocomotionCalls;
    *proposed = fixtureLocomotionOutput;
}

void TestQualifiedPlayerSpeed()
{
    Scene scene(2); scene.AddPlayerCheats();
    std::array<uintptr_t, 11> slots{};
    std::array<unsigned char, 0x1900> heroController{}, secondController{};
    const uintptr_t first = Address(scene.objects[0]);
    const uintptr_t other = Address(scene.objects[1]);
    const uintptr_t original = reinterpret_cast<uintptr_t>(&FixtureLocomotionStep);
    slots[10] = original;
    locomotionVtable = Address(slots); locomotionSlot = locomotionVtable + 0x50;
    originalLocomotionStep = &FixtureLocomotionStep;
    normalMovementCaller = 0x123456; alternateMovementCaller = 0x654321;
    Put(heroController, 0, locomotionVtable); Put(heroController, 0x38, first);
    Put(secondController, 0, locomotionVtable); Put(secondController, 0x38, other);
    Put(scene.objects[0], 0xAA0, Address(heroController)); Put(scene.objects[1], 0xAA0, Address(secondController));

    auto set = [](double multiplier) { return Invoke(PlayerCheat(PlayerSpeedProperty, Numeric(multiplier))); };
    auto prop = [](const char* name)
    {
        const auto result = Invoke(Request());
        return Real(Field(Field(Field(Field(result, "entity"), "properties"), name), "data"));
    };
    Matrix from{};
    from.values[0] = from.values[5] = from.values[10] = from.values[15] = 1.0f;
    from.values[12] = 24.0f; from.values[13] = -8.0f; from.values[14] = 52.0f;
    fixtureLocomotionOutput = from;
    fixtureLocomotionOutput.values[12] += 0.0625f;
    fixtureLocomotionOutput.values[13] -= 0.03125f;
    fixtureLocomotionOutput.values[14] += 0.015625f;
    int64_t frameTicks = 16384;
    auto step = [&](uintptr_t caller, uintptr_t controller)
    {
        Matrix result{}; unsigned calls = fixtureLocomotionCalls;
        DispatchLocomotionStep(caller, controller, &from, &result, &frameTicks);
        Check(fixtureLocomotionCalls == calls + 1, "each movement dispatch executes the original controller exactly once");
        return result;
    };
    auto normalStep = [&] { return step(normalMovementCaller, Address(heroController)); };

    Check(prop(PlayerSpeedProperty) == 1.0 && slots[10] == original, "default player movement requires no installed hook");
    Reject([&] { set(0); }, "between 0.5x and 3x");
    Reject([&] { set(3.01); }, "between 0.5x and 3x");
    auto enabled = set(2.0);
    Check(slots[10] == reinterpret_cast<uintptr_t>(&PlayerLocomotionHook) &&
        Real(Field(Field(Field(Field(enabled, "entity"), "properties"), PlayerSpeedProperty), "data")) == 2.0,
        "the named player operation installs the qualified slot and reports the chosen multiplier");
    Matrix expected = fixtureLocomotionOutput;
    expected.values[12] = 24.125f; expected.values[13] = -8.0625f;
    Check(ExactMatrix(normalStep(), expected), "the game receives doubled normal horizontal walking translation with original height and orientation");
    Check(ExactMatrix(step(alternateMovementCaller, Address(heroController)), expected), "the second qualified movement call scales its proposed step too");
    Check(prop(PlayerSpeedStepsProperty) == 2.0, "status counts actual modified locomotion results");
    Check(ExactMatrix(step(0x123457, Address(heroController)), fixtureLocomotionOutput), "other callers preserve their proposed transforms");
    Check(ExactMatrix(step(normalMovementCaller, Address(secondController)), fixtureLocomotionOutput), "another character using this class keeps its normal movement");
    for (const size_t offset : {0x1762u, 0x1828u, 0x1620u})
    {
        Put(heroController, offset, uint8_t{1});
        Check(ExactMatrix(normalStep(), fixtureLocomotionOutput), "scripted movement, overrides and alignment pass through");
        Put(heroController, offset, uint8_t{0});
    }
    auto ordinary = fixtureLocomotionOutput;
    fixtureLocomotionOutput.values[12] += 5.0f;
    Check(ExactMatrix(normalStep(), fixtureLocomotionOutput), "teleport-sized displacements pass through");
    fixtureLocomotionOutput = ordinary; fixtureLocomotionOutput.values[14] += 1.0f;
    Check(ExactMatrix(normalStep(), fixtureLocomotionOutput), "steep vertical transitions pass through");
    fixtureLocomotionOutput = from;
    Check(ExactMatrix(normalStep(), from), "stationary 47 remains in place");
    fixtureLocomotionOutput = ordinary; set(0.5);
    expected = ordinary; expected.values[12] = 24.03125f; expected.values[13] = -8.015625f;
    Check(ExactMatrix(normalStep(), expected), "the adjusted setting halves only the walking displacement");
    set(1.0);
    Check(slots[10] == original && ExactMatrix(normalStep(), ordinary), "reset restores the game's original slot and displacement");
    slots[10] = reinterpret_cast<uintptr_t>(&FixtureCamera);
    Reject([&] { set(1.5); }, "Another component");
    Check(slots[10] == reinterpret_cast<uintptr_t>(&FixtureCamera) && prop(PlayerSpeedProperty) == 1.0, "a foreign hook is preserved and an unsuccessful activation stays off");
    slots[10] = original; set(1.5);
    Put(scene.context, 0x178, int{7});
    Check(ExactMatrix(normalStep(), ordinary), "a scene transition disables movement adjustment before the next frame");
    Frame(nullptr);
    Check(slots[10] == original && !std::atomic_load(&playerSpeedSelection), "scene invalidation releases the slot and selected player");
    locomotionSlot = locomotionVtable = normalMovementCaller = alternateMovementCaller = 0;
    originalLocomotionStep = nullptr;
}
