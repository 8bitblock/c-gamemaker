// Surveillance detects the local ZHitman5 and records a visibility byte at
// camera+0x100. Its manager consumes that byte through the camera's +0x20
// interface. Neither control path below writes the recorder/evidence store.
constexpr char CameraUndetectedProperty[] = "trainer.CameraUndetected";
constexpr char CameraChecksProperty[] = "trainer.CameraChecksFiltered";
constexpr char CameraStatusProperty[] = "trainer.CameraStatus";
using CameraVisibilityGetter = bool(*)(uintptr_t);
NpcPerceptionGate cameraPlayerGate{};
CameraVisibilityGetter originalCameraGetter = nullptr;
uintptr_t cameraGetterSlot = 0, cameraManagerCaller = 0;
std::atomic<bool> cameraQueryFilter{false};
std::atomic<uint64_t> cameraChecks{0};
bool cameraSlotOwned = false, cameraCleanupFailed = false;
uint64_t cameraCheatScene = 0;
std::string cameraBindingError;

bool DispatchCameraVisibility(uintptr_t caller, uintptr_t cameraView)
{
    if (caller == cameraManagerCaller && cameraQueryFilter.load(std::memory_order_acquire))
    {
        cameraChecks.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    return originalCameraGetter(cameraView);
}
__declspec(noinline) bool CameraVisibilityHook(uintptr_t cameraView)
{
    return DispatchCameraVisibility(reinterpret_cast<uintptr_t>(_ReturnAddress()), cameraView);
}
void ChangeCameraSlot(bool enabled)
{
    uintptr_t original = reinterpret_cast<uintptr_t>(originalCameraGetter);
    uintptr_t hook = reinterpret_cast<uintptr_t>(&CameraVisibilityHook);
    uintptr_t expected = cameraSlotOwned ? hook : original;
    if (Read<uintptr_t>(cameraGetterSlot) != expected) Fail("Another component changed the camera visibility getter.");
    if (cameraSlotOwned == enabled) return;
    ExchangeHookSlot(cameraGetterSlot, expected, enabled ? hook : original);
    cameraSlotOwned = enabled;
}
void ChangeCameraShield(bool enable, const std::function<void()>& check)
{
    if (!cameraGetterSlot || !originalCameraGetter || !cameraPlayerGate.start)
        Fail(cameraBindingError.empty() ? "The camera visibility controls are unavailable." : cameraBindingError);
    const bool priorGate = cameraPlayerGate.owned, priorSlot = cameraSlotOwned;
    const bool priorFilter = cameraQueryFilter.load(std::memory_order_acquire);
    if (!NpcGateMatches(cameraPlayerGate, priorGate)) Fail("Another component changed the camera's player visibility decision.");
    if (Read<uintptr_t>(cameraGetterSlot) != (priorSlot ? reinterpret_cast<uintptr_t>(&CameraVisibilityHook) : reinterpret_cast<uintptr_t>(originalCameraGetter)))
        Fail("Another component changed the camera visibility getter.");
    try
    {
        check();
        ChangeNpcGate(cameraPlayerGate, enable);
        check();
        ChangeCameraSlot(enable);
        check();
        if (enable && !priorFilter) cameraChecks.store(0, std::memory_order_relaxed);
        cameraQueryFilter.store(enable, std::memory_order_release);
        cameraCleanupFailed = false;
    }
    catch (...)
    {
        bool restored = true;
        try { if (cameraSlotOwned != priorSlot) ChangeCameraSlot(priorSlot); } catch (...) { restored = false; }
        try
        {
            RestoreNpcProtection(cameraPlayerGate);
            if (cameraPlayerGate.owned != priorGate) ChangeNpcGate(cameraPlayerGate, priorGate);
        }
        catch (...) { restored = false; }
        if (!restored)
        {
            cameraCleanupFailed = true; cameraQueryFilter.store(false, std::memory_order_release);
            Fail("Camera recovery encountered a conflicting change. Restart HITMAN to restore normal surveillance.");
        }
        throw;
    }
}
void SetCameraUndetected(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    if (value.kind != Kind::Bool) Fail("Camera undetected needs an On or Off value.");
    if (!QualifiedCurrentHitman(entity, Interfaces(entity))) Fail("Choose the current local Agent 47 for camera undetected.");
    BeforeMutation(job, entity, generation);
    ChangeCameraShield(value.boolean, [&] { CheckJob(job); });
    cameraCheatScene = value.boolean ? sceneSerial : 0;
}
void AddCameraCheatProperties(Value& values, const Entity& entity, const std::vector<Interface>& interfaces)
{
    if ((!cameraPlayerGate.start && cameraBindingError.empty()) || !QualifiedCurrentHitman(entity, interfaces)) return;
    if (values.Find(CameraUndetectedProperty) || values.Find(CameraChecksProperty) || values.Find(CameraStatusProperty))
        Fail("An engine property conflicts with a reserved camera control.");
    bool verified = false;
    if (cameraPlayerGate.owned && cameraSlotOwned && cameraQueryFilter.load(std::memory_order_acquire))
    {
        try { verified = NpcGateMatches(cameraPlayerGate, true) && Read<uintptr_t>(cameraGetterSlot) == reinterpret_cast<uintptr_t>(&CameraVisibilityHook); }
        catch (const std::exception&) { /* The rest of the player snapshot remains usable. */ }
    }
    std::string status = cameraBindingError;
    if (status.empty()) status = cameraCleanupFailed || ((cameraSlotOwned || cameraPlayerGate.owned) && !verified)
        ? "A camera instruction or getter changed. Restart HITMAN to restore normal surveillance." : "Ready";
    values.members.emplace_back(CameraUndetectedProperty, Object({{"type", String("bool")}, {"data", Boolean(verified)}}));
    values.members.emplace_back(CameraChecksProperty, Object({{"type", String("uint64")}, {"data", Numeric(verified ? cameraChecks.load(std::memory_order_relaxed) : uint64_t{0})}}));
    values.members.emplace_back(CameraStatusProperty, Object({{"type", String("ZString")}, {"data", String(status)}}));
}
void CameraCheatFrame(bool sceneError) noexcept
{
    if (!cameraCheatScene || (!sceneError && sceneStage == 8 && cameraCheatScene == sceneSerial)) return;
    cameraCheatScene = 0;
    cameraQueryFilter.store(false, std::memory_order_release);
    if (cameraSlotOwned) try { ChangeCameraSlot(false); } catch (...) { cameraCleanupFailed = true; }
    if (cameraPlayerGate.owned) try { ChangeNpcGate(cameraPlayerGate, false); } catch (...) { cameraCleanupFailed = true; }
}
void InitializeCameraCheat()
{
    try
    {
        // Primary SDK callback signatures, exact local-player query, both
        // normal visibility transitions, and the manager's cached query.
        Anchor(0x45CFC0, "40554156488D6C24884881EC78010000");
        Anchor(0x45D0AC, "488B8EA80000004885C90F8458060000488D158DA11C044C89AC2468010000E8005DAB004C8BE84885C00F8430060000");
        Anchor(0x45D34D, "85C0744D4180BE00010000007410498BCE41C6860001000000E875F3FFFF");
        Anchor(0x45D6AA, "40387D9E49897E600F94C0413A8600010000740F498BCE41888600010000E813F0FFFF");
        Anchor(0x45D6D9, "4180BE00010000007410498BCE41C6860001000000E8EDEFFFFF");
        Anchor(0x45E970, "48894C2408554156488DAC2458EEFFFF");
        Anchor(0x45EE1B, "498BCEE8AD290000");
        Anchor(0x461953, "488B4CF0284883C1204889442420488B01FF502841807CF71800888424F0000000");
        Anchor(0x46199E, "84C00F84D2010000488B0D13CECF02");
        Anchor(0x461B9E, "41807C243400744080BC24F0000000007436");
        Anchor(0x45CB10, "0FB681E0000000C3");
        const uintptr_t table = imageBase + 0x1DF3BC0;
        const uintptr_t locator = imageBase + 0x2029780;
        if (Read<uintptr_t>(table - 8) != locator || Read<uint32_t>(locator + 4) != 0x20 ||
            Read<uint32_t>(locator + 12) != 0x25518A8 || CString(imageBase + 0x25518A8 + 16, 64) != ".?AVZSecuritySystemCamera@@" ||
            Read<uintptr_t>(table + 0x28) != imageBase + 0x45CB10)
            Fail("The current camera class or visibility getter differs from this trainer's supported layout.");
        // TEST EAX,EAX clears OF. Changing JE to JO selects the existing
        // no-sight path for either input, including when 47 is initially seen.
        BindPerceptionGate(cameraPlayerGate, imageBase + 0x45D34D, 2, 30, 0x74, 0x70);
        originalCameraGetter = reinterpret_cast<CameraVisibilityGetter>(imageBase + 0x45CB10);
        cameraGetterSlot = table + 0x28; cameraManagerCaller = imageBase + 0x461967;
        cameraBindingError.clear();
    }
    catch (const std::exception& error)
    {
        // An unavailable optional camera feature cannot disable ammo, movement,
        // ordinary player inspection or any of the existing trainer controls.
        cameraPlayerGate = {}; cameraGetterSlot = cameraManagerCaller = 0; originalCameraGetter = nullptr;
        cameraBindingError = error.what();
    }
}
