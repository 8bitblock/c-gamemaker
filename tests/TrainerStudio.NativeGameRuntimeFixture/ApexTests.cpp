// Executes the production Apex backend against owned memory and functions only.
// Never initializes the provider against an installed image or opens a game process.
#include "../../trainers/HelperRuntime/NativeGameRuntime/Apex.cpp"
#include <array>
#include <future>
#include <iostream>
#include <thread>

namespace {
using namespace nativegame;
int assertions = 0, setterCalls = 0, originalCalls = 0;
float originalDelta = 0;
std::atomic<bool> authorized{true};
bool revokeAfterWrite = false, wrongReadback = false, recursiveOriginal = false;
void Check(bool condition, const char* message) { ++assertions; if (!condition) throw std::runtime_error(std::string("Fixture assertion: ") + message); }
template<class F> void Reject(F action, const std::string& part)
{
    bool rejected = false;
    try { action(); }
    catch (const std::exception& error) { rejected = std::string(error.what()).find(part) != std::string::npos; if (!rejected) throw; }
    Check(rejected, "operation should fail with the expected reason");
}
template<class T> uintptr_t Address(T& value) { return reinterpret_cast<uintptr_t>(&value); }
template<class T> void Put(uintptr_t at, T value) { std::memcpy(reinterpret_cast<void*>(at), &value, sizeof(value)); }
__declspec(noinline) void FixtureSetter(void* object, int16_t desired, void* attribution)
{
    ++setterCalls;
    if (attribution) throw std::runtime_error("Unexpected healing attribution.");
    auto character = reinterpret_cast<uintptr_t>(object);
    Put(character + 0x222, Read<int16_t>(character + 0x220));
    Put(character + 0x220, static_cast<int16_t>(wrongReadback ? desired - 1 : desired));
    if (revokeAfterWrite) authorized = false;
}
__declspec(noinline) void FixtureOriginal(void* object, float delta)
{
    ++originalCalls; originalDelta = delta;
    if (recursiveOriginal) { recursiveOriginal = false; Frame(object, delta); }
}
struct Scene
{
    alignas(8) std::array<unsigned char, 0x100> context{};
    alignas(8) std::array<unsigned char, 0x200> owner{};
    alignas(8) std::array<unsigned char, 0x2800> player{};
    alignas(8) std::array<unsigned char, 0x2500> character{};
    std::array<uintptr_t, 40> vtable{}, interfaceTable{};
    std::array<uintptr_t, 4> primary{}, virtualBase{}, rtti{};
    uintptr_t root = 0;
    Scene()
    {
        setterCalls = originalCalls = 0; originalDelta = 0; authorized = true; revokeAfterWrite = wrongReadback = recursiveOriginal = false;
        { std::lock_guard<std::mutex> lock(queueGate); queue.clear(); }
        imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        auto dos = Read<IMAGE_DOS_HEADER>(imageBase); imageSize = Read<IMAGE_NT_HEADERS64>(imageBase + dos.e_lfanew).OptionalHeader.SizeOfImage;
        root = Address(context); rootSlot = Address(root); playerVtable = Address(primary); interfaceVtable = Address(interfaceTable);
        virtualBaseTable = Address(virtualBase); rttiVtable = Address(rtti); characterVtable = Address(vtable);
        healthGetter = reinterpret_cast<uintptr_t>(&FixtureOriginal); healthSetter = reinterpret_cast<uintptr_t>(&FixtureSetter);
        originalUpdate = FixtureOriginal; updateSlot = Address(interfaceTable) + 16; updateReturn = 0x12345678;
        interfaceTable[2] = reinterpret_cast<uintptr_t>(&Frame); vtable[0x90 / 8] = healthSetter; vtable[0x98 / 8] = healthGetter;
        Put(Address(context) + 0x60, Address(owner)); Put(Address(owner) + 0x160, Interface());
        Put(Address(player), playerVtable); Put(Interface(), interfaceVtable); Put(Address(player) + 0x18, virtualBaseTable); Put(Address(player) + 0x2708, rttiVtable);
        Put(Address(player) + 0x68, Character()); Put(Character(), characterVtable); Put(Character() + 0x2400, Interface());
        Put(Character() + 0x220, int16_t{75}); Put(Character() + 0x222, int16_t{42}); Put(Character() + 0x1B8, int16_t{100});
        Put(Character() + 0x1BA, int16_t{0}); Put(Character() + 0x21C, uint8_t{0});
        Put(Character() + 0x2294, 100.25f); Put(Character() + 0x2298, -9.5f); Put(Character() + 0x229C, 200.75f);
        Put(Address(player) + 0x24C0, 12.5f); Put(Address(player) + 0x24D0, 23.75f); Put(Address(player) + 0x24E0, 7.25f);
        initialized.store(true);
    }
    uintptr_t Character() { return Address(character); }
    uintptr_t Interface() { return Address(player) + 0x10; }
    std::shared_ptr<Job> Request(const char* operation = "SetHealth", const char* health = "90")
    {
        auto job = std::make_shared<Job>();
        job->request = Object({{"operation", String(operation)}, {"expectedModule", String("theHunterCotW_F.exe")}, {"expectedSha256", String(QualifiedHash)}});
        if (std::string(operation) == "SetHealth") job->request.members.emplace_back("health", Number(health));
        job->check = [] { if (!authorized) Fail("Fixture authorization revoked."); };
        return job;
    }
    void Enqueue(const std::shared_ptr<Job>& job) { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); }
};
void SuccessfulHealing()
{
    Scene scene; auto describe = scene.Request("Describe"); auto value = Run(*describe, scene.Interface());
    Check(Field(value, "ready").boolean && Field(value, "confirmed").boolean, "describe confirms availability");
    Check(Field(Field(value, "player"), "positionY").text == "-9.5", "snapshot uses the character base");
    Check(setterCalls == 0, "describe is read-only");
    auto heal = scene.Request(); value = Run(*heal, scene.Interface());
    Check(setterCalls == 1 && heal->mutationStarted, "healing calls the setter exactly once");
    Check(Read<int16_t>(scene.Character() + 0x222) == 75 && Read<int16_t>(scene.Character() + 0x220) == 90, "engine bookkeeping is preserved");
    Check(Field(Field(value, "player"), "health").text == "90", "returned snapshot confirms requested health");
    auto restore = scene.Request("RestoreHealth"); Run(*restore, scene.Interface());
    Check(setterCalls == 2 && Read<int16_t>(scene.Character() + 0x220) == 100, "restore uses current maximum");
    auto noOp = scene.Request("SetHealth", "100"); Run(*noOp, scene.Interface());
    Check(setterCalls == 2 && Read<int16_t>(scene.Character() + 0x222) == 90 && !noOp->mutationStarted, "equal health is a bookkeeping-preserving no-op");
}
void BoundsAndIdentity()
{
    for (const char* value : {"74", "0", "-1", "101", "32768", "90.5", "1e2", "9999999999999999999999"})
    {
        Scene scene; auto job = scene.Request("SetHealth", value);
        Reject([&] { Run(*job, scene.Interface()); }, value == std::string("90.5") || value == std::string("1e2") || std::strlen(value) > 10 ? "integer" : "HealTo");
        Check(setterCalls == 0, "invalid requested values never call the setter");
    }
    for (const char* state : {"dead", "dead-flag", "max-zero", "over-max", "invalid-min", "below-min", "nan", "character", "reciprocal", "slot"})
    {
        Scene scene; auto job = scene.Request(); std::string expected = "living";
        if (std::string(state) == "dead") Put(scene.Character() + 0x220, int16_t{0});
        if (std::string(state) == "dead-flag") Put(scene.Character() + 0x21C, uint8_t{1});
        if (std::string(state) == "max-zero") { Put(scene.Character() + 0x1B8, int16_t{0}); expected = "not initialized"; }
        if (std::string(state) == "over-max") Put(scene.Character() + 0x220, int16_t{101});
        if (std::string(state) == "invalid-min") Put(scene.Character() + 0x1BA, int16_t{101});
        if (std::string(state) == "below-min") { Put(scene.Character() + 0x1BA, int16_t{95}); expected = "HealTo"; }
        if (std::string(state) == "nan") { Put(scene.Character() + 0x2294, std::numeric_limits<float>::quiet_NaN()); expected = "not initialized"; }
        if (std::string(state) == "character") { Put(scene.Character(), interfaceVtable); expected = "layout"; }
        if (std::string(state) == "reciprocal") { Put(scene.Character() + 0x2400, Address(scene.player)); expected = "layout"; }
        if (std::string(state) == "slot") { Put(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate)); expected = "layout"; }
        Reject([&] { Run(*job, scene.Interface()); }, expected);
        Check(setterCalls == 0, "invalid live state never calls the setter");
    }
    Scene scene; Put(scene.Character() + 0x1BA, int16_t{95}); auto valid = scene.Request("SetHealth", "96"); Run(*valid, scene.Interface());
    Check(Read<int16_t>(scene.Character() + 0x220) == 96, "positive minimum is honored");
}
void CancellationAndUncertainty()
{
    {
        Scene scene; auto job = scene.Request(); job->abandoned = true; scene.Enqueue(job); Pump(scene.Interface(), updateReturn);
        Check(job->done && job->error.find("cancelled") != std::string::npos && setterCalls == 0, "abandoned work is not executed later");
    }
    {
        Scene scene; auto job = scene.Request(); int checked = 0;
        job->check = [&] { if (++checked == 3) Fail("Fixture authorization revoked at the write boundary."); };
        scene.Enqueue(job); Pump(scene.Interface(), updateReturn);
        Check(job->done && setterCalls == 0 && job->error.find("write boundary") != std::string::npos, "authorization is checked immediately before mutation");
    }
    {
        Scene scene; auto job = scene.Request(); int checked = 0;
        job->check = [&] { if (++checked == 2) Put(Address(scene.owner) + 0x160, uintptr_t{0}); };
        scene.Enqueue(job); Pump(scene.Interface(), updateReturn);
        Check(job->done && setterCalls == 0 && !job->error.empty(), "scene changes before mutation are rejected");
    }
    for (bool badReadback : {false, true})
    {
        Scene scene; auto job = scene.Request(); revokeAfterWrite = !badReadback; wrongReadback = badReadback;
        scene.Enqueue(job); Pump(scene.Interface(), updateReturn); Pump(scene.Interface(), updateReturn);
        Check(job->done && setterCalls == 1 && job->error.find("may have started") != std::string::npos, "post-call errors preserve uncertainty and never replay");
    }
}
void DispatchAndOverlap()
{
    Scene scene; auto job = scene.Request(); scene.Enqueue(job);
    DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn + 1);
    DispatchAfterUpdate(Address(scene.player), 0.016f, updateReturn);
    DispatchAfterUpdate(scene.Interface(), -1.0f, updateReturn);
    Check(!job->done && setterCalls == 0, "foreign callers, objects and invalid delta do not dispatch");
    std::promise<void> holding, release; auto released = release.get_future();
    std::thread reader([&] { std::shared_lock<std::shared_mutex> lock(updateGate); holding.set_value(); released.wait(); });
    holding.get_future().wait();
    auto started = std::chrono::steady_clock::now(); DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn);
    Check(!job->done && std::chrono::steady_clock::now() - started < std::chrono::milliseconds(200), "dispatch never waits for a running engine update");
    release.set_value(); reader.join(); DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn);
    Check(job->done && job->error.empty() && setterCalls == 1, "next eligible update dispatches one queued operation");
    recursiveOriginal = true; Frame(reinterpret_cast<void*>(scene.Interface()), 0.125f);
    Check(originalCalls == 2 && originalDelta == 0.125f && updateDepth == 0, "original update and recursive ABI are preserved");
    auto another = scene.Request("RestoreHealth"); scene.Enqueue(another); initialized.store(false);
    DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn); Check(!another->done, "initialization must finish before dispatch");
    initialized.store(true);
    std::promise<void> holdingAgain, releaseAgain; auto releasedAgain = releaseAgain.get_future();
    std::thread overlapping([&] { std::shared_lock<std::shared_mutex> lock(updateGate); holdingAgain.set_value(); releasedAgain.wait(); });
    holdingAgain.get_future().wait(); another->abandoned.store(true);
    DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn);
    Check(!another->done && setterCalls == 1, "an overlapping update postpones even abandoned work without touching health");
    releaseAgain.set_value(); overlapping.join(); DispatchAfterUpdate(scene.Interface(), 0.016f, updateReturn);
    Check(another->done && another->error.find("cancelled") != std::string::npos && setterCalls == 1, "later dispatch discards the cancelled overlapping request");
}
void SlotInstallation()
{
    Scene scene; Put(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate));
    MEMORY_BASIC_INFORMATION before{}, after{}; VirtualQuery(reinterpret_cast<void*>(updateSlot), &before, sizeof(before));
    InstallHook(); VirtualQuery(reinterpret_cast<void*>(updateSlot), &after, sizeof(after));
    Check(Read<uintptr_t>(updateSlot) == reinterpret_cast<uintptr_t>(&Frame) && before.Protect == after.Protect, "one slot is atomically installed and original protection restored");
    Reject([] { InstallHook(); }, "layout");
    Check(Read<uintptr_t>(updateSlot) == reinterpret_cast<uintptr_t>(&Frame), "unexpected slot ownership is not overwritten");
}
void RealQueueAndCancellation()
{
    Scene scene; auto job = scene.Request(); RuntimeContext runtime; runtime.executableSha256 = QualifiedHash;
    RequestContext context{runtime, 0, [] { if (!authorized) Fail("Fixture authorization revoked."); }};
    auto pending = std::async(std::launch::async, [&] { return ExecuteApex(job->request, context); });
    bool queued = false;
    for (int i = 0; i < 100 && !queued; ++i) { { std::lock_guard<std::mutex> lock(queueGate); queued = !queue.empty(); } if (!queued) std::this_thread::sleep_for(std::chrono::milliseconds(2)); }
    Check(queued, "transport-style request enters the engine queue"); Pump(scene.Interface(), updateReturn);
    auto result = pending.get(); Check(Field(result, "confirmed").boolean && setterCalls == 1, "owned queue returns confirmed response");
    auto cancelled = std::async(std::launch::async, [&] { return ExecuteApex(job->request, context); });
    queued = false;
    for (int i = 0; i < 100 && !queued; ++i) { { std::lock_guard<std::mutex> lock(queueGate); queued = !queue.empty(); } if (!queued) std::this_thread::sleep_for(std::chrono::milliseconds(2)); }
    Check(queued, "second request is queued"); authorized = false;
    Reject([&] { cancelled.get(); }, "revoked"); authorized = true; Pump(scene.Interface(), updateReturn);
    Check(setterCalls == 1, "a late callback cannot replay a revoked queued request");
    { std::lock_guard<std::mutex> lock(queueGate); for (int i = 0; i < 16; ++i) queue.push_back(scene.Request()); }
    Reject([&] { ExecuteApex(job->request, context); }, "queue is full");
}
}
int main()
{
    try
    {
        SuccessfulHealing(); BoundsAndIdentity(); CancellationAndUncertainty(); DispatchAndOverlap(); SlotInstallation(); RealQueueAndCancellation();
        std::cout << "PASS: " << assertions << " owned Apex backend assertions. No game process was opened.\n"; return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
