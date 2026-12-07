// First-party, build-qualified Glacier provider. No game SDK implementation is linked or vendored.
// ABI observations and installed-image instruction evidence are retained in
// artifacts/analysis/native-game-feasibility-20261103/hitman-own-runtime-static.json.
#define NOMINMAX
#include <windows.h>
#include <intrin.h>
#include <DirectXMath.h>
#include "NativeGameApi.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <charconv>
#include <cctype>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <deque>
#include <limits>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <sstream>
#include <stdexcept>
#include <unordered_map>
#include <vector>

namespace nativegame {
namespace {
using json::Value;
using json::Kind;
constexpr char QualifiedHash[] = "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF";
// The newer signed file has identical loaded sections; only checksum/certificate bytes differ.
// See hitman-signing-update-equivalence-20261104.json. Each session still binds one exact hash.
constexpr char UpdatedQualifiedHash[] = "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52";
constexpr size_t MaxEntities = 250000;
constexpr size_t MaxProperties = 5000;
constexpr char InfiniteAmmoProperty[] = "trainer.InfiniteAmmo";
constexpr char AiHiddenProperty[] = "trainer.AiHidden";
constexpr uint64_t LimitedAmmoMask = 0x02000000ULL;
constexpr int64_t PlayerCustomFlagsOffset = 0x1248;
constexpr int64_t PlayerHidingOffset = 0xF8C;
constexpr char Capabilities[] =
    "Trainer Studio's own HITMAN runtime supports Player, Camera, logical entity IDs, reflected scalar, ZString, vector and color values, "
    "rigid world Position/rotation and discovered no-payload pins. Player gameplay properties include trainer.NoReload for loaded magazines, "
    "trainer.InfiniteAmmo for reserves, trainer.PlayerSpeed for ordinary locomotion, trainer.FireRate for player weapon timing, trainer.NoDetection for NPC perception and restricted-area access, and trainer.FreezeNpcAi for NPC behavior. "
    "Named inventory grants submit one catalog item to 47's inventory. Gameplay options include copying a nearby wearable disguise, lethal gunshots and gun kick suppression. "
    "Owned firearms expose trainer.LoadedRounds and trainer.MagazineCapacity. Qualified loose pickups expose trainer.ItemName, trainer.ItemAvailable, "
    "trainer.ItemStatus and trainer.ItemPosition. Mission changes can reset gameplay options. Strings use engine-owned reference-counted storage. "
    "Pin dispatch completion confirms dispatch only. General world scale, matrices, arrays, pointers and other complex writes remain unqualified.";

[[noreturn]] void Fail(const std::string& message) { throw std::runtime_error(message); }
Value String(std::string text) { Value v; v.kind = Kind::String; v.text = std::move(text); return v; }
Value Number(std::string text) { Value v; v.kind = Kind::Number; v.text = std::move(text); return v; }
Value Boolean(bool value) { Value v; v.kind = Kind::Bool; v.boolean = value; return v; }
Value Object(std::initializer_list<std::pair<std::string, Value>> members) { Value v; v.kind = Kind::Object; v.members = members; return v; }
Value Array() { Value v; v.kind = Kind::Array; return v; }
Value Success(const std::string& message) { return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(true)}, {"message", String(message)}}); }
const Value& Field(const Value& value, const char* key) { auto p = value.Find(key); if (!p) Fail(std::string("Missing HITMAN request field: ") + key); return *p; }
std::string Text(const Value& value) { if (value.kind != Kind::String) Fail("A HITMAN request string has an invalid type."); return value.text; }
std::string TextOr(const Value& value, const char* key, const std::string& fallback = "") { auto p = value.Find(key); return p && p->kind != Kind::Null ? Text(*p) : fallback; }
std::string Upper(std::string value) { for (char& c : value) if (c >= 'a' && c <= 'z') c = static_cast<char>(c - ('a' - 'A')); return value; }
bool IsQualifiedBuild(const std::string& hash) { return hash == QualifiedHash || hash == UpdatedQualifiedHash; }
std::string Lower(std::string value) { for (char& c : value) if (c >= 'A' && c <= 'Z') c = static_cast<char>(c + ('a' - 'A')); return value; }
std::string Hex(uint64_t value, unsigned digits = 16)
{
    static const char alphabet[] = "0123456789abcdef";
    std::string result(digits, '0');
    for (unsigned i = 0; i < digits; ++i) { result[digits - i - 1] = alphabet[value & 15u]; value >>= 4; }
    return result;
}
uint64_t ParseHex(const std::string& value)
{
    if (value.size() != 16) Fail("A native HITMAN entity ID needs 16 hexadecimal digits.");
    uint64_t result = 0;
    auto parsed = std::from_chars(value.data(), value.data() + value.size(), result, 16);
    if (parsed.ec != std::errc{} || parsed.ptr != value.data() + value.size()) Fail("Invalid native HITMAN entity ID.");
    return result;
}
double Real(const Value& value)
{
    if (value.kind != Kind::Number) Fail("A finite numeric value is required.");
    double number = 0;
    auto parsed = std::from_chars(value.text.data(), value.text.data() + value.text.size(), number);
    if (parsed.ec != std::errc{} || parsed.ptr != value.text.data() + value.text.size() || !std::isfinite(number)) Fail("A finite numeric value is required.");
    return number;
}
int PageNumber(const Value& request, const char* key, int fallback, int maximum)
{
    const Value* v = request.Find(key); if (!v) return fallback;
    double n = Real(*v);
    if (n < 0 || n > maximum || std::floor(n) != n) Fail("The HITMAN entity page is outside its supported range.");
    return static_cast<int>(n);
}
template<class T> Value Numeric(T value)
{
    char text[128];
    std::to_chars_result result;
    if constexpr (std::is_floating_point_v<T>)
    {
        if (!std::isfinite(value)) return Object({{"unavailable", String("The engine value is not finite.")}});
        result = std::to_chars(text, text + sizeof(text), value, std::chars_format::general, std::numeric_limits<T>::max_digits10);
    }
    else result = std::to_chars(text, text + sizeof(text), value);
    if (result.ec != std::errc{}) Fail("A native scalar could not be formatted.");
    return Number(std::string(text, result.ptr));
}

uintptr_t imageBase = 0;
size_t imageSize = 0;
uintptr_t entityManager = 0;
uintptr_t playerRegistry = 0;
uintptr_t typeRegistrySlot = 0;
uintptr_t updateContainer = 0;
uintptr_t setPropertyFunction = 0;
uintptr_t currentCameraFunction = 0;
uintptr_t updateMatrixFunction = 0;
uintptr_t spatialSetterThunk = 0;
uintptr_t spatialSetterImplementation = 0;
uintptr_t stringAllocateFunction = 0;
uintptr_t stringDestroyFunction = 0;
uintptr_t stringTypeMetadata = 0;
uintptr_t signalInputFunction = 0;
uintptr_t signalOutputFunction = 0;
uintptr_t noPayloadInvoker = 0;
uintptr_t voidTypeId = 0;
uintptr_t hitmanTypeId = 0;
uintptr_t hitmanFlagGetter = 0;
struct ValueCodec
{
    const char* name;
    uintptr_t metadata;
    uint32_t metadataRva;
    size_t count;
    std::array<const char*, 4> fields;
};
std::array<ValueCodec, 5> valueCodecs{{
    {"SVector2", 0, 0x22C6930, 2, {"x", "y", nullptr, nullptr}},
    {"SVector3", 0, 0x22C69A0, 3, {"x", "y", "z", nullptr}},
    {"SVector4", 0, 0x22C66A0, 4, {"x", "y", "z", "w"}},
    {"SColorRGB", 0, 0x237AB80, 3, {"r", "g", "b", nullptr}},
    {"SColorRGBA", 0, 0x237AD90, 4, {"r", "g", "b", "a"}}
}};
std::atomic<bool> initialized{false};
// Written once before initialized is published; requests never widen this to the whole allowlist.
std::string initializedHash;
std::atomic<DWORD> updateThread{0};

uintptr_t Offset(uintptr_t address, int64_t offset)
{
    if (address < 0x10000 || address > 0x00007FFFFFFFFFFFULL || offset < -0x10000000LL || offset > 0x10000000LL) Fail("Invalid Glacier metadata address or offset.");
    int64_t result = static_cast<int64_t>(address) + offset;
    if (result < 0x10000 || result > 0x00007FFFFFFFFFFFLL) Fail("Glacier metadata address overflow.");
    return static_cast<uintptr_t>(result);
}
void ReadMemory(uintptr_t address, void* data, size_t length)
{
    if (length > 16 * 1024 * 1024 || address < 0x10000 || address > 0x00007FFFFFFFFFFFULL - length) Fail("Glacier metadata read exceeded its bounds.");
    SIZE_T actual = 0;
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(address), data, length, &actual) || actual != length)
        Fail("A Glacier object changed or its metadata is unreadable. Resolve the entity again.");
}
template<class T> T Read(uintptr_t address) { T value{}; ReadMemory(address, &value, sizeof(value)); return value; }
std::string CString(uintptr_t address, size_t maximum = 1024)
{
    if (!address) return "";
    std::string value; value.reserve(std::min(maximum, size_t{128}));
    size_t offset = 0;
    while (offset <= maximum)
    {
        uintptr_t at = Offset(address, static_cast<int64_t>(offset));
        // Stay on the current mapped page so a valid terminator at its end never requires reading the next page.
        size_t length = std::min({size_t{64}, 4096u - (at & 4095u), maximum + 1 - offset});
        char block[64]; ReadMemory(at, block, length);
        for (size_t i = 0; i < length; ++i)
        {
            char c = block[i]; if (!c) return value;
            if (static_cast<unsigned char>(c) < 0x20) Fail("Glacier returned an invalid metadata name.");
            value += c;
        }
        offset += length;
    }
    Fail("Glacier returned an overlong metadata name.");
}
void RequireCode(uintptr_t address)
{
    MEMORY_BASIC_INFORMATION info{};
    if (address < imageBase || address - imageBase >= imageSize ||
        VirtualQuery(reinterpret_cast<void*>(address), &info, sizeof(info)) != sizeof(info) ||
        info.State != MEM_COMMIT || info.Type != MEM_IMAGE || reinterpret_cast<uintptr_t>(info.AllocationBase) != imageBase ||
        (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)) || !(info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
        Fail("A Glacier function is outside the qualified executable image.");
}
void Anchor(uint32_t rva, const char* hex)
{
    size_t length = std::strlen(hex) / 2;
    std::vector<unsigned char> expected(length), actual(length);
    for (size_t i = 0; i < length; ++i)
    {
        unsigned parsed = 0;
        auto result = std::from_chars(hex + i * 2, hex + i * 2 + 2, parsed, 16);
        if (result.ec != std::errc{}) Fail("Invalid internal HITMAN qualification anchor.");
        expected[i] = static_cast<unsigned char>(parsed);
    }
    RequireCode(imageBase + rva); ReadMemory(imageBase + rva, actual.data(), length);
    if (actual != expected) Fail("The running HITMAN code differs from this runtime's qualified build. No engine operation was attempted.");
}

// Engine calls are kept in small SEH boundaries with no C++ objects requiring unwinding.
struct alignas(16) Matrix { float values[16]; };
struct NativeValue { uintptr_t type; const void* data; };
struct NativeString { uint32_t length = 0x80000000u; uint32_t reserved = 0; uintptr_t characters = reinterpret_cast<uintptr_t>(""); };
static_assert(sizeof(NativeString) == 16);
struct FrameDelegate { uintptr_t member; int64_t adjustment; void(*callback)(const void*); uintptr_t instance; };
static_assert(sizeof(FrameDelegate) == 32);
bool CallRegister(uintptr_t function, uintptr_t container, const FrameDelegate* callback)
{
    __try { reinterpret_cast<void(*)(void*, const FrameDelegate*, int, unsigned char)>(function)(reinterpret_cast<void*>(container), callback, 10000, 2); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallCamera(uintptr_t function, uintptr_t* result)
{
    __try { *result = reinterpret_cast<uintptr_t(*)()>(function)(); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallGetter(uintptr_t function, uintptr_t source, void* destination, uint64_t extra)
{
    __try { reinterpret_cast<void(*)(void*, void*, uint64_t)>(function)(reinterpret_cast<void*>(source), destination, extra); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallScalarSetter(uintptr_t function, uintptr_t reference, uint32_t id, const NativeValue* value, bool* result)
{
    __try { *result = reinterpret_cast<bool(*)(uintptr_t, uint32_t, const NativeValue*, bool)>(function)(reference, id, value, true); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallNoArgMember(uintptr_t function, uintptr_t object)
{
    __try { reinterpret_cast<void(*)(void*)>(function)(reinterpret_cast<void*>(object)); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallMatrixSetter(uintptr_t function, uintptr_t object, const Matrix* matrix)
{
    __try { reinterpret_cast<void(*)(void*, Matrix)>(function)(reinterpret_cast<void*>(object), *matrix); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallStringAllocate(uintptr_t function, const char* text, size_t length, uintptr_t* result)
{
    __try { *result = reinterpret_cast<uintptr_t(*)(const char*, size_t)>(function)(text, length); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallStringDestroy(uintptr_t function, NativeString* value)
{
    __try { reinterpret_cast<void(*)(NativeString*)>(function)(value); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool CallPin(uintptr_t function, uintptr_t reference, uint32_t id, const NativeValue* value)
{
    // The dispatcher does not establish a reliable return value. Completion is separate from gameplay effects.
    __try { reinterpret_cast<void(*)(uintptr_t, uint32_t, const NativeValue*)>(function)(reference, id, value); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool ComparePlayerFlags(uintptr_t address, uint64_t expected, uint64_t desired, uint64_t* observed)
{
    __try
    {
        *observed = static_cast<uint64_t>(InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(address), static_cast<LONG64>(desired), static_cast<LONG64>(expected)));
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool ComparePlayerHiding(uintptr_t address, unsigned char expected, unsigned char desired, unsigned char* observed)
{
    __try
    {
        *observed = static_cast<unsigned char>(_InterlockedCompareExchange8(reinterpret_cast<volatile char*>(address), static_cast<char>(desired), static_cast<char>(expected)));
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
class TemporaryString
{
    bool active = true;
public:
    NativeString value;
    TemporaryString() = default;
    TemporaryString(const TemporaryString&) = delete;
    TemporaryString& operator=(const TemporaryString&) = delete;
    ~TemporaryString() { if (active) CallStringDestroy(stringDestroyFunction, &value); }
    void Allocate(const std::string& text)
    {
        RequireCode(stringAllocateFunction); RequireCode(stringDestroyFunction);
        uintptr_t allocation = 0;
        if (!CallStringAllocate(stringAllocateFunction, text.c_str(), text.size(), &allocation) || !allocation) Fail("The engine could not allocate the temporary string.");
        if (Read<uint32_t>(allocation) != text.size() + 1 || Read<int32_t>(Offset(allocation, 4)) <= 0) Fail("The engine returned an invalid owned string allocation.");
        value.length = static_cast<uint32_t>(text.size()); value.characters = Offset(allocation, 16);
    }
    void Release()
    {
        if (!active) return;
        active = false; RequireCode(stringDestroyFunction);
        if (!CallStringDestroy(stringDestroyFunction, &value)) Fail("The engine string cleanup failed; its ownership outcome is uncertain.");
    }
    void AbandonAfterFault() { active = false; }
};
std::string StringData(const NativeString& value)
{
    size_t length = value.length & 0x3FFFFFFFu;
    if (length > 16000) Fail("The string exceeds the 16000-byte inspection bound.");
    std::string result(length, '\0'); if (length) ReadMemory(value.characters, result.data(), length);
    return result;
}

struct NativeArray { uintptr_t data = 0; size_t count = 0; };
NativeArray ArrayView(uintptr_t address, size_t stride, size_t maximum)
{
    if (!address) return {};
    auto storage = Read<std::array<uint64_t, 3>>(address);
    if (storage[2] & (1ULL << 62))
    {
        size_t count = static_cast<unsigned char>(storage[2]);
        if (!count) return {address, 0};
        if (count > 16 / stride || count > maximum) Fail("Invalid inline Glacier array.");
        return {address, count};
    }
    if (storage[1] < storage[0] || (storage[1] - storage[0]) % stride || (storage[1] - storage[0]) / stride > maximum)
        Fail("A Glacier array exceeds its supported bounds.");
    size_t count = static_cast<size_t>((storage[1] - storage[0]) / stride);
    if (count && storage[0] < 0x10000) Fail("Invalid Glacier array storage.");
    return {static_cast<uintptr_t>(storage[0]), count};
}
struct TypeInfo { uintptr_t id = 0; uintptr_t metadata = 0; uint16_t size = 0; uint16_t flags = 0; std::string name; };
// Some live interface/property registrations have no IType yet. Only that explicit
// absence is recoverable during inspection; invalid reads, aliases and layouts fail.
class MissingTypeMetadata final : public std::runtime_error
{
public:
    MissingTypeMetadata() : std::runtime_error("The reflected property has no native type information.") {}
};
TypeInfo Type(uintptr_t id)
{
    if (!id) throw MissingTypeMetadata();
    uintptr_t current = id;
    for (int level = 0; level < 4; ++level)
    {
        uint16_t flags = Read<uint16_t>(current);
        uintptr_t metadata = Read<uintptr_t>(Offset(current, 8));
        uintptr_t source = Read<uintptr_t>(Offset(current, 16));
        if ((flags == 1 || !metadata) && source)
        {
            if (source == current) Fail("The reflected property has a cyclic native type alias.");
            current = source; continue;
        }
        if (!metadata) throw MissingTypeMetadata();
        return {id, metadata, Read<uint16_t>(Offset(metadata, 8)), Read<uint16_t>(Offset(metadata, 12)), CString(Read<uintptr_t>(Offset(metadata, 16)), 256)};
    }
    Fail("The reflected property has a cyclic native type alias.");
}
const ValueCodec* Codec(const TypeInfo& type)
{
    for (const auto& codec : valueCodecs)
        if (type.name == codec.name && type.metadata == codec.metadata && type.size == codec.count * sizeof(float)) return &codec;
    return nullptr;
}
bool QualifiedString(const TypeInfo& type) { return type.name == "ZString" && type.metadata == stringTypeMetadata && type.size == sizeof(NativeString); }
uintptr_t NormalizeReference(uintptr_t reference)
{
    std::array<uintptr_t, 4> visited{};
    for (size_t depth = 0; depth < visited.size(); ++depth)
    {
        auto encoded = Read<int64_t>(reference);
        if (!(encoded & 1)) return reference;
        visited[depth] = reference;
        reference = Offset(reference, encoded >> 1);
        if (std::find(visited.begin(), visited.end(), reference) != visited.end()) Fail("The entity reference contains a cyclic relative tag.");
    }
    Fail("The entity reference contains too many relative tags.");
}
uintptr_t EntityType(uintptr_t reference)
{
    uintptr_t type = Read<uintptr_t>(NormalizeReference(reference));
    if (!type) Fail("The selected HITMAN entity no longer exists.");
    return type;
}
struct Entity { uint64_t id = 0; uintptr_t reference = 0; uintptr_t type = 0; };
struct EntityEntry { uint64_t id; uintptr_t reference; };
std::vector<EntityEntry> EntityEntries()
{
    auto map = Read<std::array<uint64_t, 4>>(Offset(entityManager, 0x28));
    uint32_t count = static_cast<uint32_t>(map[0]);
    uint32_t buckets = static_cast<uint32_t>(map[1]);
    if (buckets > MaxEntities || count > buckets) Fail("The scene entity map exceeds this runtime's bounded capacity.");
    if (!buckets) { if (count) Fail("Invalid scene entity map."); return {}; }
    std::vector<uint32_t> heads(buckets);
    std::vector<unsigned char> nodes(static_cast<size_t>(buckets) * 24);
    ReadMemory(static_cast<uintptr_t>(map[2]), heads.data(), heads.size() * sizeof(uint32_t));
    ReadMemory(static_cast<uintptr_t>(map[3]), nodes.data(), nodes.size());
    std::vector<bool> seen(buckets, false);
    std::vector<EntityEntry> entries; entries.reserve(count);
    for (uint32_t head : heads)
    {
        uint32_t index = head;
        while (index != UINT32_MAX)
        {
            if (index >= buckets || seen[index] || entries.size() >= count) Fail("The scene entity map changed or contains an invalid chain.");
            seen[index] = true;
            const unsigned char* node = nodes.data() + static_cast<size_t>(index) * 24;
            EntityEntry entry{}; std::memcpy(&entry.id, node + 8, 8); std::memcpy(&entry.reference, node + 16, 8);
            entries.push_back(entry); std::memcpy(&index, node, 4);
        }
    }
    if (entries.size() != count || Read<std::array<uint64_t, 4>>(Offset(entityManager, 0x28)) != map)
        Fail("The scene entity map changed during inspection.");
    return entries;
}
Entity ResolveReference(uintptr_t reference)
{
    if (!reference) Fail("The requested HITMAN entity is not currently available.");
    reference = NormalizeReference(reference);
    uintptr_t type = EntityType(reference);
    uint32_t flags = Read<uint32_t>(Offset(reference, 12));
    if (flags & 8u) Fail("The requested HITMAN entity is being deleted.");
    return {Read<uint64_t>(Offset(type, 0x58)), reference, type};
}

uintptr_t sceneContext = 0;
uintptr_t sceneReference = 0;
uint64_t sceneResource = 0;
uint64_t DiscoveryResourceId(uintptr_t address);
int sceneStage = -1;
uint64_t sceneNonce = 0;
uint64_t sceneSerial = 0;
std::string sceneGeneration;
void ForgetHeldObjectives();
void SampleScene()
{
    uintptr_t context = Read<uintptr_t>(Offset(entityManager, 8));
    uintptr_t reference = context ? Read<uintptr_t>(Offset(context, 0xD8)) : 0;
    uint64_t resource = context ? Read<uint64_t>(Offset(context, 0x60)) : 0;
    int stage = context ? Read<int>(Offset(context, 0x178)) : -1;
    if (context != sceneContext || reference != sceneReference || resource != sceneResource || stage != sceneStage || sceneGeneration.empty())
    {
        // Retain the outgoing contract through its final events. A new playable
        // scene gets its own selections, including a restart of the same contract.
        if (stage == 8) ForgetHeldObjectives();
        sceneContext = context; sceneReference = reference; sceneResource = resource; sceneStage = stage;
        sceneGeneration = Hex(sceneNonce ^ (++sceneSerial * 0x9E3779B97F4A7C15ULL));
    }
}
void RequireScene()
{
    SampleScene();
    if (!sceneContext || !sceneReference || sceneStage != 8) Fail("Load a playable HITMAN mission before using entity helpers. The scene is absent or transitioning.");
}
uintptr_t CurrentPlayerReference()
{
    NativeArray records = ArrayView(Offset(playerRegistry, 0x390), sizeof(uintptr_t), 4);
    uintptr_t selected = 0;
    for (size_t i = 0; i < records.count; ++i)
    {
        uintptr_t record = Read<uintptr_t>(Offset(records.data, static_cast<int64_t>(i * 8)));
        if (!record) continue;
        uintptr_t reference = Read<uintptr_t>(Offset(record, 0xA8));
        if (!reference) continue;
        if (selected) Fail("More than one local HITMAN player is present. This runtime requires one unambiguous local player.");
        selected = reference;
    }
    return selected;
}
uintptr_t CurrentCameraReference()
{
    RequireCode(currentCameraFunction);
    uintptr_t camera = 0;
    if (!CallCamera(currentCameraFunction, &camera)) Fail("The qualified engine camera query failed.");
    return camera ? Offset(camera, 8) : 0;
}
Entity Resolve(const Value& selector)
{
    std::string kind = TextOr(selector, "kind", "Entity");
    if (kind == "Player")
    {
        auto player = ResolveReference(CurrentPlayerReference());
        if (TextOr(selector, "source") == "trainer.MaintainedAbility" &&
            (TextOr(selector, "id") != Hex(player.id) || TextOr(selector, "sceneGeneration") != sceneGeneration))
            Fail("The observed HITMAN mission or current player changed. Read the current player again.");
        return player;
    }
    if (kind == "Camera")
    {
        uintptr_t reference = CurrentCameraReference();
        if (!reference) Fail("HITMAN currently has no active camera.");
        return ResolveReference(reference);
    }
    if (kind != "Entity") Fail("Unknown HITMAN entity selector kind.");
    if (TextOr(selector, "source") != "native") Fail("This entity selector belongs to the former Editor provider. Inspect Player/Camera or list Entities again using the native runtime.");
    if (TextOr(selector, "sceneGeneration") != sceneGeneration) Fail("The HITMAN scene or runtime session changed. Resolve a new entity selector.");
    const std::string generation = sceneGeneration;
    uint64_t id = ParseHex(Text(Field(selector, "id")));
    Entity selected{};
    auto match = [&](const Entity& entity)
    {
        if (entity.id != id) return;
        if (selected.reference && (selected.reference != entity.reference || selected.type != entity.type))
            Fail("The logical HITMAN entity ID is ambiguous in this scene. No entity was selected.");
        selected = entity;
    };
    for (const auto& item : EntityEntries()) if (item.id == id)
    {
        Entity entity = ResolveReference(item.reference);
        if (entity.id != id) Fail("The engine entity ID changed during resolution.");
        match(entity);
    }
    if (!selected.reference)
    {
        // Dynamic local endpoints need not belong to the scene's enumerated map.
        // Consult these qualified paths only when the map has no match, keeping
        // ordinary mapped selections independent of player/camera availability.
        // Require the same logical ID; never substitute a different current entity.
        uintptr_t player = CurrentPlayerReference();
        if (player) match(ResolveReference(player));
        uintptr_t camera = CurrentCameraReference();
        if (camera) match(ResolveReference(camera));
    }
    RequireScene();
    if (sceneGeneration != generation) Fail("The HITMAN scene or runtime session changed. Resolve a new entity selector.");
    if (selected.reference) return selected;
    Fail("The logical HITMAN entity ID does not exist in this scene.");
}
struct Interface { std::string name; uintptr_t address; uintptr_t typeId = 0; };
std::vector<Interface> Interfaces(const Entity& entity)
{
    NativeArray array = ArrayView(Read<uintptr_t>(Offset(entity.type, 0x20)), 16, 256);
    std::vector<Interface> interfaces;
    for (size_t i = 0; i < array.count; ++i)
    {
        uintptr_t item = Offset(array.data, static_cast<int64_t>(i * 16));
        try
        {
            auto type = Type(Read<uintptr_t>(item));
            interfaces.push_back({type.name, Offset(entity.reference, Read<int64_t>(Offset(item, 8))), type.id});
        }
        catch (const MissingTypeMetadata&)
        {
            // Keep the gap visible without manufacturing an interface name or address.
            interfaces.push_back({"<unavailable interface " + std::to_string(i) + ": native type metadata is missing>", 0});
        }
    }
    return interfaces;
}
uintptr_t Spatial(const std::vector<Interface>& interfaces)
{
    uintptr_t spatial = 0;
    for (const auto& item : interfaces) if (item.name == "ZSpatialEntity")
    {
        if (spatial && spatial != item.address) Fail("The entity has ambiguous ZSpatialEntity interfaces.");
        spatial = item.address;
    }
    return spatial;
}
uintptr_t QualifiedCurrentHitman(const Entity& entity, const std::vector<Interface>& interfaces)
{
    if (!hitmanTypeId || !hitmanFlagGetter) return 0;
    uintptr_t player = 0;
    for (const auto& item : interfaces) if (item.typeId == hitmanTypeId && item.name == "ZHitman5")
    {
        if (player && player != item.address) Fail("The entity has ambiguous ZHitman5 interfaces.");
        player = item.address;
    }
    if (!player) return 0;
    uintptr_t current = CurrentPlayerReference();
    if (!current) return 0;
    Entity local = ResolveReference(current);
    if (local.reference != entity.reference || local.type != entity.type || local.id != entity.id) return 0;
    // Inventory queries in the qualified image use player+2F8, virtual slot120.
    // Its exact getter tests +F50, corroborating the player+1248 custom flags.
    uintptr_t vtable = Read<uintptr_t>(Offset(player, 0x2F8));
    if (Read<uintptr_t>(Offset(vtable, 0x120)) != hitmanFlagGetter) Fail("The current player's custom-flag getter differs from the qualified HITMAN build.");
    RequireCode(hitmanFlagGetter);
    return player;
}
bool IsPlayerCheatProperty(const std::string& name) { return name == InfiniteAmmoProperty || name == AiHiddenProperty; }
void AddPlayerCheatProperties(Value& properties, const Entity& entity, const std::vector<Interface>& interfaces)
{
    uintptr_t player = QualifiedCurrentHitman(entity, interfaces);
    if (!player) return;
    if (properties.Find(InfiniteAmmoProperty) || properties.Find(AiHiddenProperty)) Fail("A native reflected property conflicts with the qualified trainer property namespace.");
    uint64_t flags = Read<uint64_t>(Offset(player, PlayerCustomFlagsOffset));
    unsigned char hiding = Read<unsigned char>(Offset(player, PlayerHidingOffset));
    if (hiding > 1) Fail("The current player's hiding flag is outside its qualified bool layout.");
    properties.members.emplace_back(InfiniteAmmoProperty, Object({{"type", String("bool")}, {"data", Boolean((flags & LimitedAmmoMask) == 0)}}));
    properties.members.emplace_back(AiHiddenProperty, Object({{"type", String("bool")}, {"data", Boolean(hiding != 0)}}));
}
struct Property
{
    uint32_t id = 0;
    std::string name;
    TypeInfo type;
    uintptr_t address = 0;
    uint32_t flags = 0;
    uint64_t extra = 0;
    uintptr_t getter = 0;
    std::string unavailable;
    bool ambiguous = false;
};
std::vector<Property> Properties(const Entity& entity)
{
    NativeArray array = ArrayView(Read<uintptr_t>(Offset(entity.type, 8)), 40, MaxProperties);
    std::vector<Property> properties; properties.reserve(array.count);
    std::unordered_map<std::string, size_t> names;
    std::unordered_map<uint32_t, size_t> ids;
    for (size_t i = 0; i < array.count; ++i)
    {
        uintptr_t item = Offset(array.data, static_cast<int64_t>(i * 40));
        uintptr_t info = Read<uintptr_t>(item);
        uint32_t id = Read<uint32_t>(Offset(item, 16));
        if (!info) continue;
        std::string name;
        // A dynamic PropertyInfo need not have the static named-record prefix.
        // Verify the preceding record's ID before interpreting its name pointer.
        try { if (Read<uint32_t>(Offset(info, -8)) == id) name = CString(Read<uintptr_t>(Offset(info, -16)), 256); }
        catch (const std::exception&) { }
        if (name.empty()) name = "~" + Hex(id, 8);
        Property property; property.id = id; property.name = std::move(name);
        try
        {
            property.type = Type(Read<uintptr_t>(info));
            property.address = Offset(entity.reference, Read<int64_t>(Offset(item, 8)));
            property.flags = Read<uint32_t>(Offset(info, 16));
            property.extra = Read<uint64_t>(Offset(info, 8));
            property.getter = Read<uintptr_t>(Offset(info, 32));
        }
        catch (const MissingTypeMetadata& error) { property.unavailable = error.what(); }
        // The engine setter can dispatch every matching ID. Never silently select
        // one descriptor when its ID or displayed name is duplicated.
        auto [named, newName] = names.emplace(property.name, properties.size());
        auto [identified, newId] = ids.emplace(id, properties.size());
        if (!newName) properties[named->second].ambiguous = property.ambiguous = true;
        if (!newId) properties[identified->second].ambiguous = property.ambiguous = true;
        properties.push_back(std::move(property));
    }
    return properties;
}
uint32_t PinId(const std::string& name)
{
    if (name.empty() || name.size() > 256) Fail("Choose a pin name or ~ID of 1 to 256 bytes.");
    if (name[0] == '~')
    {
        uint32_t id = 0;
        if (name.size() != 9) Fail("A pin ID uses ~ followed by eight hexadecimal digits.");
        auto parsed = std::from_chars(name.data() + 1, name.data() + name.size(), id, 16);
        if (parsed.ec != std::errc{} || parsed.ptr != name.data() + name.size()) Fail("Invalid pin ID.");
        return id;
    }
    // Standard IEEE CRC-32, verified against installed named-property IDs.
    uint32_t crc = UINT32_MAX;
    for (unsigned char value : name)
    {
        if (value < 0x20) Fail("Pin names cannot contain control characters.");
        crc ^= value;
        for (int bit = 0; bit < 8; ++bit) crc = (crc >> 1) ^ ((crc & 1) ? 0xEDB88320u : 0u);
    }
    return ~crc;
}
std::map<uint32_t, bool> Pins(const Entity& entity, bool output)
{
    NativeArray array = ArrayView(Read<uintptr_t>(Offset(entity.type, output ? 0x40 : 0x38)), 40, 4096);
    std::map<uint32_t, bool> pins;
    for (size_t i = 0; i < array.count; ++i)
    {
        uintptr_t item = Offset(array.data, static_cast<int64_t>(i * 40));
        uint32_t id = Read<uint32_t>(Offset(item, 32));
        bool qualified = false;
        try
        {
            uintptr_t info = Read<uintptr_t>(Offset(item, 8));
            uintptr_t invoker = Read<uintptr_t>(info);
            if (invoker == noPayloadInvoker)
            {
                RequireCode(invoker); RequireCode(Read<uintptr_t>(Offset(info, 8)));
                uintptr_t instance = Offset(entity.reference, Read<int64_t>(item));
                instance = Offset(instance, Read<int32_t>(Offset(info, 16)));
                Read<unsigned char>(instance); qualified = true;
            }
        }
        catch (const std::exception&) { }
        auto found = pins.find(id);
        if (found == pins.end()) pins.emplace(id, qualified); else found->second = found->second && qualified;
    }
    return pins;
}
Value PinList(const Entity& entity, bool output)
{
    Value result = Array();
    for (const auto& pin : Pins(entity, output)) if (pin.second) result.items.push_back(String("~" + Hex(pin.first, 8)));
    return result;
}
size_t ScalarSize(const std::string& type)
{
    if (type == "bool" || type == "int8" || type == "uint8") return 1;
    if (type == "int16" || type == "uint16") return 2;
    if (type == "int32" || type == "uint32" || type == "float32") return 4;
    if (type == "int64" || type == "uint64" || type == "float64") return 8;
    return 0;
}
std::array<unsigned char, 16> ScalarBytes(const Property& property)
{
    size_t size = ScalarSize(property.type.name);
    if (!size) { auto codec = Codec(property.type); if (codec) size = codec->count * sizeof(float); }
    if (!size || property.type.size != size) Fail("This reflected scalar layout is not qualified.");
    alignas(16) std::array<unsigned char, 16> data{};
    if (property.flags & 16u)
    {
        RequireCode(property.getter);
        if (!CallGetter(property.getter, property.address, data.data(), property.extra)) Fail("The reflected scalar getter failed.");
    }
    else ReadMemory(property.address, data.data(), size);
    return data;
}
template<class T> T FromBytes(const std::array<unsigned char, 16>& bytes) { T value{}; std::memcpy(&value, bytes.data(), sizeof(value)); return value; }
Value PropertyValue(const Property& property)
{
    const std::string& type = property.type.name;
    if (ScalarSize(type))
    {
        auto bytes = ScalarBytes(property);
        if (type == "bool") return Boolean(FromBytes<unsigned char>(bytes) != 0);
        if (type == "int8") return Numeric(FromBytes<int8_t>(bytes));
        if (type == "uint8") return Numeric(FromBytes<uint8_t>(bytes));
        if (type == "int16") return Numeric(FromBytes<int16_t>(bytes));
        if (type == "uint16") return Numeric(FromBytes<uint16_t>(bytes));
        if (type == "int32") return Numeric(FromBytes<int32_t>(bytes));
        if (type == "uint32") return Numeric(FromBytes<uint32_t>(bytes));
        if (type == "int64") return Numeric(FromBytes<int64_t>(bytes));
        if (type == "uint64") return Numeric(FromBytes<uint64_t>(bytes));
        if (type == "float32") return Numeric(FromBytes<float>(bytes));
        return Numeric(FromBytes<double>(bytes));
    }
    if (auto codec = Codec(property.type))
    {
        auto bytes = ScalarBytes(property); Value result = Object({});
        for (size_t i = 0; i < codec->count; ++i)
        {
            float value = 0; std::memcpy(&value, bytes.data() + i * sizeof(float), sizeof(float));
            result.members.emplace_back(codec->fields[i], Numeric(value));
        }
        return result;
    }
    if (QualifiedString(property.type))
    {
        if (!(property.flags & 16u)) return String(StringData(Read<NativeString>(property.address)));
        RequireCode(stringDestroyFunction); RequireCode(property.getter);
        TemporaryString value;
        if (!CallGetter(property.getter, property.address, &value.value, property.extra))
        { value.AbandonAfterFault(); Fail("The reflected string getter faulted; partial native ownership was not assumed."); }
        std::string result = StringData(value.value); value.Release(); return String(std::move(result));
    }
    if (property.flags & 16u) return Object({{"unavailable", String("This complex getter's layout and lifetime are not qualified; it was not invoked.")}});
    if (type == "ZString" && property.type.size == 16)
    {
        auto text = Read<std::array<uint64_t, 2>>(property.address);
        size_t length = static_cast<size_t>(text[0] & 0x3FFFFFFFu);
        if (length > 16000) return Object({{"unavailable", String("The string exceeds the 16000-byte inspection bound.")}});
        std::string result(length, '\0'); if (length) ReadMemory(static_cast<uintptr_t>(text[1]), result.data(), length);
        return String(std::move(result));
    }
    size_t length = std::min(size_t{256}, static_cast<size_t>(property.type.size));
    std::vector<unsigned char> bytes(length); if (length) ReadMemory(property.address, bytes.data(), length);
    std::string hex; hex.reserve(length * 2); for (unsigned char value : bytes) hex += Hex(value, 2);
    return Object({{"rawBytes", String(hex)}, {"nativeSize", Numeric(property.type.size)}, {"truncated", Boolean(length != property.type.size)}, {"interpreted", Boolean(false)}});
}
template<class T> void EncodeInteger(const Value& value, std::array<unsigned char, 16>& bytes)
{
    if (value.kind != Kind::Number) Fail("The requested value does not fit the reflected integer type.");
    T number{};
    auto result = std::from_chars(value.text.data(), value.text.data() + value.text.size(), number);
    if (result.ec != std::errc{} || result.ptr != value.text.data() + value.text.size()) Fail("The requested value does not fit the reflected integer type.");
    std::memcpy(bytes.data(), &number, sizeof(number));
}
std::array<unsigned char, 16> EncodeScalar(const Property& property, const Value& value)
{
    const std::string& type = property.type.name;
    std::array<unsigned char, 16> bytes{};
    if (auto codec = Codec(property.type))
    {
        if (value.kind != Kind::Object || value.members.size() != codec->count) Fail("The typed vector/color value needs exactly its named components.");
        std::array<bool, 4> seen{};
        for (const auto& member : value.members)
        {
            size_t index = 0; while (index < codec->count && member.first != codec->fields[index]) ++index;
            if (index == codec->count || seen[index]) Fail("The typed vector/color value contains an unknown or duplicate component.");
            seen[index] = true;
            float number = static_cast<float>(Real(member.second)); if (!std::isfinite(number)) Fail("Vector/color components must fit finite float32 values.");
            std::memcpy(bytes.data() + index * sizeof(float), &number, sizeof(float));
        }
        return bytes;
    }
    if (!ScalarSize(type) || property.type.size != ScalarSize(type)) Fail("This native complex type is not qualified for writes. Use numeric/bool, ZString, or a supported typed vector/color value.");
    if (type == "bool") { if (value.kind != Kind::Bool) Fail("A bool property needs true or false."); bytes[0] = value.boolean ? 1 : 0; }
    else if (type == "int8") EncodeInteger<int8_t>(value, bytes);
    else if (type == "uint8") EncodeInteger<uint8_t>(value, bytes);
    else if (type == "int16") EncodeInteger<int16_t>(value, bytes);
    else if (type == "uint16") EncodeInteger<uint16_t>(value, bytes);
    else if (type == "int32") EncodeInteger<int32_t>(value, bytes);
    else if (type == "uint32") EncodeInteger<uint32_t>(value, bytes);
    else if (type == "int64") EncodeInteger<int64_t>(value, bytes);
    else if (type == "uint64") EncodeInteger<uint64_t>(value, bytes);
    else if (type == "float32") { float number = static_cast<float>(Real(value)); if (!std::isfinite(number)) Fail("The value is outside float32 range."); std::memcpy(bytes.data(), &number, sizeof(number)); }
    else { double number = Real(value); std::memcpy(bytes.data(), &number, sizeof(number)); }
    return bytes;
}

Matrix WorldMatrix(uintptr_t spatial)
{
    if (!spatial) Fail("This entity has no verified ZSpatialEntity interface.");
    if (Read<uint32_t>(Offset(spatial, 0x6C)) & 0x80000u)
    {
        RequireCode(updateMatrixFunction);
        if (!CallNoArgMember(updateMatrixFunction, spatial)) Fail("The engine world-transform refresh failed.");
    }
    auto packed = Read<std::array<float, 12>>(Offset(spatial, 0x20));
    Matrix matrix{};
    for (size_t row = 0; row < 4; ++row) for (size_t column = 0; column < 3; ++column)
    {
        float value = packed[row * 3 + column]; if (!std::isfinite(value)) Fail("The entity has a non-finite world transform.");
        matrix.values[row * 4 + column] = value;
    }
    matrix.values[15] = 1;
    return matrix;
}
Value VectorJson(float x, float y, float z) { return Object({{"x", Numeric(x)}, {"y", Numeric(y)}, {"z", Numeric(z)}}); }
bool RigidMatrix(const Matrix& matrix)
{
    for (size_t row = 0; row < 3; ++row)
        for (size_t other = row; other < 3; ++other)
        {
            double dot = 0;
            for (size_t axis = 0; axis < 3; ++axis) dot += static_cast<double>(matrix.values[row * 4 + axis]) * matrix.values[other * 4 + axis];
            if (!std::isfinite(dot) || std::abs(dot - (row == other ? 1.0 : 0.0)) > 0.0001) return false;
        }
    const float* v = matrix.values;
    double determinant = static_cast<double>(v[0]) * (static_cast<double>(v[5]) * v[10] - static_cast<double>(v[6]) * v[9]) -
        static_cast<double>(v[1]) * (static_cast<double>(v[4]) * v[10] - static_cast<double>(v[6]) * v[8]) +
        static_cast<double>(v[2]) * (static_cast<double>(v[4]) * v[9] - static_cast<double>(v[5]) * v[8]);
    return std::isfinite(determinant) && std::abs(determinant - 1.0) <= 0.0001;
}
Value TransformJson(const Matrix& matrix)
{
    using namespace DirectX;
    XMVECTOR scale{}, rotation{}, translation{};
    XMMATRIX m = XMLoadFloat4x4(reinterpret_cast<const XMFLOAT4X4*>(matrix.values));
    if (!XMMatrixDecompose(&scale, &rotation, &translation, m)) Fail("The engine transform cannot be represented as position, rotation and scale.");
    XMFLOAT4 q{}; XMStoreFloat4(&q, XMQuaternionNormalize(rotation));
    float pitch = std::asin(std::clamp(2.0f * (q.w * q.x - q.y * q.z), -1.0f, 1.0f));
    float yaw = std::atan2(2.0f * (q.w * q.y + q.x * q.z), 1.0f - 2.0f * (q.x * q.x + q.y * q.y));
    float roll = std::atan2(2.0f * (q.w * q.z + q.x * q.y), 1.0f - 2.0f * (q.x * q.x + q.z * q.z));
    return Object({{"position", VectorJson(matrix.values[12], matrix.values[13], matrix.values[14])},
        {"rotation", Object({{"yaw", Numeric(yaw)}, {"pitch", Numeric(pitch)}, {"roll", Numeric(roll)}})},
        {"scale", RigidMatrix(matrix) ? VectorJson(1, 1, 1) : VectorJson(XMVectorGetX(scale), XMVectorGetY(scale), XMVectorGetZ(scale))}});
}
float Coordinate(const Value& object, const char* name)
{
    float value = static_cast<float>(Real(Field(object, name)));
    if (!std::isfinite(value)) Fail("Transform components must fit finite float32 values.");
    return value;
}
Matrix RequestedTransform(const Value& value)
{
    using namespace DirectX;
    const auto& position = Field(value, "position"); const auto& rotation = Field(value, "rotation"); const auto& scale = Field(value, "scale");
    float x = Coordinate(position, "x"), y = Coordinate(position, "y"), z = Coordinate(position, "z");
    float sx = Coordinate(scale, "x"), sy = Coordinate(scale, "y"), sz = Coordinate(scale, "z");
    if (sx != 1.0f || sy != 1.0f || sz != 1.0f) Fail("The verified spatial setter supports rigid transforms only. Scale changes are not qualified; use unit scale (1, 1, 1).");
    XMMATRIX matrix = XMMatrixScaling(sx, sy, sz) * XMMatrixRotationRollPitchYaw(Coordinate(rotation, "pitch"), Coordinate(rotation, "yaw"), Coordinate(rotation, "roll")) * XMMatrixTranslation(x, y, z);
    Matrix result{}; XMStoreFloat4x4(reinterpret_cast<XMFLOAT4X4*>(result.values), matrix); return result;
}
bool SameMatrix(const Matrix& a, const Matrix& b)
{
    for (size_t i = 0; i < 16; ++i) if (!std::isfinite(a.values[i]) || !std::isfinite(b.values[i]) || (a.values[i] != b.values[i] && std::abs(a.values[i] - b.values[i]) > 0.0001f)) return false;
    return true;
}
bool ExactMatrix(const Matrix& a, const Matrix& b)
{
    for (size_t i = 0; i < 16; ++i) if (!std::isfinite(a.values[i]) || a.values[i] != b.values[i]) return false;
    return true;
}
struct Job;
void CheckJob(Job& job);
void BeforeMutation(Job& job, const Entity& entity, const std::string& generation);

// Qualified vtable entries are aligned pointers in read-only data. Change one
// atomically and preserve a hook installed by another component.
void ExchangeHookSlot(uintptr_t location, uintptr_t expected, uintptr_t replacement)
{
    if (location % alignof(uintptr_t)) Fail("Unaligned HITMAN virtual method slot.");
    uintptr_t before = Read<uintptr_t>(location);
    if (before == replacement) return;
    if (before != expected) Fail("Another component changed this virtual method slot.");
    auto slot = reinterpret_cast<void* volatile*>(location);
    DWORD protection = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(location), sizeof(void*), PAGE_READWRITE, &protection))
        Fail("The virtual method slot could not be prepared.");
    void* old = InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(replacement), reinterpret_cast<void*>(expected));
    DWORD ignored = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(location), sizeof(void*), protection, &ignored))
    {
        if (old == reinterpret_cast<void*>(expected))
            InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(expected), reinterpret_cast<void*>(replacement));
        VirtualProtect(reinterpret_cast<void*>(location), sizeof(void*), protection, &ignored);
        Fail("The virtual method slot protection could not be restored.");
    }
    if (old != reinterpret_cast<void*>(expected)) Fail("Another component changed the virtual method slot during activation.");
}

#include "GlacierItems.h"
#include "GlacierInventory.h"
#include "GlacierMagazine.h"
#include "GlacierAim.h"
#include "GlacierCombat.h"
#include "GlacierNpcDetection.h"
#include "GlacierCameras.h"
#include "GlacierCarry.h"
#include "GlacierSpeed.h"
#include "GlacierEvidence.h"
#include "GlacierChallengeJournal.h"
#include "GlacierObjectives.h"
#include "GlacierDisguise.h"
#include "GlacierNpcEsp.h"
#include "GlacierRenderQueue.h"
using GlacierPresentation::ReadPresentation;
uintptr_t renderDeviceSlot{};

Value Snapshot(const Entity& entity, bool details, bool objectiveNames = false)
{
    auto interfaces = Interfaces(entity);
    std::string type = "GlacierEntity";
    Value names = Array();
    for (const auto& item : interfaces)
    {
        names.items.push_back(String(item.name));
        if (type == "GlacierEntity" && item.name.size() > 1 && item.name[0] == 'Z') type = item.name;
    }
    Value result = Object({{"id", String(Hex(entity.id))}, {"source", String("native")}, {"tblu", String("")},
        {"sceneGeneration", String(sceneGeneration)}, {"name", String(type + " [" + Hex(entity.id) + "]")}, {"type", String(type)}, {"interfaces", std::move(names)}});
    if (!details) return result;
    result.members.emplace_back("inputPins", PinList(entity, false));
    result.members.emplace_back("outputPins", PinList(entity, true));
    Value values = Object({});
    std::set<std::string> propertyNames;
    for (const auto& property : Properties(entity))
    {
        if (!propertyNames.insert(property.name).second) continue;
        Value data = property.ambiguous ? Object({{"unavailable", String("The reflected property name or ID is duplicated; it cannot be selected unambiguously.")}}) :
            !property.unavailable.empty() ? Object({{"unavailable", String(property.unavailable)}}) : PropertyValue(property);
        values.members.emplace_back(property.name, Object({{"type", String(property.type.name.empty() ? "unavailable" : property.type.name)}, {"data", std::move(data)}}));
    }
    AddPlayerCheatProperties(values, entity, interfaces);
    AddInventoryProperties(values, entity);
    AddNpcCheatProperties(values, entity, interfaces);
    AddCameraCheatProperties(values, entity, interfaces);
    AddAimProperties(values, entity, interfaces);
    AddCarryProperties(values, entity, interfaces);
    AddPlayerSpeedProperties(values, entity);
    AddEvidenceProperty(values);
    AddObjectiveProperties(values, entity, objectiveNames);
    AddDisguiseProperty(values, entity, interfaces);
    AddCombatProperties(values, entity, interfaces);
    AddItemProperties(values, entity);
    AddMagazineProperties(values, entity, interfaces);
    result.members.emplace_back("properties", std::move(values));
    uintptr_t spatial = Spatial(interfaces);
    if (spatial) result.members.emplace_back("transform", TransformJson(WorldMatrix(spatial)));
    return result;
}

struct EntityPage
{
    std::vector<uint64_t> ids;
    uint64_t fingerprint = 0;
    std::string generation;
    std::string filter;
    size_t cursor = 0;
    int offset = 0;
    int count = 100;
    int total = 0;
    Value entities = Array();
};
struct Job
{
    Value request;
    std::function<void()> check;
    std::mutex gate;
    std::condition_variable changed;
    std::atomic<bool> abandoned{false};
    std::atomic<bool> mutationStarted{false};
    bool done = false;
    Value result;
    std::string error;
    std::unique_ptr<EntityPage> page;
    bool continueNextFrame = false;
};
std::mutex queueGate;
std::deque<std::shared_ptr<Job>> queue;
std::string Operation(const Value& request)
{
    const auto& operation = Field(request, "operation");
    if (operation.kind != Kind::String) Fail("HITMAN operations use their named protocol values.");
    static const std::set<std::string> allowed{"Describe", "ListEntities", "GetEntity", "SetProperty", "SetTransform", "SetPosition", "SignalInput", "SignalOutput"};
    if (!allowed.count(operation.text)) Fail("Unknown native HITMAN operation.");
    return operation.text;
}
void CheckJob(Job& job) { if (job.abandoned.load()) Fail("The HITMAN request was cancelled before engine dispatch."); job.check(); }
void BeforeMutation(Job& job, const Entity& entity, const std::string& generation)
{
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || EntityType(entity.reference) != entity.type || Read<uint64_t>(Offset(entity.type, 0x58)) != entity.id || (Read<uint32_t>(Offset(entity.reference, 12)) & 8u))
        Fail("The HITMAN scene or entity changed before the mutation.");
    const auto* selector = job.request.Find("entity");
    if (selector && TextOr(*selector, "kind") == "Player" && TextOr(*selector, "source") == "trainer.MaintainedAbility" &&
        !QualifiedCurrentHitman(entity, Interfaces(entity)))
        Fail("The observed agent is no longer the current local player.");
    CheckJob(job); job.mutationStarted.store(true);
}
void SetPlayerCheat(Job& job, const Entity& entity, const std::string& generation, const std::string& name, const Value& value)
{
    if (!IsPlayerCheatProperty(name) || value.kind != Kind::Bool) Fail("Qualified player cheats accept only their named bool values.");
    uintptr_t player = QualifiedCurrentHitman(entity, Interfaces(entity));
    if (!player) Fail("This trainer property is available only on the current qualified local ZHitman5 player.");
    if (name == InfiniteAmmoProperty)
    {
        uintptr_t address = Offset(player, PlayerCustomFlagsOffset);
        if (address % alignof(uint64_t)) Fail("The player's custom flags are not aligned for their qualified update.");
        uint64_t before = Read<uint64_t>(address);
        uint64_t desired = value.boolean ? before & ~LimitedAmmoMask : before | LimitedAmmoMask;
        if (before != desired)
        {
            BeforeMutation(job, entity, generation);
            if (QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The local player changed before its cheat update.");
            uint64_t observed = 0;
            if (!ComparePlayerFlags(address, before, desired, &observed)) Fail("The qualified custom-flag update faulted; no mutation was replayed.");
            if (observed != before) Fail("The player's flags changed before the update; the comparison refused it and no retry was made.");
            CheckJob(job); RequireScene();
            if (sceneGeneration != generation || QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The scene or local player changed after its cheat update.");
            if (Read<uint64_t>(address) != desired) Fail("The player's custom flags did not read back as requested.");
        }
    }
    else
    {
        uintptr_t address = Offset(player, PlayerHidingOffset);
        unsigned char before = Read<unsigned char>(address), desired = value.boolean ? 1 : 0;
        if (before > 1) Fail("The current player's hiding flag is outside its qualified bool layout.");
        if (before != desired)
        {
            BeforeMutation(job, entity, generation);
            if (QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The local player changed before its cheat update.");
            unsigned char observed = 0;
            if (!ComparePlayerHiding(address, before, desired, &observed)) Fail("The qualified hiding-flag update faulted; no mutation was replayed.");
            if (observed != before) Fail("The player's hiding flag changed before the update; the comparison refused it and no retry was made.");
            CheckJob(job); RequireScene();
            if (sceneGeneration != generation || QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The scene or local player changed after its cheat update.");
            if (Read<unsigned char>(address) != desired) Fail("The player's hiding flag did not read back as requested.");
        }
    }
}
#include "GlacierDiscoveryCatalog.h"
#include "GlacierDiscoveryEntities.h"
#include "GlacierDiscoveryState.h"
#include "GlacierDiscovery.h"
#include "GlacierMissionStories.h"
#include "GlacierMissionItems.h"
#include "GlacierChallengeEvents.h"

Value SampleNpcEsp(Job& job, const Value& request)
{
    if (TextOr(Field(request, "entity"), "kind") != "Player") Fail("Choose the current player to sample NPC ESP.");
    const int limit = PageNumber(request, "count", 32, 64);
    if (limit == 0) Fail("NPC ESP needs a marker limit from 1 to 64.");
    SampleScene();
    if (!sceneContext || !sceneReference || sceneStage != 8) return Success("Waiting for a playable mission.");
    const auto reference = CurrentPlayerReference();
    if (!reference) return Success("Waiting for Agent 47.");
    const auto normalized = NormalizeReference(reference);
    if (!Read<uintptr_t>(normalized) || (Read<uint32_t>(Offset(normalized, 12)) & 8u)) return Success("Waiting for Agent 47.");
    const auto player = ResolveReference(normalized);
    const auto generation = sceneGeneration;
    auto data = ReadNpcEsp(job, player, limit);
    CheckJob(job); SampleScene();
    if (sceneGeneration != generation || CurrentPlayerReference() != reference) return Success("Waiting for the new mission player.");
    Value snapshot = Snapshot(player, false);
    snapshot.members.emplace_back("properties", Object({{NpcEspProperty, Object({{"type", String("NpcEsp")}, {"data", std::move(data)}})}}));
    Value result = Success("Read active NPC screen markers from the mission camera.");
    result.members.emplace_back("entity", std::move(snapshot));
    return result;
}

Value Run(Job& job)
{
    CheckJob(job);
    const Value& request = job.request;
    std::string operation = Operation(request);
    if (!IsQualifiedBuild(initializedHash) || TextOr(request, "expectedModule") != "HITMAN3.exe" || Upper(TextOr(request, "expectedSha256")) != initializedHash)
        Fail("This helper belongs to a different HITMAN build than the initialized runtime. Regenerate it for the currently attached executable.");
    if (operation == "Describe") return Success(Capabilities);
    if (operation == "GetEntity" && TextOr(request, "property") == NpcEspProperty) return SampleNpcEsp(job, request);
    RequireScene();
    std::string generation = sceneGeneration;
    if (operation == "ListEntities")
    {
        auto entries = EntityEntries();
        uint64_t fingerprint = 0;
        std::unordered_map<uint64_t, uintptr_t> current;
        for (const auto& entry : entries) { current.emplace(entry.id, entry.reference); fingerprint ^= (entry.id + 0x9E3779B97F4A7C15ULL) * 0xBF58476D1CE4E5B9ULL; }
        if (!job.page)
        {
            job.page = std::make_unique<EntityPage>();
            auto& page = *job.page;
            page.filter = Lower(TextOr(request, "filter"));
            if (page.filter.size() > 256) Fail("The entity filter exceeds 256 characters.");
            page.offset = PageNumber(request, "offset", 0, 100000); page.count = PageNumber(request, "count", 100, 200);
            if (!page.count) Fail("Request a page of 1 to 200 entities.");
            page.generation = generation; page.fingerprint = fingerprint;
            if (page.filter.empty())
            {
                page.total = static_cast<int>(entries.size());
                size_t end = std::min(entries.size(), static_cast<size_t>(page.offset + page.count));
                for (size_t i = static_cast<size_t>(page.offset); i < end; ++i) page.ids.push_back(entries[i].id);
            }
            else for (const auto& entry : entries) page.ids.push_back(entry.id);
        }
        auto& page = *job.page;
        if (generation != page.generation || fingerprint != page.fingerprint) Fail("The HITMAN scene entity set changed during enumeration. Request a fresh page.");
        auto started = std::chrono::steady_clock::now();
        for (int work = 0; page.cursor < page.ids.size() && work < 64; ++work)
        {
            CheckJob(job);
            auto found = current.find(page.ids[page.cursor++]);
            if (found == current.end()) Fail("An enumerated HITMAN entity no longer exists.");
            Entity entity = ResolveReference(found->second);
            if (entity.id != found->first) Fail("The entity map and reflected IDs disagree.");
            Value snapshot = Snapshot(entity, false);
            bool matches = page.filter.empty() || Lower(Text(Field(snapshot, "name"))).find(page.filter) != std::string::npos || Lower(Text(Field(snapshot, "type"))).find(page.filter) != std::string::npos;
            if (!matches) for (const auto& interfaceName : Field(snapshot, "interfaces").items)
            {
                const std::string& name = Text(interfaceName);
                if (name.rfind("<unavailable interface ", 0) != 0 && Lower(name).find(page.filter) != std::string::npos) { matches = true; break; }
            }
            if (matches && (page.filter.empty() || page.total++ >= page.offset) && page.entities.items.size() < static_cast<size_t>(page.count)) page.entities.items.push_back(std::move(snapshot));
            if (std::chrono::steady_clock::now() - started >= std::chrono::milliseconds(4)) break;
        }
        RequireScene(); if (sceneGeneration != generation) Fail("The HITMAN scene changed during entity enumeration.");
        if (page.cursor < page.ids.size()) { job.continueNextFrame = true; return {}; }
        Value result = Success("Read current engine entity IDs and native interface names.");
        result.members.emplace_back("entities", std::move(page.entities)); result.members.emplace_back("total", Numeric(page.total)); return result;
    }
    const Value& selector = Field(request, "entity");
    if (operation == "SignalInput" && TextOr(request, "property") == DiscoveryInput && !TextOr(selector, "tblu").empty())
        return DispatchAreaDiscovery(job, selector, generation, LoadedDiscoveryAreas());
    if (TextOr(request, "property") == ChallengeEarnProperty && operation == "SetProperty")
    {
        if (TextOr(selector, "kind") != "Player") Fail("Choose the player in the current mission.");
        Value data = EarnChallenge(job, Field(request, "value"), generation);
        CheckJob(job); RequireScene();
        if (sceneGeneration != generation) Fail("The mission changed while earning the challenge.");
        Value snapshot = Object({{"id", String(Hex(DiscoveryResourceId(Offset(sceneContext, 0x60))))},
            {"source", String("native")}, {"type", String("ChallengeEarn")}, {"sceneGeneration", String(generation)}});
        snapshot.members.emplace_back("properties", Object({{ChallengeEarnProperty, Object({{"type", String("ChallengeEarn")}, {"data", std::move(data)}})}}));
        Value result = Success("Raised the challenge's own mission event once. HITMAN's service decides the credit.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    if (TextOr(request, "property") == MissionStoriesProperty && (operation == "GetEntity" || operation == "SetProperty"))
    {
        if (TextOr(selector, "kind") != "Player")
            Fail("Choose the player in the current mission.");
        Value data = operation == "GetEntity"
            ? ListMissionStories(generation)
            : ChangeMissionStory(job, Field(request, "value"), generation);
        CheckJob(job); RequireScene();
        if (sceneGeneration != generation) Fail("The mission changed while reading its story state.");
        // This scene-owned response is independent of 47's player registration during starts and restarts.
        Value snapshot = Object({{"id", String(Hex(DiscoveryResourceId(Offset(sceneContext, 0x60))))},
            {"source", String("native")}, {"type", String("MissionStoryList")}, {"sceneGeneration", String(generation)}});
        snapshot.members.emplace_back("properties", Object({{MissionStoriesProperty, Object({{"type", String("MissionStories")}, {"data", std::move(data)}})}}));
        Value result = Success(operation == "GetEntity" ? "Read this run's mission stories." : "Verified the selected mission story in this run.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    Entity entity = Resolve(selector);
    if (operation == "GetEntity" && TextOr(request, "property") == "trainer.AbilityState")
    {
        const auto interfaces = Interfaces(entity);
        if (TextOr(selector, "kind") != "Player" || !QualifiedCurrentHitman(entity, interfaces))
            Fail("Ability reapply is waiting for the current playable Agent 47.");
        // Only the sustained controls need polling. Avoid unrelated inventory, mission,
        // disguise, transform and pin enumeration on ordinary reapply heartbeats.
        Value values = Object({});
        for (const auto& property : Properties(entity))
        {
            if ((property.name == "m_bIsInvincible" || property.name == "m_bVisible") &&
                property.type.name == "bool" && !property.ambiguous && property.unavailable.empty())
                values.members.emplace_back(property.name, Object({{"type", String("bool")}, {"data", PropertyValue(property)}}));
        }
        AddPlayerCheatProperties(values, entity, interfaces);
        AddMagazineProperties(values, entity, interfaces);
        AddAimProperties(values, entity, interfaces);
        AddCombatProperties(values, entity, interfaces);
        AddNpcCheatProperties(values, entity, interfaces);
        AddCameraCheatProperties(values, entity, interfaces);
        AddCarryProperties(values, entity, interfaces);
        AddPlayerSpeedProperties(values, entity);
        values.members.emplace_back("trainer.AbilityState", Object({{"type", String("bool")}, {"data", Boolean(true)}}));
        CheckJob(job); RequireScene();
        if (sceneGeneration != generation || ResolveReference(CurrentPlayerReference()).reference != entity.reference)
            Fail("The mission or local player changed while reading abilities.");
        Value snapshot = Snapshot(entity, false);
        snapshot.members.emplace_back("properties", std::move(values));
        Value result = Success("Read the current mission's player abilities.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    if (operation == "GetEntity" && TextOr(request, "property") == DiscoveryListProperty)
    {
        if (TextOr(selector, "kind") != "Player") Fail("Read the discovery area list from the current player.");
        Value rows = DiscoveryList(LoadedDiscoveryAreas());
        CheckJob(job); RequireScene();
        if (generation != sceneGeneration) Fail("The mission changed while listing discovery areas.");
        Value snapshot = Snapshot(entity, false);
        snapshot.members.emplace_back("properties", Object({{DiscoveryListProperty, Object({{"type", String("DiscoveryAreas")}, {"data", std::move(rows)}})}}));
        Value result = Success("Read loaded area-discovery helpers from the current scene.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    if (operation == "GetEntity" && TextOr(request, "property") == MissionItemsProperty)
    {
        if (TextOr(selector, "kind") != "Player") Fail("Read this mission's items from the current player.");
        Value rows = ListMissionItems(entity);
        CheckJob(job); RequireScene();
        if (generation != sceneGeneration) Fail("The mission changed while listing its items.");
        Value snapshot = Snapshot(entity, false);
        snapshot.members.emplace_back("properties", Object({{MissionItemsProperty, Object({{"type", String("MissionItems")}, {"data", std::move(rows)}})}}));
        Value result = Success("Read the quest items, keys and keycards this mission uses.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    if (operation == "GetEntity" && TextOr(request, "property") == ChallengeJournalProperty)
    {
        if (TextOr(Field(request, "entity"), "kind") != "Player") Fail("Choose the current player to read the mission's Challenges screen.");
        int offset = PageNumber(request, "offset", 0, 4095);
        int count = PageNumber(request, "count", 15, 20);
        if (!count) Fail("Choose a challenge page containing 1 to 20 entries.");
        auto journal = ReadChallengeJournal(offset, count);
        CheckJob(job); RequireScene();
        if (generation != sceneGeneration) Fail("The mission changed while reading the challenge list.");
        Value snapshot = Snapshot(entity, false);
        snapshot.members.emplace_back("properties", Object({{ChallengeJournalProperty, Object({{"type", String("ChallengeJournal")}, {"data", std::move(journal)}})}}));
        Value result = Success("Read the game's cached mission challenge list.");
        result.members.emplace_back("entity", std::move(snapshot));
        return result;
    }
    if (operation == "SignalInput" || operation == "SignalOutput")
    {
        if (const auto* payload = request.Find("value"); payload && payload->kind != Kind::Null) Fail("Only no-payload pins are qualified; no value may be supplied. No pin was submitted.");
        bool output = operation == "SignalOutput";
        uint32_t id = PinId(Text(Field(request, "property")));
        auto pins = Pins(entity, output); auto found = pins.find(id);
        if (found == pins.end() || !found->second) Fail("This pin is absent or requires an unqualified payload/invoker. No pin was submitted. Choose an ID from the current InputPins or OutputPins list.");
        uintptr_t function = output ? signalOutputFunction : signalInputFunction;
        NativeValue empty{voidTypeId, nullptr};
        RequireCode(function); BeforeMutation(job, entity, generation);
        if (!CallPin(function, entity.reference, id, &empty)) Fail("The engine pin dispatcher faulted; one or more connected actions may have started.");
        CheckJob(job);
        // A pin can destroy this entity or change scenes. Never dereference it after the dispatch.
        return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(false)}, {"dispatchCompleted", Boolean(true)},
            {"message", String("The qualified no-payload pin dispatch completed once. Gameplay effects are not confirmed; the entity or scene may have changed. No mutation was replayed.")}});
    }
    if (operation == "SetProperty")
    {
        std::string name = Text(Field(request, "property")); if (name.empty() || name.size() > 256) Fail("Choose a reflected property name of 1 to 256 characters.");
        if (IsPlayerCheatProperty(name)) SetPlayerCheat(job, entity, generation, name, Field(request, "value"));
        else if (name == NoReloadProperty) SetNoReload(job, entity, generation, Field(request, "value"));
        else if (IsNpcCheatProperty(name)) SetNpcCheat(job, entity, generation, name, Field(request, "value"));
        else if (name == CameraUndetectedProperty) SetCameraUndetected(job, entity, generation, Field(request, "value"));
        else if (IsAimProperty(name)) SetAim(job, entity, generation, name, Field(request, "value"));
        else if (name == UnrestrictedCarryProperty) SetUnrestrictedCarry(job, entity, generation, Field(request, "value"));
        else if (name == PlayerSpeedProperty) SetPlayerSpeed(job, entity, generation, Field(request, "value"));
        else if (name == RecordedEvidenceProperty) EraseRecordedEvidence(job, entity, generation, Field(request, "value"));
        else if (name == CompleteMissionObjectiveProperty) CompleteMissionObjective(job, entity, generation, Field(request, "value"));
        else if (name == MissionObjectivesProperty) Fail("Mission objective listings are read-only.");
        else if (name == MissionItemsProperty) Fail("The mission item list is read-only. Give an item through trainer.InventoryGrant.");
        else if (name == DisguiseProperty) CopyNearbyDisguise(job, entity, generation, Field(request, "value"));
        else if (name == InventoryGrantProperty) GrantInventoryItem(job, entity, generation, Field(request, "value"));
        else if (IsCombatProperty(name)) SetCombat(job, entity, generation, name, Field(request, "value"));
        else if (name == LoadedRoundsProperty) RefillMagazine(job, entity, generation, Field(request, "value"));
        else if (name == ItemPositionProperty) SetItemPosition(job, entity, generation, Field(request, "value"));
        else
        {
        auto properties = Properties(entity);
        auto found = std::find_if(properties.begin(), properties.end(), [&](const Property& p) { return p.name == name; });
        if (found == properties.end()) Fail("The current entity has no reflected property named " + name + ".");
        if (found->ambiguous) Fail("The reflected property name or ID is duplicated; no property update was submitted.");
        if (!found->unavailable.empty()) Fail(found->unavailable + " No property update was submitted.");
        if (found->flags & 2u) Fail("This engine property is constant after startup.");
        auto submit = [&](const void* data)
        {
            NativeValue value{found->type.id, data};
            RequireCode(setPropertyFunction); BeforeMutation(job, entity, generation);
            bool accepted = false;
            if (!CallScalarSetter(setPropertyFunction, entity.reference, found->id, &value, &accepted)) Fail("The engine property setter faulted.");
            if (!accepted) Fail("The engine rejected the property update.");
            CheckJob(job); RequireScene();
            if (sceneGeneration != generation || EntityType(entity.reference) != entity.type || (Read<uint32_t>(Offset(entity.reference, 12)) & 8u)) Fail("The scene or entity changed after the property request.");
        };
        if (QualifiedString(found->type))
        {
            std::string desired = Text(Field(request, "value"));
            if (desired.size() > 16000 || desired.find('\0') != std::string::npos) Fail("A ZString write supports up to 16000 UTF-8 bytes without embedded NUL characters.");
            if (Text(PropertyValue(*found)) != desired)
            {
                CheckJob(job); TemporaryString owned; owned.Allocate(desired);
                submit(&owned.value);
                if (Text(PropertyValue(*found)) != desired) Fail("The string property did not read back as requested.");
                owned.Release();
            }
        }
        else
        {
            alignas(16) auto desired = EncodeScalar(*found, Field(request, "value"));
            if (ScalarBytes(*found) != desired)
            {
                submit(desired.data());
                if (ScalarBytes(*found) != desired) Fail("The typed property did not read back as requested.");
            }
        }
        }
    }
    else if (operation == "SetTransform" || operation == "SetPosition")
    {
        uintptr_t spatial = Spatial(Interfaces(entity));
        Matrix current = WorldMatrix(spatial), desired{};
        if (!RigidMatrix(current)) Fail("This entity has a scaled, mirrored or sheared transform. Its spatial mutation ABI is not qualified; no change was requested.");
        if (operation == "SetPosition")
        {
            desired = current; const auto& position = Field(request, "position");
            desired.values[12] = Coordinate(position, "x"); desired.values[13] = Coordinate(position, "y"); desired.values[14] = Coordinate(position, "z");
        }
        else desired = RequestedTransform(Field(request, "transform"));
        if (!ExactMatrix(current, desired))
        {
            uintptr_t function = Read<uintptr_t>(Offset(Read<uintptr_t>(spatial), 31 * 8));
            if (function != spatialSetterThunk && function != spatialSetterImplementation) Fail("This entity overrides the spatial setter with an unqualified implementation.");
            RequireCode(function); BeforeMutation(job, entity, generation);
            if (!CallMatrixSetter(function, spatial, &desired)) Fail("The qualified engine spatial setter faulted.");
            CheckJob(job); RequireScene();
            if (sceneGeneration != generation || EntityType(entity.reference) != entity.type) Fail("The scene or entity changed after the transform request.");
            if (!SameMatrix(WorldMatrix(spatial), desired)) Fail("The transform did not read back as requested.");
        }
    }
    Value snapshot = Snapshot(entity, true, operation == "GetEntity" && TextOr(request, "property") == MissionObjectivesProperty);
    CheckJob(job); RequireScene(); if (sceneGeneration != generation) Fail("The HITMAN scene changed during the operation.");
    if (TextOr(selector, "kind") == "Player" && TextOr(selector, "source") == "trainer.MaintainedAbility" && !QualifiedCurrentHitman(entity, Interfaces(entity)))
        Fail("The observed agent changed before ability read-back.");
    Value result = Success(operation == "GetEntity" ? "Read current native HITMAN entity metadata." : "Native HITMAN change completed and read back; no mutation was replayed.");
    result.members.emplace_back("entity", std::move(snapshot)); return result;
}
void Frame(const void*)
{
    updateThread.store(GetCurrentThreadId());
    std::string sceneError;
    try { SampleScene(); } catch (const std::exception& error) { sceneError = error.what(); }
    MagazineFrame(!sceneError.empty());
    AimFrame(!sceneError.empty());
    CombatFrame(!sceneError.empty());
    CarryFrame(!sceneError.empty());
    CameraCheatFrame(!sceneError.empty());
    DetectionFrame(!sceneError.empty());
    try { RefreshPlayerSpeed(sceneError.empty() && sceneStage == 8); }
    catch (const std::exception& error) { sceneError = error.what(); }
    // A single bounded request per frame avoids executing the whole queue in one update.
    std::shared_ptr<Job> job;
    { std::lock_guard<std::mutex> lock(queueGate); if (!queue.empty()) { job = queue.front(); queue.pop_front(); } }
    if (!job) return;
    Value result; std::string error;
    job->continueNextFrame = false;
    try { if (!sceneError.empty()) Fail(sceneError); result = Run(*job); }
    catch (const std::exception& problem)
    {
        error = problem.what();
        if (job->mutationStarted.load()) error += " A change may have started. Inspect the game before retrying; no mutation was replayed.";
    }
    catch (...) { error = "The native HITMAN operation failed. A submitted change may have started; no mutation was replayed."; }
    if (error.empty() && job->continueNextFrame)
    {
        std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); return;
    }
    { std::lock_guard<std::mutex> lock(job->gate); job->result = std::move(result); job->error = std::move(error); job->done = true; }
    job->changed.notify_all();
}
FrameDelegate frameDelegate{0, 0, Frame, 0};
}

// Process-local renderer interop. This entry point is never exposed through
// the script broker. The caller must already hold the actual IDXGISwapChain3.
extern "C" __declspec(dllexport) IUnknown* WINAPI TrainerStudioGlacierPresentQueueV1(void* chain) noexcept
{
    return initialized.load() ? GlacierPresentation::QueueForPresent(renderDeviceSlot, chain) : nullptr;
}

void InitializeGlacier(const RuntimeContext& context)
{
    std::string hash = Upper(context.executableSha256);
    if (!IsQualifiedBuild(hash)) Fail("Trainer Studio's native HITMAN provider currently qualifies only the two statically equivalent 3.290.1.0 executable identities.");
    if (initialized.load())
    {
        if (hash != initializedHash) Fail("The native HITMAN runtime cannot switch its initialized executable identity.");
        return;
    }
    imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    auto dos = Read<IMAGE_DOS_HEADER>(imageBase);
    if (dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < 64 || dos.e_lfanew > 1024 * 1024) Fail("The running HITMAN image has an invalid DOS header.");
    auto pe = Read<IMAGE_NT_HEADERS64>(imageBase + static_cast<uint32_t>(dos.e_lfanew));
    if (pe.Signature != IMAGE_NT_SIGNATURE || pe.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || pe.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) Fail("The HITMAN provider requires its qualified x64 Windows image.");
    imageSize = pe.OptionalHeader.SizeOfImage;
    entityManager = imageBase + 0x318B3A0; playerRegistry = imageBase + 0x315E420; typeRegistrySlot = imageBase + 0x29A0170;
    setPropertyFunction = imageBase + 0xF3EF70; currentCameraFunction = imageBase + 0x143D9B0; updateMatrixFunction = imageBase + 0xF412E0;
    spatialSetterThunk = imageBase + 0xF41E20; spatialSetterImplementation = imageBase + 0xF40750;
    stringAllocateFunction = imageBase + 0x53F20; stringDestroyFunction = imageBase + 0x54360; stringTypeMetadata = imageBase + 0x22C6C68;
    signalInputFunction = imageBase + 0xF3EBE0; signalOutputFunction = imageBase + 0xF3EAF0;
    noPayloadInvoker = imageBase + 0x907D0; voidTypeId = imageBase + 0x2379910;
    hitmanTypeId = imageBase + 0x4627250; hitmanFlagGetter = imageBase + 0x2D8420;
    for (auto& codec : valueCodecs) codec.metadata = imageBase + codec.metadataRva;
    Anchor(0xF102C0, "48895C241048896C2418565741564883EC70410FB6E9458BF0488BF2488BF933C0F00FC181B000000085C07537488D9980000000488BCB");
    Anchor(0xF10980, "48895C241055565741544155415641574883EC30B801000000488D99800000008781B00000004C8BF1458BE8488BCB4C8BFA");
    Anchor(0x143D9B0, "40534883EC30488B1D63DBE6014885DB742F488B03488BCBFF502884C07422488B03488BCBFF507083F8017514");
    Anchor(0xF412E0, "488BC4534881ECC0000000F7416C00000800488BD90F846C020000488B8980000000");
    Anchor(0xF3EF70, "4055564154415641574883EC30488B294D8BE04C8BF148C744246000000000488BCD4C8D442460450FB6F98BF2E84EDEFFFF84C00F8490000000488B55084889");
    Anchor(0xF41E20, "E92BE9FFFFCCCCCCCCCCCCCCCCCCCCCC");
    Anchor(0xF40750, "488BC44889580848897010574881ECF0000000488BB180000000488BFA488BD9");
    Anchor(0x53F20, "48895c240848896c2410488974242057415641574883ec208bea4c8bf1e8fefeffff41b87b1a8fc58bd5498bce488bf0e8abd1000025ffff0100448bc04183e0");
    Anchor(0x54070, "48895c241848896c2420564883ec20488bf1e8b9fdffff488be8bafffffffff00fc1560483fa010f85900000008b16488d4e10ffca48897c243841b87b1a8fc5");
    Anchor(0x54360, "f701000000c0750d488b49084883e910e9fbfcffffc3");
    Anchor(0xF3EBE0, "48896c242056415641574883ec30488b294d8bf84c8bf148c744245000000000488bcd4c8d4424508bf2e8a1e2ffff84c00f848f000000488b553848895c2458");
    Anchor(0xF3EAF0, "48896c2418565741564883ec40488b31498be84c8bf148c744246000000000488bce4c8d4424608bfae852e4ffff84c00f84ab0000004c8b4640488b44246048");
    Anchor(0x907D0, "488bc1486349084803ca48ff20");
    Anchor(0x76770, "40534883ec208b024c8bc2488bd90fbae01e732025ffffff3f89018bd0498b4808e88ad7fdff4883c010488943084883c4205bc3a9000000c0750a488b4208f0");
    Anchor(0x76760, "e92bdcfdff");
    Anchor(0x54390, "48895c2408574883ec20488bd9488bfa8b0a0fbae11e7340f703000000c0750f488b4b084883e910e8b3fcffff8b0f81e1ffffff3f890b8bd1488b4f08e84efb");
    Anchor(0x76290, "488b02488901c3");
    Anchor(0x76550, "f20f1002f20f11018b4208894108c3");
    Anchor(0x76500, "0f10020f1101c3");
    // Current-build native commands and inventory code independently establish
    // these two finite player fields. See hitman-cheats-20261105 static evidence.
    Anchor(0x2D8420, "4863C2488581500F00000F95C0C3");
    Anchor(0x3FF5F0, "80796F00740B4881898800000000000002");
    Anchor(0x3FFDB9, "4989AF381200004189B740120000BE800000004989BF48120000");
    Anchor(0x750F80, "488D15C962ED03E8441E7C00488BD8488D8BF8020000BA00000002488B01FF902001000084C0750AB8E7030000");
    Anchor(0x596DE1, "488D1568040904E8E3BF9700EBCA");
    Anchor(0x596DC8, "C6808C0F000001");
    Anchor(0x596EA0, "488D15A9030904E824BF9700C6808C0F000000");
    if (!Read<uintptr_t>(typeRegistrySlot)) Fail("HITMAN's type registry is not initialized. Start a mission before loading the native runtime.");
    auto stringType = Type(imageBase + 0x2379880), voidType = Type(voidTypeId);
    if (!QualifiedString(stringType) || voidType.name != "void" || voidType.size != 0 || voidType.metadata != imageBase + 0x22C6798)
        Fail("HITMAN's string/void type identities differ from the qualified layout.");
    auto hitmanType = Type(hitmanTypeId);
    if (hitmanType.name != "ZHitman5" || hitmanType.size != 0x1460 || hitmanType.metadata != imageBase + 0x237ED70)
        Fail("HITMAN's player type identity differs from the qualified cheat-field layout.");
    uintptr_t stringFunctions = Read<uintptr_t>(stringType.metadata);
    if (Read<uintptr_t>(stringFunctions + 8) != imageBase + 0x76770 || Read<uintptr_t>(stringFunctions + 16) != stringDestroyFunction || Read<uintptr_t>(stringFunctions + 24) != imageBase + 0x76760)
        Fail("HITMAN's string ownership functions differ from the qualified layout.");
    for (const auto& codec : valueCodecs)
    {
        uintptr_t functions = Read<uintptr_t>(codec.metadata);
        uintptr_t copy = imageBase + (codec.count == 2 ? 0x76290 : codec.count == 3 ? 0x76550 : 0x76500);
        if (Read<uint16_t>(codec.metadata + 8) != codec.count * sizeof(float) || CString(Read<uintptr_t>(codec.metadata + 16), 256) != codec.name ||
            Read<uintptr_t>(functions + 8) != copy || Read<uintptr_t>(functions + 16) != imageBase + 0x38980)
            Fail("HITMAN's vector/color layout differs from the qualified fixed-size type.");
    }
    InitializeItems();
    InitializeInventory();
    InitializeMagazines();
    InitializeAim();
    InitializeCombat();
    InitializeNpcCheats();
    InitializeNpcEsp();
    renderDeviceSlot = GlacierPresentation::DeviceSlot(imageBase);
    InitializeCameraCheat();
    InitializeCarry();
    InitializePlayerSpeed();
    InitializeEvidence();
    InitializeObjectives();
    InitializeDisguises();
    InitializeChallengeJournal();
    updateContainer = Read<uintptr_t>(imageBase + 0x318AFF8);
    if (!updateContainer) Fail("HITMAN's frame update container is not initialized. Start a mission before loading the native runtime.");
    // The host supplies a random per-runtime session. This token is a scene boundary, never a native pointer.
    sceneNonce = 1469598103934665603ULL;
    for (unsigned char c : context.runtimeSession) { sceneNonce ^= c; sceneNonce *= 1099511628211ULL; }
    sceneGeneration.clear(); sceneSerial = 0;
    if (!CallRegister(imageBase + 0xF102C0, updateContainer, &frameDelegate)) Fail("The qualified HITMAN frame callback registration failed.");
    // The callback and DLL remain loaded for the process lifetime; no unsafe unload/removal is attempted.
    initializedHash = std::move(hash);
    initialized.store(true);
}

Value ExecuteGlacier(const Value& request, const RequestContext& context)
{
    if (!initialized.load()) Fail("The native HITMAN provider has not initialized.");
    std::string hash = Upper(context.runtime.executableSha256);
    if (!IsQualifiedBuild(hash) || hash != initializedHash) Fail("The native HITMAN runtime identity changed.");
    if (TextOr(request, "expectedModule") != "HITMAN3.exe" || Upper(TextOr(request, "expectedSha256")) != hash)
        Fail("This helper belongs to a different HITMAN build than the attached runtime. Regenerate it for the currently attached executable.");
    context.check();
    const bool samplesNpcEsp = Operation(request) == "GetEntity" && TextOr(request, "property") == NpcEspProperty;
    auto job = std::make_shared<Job>(); job->request = request; job->check = context.check;
    { std::lock_guard<std::mutex> lock(queueGate); if (queue.size() >= 16) Fail("The HITMAN engine request queue is full."); queue.push_back(job); }
    std::unique_lock<std::mutex> lock(job->gate);
    auto started = std::chrono::steady_clock::now();
    while (!job->done)
    {
        job->changed.wait_for(lock, std::chrono::milliseconds(20));
        if (job->done) break;
        try
        {
            context.check();
            const auto elapsed = std::chrono::steady_clock::now() - started;
            if (samplesNpcEsp && elapsed > std::chrono::seconds(1))
            {
                // Some loads suspend frame callbacks entirely. Retire this read so a
                // long load cannot fill the queue with expired marker requests.
                job->abandoned.store(true);
                std::lock_guard<std::mutex> pending(queueGate);
                queue.erase(std::remove(queue.begin(), queue.end(), job), queue.end());
                return Success("Waiting for the mission frame.");
            }
            if (elapsed > std::chrono::seconds(8)) Fail("HITMAN did not dispatch the request before its deadline. Resume a playable mission before trying again.");
        }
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
