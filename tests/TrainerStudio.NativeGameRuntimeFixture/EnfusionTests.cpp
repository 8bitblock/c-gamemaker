// Exercises the production Enfusion backend using owned memory/functions only.
// InitializeEnfusion is deliberately never called against an installed game image.
#include "../../trainers/HelperRuntime/NativeGameRuntime/Enfusion.cpp"
#include <array>
#include <future>
#include <iostream>
#include <thread>

namespace {
using namespace nativegame;
int assertions = 0, originReads = 0, originalCalls = 0;
const enfusion::Build* fixtureBuild = nullptr;
float originalDelta = 0;
std::atomic<bool> authorized{true};
bool recursiveOriginal = false;
enum class GetterAction { Normal, Cancel, GameChange, ControllerChange, EntityChange, IdChange, NameChange, SlotChange, Null, Fault };
GetterAction getterAction = GetterAction::Normal;
uintptr_t expectedEntity = 0, controllerField = 0, entityField = 0, idField = 0, nameField = 0;
alignas(16) std::array<float, 3> physicalOrigin{3.25f, -4.5f, 200.75f};
const char alternativeName[] = "Changed fixture entity";

void Check(bool condition, const char* message) { ++assertions; if (!condition) throw std::runtime_error(std::string("Fixture assertion: ") + message); }
template<class F> void Reject(F action, const std::string& message)
{
    bool rejected = false;
    try { action(); }
    catch (const std::exception& error) { rejected = std::string(error.what()).find(message) != std::string::npos; if (!rejected) throw; }
    Check(rejected, "operation must fail with the expected reason");
}
template<class T> uintptr_t Address(T& object) { return reinterpret_cast<uintptr_t>(&object); }
template<class T> void Put(uintptr_t address, const T& value) { std::memcpy(reinterpret_cast<void*>(address), &value, sizeof(value)); }

__declspec(noinline) const float* FixtureOrigin(void* object)
{
    ++originReads;
    if (reinterpret_cast<uintptr_t>(object) != expectedEntity) RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
    switch (getterAction) {
    case GetterAction::Cancel: authorized = false; break;
    case GetterAction::GameChange: Put(rootSlot, uintptr_t{0}); break;
    case GetterAction::ControllerChange: Put(controllerField, uintptr_t{0}); break;
    case GetterAction::EntityChange: Put(entityField, uintptr_t{0}); break;
    case GetterAction::IdChange: Put(idField, int32_t{99}); break;
    case GetterAction::NameChange: Put(nameField, reinterpret_cast<uintptr_t>(alternativeName)); break;
    case GetterAction::SlotChange: Put(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate)); break;
    case GetterAction::Null: return nullptr;
    case GetterAction::Fault: RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr); return nullptr;
    default: break;
    }
    return physicalOrigin.data();
}
__declspec(noinline) void FixtureOriginal(void* object, float delta)
{
    ++originalCalls; originalDelta = delta;
    if (recursiveOriginal) { recursiveOriginal = false; Frame(object, delta); }
}

struct Scene
{
    alignas(8) std::array<unsigned char, 0x400> game{};
    alignas(8) std::array<unsigned char, 0x200> controller{}, entity{};
    std::array<uintptr_t, 40> gameTable{}, controllerTable{}, characterTable{};
    uintptr_t root = 0, controllerHandle = 0, entityHandle = 0;
    std::string name = "Owned controlled character";
    Scene()
    {
        authorized = true; getterAction = GetterAction::Normal; recursiveOriginal = false;
        originReads = originalCalls = 0; originalDelta = 0; physicalOrigin = {3.25f, -4.5f, 200.75f};
        { std::lock_guard<std::mutex> lock(queueGate); queue.clear(); }
        imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        auto dos = Read<IMAGE_DOS_HEADER>(imageBase); imageSize = Read<IMAGE_NT_HEADERS64>(imageBase + dos.e_lfanew).OptionalHeader.SizeOfImage;
        root = Game(); rootSlot = Address(root);
        loadedBuild = fixtureBuild;
        gameVtable = Address(gameTable); controllerVtable = Address(controllerTable); characterVtable = Address(characterTable);
        originGetter = reinterpret_cast<uintptr_t>(&FixtureOrigin);
        originalUpdate = FixtureOriginal; updateSlot = gameVtable + 0x70; updateReturn = 0x12345678;
        gameTable[14] = reinterpret_cast<uintptr_t>(&Frame); characterTable[14] = originGetter;
        Put(Game(), gameVtable); Put(Controller(), controllerVtable); Put(Entity(), characterVtable);
        controllerHandle = Controller() + 0x10; entityHandle = Entity() + 0x10;
        // Real 1.9 moved this field eight bytes. A resolver using the other build's layout must fail here.
        const bool newer = fixtureBuild == &enfusion::Reforger19037;
        Put(Game() + (newer ? 0x310 : 0x318), uintptr_t{1});
        controllerField = Game() + (newer ? 0x318 : 0x310);
        entityField = Controller() + 0x120; idField = Controller() + 0x110; nameField = Entity() + 0xE0;
        Put(controllerField, Address(controllerHandle)); Put(entityField, Address(entityHandle));
        Put(idField, int32_t{17}); SetName(name);
        // The real character getter can return a physics-owned float3. Inline origin is deliberately different.
        Put(Entity() + 0xA4, 9999.0f); Put(Entity() + 0xA8, 8888.0f); Put(Entity() + 0xAC, 7777.0f);
        expectedEntity = Entity(); initialized.store(true);
    }
    uintptr_t Game() { return Address(game); }
    uintptr_t Controller() { return Address(controller); }
    uintptr_t Entity() { return Address(entity); }
    void SetName(const std::string& value) { name = value; Put(nameField, reinterpret_cast<uintptr_t>(name.c_str())); }
    std::shared_ptr<Job> Request(const char* operation = "GetPlayer")
    {
        auto job = std::make_shared<Job>();
        job->request = Object({{"operation", String(operation)}, {"expectedModule", String("ArmaReforgerSteam.exe")}, {"expectedSha256", String(fixtureBuild->sha256)}});
        job->check = [] { if (!authorized) Fail("Fixture authorization revoked."); };
        return job;
    }
    void Enqueue(const std::shared_ptr<Job>& job) { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); }
};

void SampleAndAbsence()
{
    {
        Scene scene; auto gameBefore = scene.game; auto controllerBefore = scene.controller; auto entityBefore = scene.entity;
        auto result = Run(*scene.Request(), scene.Game()); const auto& player = Field(result, "player");
        Check(Field(result, "ready").boolean && Field(result, "confirmed").boolean, "owned sample is confirmed");
        Check(Field(player, "playerId").text == "17" && Text(Field(player, "name")) == scene.name, "logical player identity is decoded");
        Check(Field(Field(player, "origin"), "x").text == "3.25" && Field(Field(player, "origin"), "y").text == "-4.5", "origin comes from the qualified getter, not the inline sentinel");
        Check(originReads == 1 && scene.game == gameBefore && scene.controller == controllerBefore && scene.entity == entityBefore, "sample performs one getter and no gameplay data write");
        Put(idField, int32_t{-17}); scene.SetName("caf\xC3\xA9");
        result = Run(*scene.Request(), scene.Game());
        Check(Field(Field(result, "player"), "playerId").text == "-17" && Text(Field(Field(result, "player"), "name")) == scene.name, "signed engine IDs and UTF-8 names survive sampling");
        Put(nameField, uintptr_t{0}); result = Run(*scene.Request(), scene.Game());
        Check(Field(result, "confirmed").boolean && Text(Field(Field(result, "player"), "name")).empty(), "null engine name becomes an empty string");
    }
    for (int missing = 0; missing < 4; ++missing) {
        Scene scene;
        if (missing == 0) Put(controllerField, uintptr_t{0});
        if (missing == 1) scene.controllerHandle = 0;
        if (missing == 2) Put(entityField, uintptr_t{0});
        if (missing == 3) scene.entityHandle = 0;
        auto result = Run(*scene.Request(), scene.Game());
        Check(Field(result, "ready").boolean && Field(result, "confirmed").boolean && Field(result, "player").kind == Kind::Null, "null handle is confirmed absence, not an invented object");
        Check(originReads == 0 && Text(Field(result, "message")).find("No local controlled") != std::string::npos, "absent player never invokes the origin getter");
    }
}

void UnknownLayoutsAndBounds()
{
    for (int invalid = 0; invalid < 7; ++invalid) {
        Scene scene;
        if (invalid == 0) Put(scene.Controller(), gameVtable);
        if (invalid == 1) Put(scene.Entity(), controllerVtable);
        if (invalid == 2) Put(controllerField, uintptr_t{1});
        if (invalid == 3) scene.controllerHandle = 0x10000;
        if (invalid == 4) scene.entityHandle = 0x10000;
        if (invalid == 5) Put(nameField, uintptr_t{1});
        if (invalid == 6) scene.SetName("\xC3\x28");
        auto result = Run(*scene.Request(), scene.Game());
        Check(Field(result, "ready").boolean && !Field(result, "confirmed").boolean && Field(result, "player").kind == Kind::Null, "invalid or unknown layout is incomplete, not confirmed absence");
        Check(originReads == 0, "invalid identity or name is refused before engine getter");
    }
    {
        Scene scene; scene.SetName(std::string(4096, 'x')); auto result = Run(*scene.Request(), scene.Game());
        Check(Text(Field(Field(result, "player"), "name")).size() == 4096, "4096-byte name limit is inclusive");
        scene.SetName(std::string(4097, 'x')); result = Run(*scene.Request(), scene.Game());
        Check(!Field(result, "confirmed").boolean && originReads == 1, "oversized name is refused before an additional getter");
    }
    for (int invalid = 0; invalid < 4; ++invalid) {
        Scene scene;
        if (invalid == 0) physicalOrigin[0] = std::numeric_limits<float>::quiet_NaN();
        if (invalid == 1) physicalOrigin[1] = std::numeric_limits<float>::infinity();
        if (invalid == 2) getterAction = GetterAction::Null;
        if (invalid == 3) getterAction = GetterAction::Fault;
        auto result = Run(*scene.Request(), scene.Game());
        Check(!Field(result, "confirmed").boolean && Field(result, "player").kind == Kind::Null && originReads == 1, "invalid, unavailable or faulting origin never yields a fabricated sample");
    }
    {
        Scene scene; Put(characterVtable + 0x70, reinterpret_cast<uintptr_t>(&FixtureOriginal));
        Reject([&] { Run(*scene.Request(), scene.Game()); }, "qualified layout");
        Check(originReads == 0, "unexpected virtual getter is never called");
    }
}

void ChangedIdentityAndCancellation()
{
    for (auto action : {GetterAction::GameChange, GetterAction::ControllerChange, GetterAction::EntityChange,
        GetterAction::IdChange, GetterAction::NameChange, GetterAction::SlotChange, GetterAction::Cancel}) {
        Scene scene; getterAction = action; auto job = scene.Request(); scene.Enqueue(job);
        Pump(scene.Game(), updateReturn); Pump(scene.Game(), updateReturn);
        Check(job->done && !job->error.empty() && originReads == 1, "changed identity or post-getter cancellation is not published or replayed");
    }
    {
        Scene scene; auto job = scene.Request(); job->abandoned = true; scene.Enqueue(job); Pump(scene.Game(), updateReturn);
        Check(job->done && job->error.find("cancelled") != std::string::npos && originReads == 0, "abandoned queued read never calls the getter");
    }
    {
        Scene scene; auto job = scene.Request(); int checks = 0;
        job->check = [&] { if (++checks == 2) Fail("Fixture authorization revoked before getter."); };
        scene.Enqueue(job); Pump(scene.Game(), updateReturn);
        Check(job->done && originReads == 0 && job->error.find("before getter") != std::string::npos, "authorization is checked at the engine call boundary");
    }
}

void DispatchAndOriginalCall()
{
    Scene scene; auto job = scene.Request(); scene.Enqueue(job);
    DispatchAfterUpdate(scene.Game(), .016f, updateReturn + 1);
    DispatchAfterUpdate(scene.Controller(), .016f, updateReturn);
    DispatchAfterUpdate(scene.Game(), -1.0f, updateReturn);
    DispatchAfterUpdate(scene.Game(), std::numeric_limits<float>::quiet_NaN(), updateReturn);
    Check(!job->done && originReads == 0, "foreign call site, object and invalid delta leave the request queued");
    std::promise<void> holding, release; auto released = release.get_future();
    std::thread updating([&] { std::shared_lock<std::shared_mutex> lock(updateGate); holding.set_value(); released.wait(); });
    holding.get_future().wait();
    auto start = std::chrono::steady_clock::now(); DispatchAfterUpdate(scene.Game(), .016f, updateReturn);
    bool returnedWithoutWaiting = std::chrono::steady_clock::now() - start < std::chrono::milliseconds(200);
    bool stillQueued = !job->done && originReads == 0;
    release.set_value(); updating.join();
    Check(returnedWithoutWaiting && stillQueued, "sampling never waits on an active engine update");
    DispatchAfterUpdate(scene.Game(), .016f, updateReturn);
    Check(job->done && job->error.empty() && originReads == 1, "a later eligible update samples exactly once");
    recursiveOriginal = true; Frame(reinterpret_cast<void*>(scene.Game()), .125f);
    Check(originalCalls == 2 && originalDelta == .125f && updateDepth == 0, "original update float ABI and recursive calls are preserved");
    auto cancelled = scene.Request(); scene.Enqueue(cancelled);
    std::promise<void> holdingAgain, releaseAgain; auto releasedAgain = releaseAgain.get_future();
    std::thread otherUpdate([&] { std::shared_lock<std::shared_mutex> lock(updateGate); holdingAgain.set_value(); releasedAgain.wait(); });
    holdingAgain.get_future().wait(); cancelled->abandoned = true;
    DispatchAfterUpdate(scene.Game(), .016f, updateReturn);
    bool cancellationWaitsForEligibleFrame = !cancelled->done;
    releaseAgain.set_value(); otherUpdate.join(); DispatchAfterUpdate(scene.Game(), .016f, updateReturn);
    Check(cancellationWaitsForEligibleFrame && cancelled->done && !cancelled->error.empty() && originReads == 1, "cancelled work blocked by another update never executes later");
}

void SlotAndRequestIdentity()
{
    Scene scene; Put(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate));
    MEMORY_BASIC_INFORMATION before{}, after{}; VirtualQuery(reinterpret_cast<void*>(updateSlot), &before, sizeof(before));
    InstallHook(); VirtualQuery(reinterpret_cast<void*>(updateSlot), &after, sizeof(after));
    Check(Read<uintptr_t>(updateSlot) == reinterpret_cast<uintptr_t>(&Frame) && before.Protect == after.Protect, "owned vtable slot changes atomically and protection is restored");
    Reject([] { InstallHook(); }, "qualified layout");
    Check(Read<uintptr_t>(updateSlot) == reinterpret_cast<uintptr_t>(&Frame), "a preexisting slot owner is not overwritten");
    RuntimeContext runtime; runtime.executableSha256 = fixtureBuild->sha256;
    RequestContext context{runtime, 0, [] { if (!authorized) Fail("Fixture authorization revoked."); }};
    scene.root = 0;
    auto describe = ExecuteEnfusion(scene.Request("Describe")->request, context);
    Check(Field(describe, "ready").boolean && Field(describe, "confirmed").boolean && Field(describe, "player").kind == Kind::Null, "Describe confirms runtime readiness without a game object or controlled entity");
    Check(queue.empty() && originReads == 0, "Describe does not wait for a frame or invoke the getter");
    auto lowerCase = scene.Request("Describe"); lowerCase->request.members[1].second = String("armareforgersteam.exe");
    Check(Field(ExecuteEnfusion(lowerCase->request, context), "confirmed").boolean, "module name matching agrees with managed case-insensitive validation");
    Reject([&] { ExecuteEnfusion(scene.Request("SetHealth")->request, context); }, "read-only");
    auto wrong = scene.Request(); wrong->request.members[1].second = String("ArmaReforger.exe");
    Reject([&] { ExecuteEnfusion(wrong->request, context); }, "different Arma Reforger");
    wrong = scene.Request(); wrong->request.members[2].second = String(std::string(64, 'A'));
    Reject([&] { ExecuteEnfusion(wrong->request, context); }, "different Arma Reforger");
    const auto& otherBuild = fixtureBuild == &enfusion::Reforger18013 ? enfusion::Reforger19037 : enfusion::Reforger18013;
    wrong->request.members[2].second = String(otherBuild.sha256);
    Reject([&] { ExecuteEnfusion(wrong->request, context); }, "different Arma Reforger");
    runtime.executableSha256 = otherBuild.sha256;
    Reject([&] { InitializeEnfusion(runtime); }, "identity changed");
    Reject([&] { ExecuteEnfusion(wrong->request, context); }, "identity changed");
    runtime.executableSha256 = std::string(64, 'A');
    Reject([&] { ExecuteEnfusion(scene.Request("Describe")->request, context); }, "identity changed");
    runtime.executableSha256 = fixtureBuild->sha256; initialized.store(false);
    Reject([&] { ExecuteEnfusion(scene.Request("Describe")->request, context); }, "not initialized");
}

bool WaitQueued()
{
    for (int attempt = 0; attempt < 200; ++attempt) {
        { std::lock_guard<std::mutex> lock(queueGate); if (!queue.empty()) return true; }
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
    return false;
}
void RealQueueAndLateCancellation()
{
    Scene scene; auto request = scene.Request()->request;
    RuntimeContext runtime; runtime.executableSha256 = fixtureBuild->sha256;
    RequestContext context{runtime, 0, [] { if (!authorized) Fail("Fixture authorization revoked."); }};
    auto pending = std::async(std::launch::async, [&] { return ExecuteEnfusion(request, context); });
    Check(WaitQueued(), "transport-style read enters the engine queue");
    Pump(scene.Game(), updateReturn); auto result = pending.get();
    Check(Field(result, "confirmed").boolean && originReads == 1, "queued read returns one confirmed sample");
    auto cancelled = std::async(std::launch::async, [&] { return ExecuteEnfusion(request, context); });
    Check(WaitQueued(), "second read enters the queue"); authorized = false;
    Reject([&] { cancelled.get(); }, "revoked"); authorized = true; Pump(scene.Game(), updateReturn);
    Check(originReads == 1, "late callback cannot revive a canceled request");
    for (int attempt = 0; attempt < 20; ++attempt) {
        auto waiting = std::async(std::launch::async, [&] { return ExecuteEnfusion(request, context); });
        Check(WaitQueued(), "paused read enters the queue before cancellation"); authorized = false;
        Reject([&] { waiting.get(); }, "revoked"); authorized = true;
        std::lock_guard<std::mutex> lock(queueGate);
        Check(queue.empty(), "canceled paused reads release their queue slots immediately");
    }
    Check(originReads == 1, "more than sixteen canceled paused requests never exhaust or execute the queue");
    std::shared_ptr<Job> observed;
    RequestContext completedContext{runtime, 0, [&] {
        auto job = std::atomic_load(&observed);
        // Execute checks under job->gate; dispatch checks while its own job is still incomplete.
        if (job && job->done) Fail("Fixture authorization revoked after completion.");
    }};
    auto completed = std::async(std::launch::async, [&] { return ExecuteEnfusion(request, completedContext); });
    Check(WaitQueued(), "completion-revocation read enters the queue");
    { std::lock_guard<std::mutex> lock(queueGate); std::atomic_store(&observed, queue.front()); }
    Pump(scene.Game(), updateReturn);
    Reject([&] { completed.get(); }, "revoked after completion");
    Check(originReads == 2, "completed stale read is rejected without a second getter or replay");
    { std::lock_guard<std::mutex> lock(queueGate); for (int i = 0; i < 16; ++i) queue.push_back(scene.Request()); }
    Reject([&] { ExecuteEnfusion(request, context); }, "queue is full");
}
}

int main()
{
    try {
        for (const auto* build : {&enfusion::Reforger18013, &enfusion::Reforger19037}) {
            fixtureBuild = build;
            SampleAndAbsence(); UnknownLayoutsAndBounds(); ChangedIdentityAndCancellation(); DispatchAndOriginalCall(); SlotAndRequestIdentity(); RealQueueAndLateCancellation();
        }
        std::cout << "PASS: " << assertions << " owned Enfusion backend assertions. No game process was opened.\n";
        return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
