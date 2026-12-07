// First-party, exact-build theHunter provider. No game SDK, patching library or mod loader.
// Static evidence: artifacts/analysis/native-game-feasibility-20261103/hunter-write-static.json.
#define NOMINMAX
#include <windows.h>
#include <intrin.h>
#include "NativeGameApi.h"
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
#include <stdexcept>
#include <type_traits>
#include <vector>

namespace nativegame {
namespace {
using json::Value;
using json::Kind;
constexpr char QualifiedHash[] = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
constexpr uint32_t QualifiedImageSize = 0x2A0E000;
using UpdateFunction = void(*)(void*, float);
uintptr_t imageBase = 0, rootSlot = 0, playerVtable = 0, interfaceVtable = 0, virtualBaseTable = 0, rttiVtable = 0;
uintptr_t characterVtable = 0, healthGetter = 0, healthSetter = 0, updateSlot = 0, updateReturn = 0;
size_t imageSize = 0;
UpdateFunction originalUpdate = nullptr;
std::atomic<bool> initialized{false};
std::shared_mutex updateGate;
thread_local unsigned updateDepth = 0;

[[noreturn]] void Fail(const std::string& message) { throw std::runtime_error(message); }
Value String(std::string text) { Value v; v.kind = Kind::String; v.text = std::move(text); return v; }
Value Number(std::string text) { Value v; v.kind = Kind::Number; v.text = std::move(text); return v; }
Value Boolean(bool value) { Value v; v.kind = Kind::Bool; v.boolean = value; return v; }
Value Object(std::initializer_list<std::pair<std::string, Value>> members) { Value v; v.kind = Kind::Object; v.members = members; return v; }
const Value& Field(const Value& value, const char* key) { auto p = value.Find(key); if (!p) Fail(std::string("Missing theHunter request field: ") + key); return *p; }
std::string Text(const Value& value) { if (value.kind != Kind::String) Fail("A theHunter request string has an invalid type."); return value.text; }
std::string Upper(std::string value) { for (char& c : value) if (c >= 'a' && c <= 'z') c = static_cast<char>(c - ('a' - 'A')); return value; }
template<class T> Value Numeric(T value)
{
    char text[64]; std::to_chars_result result;
    if constexpr (std::is_floating_point_v<T>)
    {
        if (!std::isfinite(value)) Fail("The local player's values are not initialized.");
        result = std::to_chars(text, text + sizeof(text), value, std::chars_format::general, std::numeric_limits<T>::max_digits10);
    }
    else result = std::to_chars(text, text + sizeof(text), value);
    if (result.ec != std::errc{}) Fail("A theHunter value could not be formatted.");
    return Number(std::string(text, result.ptr));
}
void ReadMemory(uintptr_t address, void* data, size_t length)
{
    if (length > 4096 || address < 0x10000 || address > 0x00007FFFFFFFFFFFULL - length) Fail("Invalid theHunter object address.");
    SIZE_T actual = 0;
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), data, length, &actual) || actual != length)
        Fail("The local theHunter object changed or is unreadable. Wait for the reserve to load.");
}
template<class T> T Read(uintptr_t address) { T result{}; ReadMemory(address, &result, sizeof(result)); return result; }
uintptr_t Pointer(uintptr_t address)
{
    auto value = Read<uintptr_t>(address);
    if (value < 0x10000 || value >= 0x0000800000000000ULL || (value & 7u)) Fail("The local player is unavailable. Enter a reserve and wait for it to load.");
    return value;
}
void Expect(uintptr_t address, uintptr_t expected)
{
    if (Read<uintptr_t>(address) != expected) Fail("A theHunter object or function differs from the qualified layout.");
}
void RequireCode(uintptr_t address)
{
    MEMORY_BASIC_INFORMATION info{};
    if (address < imageBase || address - imageBase >= imageSize ||
        VirtualQuery(reinterpret_cast<void*>(address), &info, sizeof(info)) != sizeof(info) ||
        info.State != MEM_COMMIT || info.Type != MEM_IMAGE || reinterpret_cast<uintptr_t>(info.AllocationBase) != imageBase ||
        (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)) || !(info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
        Fail("The qualified theHunter function is outside its executable image.");
}
void Anchor(uint32_t rva, const char* hex)
{
    size_t length = std::strlen(hex) / 2;
    std::vector<unsigned char> expected(length), actual(length);
    for (size_t i = 0; i < length; ++i)
    {
        unsigned parsed = 0;
        auto result = std::from_chars(hex + i * 2, hex + i * 2 + 2, parsed, 16);
        if (result.ec != std::errc{}) Fail("Invalid internal theHunter qualification anchor.");
        expected[i] = static_cast<unsigned char>(parsed);
    }
    ReadMemory(imageBase + rva, actual.data(), length);
    if (expected != actual) Fail("The loaded theHunter instructions differ from this runtime's qualified build.");
}
struct Player
{
    uintptr_t context, owner, object, interfacePointer, character;
    bool operator==(const Player& other) const { return context == other.context && owner == other.owner && object == other.object && interfacePointer == other.interfacePointer && character == other.character; }
};
Player Resolve()
{
    auto context = Pointer(rootSlot), owner = Pointer(context + 0x60), interfacePointer = Pointer(owner + 0x160);
    if (interfacePointer < 0x10010) Fail("The local player interface is invalid.");
    auto object = interfacePointer - 0x10;
    Expect(object, playerVtable); Expect(interfacePointer, interfaceVtable);
    Expect(object + 0x18, virtualBaseTable); Expect(object + 0x2708, rttiVtable);
    auto character = Pointer(object + 0x68);
    Expect(character, characterVtable); Expect(character + 0x2400, interfacePointer);
    Expect(characterVtable + 0x90, healthSetter); Expect(characterVtable + 0x98, healthGetter);
    return {context, owner, object, interfacePointer, character};
}
Value Snapshot(const Player& player)
{
    auto current = Read<int16_t>(player.character + 0x220), maximum = Read<int16_t>(player.character + 0x1B8);
    if (maximum <= 0) Fail("The local character's maximum health is not initialized.");
    return Object({{"health", Numeric(current)}, {"maxHealth", Numeric(maximum)},
        {"healthRatio", Numeric(std::max(0.0f, current / static_cast<float>(maximum)))},
        {"visibility", Numeric(Read<float>(player.object + 0x24C0))}, {"playerNoise", Numeric(Read<float>(player.object + 0x24D0))},
        {"backgroundNoise", Numeric(Read<float>(player.object + 0x24E0))},
        {"positionX", Numeric(Read<float>(player.character + 0x2294))}, {"positionY", Numeric(Read<float>(player.character + 0x2298))},
        {"positionZ", Numeric(Read<float>(player.character + 0x229C))}});
}
int16_t DesiredHealth(const Value& request, int16_t current, int16_t minimum, int16_t maximum, uint8_t dead)
{
    if (current <= 0 || dead || maximum <= 0 || current > maximum || minimum > maximum)
        Fail("Healing requires a living, initialized local character. Death, revival and invalid health bounds are unsupported.");
    std::string operation = Text(Field(request, "operation"));
    int desired = maximum;
    if (operation == "SetHealth")
    {
        const auto& value = Field(request, "health");
        if (value.kind != Kind::Number) Fail("HealTo requires a positive signed 16-bit integer.");
        auto parsed = std::from_chars(value.text.data(), value.text.data() + value.text.size(), desired);
        if (parsed.ec != std::errc{} || parsed.ptr != value.text.data() + value.text.size()) Fail("HealTo requires an integer.");
    }
    if (desired <= 0 || desired < current || desired > maximum || (minimum != 0 && desired < minimum))
        Fail("HealTo can only increase living-player health within the character's current minimum and maximum; damage is unsupported.");
    return static_cast<int16_t>(desired);
}
// The qualified setter uses RCX=this, DX=signed health, R8=damage attribution. Positive healing
// crosses no downward health threshold, so it invokes neither the death nor threshold callbacks.
bool CallHealthSetter(uintptr_t function, uintptr_t character, int16_t desired)
{
    __try { reinterpret_cast<void(*)(void*, int16_t, void*)>(function)(reinterpret_cast<void*>(character), desired, nullptr); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
struct Job
{
    Value request;
    std::function<void()> check;
    std::mutex gate;
    std::condition_variable changed;
    std::atomic<bool> abandoned{false}, mutationStarted{false};
    bool done = false;
    Value result;
    std::string error;
};
std::mutex queueGate;
std::deque<std::shared_ptr<Job>> queue;
void Check(Job& job) { if (job.abandoned.load()) Fail("The theHunter request was cancelled before engine dispatch."); job.check(); }
std::string Operation(const Value& request)
{
    std::string operation = Text(Field(request, "operation"));
    if (operation != "Describe" && operation != "SetHealth" && operation != "RestoreHealth") Fail("Unknown native theHunter operation.");
    if (Text(Field(request, "expectedModule")) != "theHunterCotW_F.exe" || Upper(Text(Field(request, "expectedSha256"))) != QualifiedHash)
        Fail("This helper belongs to a different theHunter executable build.");
    auto health = request.Find("health");
    if (operation != "SetHealth" && health && health->kind != Kind::Null) Fail("Only HealTo accepts a requested health value.");
    return operation;
}
void Frame(void* object, float delta);
Value Run(Job& job, uintptr_t interfacePointer)
{
    Check(job); std::string operation = Operation(job.request);
    Expect(updateSlot, reinterpret_cast<uintptr_t>(&Frame));
    Player player = Resolve();
    if (player.interfacePointer != interfacePointer) Fail("The local character changed before its engine update.");
    // Reject uninitialized sample fields before any mutation; take the returned sample afresh below.
    Snapshot(player);
    int16_t expectedHealth = 0, expectedMaximum = 0;
    if (operation != "Describe")
    {
        auto current = Read<int16_t>(player.character + 0x220), minimum = Read<int16_t>(player.character + 0x1BA), maximum = Read<int16_t>(player.character + 0x1B8);
        auto dead = Read<uint8_t>(player.character + 0x21C);
        auto desired = DesiredHealth(job.request, current, minimum, maximum, dead);
        expectedHealth = desired; expectedMaximum = maximum;
        // A no-op preserves the previous-health bookkeeping instead of calling the setter again.
        if (desired != current)
        {
            RequireCode(healthSetter); Check(job);
            if (!(Resolve() == player) || Read<int16_t>(player.character + 0x220) != current || Read<int16_t>(player.character + 0x1B8) != maximum ||
                Read<int16_t>(player.character + 0x1BA) != minimum || Read<uint8_t>(player.character + 0x21C) != dead)
                Fail("The local character or health bounds changed before healing.");
            Expect(updateSlot, reinterpret_cast<uintptr_t>(&Frame)); Check(job);
            job.mutationStarted.store(true);
            if (!CallHealthSetter(healthSetter, player.character, desired)) Fail("The qualified theHunter health setter faulted.");
            Check(job);
            if (!(Resolve() == player) || Read<int16_t>(player.character + 0x220) != desired || Read<int16_t>(player.character + 0x222) != current ||
                Read<int16_t>(player.character + 0x1B8) != maximum || Read<uint8_t>(player.character + 0x21C) != dead)
                Fail("Healing did not read back with the expected health and bookkeeping.");
        }
    }
    Value sample = Snapshot(player);
    if (operation != "Describe" && (Field(sample, "health").text != std::to_string(expectedHealth) || Field(sample, "maxHealth").text != std::to_string(expectedMaximum) ||
        Read<uint8_t>(player.character + 0x21C) != 0))
        Fail("The character's health changed while confirming healing.");
    Check(job); if (!(Resolve() == player)) Fail("The local player changed while confirming the operation.");
    return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(true)}, {"player", std::move(sample)},
        {"message", String(operation == "Describe" ? "Trainer Studio's own theHunter runtime is ready. Living-player healing only; no external SDK or mod loader." : "Living-player health confirmed through the qualified engine setter. No mutation was replayed.")}});
}
void Pump(uintptr_t interfacePointer, uintptr_t caller)
{
    if (caller != updateReturn) return;
    try { if (Resolve().interfacePointer != interfacePointer) return; } catch (...) { return; }
    std::shared_ptr<Job> job;
    { std::lock_guard<std::mutex> lock(queueGate); if (!queue.empty()) { job = queue.front(); queue.pop_front(); } }
    if (!job) return;
    Value result; std::string error;
    try { result = Run(*job, interfacePointer); }
    catch (const std::exception& problem)
    {
        error = problem.what();
        if (job->mutationStarted.load()) error += " A change may have started. Inspect health before retrying; no mutation was replayed.";
    }
    catch (...) { error = "The native theHunter request failed. A submitted change may have started; no mutation was replayed."; }
    { std::lock_guard<std::mutex> lock(job->gate); job->result = std::move(result); job->error = std::move(error); job->done = true; }
    job->changed.notify_all();
}
void DispatchAfterUpdate(uintptr_t object, float delta, uintptr_t caller)
{
    if (!initialized.load() || caller != updateReturn || !std::isfinite(delta) || delta < 0) return;
    std::unique_lock<std::shared_mutex> writing(updateGate, std::try_to_lock);
    if (!writing.owns_lock()) return;
    // Positive healing invokes no engine callbacks; this bounded exclusive section cannot dispatch
    // another player update. Fresh update entries cannot overlap the setter or confirmation reads.
    try { Pump(object, caller); } catch (...) { /* Never unwind into the game. */ }
}
__declspec(noinline) void Frame(void* object, float delta)
{
    auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress());
    struct Depth { Depth() { ++updateDepth; } ~Depth() { --updateDepth; } } depth;
    if (updateDepth > 1) { originalUpdate(object, delta); return; }
    // Preserve concurrent engine updates. Never wait to become the writer while an engine update
    // is running: a queued engine job may itself depend on another player's update completing.
    { std::shared_lock<std::shared_mutex> reading(updateGate); originalUpdate(object, delta); }
    DispatchAfterUpdate(reinterpret_cast<uintptr_t>(object), delta, caller);
}
void InstallHook()
{
    auto slot = reinterpret_cast<void* volatile*>(updateSlot);
    void* expected = reinterpret_cast<void*>(originalUpdate);
    Expect(updateSlot, reinterpret_cast<uintptr_t>(originalUpdate));
    DWORD protection = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), PAGE_READWRITE, &protection)) Fail("The theHunter update slot could not be prepared.");
    void* previous = InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(&Frame), expected);
    DWORD ignored = 0;
    bool restored = VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), protection, &ignored) != FALSE;
    if (!restored)
    {
        if (previous == expected) InterlockedCompareExchangePointer(slot, expected, reinterpret_cast<void*>(&Frame));
        VirtualProtect(reinterpret_cast<void*>(updateSlot), sizeof(void*), protection, &ignored);
        Fail("The theHunter update slot protection could not be restored; healing was not enabled.");
    }
    if (previous != expected) Fail("Another component changed the theHunter update slot; healing was not enabled.");
}
}

void InitializeApex(const RuntimeContext& context)
{
    if (initialized.load()) return;
    if (Upper(context.executableSha256) != QualifiedHash) Fail("The theHunter runtime requires its exact qualified Steam build 26051119.");
    imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    auto dos = Read<IMAGE_DOS_HEADER>(imageBase);
    if (dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < 64 || dos.e_lfanew > 1024 * 1024) Fail("Invalid theHunter executable header.");
    auto pe = Read<IMAGE_NT_HEADERS64>(imageBase + static_cast<uint32_t>(dos.e_lfanew));
    if (pe.Signature != IMAGE_NT_SIGNATURE || pe.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || pe.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || pe.OptionalHeader.SizeOfImage != QualifiedImageSize)
        Fail("The theHunter runtime requires the qualified native x64 image.");
    imageSize = pe.OptionalHeader.SizeOfImage;
    rootSlot = imageBase + 0x27F1478; playerVtable = imageBase + 0x1EE24A0; interfaceVtable = imageBase + 0x1EE24B0;
    virtualBaseTable = imageBase + 0x1EE25C8; rttiVtable = imageBase + 0x1EE25B0; characterVtable = imageBase + 0x1A60028;
    healthGetter = imageBase + 0x67C5B0; healthSetter = imageBase + 0x746CD0;
    updateSlot = imageBase + 0x1EE24C0; updateReturn = imageBase + 0x6B41CF;
    originalUpdate = reinterpret_cast<UpdateFunction>(imageBase + 0xAB8510);
    Anchor(0x746CD0, "40534883EC500FB78120020000488BD9663BD0750D663B81220200000F8419010000668981220200000FB7C2668991200200000FB789BA0100006685C9740F663BD17D0A66898B200200000FB7C10FB78BB8010000663BC17E0A66898B200200000FB7C180BB1C02000000751B6685C07F16488B03498BD0488BCBC6831C02000001FF90D0000000488B8BA0010000483B8BA80100000F849F0000000FBF83B8010000F30F100D95B91E01660F6EC00FBF83220200000F5BC0660F6ED00FBF8320020000F30F5EC8660F6ED8488B83A80100000F5BD20F5BDBF30F59D1F30F59D9483BC87455F30F10010F2FD076050F2FD8760F4883C110483BC875E94883C4505BC348B8FFFFFFFFFF00000048C7442448000000000F57C048894424200F57C9488D5424204883C108F30F7F442428F30F7F4C2438E865959AFF4883C4505BC3");
    Anchor(0xAB8510, "48895C24084889742410574881ECA0000000F30F1081E4260000488BD9440F29542450440F28D1440F295C2440450F57DB410F2FC3760DF3410F5CC2F30F1181E4260000");
    Anchor(0xAB863B, "488D73F0488BCEE8A9A1FFFF");
    Anchor(0x6B41B8, "488B8F002400004885C9740B488B01F30F104D00FF5010");
    Anchor(0x6B4340, "40534883EC2033C0488D59F84885C9480F44D8488BCBE8E5FCFFFF488D4B084883C4205BE98772E7FF");
    Anchor(0x73E900, "40534883EC200FB78120020000488BD9440FBFC26685C0790933C0668981200200000FBF89B80100000FB7D0488B034103D03BCA660F4CD14533C0488BCB66899322020000FF909000000080BB1C020000007407C6831C020000004883C4205BC3");
    RequireCode(healthSetter); RequireCode(reinterpret_cast<uintptr_t>(originalUpdate));
    Expect(characterVtable + 0x90, healthSetter); Expect(characterVtable + 0x98, healthGetter);
    // Runtime.cpp pins the DLL before backend initialization. The shared image slot is changed
    // once by expected-value compare/exchange; no code bytes or per-object vptrs are rewritten.
    InstallHook(); initialized.store(true);
}

Value ExecuteApex(const Value& request, const RequestContext& context)
{
    if (!initialized.load()) Fail("The native theHunter provider has not initialized.");
    if (Upper(context.runtime.executableSha256) != QualifiedHash) Fail("The native theHunter runtime identity changed.");
    context.check(); Operation(request);
    auto job = std::make_shared<Job>(); job->request = request; job->check = context.check;
    { std::lock_guard<std::mutex> lock(queueGate); if (queue.size() >= 16) Fail("The theHunter engine request queue is full."); queue.push_back(job); }
    std::unique_lock<std::mutex> lock(job->gate);
    auto started = std::chrono::steady_clock::now();
    while (!job->done)
    {
        job->changed.wait_for(lock, std::chrono::milliseconds(20));
        if (job->done) break;
        try { context.check(); if (std::chrono::steady_clock::now() - started > std::chrono::seconds(8)) Fail("The local theHunter character did not dispatch the request before its deadline. Resume a loaded reserve."); }
        catch (const std::exception& error)
        {
            job->abandoned.store(true);
            if (job->mutationStarted.load()) Fail(std::string(error.what()) + " A change may have started; no mutation was replayed.");
            throw;
        }
    }
    if (!job->error.empty()) Fail(job->error);
    return job->result;
}
}
