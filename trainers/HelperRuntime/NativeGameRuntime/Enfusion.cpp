// First-party, exact-build Enfusion provider. No game SDK, mod loader or script-VM calls.
// Static evidence: artifacts/analysis/enfusion-native-20261104 and enfusion-reforger-1.9.0.37.
#define NOMINMAX
#include <windows.h>
#include <intrin.h>
#include "NativeGameApi.h"
#include "EnfusionBuilds.h"
#include <algorithm>
#include <atomic>
#include <charconv>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <deque>
#include <limits>
#include <memory>
#include <mutex>
#include <shared_mutex>
#include <type_traits>
#include <vector>

namespace nativegame {
namespace {
using json::Value;
using json::Kind;
const enfusion::Build* loadedBuild = nullptr;
using UpdateFunction = void(*)(void*, float);
uintptr_t imageBase = 0, rootSlot = 0, gameVtable = 0, controllerVtable = 0, characterVtable = 0;
uintptr_t originGetter = 0, updateSlot = 0, updateReturn = 0;
size_t imageSize = 0;
UpdateFunction originalUpdate = nullptr;
std::atomic<bool> initialized{false};
std::shared_mutex updateGate;
thread_local unsigned updateDepth = 0;

[[noreturn]] void Fail(const std::string& message) { throw std::runtime_error(message); }
class Unavailable : public std::runtime_error { public: using std::runtime_error::runtime_error; };
Value String(std::string text) { Value value; value.kind = Kind::String; value.text = std::move(text); return value; }
Value Boolean(bool value) { Value result; result.kind = Kind::Bool; result.boolean = value; return result; }
Value Object(std::initializer_list<std::pair<std::string, Value>> members) { Value result; result.kind = Kind::Object; result.members = members; return result; }
const Value& Field(const Value& object, const char* name)
{
    auto value = object.Find(name);
    if (object.kind != Kind::Object || !value) Fail(std::string("Missing Enfusion request field: ") + name);
    return *value;
}
std::string Text(const Value& value) { if (value.kind != Kind::String) Fail("An Enfusion request string has an invalid type."); return value.text; }
std::string Upper(std::string value) { for (char& c : value) if (c >= 'a' && c <= 'z') c = static_cast<char>(c - ('a' - 'A')); return value; }
template<class T> Value Numeric(T value)
{
    char text[64]; std::to_chars_result formatted;
    if constexpr (std::is_floating_point_v<T>) {
        if (!std::isfinite(value)) throw Unavailable("The controlled character's origin is not initialized.");
        formatted = std::to_chars(text, text + sizeof(text), value, std::chars_format::general, std::numeric_limits<T>::max_digits10);
    }
    else formatted = std::to_chars(text, text + sizeof(text), value);
    if (formatted.ec != std::errc{}) Fail("An Enfusion value could not be formatted.");
    Value result; result.kind = Kind::Number; result.text.assign(text, formatted.ptr); return result;
}
void ReadMemory(uintptr_t address, void* result, size_t length)
{
    if (length > 4096 || address < 0x10000 || address > 0x00007FFFFFFFFFFFULL - length)
        throw Unavailable("An Enfusion object address is invalid.");
    SIZE_T actual = 0;
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), result, length, &actual) || actual != length)
        throw Unavailable("The Enfusion scene changed or an object is unreadable. Wait for the world to finish loading.");
}
template<class T> T Read(uintptr_t address) { T result{}; ReadMemory(address, &result, sizeof(result)); return result; }
uintptr_t OptionalPointer(uintptr_t address)
{
    auto value = Read<uintptr_t>(address);
    if (value != 0 && (value < 0x10000 || value >= 0x0000800000000000ULL || (value & 7u)))
        throw Unavailable("An Enfusion scene handle is invalid.");
    return value;
}
void Expect(uintptr_t address, uintptr_t expected)
{
    if (Read<uintptr_t>(address) != expected) Fail("An Enfusion object or function differs from the qualified layout.");
}
void RequireCode(uintptr_t address)
{
    MEMORY_BASIC_INFORMATION memory{};
    if (address < imageBase || address - imageBase >= imageSize ||
        VirtualQuery(reinterpret_cast<void*>(address), &memory, sizeof(memory)) != sizeof(memory) ||
        memory.State != MEM_COMMIT || memory.Type != MEM_IMAGE || reinterpret_cast<uintptr_t>(memory.AllocationBase) != imageBase ||
        (memory.Protect & (PAGE_GUARD | PAGE_NOACCESS)) || !(memory.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
        Fail("The qualified Enfusion getter is outside its executable image.");
}
void Anchor(uint32_t rva, const char* hex)
{
    size_t count = std::strlen(hex) / 2;
    std::vector<unsigned char> expected(count), actual(count);
    for (size_t index = 0; index < count; ++index) {
        unsigned value = 0;
        auto parsed = std::from_chars(hex + index * 2, hex + index * 2 + 2, value, 16);
        if (parsed.ec != std::errc{}) Fail("Invalid internal Enfusion qualification anchor.");
        expected[index] = static_cast<unsigned char>(value);
    }
    ReadMemory(imageBase + rva, actual.data(), count);
    if (expected != actual) Fail("The loaded Enfusion instructions differ from this runtime's qualified build.");
}
struct Player
{
    uintptr_t game, controllerHandle, controllerValue, controller, entityHandle, entityValue, entity;
    bool operator==(const Player& other) const {
        return game == other.game && controllerHandle == other.controllerHandle && controllerValue == other.controllerValue &&
            controller == other.controller && entityHandle == other.entityHandle && entityValue == other.entityValue && entity == other.entity;
    }
};
// These native getters return the complete object ten hex bytes before the handle's pointee.
// Preserve both handle levels so a possession transition cannot pass final identity validation.
Player Resolve(uintptr_t expectedGame)
{
    Player player{}; player.game = OptionalPointer(rootSlot);
    if (player.game != expectedGame || !player.game) Fail("The Enfusion game changed while sampling the player.");
    Expect(player.game, gameVtable);
    player.controllerHandle = OptionalPointer(player.game + loadedBuild->controllerField);
    if (!player.controllerHandle) return player;
    player.controllerValue = OptionalPointer(player.controllerHandle);
    if (!player.controllerValue) return player;
    if (player.controllerValue < 0x10010) throw Unavailable("The local controller handle is invalid.");
    player.controller = player.controllerValue - 0x10;
    if (Read<uintptr_t>(player.controller) != controllerVtable)
        throw Unavailable("This local controller class is not qualified by the read-only Enfusion provider.");
    player.entityHandle = OptionalPointer(player.controller + 0x120);
    if (!player.entityHandle) return player;
    player.entityValue = OptionalPointer(player.entityHandle);
    if (!player.entityValue) return player;
    if (player.entityValue < 0x10010) throw Unavailable("The controlled entity handle is invalid.");
    player.entity = player.entityValue - 0x10;
    if (Read<uintptr_t>(player.entity) != characterVtable)
        throw Unavailable("This controlled entity class is not qualified. Only the installed build's ChimeraCharacter is supported.");
    Expect(characterVtable + 0x70, originGetter);
    return player;
}
std::string Name(uintptr_t pointer)
{
    if (!pointer) return {};
    std::string result;
    for (size_t count = 0; count < 4097;) {
        MEMORY_BASIC_INFORMATION memory{};
        if (pointer < 0x10000 || pointer >= 0x0000800000000000ULL ||
            VirtualQuery(reinterpret_cast<const void*>(pointer), &memory, sizeof(memory)) != sizeof(memory) ||
            memory.State != MEM_COMMIT || (memory.Protect & (PAGE_GUARD | PAGE_NOACCESS)))
            throw Unavailable("The controlled entity name is unreadable.");
        auto end = reinterpret_cast<uintptr_t>(memory.BaseAddress) + memory.RegionSize;
        size_t chunk = std::min<size_t>({64, 4097 - count, end - pointer});
        if (!chunk) throw Unavailable("The controlled entity name is unreadable.");
        char bytes[64]; ReadMemory(pointer, bytes, chunk);
        auto terminator = static_cast<const char*>(std::memchr(bytes, 0, chunk));
        result.append(bytes, terminator ? static_cast<size_t>(terminator - bytes) : chunk);
        if (terminator) {
            if (result.size() > 4096 || (!result.empty() && !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, result.data(), static_cast<int>(result.size()), nullptr, 0)))
                throw Unavailable("The controlled entity name is not bounded valid UTF-8.");
            return result;
        }
        count += chunk; pointer += chunk;
    }
    throw Unavailable("The controlled entity name exceeds the 4096-byte read limit.");
}
// The named IEntity.GetOrigin wrapper uses RCX=entity, returns a float3 pointer in RAX.
// The qualified character implementation may read its physics component; entity+A4 alone is wrong.
bool CallOrigin(uintptr_t function, uintptr_t entity, uintptr_t& result)
{
    __try { result = reinterpret_cast<uintptr_t>(reinterpret_cast<const float*(*)(void*)>(function)(reinterpret_cast<void*>(entity))); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
struct Job
{
    Value request;
    std::function<void()> check;
    std::mutex gate;
    std::condition_variable changed;
    std::atomic<bool> abandoned{false};
    bool done = false;
    Value result;
    std::string error;
};
std::mutex queueGate;
std::deque<std::shared_ptr<Job>> queue;
void Check(Job& job) { if (job.abandoned.load()) Fail("The Enfusion request was cancelled before engine dispatch."); job.check(); }
std::string Operation(const Value& request)
{
    auto operation = Text(Field(request, "operation"));
    if (operation != "Describe" && operation != "GetPlayer") Fail("Unknown native Enfusion operation. This provider is read-only.");
    if (Upper(Text(Field(request, "expectedModule"))) != "ARMAREFORGERSTEAM.EXE" || Upper(Text(Field(request, "expectedSha256"))) != loadedBuild->sha256)
        Fail("This helper belongs to a different Arma Reforger executable build.");
    return operation;
}
Value Result(bool confirmed, std::string message, Value player = {})
{
    return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(confirmed)}, {"message", String(std::move(message))}, {"player", std::move(player)}});
}
void Frame(void* object, float delta);
Value Run(Job& job, uintptr_t game)
{
    Check(job); Operation(job.request); Expect(updateSlot, reinterpret_cast<uintptr_t>(&Frame));
    try {
        auto player = Resolve(game);
        if (!player.entity) {
            Check(job); if (!(Resolve(game) == player)) Fail("Local player possession changed while sampling.");
            return Result(true, "No local controlled character is currently available. Enter a world and possess a character.");
        }
        auto playerId = Read<int32_t>(player.controller + 0x110);
        auto namePointer = Read<uintptr_t>(player.entity + 0xE0);
        auto name = Name(namePointer);
        RequireCode(originGetter); Expect(characterVtable + 0x70, originGetter); Check(job);
        if (!(Resolve(game) == player)) Fail("Local player possession changed before reading its origin.");
        uintptr_t origin = 0;
        if (!CallOrigin(originGetter, player.entity, origin)) throw Unavailable("The qualified character origin getter could not complete.");
        float coordinates[3]; ReadMemory(origin, coordinates, sizeof(coordinates));
        auto sample = Object({{"playerId", Numeric(playerId)}, {"name", String(std::move(name))},
            {"origin", Object({{"x", Numeric(coordinates[0])}, {"y", Numeric(coordinates[1])}, {"z", Numeric(coordinates[2])}})}});
        Check(job); Expect(updateSlot, reinterpret_cast<uintptr_t>(&Frame));
        if (!(Resolve(game) == player) || Read<int32_t>(player.controller + 0x110) != playerId || Read<uintptr_t>(player.entity + 0xE0) != namePointer)
            Fail("Local player identity changed while confirming the sample.");
        return Result(true, "Local character sampled on the qualified Enfusion game update. Read-only; no game SDK or mod loader.", std::move(sample));
    }
    catch (const Unavailable& problem) { Check(job); return Result(false, problem.what()); }
}
void Pump(uintptr_t game, uintptr_t caller)
{
    if (caller != updateReturn) return;
    try { if (!game || OptionalPointer(rootSlot) != game || Read<uintptr_t>(game) != gameVtable) return; }
    catch (...) { return; }
    std::shared_ptr<Job> job;
    { std::lock_guard<std::mutex> lock(queueGate); if (!queue.empty()) { job = queue.front(); queue.pop_front(); } }
    if (!job) return;
    Value result; std::string error;
    try { result = Run(*job, game); }
    catch (const std::exception& problem) { error = problem.what(); }
    catch (...) { error = "The read-only Enfusion request could not complete."; }
    { std::lock_guard<std::mutex> lock(job->gate); job->result = std::move(result); job->error = std::move(error); job->done = true; }
    job->changed.notify_all();
}
void DispatchAfterUpdate(uintptr_t game, float delta, uintptr_t caller)
{
    if (!initialized.load() || caller != updateReturn || !std::isfinite(delta) || delta < 0) return;
    std::unique_lock<std::shared_mutex> reading(updateGate, std::try_to_lock);
    if (!reading.owns_lock()) return;
    try { Pump(game, caller); } catch (...) { /* Never unwind helper errors into the engine. */ }
}
__declspec(noinline) void Frame(void* object, float delta)
{
    auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress());
    struct Depth { Depth() { ++updateDepth; } ~Depth() { --updateDepth; } } depth;
    if (updateDepth > 1) { originalUpdate(object, delta); return; }
    { std::shared_lock<std::shared_mutex> updating(updateGate); originalUpdate(object, delta); }
    DispatchAfterUpdate(reinterpret_cast<uintptr_t>(object), delta, caller);
}
void InstallHook()
{
    auto slot = reinterpret_cast<void* volatile*>(updateSlot);
    auto expected = reinterpret_cast<void*>(originalUpdate);
    Expect(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate));
    DWORD protection = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), PAGE_READWRITE, &protection)) Fail("The Enfusion update slot could not be prepared.");
    auto previous = InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(&Frame), expected);
    DWORD ignored = 0;
    bool restored = VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), protection, &ignored) != FALSE;
    if (!restored) {
        if (previous == expected) InterlockedCompareExchangePointer(slot, expected, reinterpret_cast<void*>(&Frame));
        VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), protection, &ignored);
        Fail("The Enfusion update slot protection could not be restored; sampling was not enabled.");
    }
    if (previous != expected) Fail("Another component changed the Enfusion update slot; sampling was not enabled.");
}
}

void InitializeEnfusion(const RuntimeContext& context)
{
    const auto* build = enfusion::FindBuild(Upper(context.executableSha256));
    if (!build) Fail("The Enfusion runtime requires a qualified retail Arma Reforger build.");
    if (initialized.load()) {
        if (loadedBuild != build) Fail("The native Enfusion runtime identity changed.");
        return;
    }
    imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    auto dos = Read<IMAGE_DOS_HEADER>(imageBase);
    if (dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < 64 || dos.e_lfanew > 1024 * 1024) Fail("Invalid Enfusion executable header.");
    auto pe = Read<IMAGE_NT_HEADERS64>(imageBase + static_cast<uint32_t>(dos.e_lfanew));
    if (pe.Signature != IMAGE_NT_SIGNATURE || pe.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || pe.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || pe.OptionalHeader.SizeOfImage != build->imageSize)
        Fail("The Enfusion runtime requires the qualified native x64 image.");
    imageSize = pe.OptionalHeader.SizeOfImage;
    rootSlot = imageBase + build->rootSlot; gameVtable = imageBase + build->game.vtable;
    controllerVtable = imageBase + build->controller.vtable; characterVtable = imageBase + build->character.vtable;
    originGetter = imageBase + build->originMethod; updateSlot = gameVtable + 0x70; updateReturn = imageBase + build->updateReturn;
    originalUpdate = reinterpret_cast<UpdateFunction>(imageBase + build->updateMethod);
    for (const auto& anchor : build->anchors) Anchor(anchor.rva, anchor.hex);
    RequireCode(originGetter); RequireCode(imageBase + build->originPredicate); RequireCode(reinterpret_cast<uintptr_t>(originalUpdate));
    Expect(characterVtable + 0x70, originGetter);
    Expect(gameVtable - 8, imageBase + build->game.locator); Expect(controllerVtable - 8, imageBase + build->controller.locator);
    Expect(characterVtable - 8, imageBase + build->character.locator);
    // Runtime.cpp pins this DLL before initialization. Only a qualified image vtable slot changes;
    // code bytes, object vptrs and gameplay data are not patched. No game-owned object is retained.
    InstallHook();
    loadedBuild = build;
    initialized.store(true);
}

Value ExecuteEnfusion(const Value& request, const RequestContext& context)
{
    if (!initialized.load()) Fail("The native Enfusion provider has not initialized.");
    if (Upper(context.runtime.executableSha256) != loadedBuild->sha256) Fail("The native Enfusion runtime identity changed.");
    context.check(); auto operation = Operation(request); Expect(updateSlot, reinterpret_cast<uintptr_t>(&Frame));
    if (operation == "Describe") {
        context.check();
        return Result(true, "Trainer Studio's own read-only Enfusion runtime is initialized. GetPlayer samples local ID, name and origin on a qualified game update.");
    }
    auto job = std::make_shared<Job>(); job->request = request; job->check = context.check;
    { std::lock_guard<std::mutex> lock(queueGate); if (queue.size() >= 16) Fail("The Enfusion engine request queue is full."); queue.push_back(job); }
    std::unique_lock<std::mutex> lock(job->gate);
    auto started = std::chrono::steady_clock::now();
    while (!job->done) {
        job->changed.wait_for(lock, std::chrono::milliseconds(20));
        if (job->done) break;
        try {
            context.check();
            if (std::chrono::steady_clock::now() - started > std::chrono::seconds(8)) Fail("The Enfusion game update did not dispatch the request before its deadline. Resume a loaded world.");
        }
        catch (...) {
            job->abandoned.store(true);
            // Remove only waiting work. A callback that already owns the job retains its shared
            // state and observes abandonment at its next boundary; no work is replayed.
            { std::lock_guard<std::mutex> queueLock(queueGate); queue.erase(std::remove(queue.begin(), queue.end(), job), queue.end()); }
            throw;
        }
    }
    if (!job->error.empty()) Fail(job->error);
    context.check();
    return job->result;
}
}
