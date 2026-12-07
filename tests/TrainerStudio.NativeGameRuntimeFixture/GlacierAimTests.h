// Included after GlacierMagazineTests.h. The simulated firing decisions use
// the same active owner, call sites, virtual slots and cooldown arithmetic.
int fixtureSpreadReads = 0, fixtureIntervalReads = 0;
float fixtureInterval = 0.24f;
float FixtureSpreadGetter(uintptr_t, float factor, unsigned char projectile)
{
    ++fixtureSpreadReads;
    return factor * (projectile ? 0.25f : 0.5f);
}
float FixtureIntervalGetter(uintptr_t)
{
    ++fixtureIntervalReads;
    return fixtureInterval;
}

void TestQualifiedWeaponHandling()
{
    MagazineFixture fixture;
    std::array<uintptr_t, 80> slots{};
    std::copy(fixture.gunTable.begin(), fixture.gunTable.end(), slots.begin());
    firearmVtable = Address(slots);
    for (size_t i = 1; i < fixture.scene.objects.size(); ++i)
        Put(fixture.scene.objects[i], FirearmOffset, firearmVtable);
    slots[78] = reinterpret_cast<uintptr_t>(&FixtureSpreadGetter);
    slots[60] = reinterpret_cast<uintptr_t>(&FixtureIntervalGetter);
    spreadRule.slot = firearmVtable + 78 * 8; spreadRule.original = slots[78]; spreadRule.hook = reinterpret_cast<uintptr_t>(&PlayerSpreadHook);
    rapidFireRule.slot = firearmVtable + 60 * 8; rapidFireRule.original = slots[60]; rapidFireRule.hook = reinterpret_cast<uintptr_t>(&PlayerFireIntervalHook);
    projectileSpreadCaller = 0x1010;
    firingIntervalCallers = {0x2010, 0x2020, 0x2030, 0x2040};
    fixtureSpreadReads = fixtureIntervalReads = 0;
    fixtureInterval = 0.24f;
    auto set = [](const char* name, bool on) { return Invoke(PlayerCheat(name, Boolean(on))); };
    auto spread = [&](size_t gun) { return DispatchPlayerSpread(projectileSpreadCaller, fixture.Gun(gun), 0.8f, 1); };
    auto interval = [&](size_t gun) { return DispatchPlayerFireInterval(firingIntervalCallers[0], fixture.Gun(gun)); };
    auto prop = [](const Value& snapshot, const char* key) -> const Value& { return Field(Field(Field(Field(snapshot, "entity"), "properties"), key), "data"); };

    Check(spread(1) == 0.2f && interval(1) == 0.24f, "unselected firearm uses its original spread and firing delay");
    set(NoSpreadProperty, true);
    Check(slots[78] == spreadRule.hook && slots[60] == rapidFireRule.original, "weapon spread owns only its qualified slot");
    Check(spread(1) == 0 && spread(2) == 0 && spread(3) == 0.2f, "player shot spread is zero across two guns while an NPC fires normally");
    auto foreignSpread = reinterpret_cast<SpreadGetter>(slots[78]);
    Check(foreignSpread(fixture.Gun(1), 0.8f, 1) == 0.2f &&
        DispatchPlayerSpread(projectileSpreadCaller, fixture.Gun(1), 0.8f, 0) == 0.4f,
        "foreign callers and other query modes retain the original spread calculation");
    set(RapidFireProperty, true);
    const int previousReads = fixtureIntervalReads;
    for (uintptr_t caller : firingIntervalCallers)
        Check(DispatchPlayerFireInterval(caller, fixture.Gun(2)) == 0.12f, "each qualified firing path uses the shortened positive cooldown");
    Check(fixtureIntervalReads == previousReads + 4, "each firing lookup invokes the original engine getter exactly once");
    Check(0.18f > interval(1) && 0.18f < interval(3), "the player can fire again before the NPC's normal cooldown expires");
    auto foreignInterval = reinterpret_cast<IntervalGetter>(slots[60]);
    Check(foreignInterval(fixture.Gun(1)) == 0.24f, "non-firing interval reads retain original values");
    fixtureInterval = 0;
    Check(interval(1) == 0, "a zero duration sentinel passes through");
    fixtureInterval = 0.24f;
    Put(fixture.scene.objects[1], 0x358, uintptr_t{0});
    Check(spread(1) == 0.2f && interval(1) == 0.24f, "a dropped gun immediately loses both effects");
    Put(fixture.scene.objects[3], 0x358, Address(fixture.scene.objects[0]) + 8);
    Check(spread(3) == 0 && interval(3) == 0.12f, "a newly acquired gun receives both effects");
    const auto status = Invoke(Request());
    Check(prop(status, NoSpreadProperty).boolean && prop(status, RapidFireProperty).boolean &&
        Real(prop(status, spreadRule.counter)) == 3 && Real(prop(status, rapidFireRule.counter)) == 6,
        "status reads separate active selections and matched engine query counts");
    auto old = Field(status, "entity");
    auto rate = [&](double multiplier) { return Invoke(PlayerCheat(FireRateProperty, Numeric(multiplier))); };
    Check(Real(prop(status, FireRateProperty)) == 2.0, "the legacy toggle selects double fire rate");
    rate(5.0);
    Check(std::abs(interval(2) - 0.048f) < 0.00001f && interval(1) == fixtureInterval,
        "500 percent gives one fifth of the cooldown on an owned gun only");
    auto slower = rate(0.25);
    Check(Real(prop(slower, FireRateProperty)) == 0.25 && interval(3) == 0.96f,
        "changing an enabled selection immediately applies the slower rate to the switched gun");
    Reject([&] { rate(0); }, "25% and 500%"); Reject([&] { rate(5.1); }, "25% and 500%");
    Check(interval(2) == 0.96f, "invalid rates preserve the active selection");
    auto normal = rate(1.0);
    Check(slots[60] == rapidFireRule.original && interval(2) == fixtureInterval && Real(prop(normal, FireRateProperty)) == 1.0,
        "100 percent restores the original getter and normal read-back");
    set(RapidFireProperty, true);
    set(NoSpreadProperty, false);
    Check(spread(3) == 0.2f && interval(3) == 0.12f, "disabling one firearm effect preserves its sibling");
    Put(fixture.scene.context, 0x60, uint64_t{8765});
    Check(interval(3) == 0.24f, "a changed scene passes through before engine frame cleanup");
    Frame(nullptr);
    Check(slots[78] == spreadRule.original && slots[60] == rapidFireRule.original &&
        !std::atomic_load(&rapidFireRule.selection), "scene transition releases the remaining hook");
    Reject([&] { Invoke(ForSnapshot(PlayerCheat(NoSpreadProperty, Boolean(true)), old)); }, "runtime session changed");
    slots[78] = reinterpret_cast<uintptr_t>(&FixtureMagazineGetter);
    Reject([&] { set(NoSpreadProperty, true); }, "Another component changed");
    Check(slots[78] == reinterpret_cast<uintptr_t>(&FixtureMagazineGetter), "a foreign firearm slot was preserved");
    slots[78] = spreadRule.original;
    authorized = false;
    Reject([&] { set(RapidFireProperty, true); }, "authorization expired");
    Check(slots[60] == rapidFireRule.original, "an expired request did not install the cooldown hook");
    authorized = true;
    Check(fixtureSpreadReads == 9, "each spread request invokes the engine once");
    spreadRule.slot = rapidFireRule.slot = 0;
    spreadRule.original = rapidFireRule.original = 0;
    spreadRule.hook = rapidFireRule.hook = 0;
    projectileSpreadCaller = 0; firingIntervalCallers = {};
}
