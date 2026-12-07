// Exercises the actual backend against owned, synthetic memory and callback functions.
// It never calls InitializeGlacier with a supported image and never opens an installed game.
#include "../../trainers/HelperRuntime/NativeGameRuntime/Glacier.cpp"
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <iostream>
#include <thread>

namespace {
using namespace nativegame;
int checks = 0;
int scalarWrites = 0;
int transformWrites = 0;
int getterReads = 0;
size_t scalarWidth = 4;
uintptr_t fixtureCamera = 0;
bool authorized = true;
bool expireOnWrite = false;
bool stringMode = false;
bool ignorePropertyWrite = false;
bool expireOnAllocate = false;
bool changeSceneOnPin = false;
uintptr_t fixtureSceneContext = 0;
int stringAllocations = 0;
int stringFrees = 0;
int inputDispatches = 0;
int outputDispatches = 0;
bool alignedPropertyBuffers = true;
std::set<uintptr_t> ownedStrings;

void Check(bool condition, const char* message)
{
    ++checks;
    if (!condition) throw std::runtime_error(std::string("Fixture assertion: ") + message);
}
template<class F> void Reject(F action, const std::string& part)
{
    bool rejected = false;
    try { action(); }
    catch (const std::exception& error) { rejected = std::string(error.what()).find(part) != std::string::npos; if (!rejected) throw; }
    Check(rejected, "operation should fail with the expected reason");
}
template<class T, size_t N> void Put(std::array<unsigned char, N>& memory, size_t at, T value)
{
    if (at + sizeof(T) > N) throw std::runtime_error("Fixture layout overflow.");
    std::memcpy(memory.data() + at, &value, sizeof(value));
}
template<class T> uintptr_t Address(T& value) { return reinterpret_cast<uintptr_t>(&value); }

__declspec(noinline) uintptr_t FixtureStringAllocate(const char* text, size_t length)
{
    auto allocation = static_cast<unsigned char*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, length + 17));
    if (!allocation) return 0;
    uint32_t size = static_cast<uint32_t>(length + 1), references = 1;
    std::memcpy(allocation, &size, 4); std::memcpy(allocation + 4, &references, 4);
    std::memcpy(allocation + 16, text, length);
    uintptr_t address = reinterpret_cast<uintptr_t>(allocation); ownedStrings.insert(address); ++stringAllocations;
    if (expireOnAllocate) authorized = false;
    return address;
}
__declspec(noinline) void FixtureStringDestroy(NativeString* value)
{
    if (!(value->length & 0xC0000000u))
    {
        uintptr_t allocation = value->characters - 16;
        if (!ownedStrings.count(allocation)) Fail("Fixture detected invalid string ownership.");
        int32_t references = Read<int32_t>(allocation + 4) - 1;
        std::memcpy(reinterpret_cast<void*>(allocation + 4), &references, 4);
        if (!references) { ownedStrings.erase(allocation); HeapFree(GetProcessHeap(), 0, reinterpret_cast<void*>(allocation)); ++stringFrees; }
    }
    *value = NativeString{};
}
void FixtureStringCopy(const NativeString& source, NativeString& destination)
{
    if (!(source.length & 0xC0000000u))
    {
        int32_t references = Read<int32_t>(source.characters - 12) + 1;
        std::memcpy(reinterpret_cast<void*>(source.characters - 12), &references, 4);
    }
    FixtureStringDestroy(&destination); destination = source;
}

__declspec(noinline) bool FixtureScalarSetter(uintptr_t reference, uint32_t id, const NativeValue* value, bool invoke)
{
    if (id != 42 || !invoke || !value || !value->data) return false;
    ++scalarWrites;
    if (!stringMode) alignedPropertyBuffers = alignedPropertyBuffers && reinterpret_cast<uintptr_t>(value->data) % 16 == 0;
    if (!ignorePropertyWrite)
    {
        if (stringMode) FixtureStringCopy(*static_cast<const NativeString*>(value->data), *reinterpret_cast<NativeString*>(reference + 0x98));
        else std::memcpy(reinterpret_cast<void*>(reference + 0x98), value->data, scalarWidth);
    }
    if (expireOnWrite) authorized = false;
    return true;
}
__declspec(noinline) void FixtureGetter(void* source, void* destination, uint64_t extra)
{
    if (extra != 77) return;
    ++getterReads;
    if (stringMode) FixtureStringCopy(*static_cast<const NativeString*>(source), *static_cast<NativeString*>(destination));
    else std::memcpy(destination, source, scalarWidth);
}
__declspec(noinline) void FixtureMatrixSetter(void* object, Matrix value)
{
    ++transformWrites;
    auto target = static_cast<unsigned char*>(object) + 0x20;
    for (size_t row = 0; row < 4; ++row) std::memcpy(target + row * 12, value.values + row * 4, 12);
    if (expireOnWrite) authorized = false;
}
__declspec(noinline) void FixtureRefresh(void*) {}
__declspec(noinline) uintptr_t FixtureCamera() { return fixtureCamera; }
__declspec(noinline) bool FixturePlayerFlagGetter(void* owner, int32_t flag)
{ return (Read<uint64_t>(reinterpret_cast<uintptr_t>(owner) + 0xF50) & static_cast<uint64_t>(flag)) != 0; }
__declspec(noinline) void FixtureNoPayloadInvoker() { ++getterReads; }
__declspec(noinline) void FixturePayloadInvoker() { ++transformWrites; }
__declspec(noinline) void FixturePinMember() { ++scalarWrites; }
void FixturePinEffect(uintptr_t reference, const NativeValue* value)
{
    if (!value || value->type != voidTypeId || value->data) Fail("Fixture pin received an unexpected payload.");
    if (changeSceneOnPin)
    {
        uint32_t deleted = 8; int stage = 7;
        std::memcpy(reinterpret_cast<void*>(reference + 12), &deleted, 4);
        std::memcpy(reinterpret_cast<void*>(fixtureSceneContext + 0x178), &stage, 4);
    }
    if (expireOnWrite) authorized = false;
}
__declspec(noinline) void FixtureInputDispatcher(uintptr_t reference, uint32_t, const NativeValue* value)
{ ++inputDispatches; FixturePinEffect(reference, value); }
__declspec(noinline) void FixtureOutputDispatcher(uintptr_t reference, uint32_t, const NativeValue* value)
{ ++outputDispatches; FixturePinEffect(reference, value); }

struct Scene
{
    std::array<unsigned char, 0x200> manager{}, context{};
    std::array<unsigned char, 0x400> registry{};
    std::array<unsigned char, 0xD0> player{};
    std::array<unsigned char, 64> scalarType{}, scalarId{}, spatialType{}, spatialId{};
    std::array<unsigned char, 64> propertyInfo{}, descriptor{};
    std::array<uintptr_t, 3> propertyArray{}, interfaceArray{};
    std::array<uintptr_t, 2> interfaceEntry{};
    std::array<uintptr_t, 32> vtable{};
    std::vector<std::array<unsigned char, 0x1460>> objects;
    std::vector<std::array<unsigned char, 0x80>> types;
    std::vector<uint32_t> buckets;
    std::vector<std::array<unsigned char, 24>> nodes;
    std::array<uintptr_t, 1> playerRecords{};
    std::array<unsigned char, 32> pinInfo{}, payloadPinInfo{};
    std::array<unsigned char, 80> inputDescriptors{};
    std::array<unsigned char, 40> outputDescriptor{};
    std::array<uintptr_t, 3> inputArray{}, outputArray{};
    std::array<unsigned char, 64> hitmanType{}, hitmanId{};
    std::array<uintptr_t, 4> hitmanInterfaces{};
    std::array<uintptr_t, 40> flagVtable{};

    explicit Scene(size_t count = 1) : objects(count), types(count)
    {
        initializedHash = QualifiedHash;
        hitmanTypeId = hitmanFlagGetter = 0;
        if (!ownedStrings.empty()) Fail("Fixture string ownership leaked between scenes.");
        scalarWrites = transformWrites = getterReads = 0; scalarWidth = 4; authorized = true; expireOnWrite = false;
        stringMode = ignorePropertyWrite = expireOnAllocate = changeSceneOnPin = false;
        stringAllocations = stringFrees = inputDispatches = outputDispatches = 0;
        alignedPropertyBuffers = true;
        vtable[31] = reinterpret_cast<uintptr_t>(&FixtureMatrixSetter);
        Scalar("int32", 4);
        Put(spatialType, 16, reinterpret_cast<uintptr_t>("ZSpatialEntity"));
        Put(spatialType, 8, uint16_t{160}); Put(spatialId, 8, Address(spatialType));
        interfaceEntry = {Address(spatialId), static_cast<uintptr_t>(-8LL)};
        interfaceArray = {Address(interfaceEntry), Address(interfaceEntry) + 16, Address(interfaceEntry) + 16};
        Put(propertyInfo, 0, reinterpret_cast<uintptr_t>("fixtureValue")); Put(propertyInfo, 8, uint32_t{42});
        Put(propertyInfo, 16, Address(scalarId)); Put(propertyInfo, 24, uint64_t{77});
        Put(propertyInfo, 48, reinterpret_cast<uintptr_t>(&FixtureGetter));
        Put(descriptor, 0, Address(propertyInfo) + 16); Put(descriptor, 8, int64_t{0x98}); Put(descriptor, 16, uint32_t{42});
        propertyArray = {Address(descriptor), Address(descriptor) + 40, Address(descriptor) + 40};
        size_t capacity = 4; while (capacity < count + 3) capacity *= 2;
        buckets.assign(capacity, UINT32_MAX); nodes.resize(capacity); buckets[0] = 3;
        for (size_t i = 0; i < count; ++i)
        {
            Put(types[i], 8, Address(propertyArray)); Put(types[i], 0x20, Address(interfaceArray)); Put(types[i], 0x58, uint64_t{100} + i);
            Put(objects[i], 0, Address(vtable)); Put(objects[i], 8, Address(types[i])); Put(objects[i], 0x14, uint32_t{7}); Put(objects[i], 0xA0, int32_t{7});
            std::array<float, 12> matrix{1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 2, 3}; std::memcpy(objects[i].data() + 0x20, matrix.data(), sizeof(matrix));
            Put(nodes[i + 3], 0, i + 1 == count ? UINT32_MAX : static_cast<uint32_t>(i + 4));
            Put(nodes[i + 3], 8, uint64_t{100} + i); Put(nodes[i + 3], 16, Address(objects[i]) + 8);
        }
        Put(manager, 8, Address(context)); Put(manager, 0x28, static_cast<uint32_t>(count)); Put(manager, 0x2C, UINT32_MAX);
        Put(manager, 0x30, static_cast<uint32_t>(capacity)); Put(manager, 0x38, reinterpret_cast<uintptr_t>(buckets.data())); Put(manager, 0x40, reinterpret_cast<uintptr_t>(nodes.data()));
        Put(context, 0xD8, Address(objects[0]) + 8); Put(context, 0x60, uint64_t{42}); Put(context, 0x178, int{8});
        Put(player, 0xA8, Address(objects[0]) + 8); playerRecords[0] = Address(player);
        Put(registry, 0x390, Address(playerRecords)); Put(registry, 0x398, Address(playerRecords) + 8); Put(registry, 0x3A0, Address(playerRecords) + 8);
        entityManager = Address(manager); playerRegistry = Address(registry); fixtureCamera = Address(objects[0]);
        setPropertyFunction = reinterpret_cast<uintptr_t>(&FixtureScalarSetter); currentCameraFunction = reinterpret_cast<uintptr_t>(&FixtureCamera);
        updateMatrixFunction = reinterpret_cast<uintptr_t>(&FixtureRefresh);
        spatialSetterThunk = spatialSetterImplementation = reinterpret_cast<uintptr_t>(&FixtureMatrixSetter);
        stringAllocateFunction = reinterpret_cast<uintptr_t>(&FixtureStringAllocate); stringDestroyFunction = reinterpret_cast<uintptr_t>(&FixtureStringDestroy);
        noPayloadInvoker = reinterpret_cast<uintptr_t>(&FixtureNoPayloadInvoker);
        signalInputFunction = reinterpret_cast<uintptr_t>(&FixtureInputDispatcher); signalOutputFunction = reinterpret_cast<uintptr_t>(&FixtureOutputDispatcher);
        voidTypeId = Address(spatialId); fixtureSceneContext = Address(context);
        sceneContext = sceneReference = 0; sceneResource = 0; sceneStage = -1; sceneGeneration.clear(); sceneNonce = 12345; sceneSerial = 0;
        SampleScene();
        std::lock_guard<std::mutex> lock(queueGate); queue.clear();
    }
    void Scalar(const char* name, uint16_t size)
    {
        if (stringMode) for (auto& object : objects) FixtureStringDestroy(reinterpret_cast<NativeString*>(object.data() + 0xA0));
        stringMode = std::string(name) == "ZString";
        if (stringMode) for (auto& object : objects) Put(object, 0xA0, NativeString{});
        Put(scalarType, 16, reinterpret_cast<uintptr_t>(name)); Put(scalarType, 8, size); Put(scalarId, 8, Address(scalarType)); scalarWidth = size;
        stringTypeMetadata = stringMode ? Address(scalarType) : 0;
        for (auto& codec : valueCodecs) codec.metadata = std::string(name) == codec.name ? Address(scalarType) : 0;
    }
    void AddPins(bool mixedInput = false)
    {
        Put(pinInfo, 0, noPayloadInvoker); Put(pinInfo, 8, reinterpret_cast<uintptr_t>(&FixturePinMember));
        payloadPinInfo = pinInfo; Put(payloadPinInfo, 0, reinterpret_cast<uintptr_t>(&FixturePayloadInvoker));
        Put(inputDescriptors, 8, Address(pinInfo)); Put(inputDescriptors, 32, PinId("FixtureInput"));
        Put(inputDescriptors, 48, Address(payloadPinInfo)); Put(inputDescriptors, 72, PinId("FixtureInput"));
        Put(outputDescriptor, 8, Address(pinInfo)); Put(outputDescriptor, 32, PinId("FixtureOutput"));
        size_t inputSize = mixedInput ? 80 : 40;
        inputArray = {Address(inputDescriptors), Address(inputDescriptors) + inputSize, Address(inputDescriptors) + inputSize};
        outputArray = {Address(outputDescriptor), Address(outputDescriptor) + 40, Address(outputDescriptor) + 40};
        for (auto& type : types) { Put(type, 0x38, Address(inputArray)); Put(type, 0x40, Address(outputArray)); }
    }
    void AddPlayerCheats()
    {
        Put(hitmanType, 8, uint16_t{0x1460}); Put(hitmanType, 16, reinterpret_cast<uintptr_t>("ZHitman5")); Put(hitmanId, 8, Address(hitmanType));
        hitmanTypeId = Address(hitmanId); hitmanFlagGetter = reinterpret_cast<uintptr_t>(&FixturePlayerFlagGetter);
        hitmanInterfaces = {interfaceEntry[0], interfaceEntry[1], hitmanTypeId, static_cast<uintptr_t>(-8LL)};
        interfaceArray = {Address(hitmanInterfaces), Address(hitmanInterfaces) + sizeof(hitmanInterfaces), Address(hitmanInterfaces) + sizeof(hitmanInterfaces)};
        flagVtable[0x120 / sizeof(uintptr_t)] = hitmanFlagGetter;
        for (auto& object : objects)
        {
            Put(object, 0x2F8, Address(flagVtable)); Put(object, 0x1248, UINT64_MAX); Put(object, 0xF8C, static_cast<unsigned char>(0));
        }
    }
    ~Scene() { if (stringMode) for (auto& object : objects) FixtureStringDestroy(reinterpret_cast<NativeString*>(object.data() + 0xA0)); }
};

Value Request(const char* operation = "GetEntity")
{
    return Object({{"operation", String(operation)}, {"expectedModule", String("HITMAN3.exe")}, {"expectedSha256", String(initializedHash)},
        {"entity", Object({{"kind", String("Player")}})}});
}
Value WithExpectedHash(Value request, const std::string& hash)
{
    for (auto& member : request.members) if (member.first == "expectedSha256") member.second = String(hash);
    return request;
}
std::shared_ptr<Job> MakeJob(Value request)
{
    auto job = std::make_shared<Job>(); job->request = std::move(request); job->check = [] { if (!authorized) Fail("Fixture authorization expired."); }; return job;
}
Value Invoke(Value request)
{
    auto job = MakeJob(std::move(request));
    { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); }
    for (int i = 0; !job->done && i < 100; ++i) Frame(nullptr);
    Check(job->done, "bounded request should finish on owned update callbacks");
    if (!job->error.empty()) throw std::runtime_error(job->error);
    return job->result;
}
Value SetValue(Value value)
{
    Value request = Request("SetProperty"); request.members.emplace_back("property", String("fixtureValue")); request.members.emplace_back("value", std::move(value)); return request;
}
Value SetPosition(float x, float y, float z)
{
    Value request = Request("SetPosition"); request.members.emplace_back("position", VectorJson(x, y, z)); return request;
}
Value Signal(const char* operation, const std::string& name)
{
    Value request = Request(operation); request.members.emplace_back("property", String(name)); return request;
}
Value ForSnapshot(Value request, const Value& snapshot)
{
    for (auto& member : request.members) if (member.first == "entity")
        member.second = Object({{"kind", String("Entity")}, {"id", Field(snapshot, "id")}, {"source", String("native")}, {"sceneGeneration", Field(snapshot, "sceneGeneration")}});
    return request;
}
Value PlayerCheat(const char* name, Value value)
{
    auto request = SetValue(std::move(value));
    for (auto& member : request.members) if (member.first == "property") member.second = String(name);
    return request;
}

#include "GlacierItemTests.h"
#include "GlacierMagazineTests.h"
#include "GlacierAimTests.h"
#include "GlacierCombatTests.h"
#include "GlacierNpcDetectionTests.h"
#include "GlacierCameraTests.h"
#include "GlacierCarryTests.h"
#include "GlacierSpeedTests.h"
#include "GlacierEvidenceTests.h"
#include "GlacierDisguiseTests.h"
#include "GlacierNpcEspTests.h"
#include "GlacierInventoryTests.h"
#include "GlacierChallengeJournalTests.h"
#include "GlacierObjectiveTests.h"
#include "GlacierDiscoveryEntityTests.h"
#include "GlacierDiscoveryTests.h"
#include "GlacierMissionStoryTests.h"
#include "GlacierMissionItemTests.h"
#include "GlacierChallengeEventTests.h"

void TestReflectionAndBounds()
{
    Scene scene;
    auto entries = EntityEntries(); Check(entries.size() == 1 && entries[0].id == 100, "sparse hash nodes beyond live count remain valid");
    auto result = Invoke(Request());
    const auto& entity = Field(result, "entity");
    Check(Text(Field(entity, "source")) == "native", "snapshot uses owned native provider");
    Check(Text(Field(entity, "sceneGeneration")) == sceneGeneration, "snapshot carries scene generation");
    Check(Real(Field(Field(Field(entity, "properties"), "fixtureValue"), "data")) == 7, "actual scalar descriptor reads named data");
    Check(Text(Field(Field(Field(entity, "properties"), "fixtureValue"), "type")) == "int32", "reflection reports actual scalar type");
    Check(Real(Field(Field(Field(entity, "transform"), "position"), "z")) == 3, "packed world translation uses offset0x44");
    Put(scene.propertyInfo, 8, uint32_t{999});
    auto unnamed = Invoke(Request()); Check(Field(Field(unnamed, "entity"), "properties").Find("~0000002a") != nullptr, "mismatched named-record prefix falls back to the actual property ID");
    Put(scene.propertyInfo, 8, uint32_t{42}); Put(scene.propertyInfo, 0, uintptr_t{1});
    unnamed = Invoke(Request()); Check(Field(Field(unnamed, "entity"), "properties").Find("~0000002a") != nullptr, "unreadable preceding name does not hide a valid reflected property");
    Put(scene.propertyInfo, 0, reinterpret_cast<uintptr_t>("fixtureValue"));
    Put(scene.nodes[3], 0, uint32_t{3}); Reject([] { EntityEntries(); }, "invalid chain"); Put(scene.nodes[3], 0, UINT32_MAX);
    std::array<uint64_t, 3> inlineArray{123, 456, (1ULL << 62) | 2};
    auto inlineView = ArrayView(Address(inlineArray), 8, 4); Check(inlineView.data == Address(inlineArray) && inlineView.count == 2, "inline pointer arrays decode flags and count");
    inlineArray[2] = (1ULL << 62) | 3; Reject([&] { ArrayView(Address(inlineArray), 8, 4); }, "Invalid inline");
    Value camera = Request(); camera.members.back().second = Object({{"kind", String("Camera")}});
    Check(Text(Field(Field(Invoke(camera), "entity"), "id")) == Hex(100), "camera uses qualified callback and fresh primary entity reference");
    uintptr_t tagged = Address(scene.objects[0]) + 0xC0;
    Put(scene.objects[0], 0xC0, int64_t{(8 - 0xC0) * 2 + 1});
    Check(ResolveReference(tagged).reference == Address(scene.objects[0]) + 8, "tagged relative entity reference normalizes its instance base");
    Put(scene.player, 0xA8, tagged); Put(scene.nodes[3], 16, tagged);
    Invoke(SetValue(Numeric(23))); Check(Read<int32_t>(Address(scene.objects[0]) + 0xA0) == 23, "tagged reference setter uses normalized field base");
    Put(scene.objects[0], 0xC0, int64_t{1}); Reject([&] { ResolveReference(tagged); }, "cyclic relative tag");
}
void TestScalarWrites()
{
    Scene scene;
    auto changed = Invoke(SetValue(Numeric(19))); Check(scalarWrites == 1, "int scalar is written once");
    Check(Real(Field(Field(Field(Field(changed, "entity"), "properties"), "fixtureValue"), "data")) == 19, "scalar readback is reported");
    Invoke(SetValue(Numeric(19))); Check(scalarWrites == 1, "equal native scalar does not write again");
    Reject([] { Invoke(SetValue(Numeric(std::numeric_limits<int64_t>::max()))); }, "does not fit"); Check(scalarWrites == 1, "out of range scalar fails before write");
    Put(scene.propertyInfo, 32, uint32_t{16}); Invoke(Request()); Check(getterReads > 0, "qualified scalar getter ABI executes"); Put(scene.propertyInfo, 32, uint32_t{0});
    scene.Scalar("float32", 4); Put(scene.objects[0], 0xA0, 1000000.0f); int before = scalarWrites;
    Invoke(SetValue(Numeric(1000001.0))); Check(scalarWrites == before + 1, "representable float32 unit change at large value is not hidden");
    Invoke(SetValue(Numeric(1.1))); before = scalarWrites; Invoke(SetValue(Numeric(1.100000023841858)));
    Check(scalarWrites == before, "equivalent float32 JSON representations compare at native precision");
    scene.Scalar("float64", 8); Put(scene.objects[0], 0xA0, 1000000.0); before = scalarWrites;
    Invoke(SetValue(Numeric(1000001.0))); Check(scalarWrites == before + 1, "representable float64 unit change at large value is not hidden");
    scene.Scalar("ZString", 16); static const char text[] = "fixture";
    Put(scene.objects[0], 0xA0, uint32_t{0x80000007}); Put(scene.objects[0], 0xA8, reinterpret_cast<uintptr_t>(text));
    auto strings = Invoke(Request()); Check(Text(Field(Field(Field(Field(strings, "entity"), "properties"), "fixtureValue"), "data")) == "fixture", "borrowed native string is read without taking ownership");
    stringTypeMetadata = 0;
    before = scalarWrites; Reject([] { Invoke(SetValue(String("changed"))); }, "not qualified for writes"); Check(scalarWrites == before, "a type name without canonical string metadata cannot authorize ownership operations");
}
void TestMissingTypeMetadata()
{
    Scene scene;
    std::array<unsigned char, 64> unresolvedType{}, unavailableInfo{};
    std::array<uintptr_t, 6> interfaces{Address(unresolvedType), 0, scene.interfaceEntry[0], scene.interfaceEntry[1], 0, 0};
    scene.interfaceArray = {Address(interfaces), Address(interfaces) + sizeof(interfaces), Address(interfaces) + sizeof(interfaces)};
    Put(unavailableInfo, 0, reinterpret_cast<uintptr_t>("untypedValue")); Put(unavailableInfo, 8, uint32_t{43});
    Put(unavailableInfo, 16, Address(unresolvedType));
    std::array<unsigned char, 80> descriptors{};
    Put(descriptors, 0, Address(unavailableInfo) + 16); Put(descriptors, 8, int64_t{0xA0}); Put(descriptors, 16, uint32_t{43});
    std::memcpy(descriptors.data() + 40, scene.descriptor.data(), 40);
    scene.propertyArray = {Address(descriptors), Address(descriptors) + sizeof(descriptors), Address(descriptors) + sizeof(descriptors)};
    auto snapshot = Field(Invoke(Request()), "entity");
    const auto& names = Field(snapshot, "interfaces");
    Check(names.items.size() == 3 && Text(names.items[1]) == "ZSpatialEntity", "inspection preserves the resolved interface among missing native metadata entries");
    Check(Text(names.items[0]).find("unavailable interface 0") != std::string::npos && Text(names.items[2]).find("unavailable interface 2") != std::string::npos,
        "missing interface registrations remain visible without fabricated addresses or types");
    Check(Real(Field(Field(Field(snapshot, "properties"), "fixtureValue"), "data")) == 7, "an unrelated unresolved type does not hide a valid property");
    const auto& unavailable = Field(Field(snapshot, "properties"), "untypedValue");
    Check(Text(Field(unavailable, "type")) == "unavailable" && Field(Field(unavailable, "data"), "unavailable").kind == Kind::String,
        "unresolved property metadata has an explicit unavailable value");
    Check(Real(Field(Field(Field(snapshot, "transform"), "position"), "x")) == 1,
        "a qualified spatial interface still supplies the world transform");
    auto page = Invoke(Request("ListEntities"));
    Check(Field(page, "entities").items.size() == 1 && Text(Field(Field(page, "entities").items[0], "type")) == "ZSpatialEntity",
        "entity listing no longer fails on unrelated unresolved interfaces");
    Invoke(SetPosition(4, 5, 6));
    Check(transformWrites == 1, "a positively resolved spatial interface still uses the qualified setter exactly once");
    Invoke(SetValue(Numeric(31)));
    Check(scalarWrites == 1 && Read<int32_t>(Address(scene.objects[0]) + 0xA0) == 31, "a separately qualified property is writable with unresolved siblings");
    Value unsupported = SetValue(Numeric(32));
    for (auto& member : unsupported.members) if (member.first == "property") member.second = String("untypedValue");
    Reject([&] { Invoke(unsupported); }, "no native type information");
    Check(scalarWrites == 1, "an unresolved target property never reaches the engine setter");
    interfaces[2] = Address(unresolvedType);
    Check(Field(Invoke(Request()), "entity").Find("transform") == nullptr, "no transform is fabricated when the spatial interface is unresolved");
    Reject([] { Invoke(SetPosition(7, 8, 9)); }, "no verified ZSpatialEntity");
    interfaces[2] = scene.interfaceEntry[0]; interfaces[4] = scene.interfaceEntry[0]; interfaces[5] = static_cast<uintptr_t>(-7LL);
    Reject([] { Invoke(SetPosition(7, 8, 9)); }, "ambiguous ZSpatialEntity");
    interfaces[4] = interfaces[5] = 0;
    Check(transformWrites == 1, "missing and ambiguous spatial interfaces never reach a setter");

    // Missing metadata is the only recoverable Type failure. Layout/read errors and
    // cyclic aliases must still invalidate inspection instead of being hidden.
    interfaces[0] = 1; Reject([] { Invoke(Request()); }, "read exceeded its bounds"); interfaces[0] = Address(unresolvedType);
    std::array<unsigned char, 64> aliasA{}, aliasB{};
    Put(aliasA, 0, uint16_t{1}); Put(aliasA, 16, Address(aliasB));
    Put(aliasB, 0, uint16_t{1}); Put(aliasB, 16, Address(aliasA));
    interfaces[0] = Address(aliasA); Reject([] { Invoke(Request()); }, "cyclic native type alias"); interfaces[0] = Address(unresolvedType);
    Put(aliasA, 16, Address(aliasA));
    interfaces[0] = Address(aliasA); Reject([] { Invoke(Request()); }, "cyclic native type alias"); interfaces[0] = Address(unresolvedType);
    Put(unavailableInfo, 16, uintptr_t{1}); Reject([] { Invoke(Request()); }, "read exceeded its bounds");
    Put(unavailableInfo, 16, Address(unresolvedType));
    scene.interfaceArray[1] += 1; Reject([] { Invoke(Request()); }, "supported bounds"); scene.interfaceArray[1] -= 1;

    // A missing-type sibling with the same ID is unsafe: the engine may dispatch
    // all descriptors sharing that ID even when the chosen member is qualified.
    Put(unavailableInfo, 8, uint32_t{42}); Put(descriptors, 16, uint32_t{42});
    snapshot = Field(Invoke(Request()), "entity");
    Check(Field(Field(Field(snapshot, "properties"), "fixtureValue"), "data").Find("unavailable") != nullptr,
        "duplicate IDs are reported as ambiguous even if only one type is qualified");
    Reject([] { Invoke(SetValue(Numeric(33))); }, "duplicated");
    Check(scalarWrites == 1, "duplicate IDs cannot broaden a single property write");
    Put(unavailableInfo, 8, uint32_t{43}); Put(descriptors, 16, uint32_t{43});
    Put(unavailableInfo, 0, reinterpret_cast<uintptr_t>("fixtureValue"));
    snapshot = Field(Invoke(Request()), "entity");
    Check(Field(snapshot, "properties").members.size() == 1 && Field(Field(Field(snapshot, "properties"), "fixtureValue"), "data").Find("unavailable") != nullptr,
        "duplicate names remain one explicit ambiguous JSON property");
    Reject([] { Invoke(SetValue(Numeric(34))); }, "duplicated");
    Check(scalarWrites == 1, "duplicate names cannot select an arbitrary descriptor");
    std::cout << "Missing-type fixture: 3 interfaces (1 ZSpatialEntity, 2 unavailable), 2 distinct properties (1 qualified, 1 unavailable); valid setters and rejection boundaries verified.\n";
}
void TestTransforms()
{
    Scene scene;
    Invoke(SetPosition(1000000, 2, 3)); int before = transformWrites;
    Invoke(SetPosition(1000001, 2, 3)); Check(transformWrites == before + 1, "large representable position delta is written");
    Invoke(SetPosition(0, 2, 3)); before = transformWrites;
    Invoke(SetPosition(0.00001f, 2, 3)); Check(transformWrites == before + 1, "small representable position delta is not skipped");
    before = transformWrites; Invoke(SetPosition(0.00001f, 2, 3)); Check(transformWrites == before, "exact native matrix is a no-op");
    Value transform = Object({{"position", VectorJson(20, 30, 40)}, {"rotation", Object({{"yaw", Numeric(0.4f)}, {"pitch", Numeric(0.5f)}, {"roll", Numeric(0.6f)}})}, {"scale", VectorJson(1, 1, 1)}});
    Value request = Request("SetTransform"); request.members.emplace_back("transform", transform); Invoke(request);
    Matrix actual = WorldMatrix(Address(scene.objects[0])); Check(SameMatrix(actual, RequestedTransform(transform)), "full engine transform ABI preserves matrix");
    auto original = actual; Invoke(SetPosition(21, 31, 41)); actual = WorldMatrix(Address(scene.objects[0]));
    bool sameBasis = true; for (int i = 0; i < 12; ++i) sameBasis = sameBasis && original.values[i] == actual.values[i];
    Check(sameBasis, "position mutation preserves current rotation and scale inside one request");
    Check(SameMatrix(actual, RequestedTransform(TransformJson(actual))), "transform JSON rotation and scale roundtrip match the native matrix");
    before = transformWrites;
    Value unsupported = transform; unsupported.members.back().second = VectorJson(2, 3, 4);
    Value unsupportedRequest = Request("SetTransform"); unsupportedRequest.members.emplace_back("transform", unsupported);
    Reject([&] { Invoke(unsupportedRequest); }, "Scale changes are not qualified"); Check(transformWrites == before, "unsupported scale request is rejected before any engine mutation");
    Put(scene.objects[0], 0x20, 2.0f); Reject([] { Invoke(SetPosition(30, 30, 30)); }, "spatial mutation ABI is not qualified"); Check(transformWrites == before, "existing nonrigid transform is not passed to an unqualified setter");
    Matrix invalid = actual; invalid.values[0] = std::numeric_limits<float>::quiet_NaN(); Check(!SameMatrix(actual, invalid) && !ExactMatrix(actual, invalid), "nonfinite matrices never compare equal");
}
void TestOwnedStrings()
{
    {
        Scene scene; scene.Scalar("ZString", 16);
        Invoke(SetValue(String("owned fixture")));
        Check(scalarWrites == 1 && ownedStrings.size() == 1, "string setter retains engine ownership after temporary release");
        auto native = Read<NativeString>(Address(scene.objects[0]) + 0xA0);
        Check(StringData(native) == "owned fixture" && Read<int32_t>(native.characters - 12) == 1, "stored string has exactly its property reference");
        int allocations = stringAllocations; Invoke(SetValue(String("owned fixture")));
        Check(stringAllocations == allocations && scalarWrites == 1, "equal strings allocate nothing and do not write again");
        Put(scene.propertyInfo, 32, uint32_t{16});
        auto read = Invoke(Request());
        Check(Text(Field(Field(Field(Field(read, "entity"), "properties"), "fixtureValue"), "data")) == "owned fixture", "owned string getter returns text");
        Check(Read<int32_t>(native.characters - 12) == 1 && ownedStrings.size() == 1, "getter temporary ownership is released");
        Invoke(SetValue(String("caf\xC3\xA9")));
        native = Read<NativeString>(Address(scene.objects[0]) + 0xA0);
        Check(StringData(native) == "caf\xC3\xA9" && Read<int32_t>(native.characters - 12) == 1, "UTF-8 bytes survive setter/getter ownership roundtrip");
        Check(stringFrees == 1 && ownedStrings.size() == 1, "replacing a string releases the previous property allocation");
        int before = scalarWrites; allocations = stringAllocations;
        Reject([] { Invoke(SetValue(String(std::string(16001, 'x')))); }, "16000 UTF-8 bytes");
        Reject([] { Invoke(SetValue(String(std::string("a\0b", 3)))); }, "embedded NUL");
        Reject([] { Invoke(SetValue(Numeric(2))); }, "invalid type");
        Check(scalarWrites == before && stringAllocations == allocations, "invalid strings fail before allocation or engine mutation");
        ignorePropertyWrite = true;
        Reject([] { Invoke(SetValue(String("ignored"))); }, "did not read back");
        Check(ownedStrings.size() == 1 && stringFrees == 2, "failed string readback releases the unused temporary");
        ignorePropertyWrite = false; before = scalarWrites; expireOnAllocate = true;
        Reject([] { Invoke(SetValue(String("expired before setter"))); }, "authorization expired");
        Check(scalarWrites == before && ownedStrings.size() == 1 && stringFrees == 3, "cancellation after allocation prevents setter and releases temporary");
        expireOnAllocate = false; authorized = true; expireOnWrite = true;
        Reject([] { Invoke(SetValue(String("applied once"))); }, "may have started");
        Check(scalarWrites == before + 1 && ownedStrings.size() == 1, "post-write cancellation retains only the property reference and never replays");
        expireOnWrite = false; authorized = true;
        Invoke(SetValue(String(std::string(16000, 'x'))));
        Check(StringData(Read<NativeString>(Address(scene.objects[0]) + 0xA0)).size() == 16000, "the documented string byte bound is inclusive");
        Invoke(SetValue(String("")));
        Check(StringData(Read<NativeString>(Address(scene.objects[0]) + 0xA0)).empty(), "empty owned string writes are valid");
    }
    Check(ownedStrings.empty() && stringAllocations == stringFrees, "all successful and failed string temporaries and properties release ownership");
}
void TestTypedValues()
{
    Scene scene;
    for (size_t codecIndex = 0; codecIndex < valueCodecs.size(); ++codecIndex)
    {
        const auto codec = valueCodecs[codecIndex];
        scene.Scalar(codec.name, static_cast<uint16_t>(codec.count * sizeof(float)));
        std::memset(scene.objects[0].data() + 0xA0, 0, 16);
        Value desired = Object({});
        for (size_t i = 0; i < codec.count; ++i) desired.members.emplace_back(codec.fields[i], Numeric(static_cast<double>(i) + 1.1));
        int before = scalarWrites; auto result = Invoke(SetValue(desired));
        const auto& data = Field(Field(Field(Field(result, "entity"), "properties"), "fixtureValue"), "data");
        Check(scalarWrites == before + 1 && data.kind == Kind::Object && data.members.size() == codec.count, "every qualified vector/color uses structured values and one engine setter");
        for (size_t i = 0; i < codec.count; ++i)
            Check(static_cast<float>(Real(Field(data, codec.fields[i]))) == static_cast<float>(static_cast<double>(i) + 1.1), "component readback matches native float32 precision");
        before = scalarWrites; Invoke(SetValue(data)); Check(scalarWrites == before, "native-equivalent vector/color JSON is a no-op");
        Put(scene.propertyInfo, 32, uint32_t{16}); Invoke(Request()); Put(scene.propertyInfo, 32, uint32_t{0});
        Check(getterReads > 0, "qualified POD getter uses the same typed codec");
        Value invalid = desired; invalid.members[0].first = "unknown";
        Reject([&] { Invoke(SetValue(invalid)); }, "unknown or duplicate");
        invalid = desired; invalid.members[1].first = invalid.members[0].first;
        Reject([&] { Invoke(SetValue(invalid)); }, "unknown or duplicate");
        invalid = desired; invalid.members[0].second = Number("1e100");
        Reject([&] { Invoke(SetValue(invalid)); }, "finite float32");
        invalid = desired; invalid.members.push_back({"extra", Numeric(1)});
        Reject([&] { Invoke(SetValue(invalid)); }, "exactly its named components");
        Check(scalarWrites == before, "malformed complex values are rejected before setters");
        valueCodecs[codecIndex].metadata = 0;
        Reject([&] { Invoke(SetValue(desired)); }, "not qualified for writes");
        valueCodecs[codecIndex].metadata = Address(scene.scalarType);
    }
    Check(alignedPropertyBuffers, "all submitted scalar/vector/color buffers satisfy sixteen-byte alignment");
    scene.Scalar("SMatrix", 16); Reject([] { Invoke(SetValue(Object({}))); }, "not qualified for writes");
    scene.Scalar("pointer", 8); Reject([] { Invoke(SetValue(Numeric(1))); }, "not qualified for writes");
}
void TestNoPayloadPins()
{
    {
        Scene scene; scene.AddPins();
        Check(PinId("m_bVisible") == 0xD0D7C06Cu && PinId("m_mTransform") == 0x113D1A0Bu, "pin-name CRC agrees with independently observed engine identifiers");
        auto entity = Field(Invoke(Request()), "entity");
        Check(Field(entity, "inputPins").items.size() == 1 && Field(entity, "outputPins").items.size() == 1, "snapshot lists only qualified no-payload pin IDs");
        Check(Text(Field(entity, "inputPins").items[0]) == "~" + Hex(PinId("FixtureInput"), 8), "snapshot pin ID roundtrips without invented semantic names");
        auto result = Invoke(Signal("SignalInput", "FixtureInput"));
        Check(Field(result, "dispatchCompleted").boolean && !Field(result, "confirmed").boolean && !result.Find("entity"), "pin dispatch completion does not claim gameplay confirmation or retain a snapshot");
        Invoke(Signal("SignalOutput", "~" + Hex(PinId("FixtureOutput"), 8)));
        Check(inputDispatches == 1 && outputDispatches == 1, "input names and output explicit IDs each dispatch once");
        auto withPayload = Signal("SignalInput", "FixtureInput"); withPayload.members.emplace_back("value", Boolean(false));
        Reject([&] { Invoke(withPayload); }, "no value may be supplied");
        Reject([] { Invoke(Signal("SignalInput", "Absent")); }, "No pin was submitted");
        Reject([] { Invoke(Signal("SignalInput", "~123")); }, "eight hexadecimal digits");
        Check(inputDispatches == 1, "payload, absent, and malformed pins never dispatch");
        scene.AddPins(true); entity = Field(Invoke(Request()), "entity");
        Check(Field(entity, "inputPins").items.empty(), "a mixed no-payload/payload connection group is not advertised");
        Reject([] { Invoke(Signal("SignalInput", "FixtureInput")); }, "No pin was submitted");
        Check(inputDispatches == 1, "mixed connection groups fail closed before all dispatches");
        scene.AddPins(); expireOnWrite = true;
        Reject([] { Invoke(Signal("SignalInput", "FixtureInput")); }, "may have started");
        Check(inputDispatches == 2, "cancellation after pin dispatch reports uncertainty without replay");
        expireOnWrite = false; authorized = true; changeSceneOnPin = true;
        result = Invoke(Signal("SignalOutput", "FixtureOutput"));
        Check(Field(result, "dispatchCompleted").boolean && !Field(result, "confirmed").boolean && outputDispatches == 2, "scene-changing entity-destroying pin returns dispatch completion without rereading stale scene or entity");
    }
    {
        Scene scene; scene.AddPins();
        auto job = MakeJob(Signal("SignalInput", "FixtureInput")); job->abandoned.store(true);
        { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); } Frame(nullptr);
        Check(job->done && inputDispatches == 0, "cancelled queued pins never dispatch");
    }
}
void TestBoundariesAndQueue()
{
    Scene scene;
    Value snapshot = Field(Invoke(Request()), "entity");
    Value selector = Object({{"kind", String("Entity")}, {"id", Field(snapshot, "id")}, {"source", String("native")}, {"sceneGeneration", Field(snapshot, "sceneGeneration")}});
    Value specific = Request(); specific.members.back().second = selector; Invoke(specific);
    std::string previous = sceneGeneration; Put(scene.context, 0x178, int{7}); Frame(nullptr); Put(scene.context, 0x178, int{8}); Frame(nullptr);
    Check(sceneGeneration != previous, "scene transitions sampled between requests advance generation");
    Reject([&] { Invoke(specific); }, "runtime session changed");
    auto abandoned = MakeJob(SetValue(Numeric(20))); abandoned->abandoned.store(true);
    { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(abandoned); } Frame(nullptr);
    Check(abandoned->done && scalarWrites == 0, "abandoned queued mutation never executes");
    authorized = false; Reject([] { Invoke(SetValue(Numeric(21))); }, "authorization expired"); Check(scalarWrites == 0, "authorization is checked before dispatch"); authorized = true;
    expireOnWrite = true; Reject([] { Invoke(SetValue(Numeric(22))); }, "may have started"); Check(scalarWrites == 1, "post-send cancellation reports uncertainty without replay"); expireOnWrite = false; authorized = true;
    RuntimeContext runtime{}; runtime.executableSha256 = QualifiedHash;
    RequestContext context{runtime, 0, [] { if (!authorized) Fail("expired"); }};
    initialized.store(true);
    std::atomic<bool> complete{false}; std::string failure;
    std::thread caller([&] { try { auto result = ExecuteGlacier(Request("Describe"), context); Check(Text(Field(result, "message")).find("own HITMAN runtime") != std::string::npos, "native describe advertises actual capability boundary"); } catch (const std::exception& error) { failure = error.what(); } complete.store(true); });
    for (int i = 0; i < 200 && !complete.load(); ++i) { Frame(nullptr); std::this_thread::sleep_for(std::chrono::milliseconds(1)); }
    caller.join(); Check(failure.empty() && complete.load(), "pipe caller is dispatched through owned engine-frame queue");
    auto esp = Request(); esp.members.emplace_back("property", String(NpcEspProperty));
    auto waiting = ExecuteGlacier(esp, context); // No callbacks while the next mission loads.
    Check(!waiting.Find("entity") && Field(waiting, "confirmed").boolean && queue.empty(),
        "a suspended mission frame retires its ESP read without filling the queue or terminating the run");
    initialized.store(false); runtime.executableSha256 = std::string(64, '0'); Reject([&] { InitializeGlacier(runtime); }, "qualifies only");
}
void TestLocalEndpointSelectors()
{
    {
        Scene scene(2);
        auto player = Field(Invoke(Request()), "entity");
        // Keep a well-formed map containing only the other object. The player is
        // still available through its qualified registry, as in a dynamic mission.
        Put(scene.manager, 0x28, uint32_t{1}); scene.buckets[0] = 4;
        auto selected = Field(Invoke(ForSnapshot(Request(), player)), "entity");
        Check(Text(Field(selected, "id")) == Hex(100), "a scene-bound player selector resolves when the player is absent from the entity map");
        Invoke(ForSnapshot(SetValue(Numeric(51)), player));
        Check(scalarWrites == 1 && Read<int32_t>(Address(scene.objects[0]) + 0xA0) == 51, "the dynamic player selector dispatches one setter against the exact selected player");
        Invoke(ForSnapshot(SetPosition(7, 8, 9), player));
        Check(transformWrites == 1, "the dynamic player selector retains qualified spatial access");

        fixtureCamera = Address(scene.objects[1]);
        Value cameraRequest = Request(); cameraRequest.members.back().second = Object({{"kind", String("Camera")}});
        auto camera = Field(Invoke(cameraRequest), "entity");
        Put(scene.manager, 0x28, uint32_t{0}); scene.buckets[0] = UINT32_MAX;
        Check(Text(Field(Field(Invoke(ForSnapshot(Request(), camera)), "entity"), "id")) == Hex(101), "an unmapped camera selector resolves through the fresh qualified camera query");
        Invoke(ForSnapshot(SetValue(Numeric(61)), camera));
        Check(scalarWrites == 2 && Read<int32_t>(Address(scene.objects[1]) + 0xA0) == 61, "camera fallback never redirects the selected write to the player");
        Value unknown = player;
        for (auto& member : unknown.members) if (member.first == "id") member.second = String(Hex(999));
        Reject([&] { Invoke(ForSnapshot(SetValue(Numeric(62)), unknown)); }, "does not exist");
        Check(scalarWrites == 2, "an unrelated missing ID never falls back to an arbitrary current endpoint");
        Put(scene.context, 0x178, int{7}); Frame(nullptr); Put(scene.context, 0x178, int{8}); Frame(nullptr);
        Reject([&] { Invoke(ForSnapshot(SetValue(Numeric(63)), player)); }, "runtime session changed");
        Check(scalarWrites == 2, "a stale scene generation cannot use the player fallback");
        player = Field(Invoke(Request()), "entity");
        Put(scene.types[1], 0x58, uint64_t{100});
        Reject([&] { Invoke(ForSnapshot(SetValue(Numeric(64)), player)); }, "ambiguous");
        Check(scalarWrites == 2, "distinct local player and camera references with the same ID are rejected");
        Put(scene.types[1], 0x58, uint64_t{101});
        scene.playerRecords[0] = 0; fixtureCamera = 0;
        Reject([&] { Invoke(ForSnapshot(Request(), player)); }, "does not exist");
        Check(scalarWrites == 2 && transformWrites == 1, "temporarily absent endpoints never manufacture a selection");
    }
    {
        Scene scene(2);
        auto snapshot = Field(Invoke(Request()), "entity");
        // Mapped selections must not depend on unrelated endpoint availability.
        currentCameraFunction = 0; Put(scene.registry, 0x398, uintptr_t{1});
        Invoke(ForSnapshot(SetValue(Numeric(71)), snapshot));
        Check(scalarWrites == 1, "a mapped selection does not query unavailable or malformed unrelated endpoints");
        Put(scene.types[1], 0x58, uint64_t{100}); Put(scene.nodes[4], 8, uint64_t{100});
        Reject([&] { Invoke(ForSnapshot(SetValue(Numeric(72)), snapshot)); }, "ambiguous");
        Check(scalarWrites == 1, "distinct map entries sharing the requested logical ID reject before mutation");
    }
    {
        Scene scene(2);
        auto snapshot = Field(Invoke(Request()), "entity");
        Put(scene.manager, 0x28, uint32_t{0}); scene.buckets[0] = UINT32_MAX;
        std::array<unsigned char, 0xD0> otherPlayer{};
        Put(otherPlayer, 0xA8, Address(scene.objects[1]) + 8);
        std::array<uintptr_t, 2> players{Address(scene.player), Address(otherPlayer)};
        Put(scene.registry, 0x390, Address(players)); Put(scene.registry, 0x398, Address(players) + sizeof(players)); Put(scene.registry, 0x3A0, Address(players) + sizeof(players));
        Reject([&] { Invoke(ForSnapshot(SetValue(Numeric(81)), snapshot)); }, "More than one local HITMAN player");
        Check(scalarWrites == 0, "fallback preserves the single-local-player requirement");
    }
}
void TestQualifiedPlayerCheats()
{
    {
        Scene scene(2); scene.AddPlayerCheats();
        auto original = scene.objects[0];
        auto otherOriginal = scene.objects[1];
        auto abilityRequest = Request(); abilityRequest.members.emplace_back("property", String("trainer.AbilityState"));
        auto abilityPlayer = Field(Invoke(abilityRequest), "entity");
        auto abilityValues = Field(abilityPlayer, "properties");
        Check(Field(Field(abilityValues, "trainer.AbilityState"), "data").boolean &&
            !Field(Field(abilityValues, InfiniteAmmoProperty), "data").boolean &&
            !abilityValues.Find("trainer.MissionStories"), "targeted ability observations expose the qualified player and current settings");
        auto boundWrite = PlayerCheat(InfiniteAmmoProperty, Boolean(true));
        boundWrite.members[3].second = Object({{"kind", String("Player")}, {"source", String("trainer.MaintainedAbility")},
            {"id", Field(abilityPlayer, "id")}, {"sceneGeneration", Field(abilityPlayer, "sceneGeneration")}});
        Put(scene.player, 0xA8, Address(scene.objects[1]) + 8); // The old agent remains in the entity map.
        Reject([&] { Invoke(boundWrite); }, "current player changed");
        Check(original == scene.objects[0] && otherOriginal == scene.objects[1], "ability restore refuses a replaced agent without writing either player");
        Put(scene.player, 0xA8, Address(scene.objects[0]) + 8);
        auto snapshot = Field(Invoke(Request()), "entity");
        auto values = Field(snapshot, "properties");
        Check(!Field(Field(values, InfiniteAmmoProperty), "data").boolean && !Field(Field(values, AiHiddenProperty), "data").boolean,
            "qualified player inspection exposes the two synthetic bools with their actual current values");
        auto enabled = Invoke(PlayerCheat(InfiniteAmmoProperty, Boolean(true)));
        Check(Field(Field(Field(Field(Invoke(abilityRequest), "entity"), "properties"), InfiniteAmmoProperty), "data").boolean,
            "reapply observes changed ability before considering another write");
        Check(Read<uint64_t>(Address(scene.objects[0]) + 0x1248) == (UINT64_MAX & ~LimitedAmmoMask) &&
            Field(Field(Field(Field(enabled, "entity"), "properties"), InfiniteAmmoProperty), "data").boolean,
            "infinite ammo clears only the qualified limited-ammo bit and returns bool readback");
        Invoke(PlayerCheat(AiHiddenProperty, Boolean(true)));
        Check(Read<unsigned char>(Address(scene.objects[0]) + 0xF8C) == 1, "AI-hidden sets only the qualified player hiding byte");
        auto expected = original; Put(expected, 0x1248, UINT64_MAX & ~LimitedAmmoMask); Put(expected, 0xF8C, static_cast<unsigned char>(1));
        Check(scene.objects[0] == expected && scalarWrites == 0, "synthetic writes leave every unrelated player byte intact and do not call arbitrary reflected setters");
        Invoke(PlayerCheat(InfiniteAmmoProperty, Boolean(true))); Invoke(PlayerCheat(AiHiddenProperty, Boolean(true)));
        Check(scene.objects[0] == expected, "setting an already matching native cheat is idempotent");
        Invoke(PlayerCheat(InfiniteAmmoProperty, Boolean(false))); Invoke(PlayerCheat(AiHiddenProperty, Boolean(false)));
        Check(scene.objects[0] == original, "disabling both native cheats restores only their intended bits");
        Reject([] { Invoke(PlayerCheat(InfiniteAmmoProperty, Numeric(1))); }, "bool values");
        Reject([] { Invoke(PlayerCheat("trainer.InfiniteAmmoExtra", Boolean(true))); }, "no reflected property");
        Check(scene.objects[0] == original, "malformed values and unlisted synthetic names cannot mutate the player");

        Value otherRequest = Request(); otherRequest.members.back().second = Object({{"kind", String("Entity")}, {"id", String(Hex(101))}, {"source", String("native")}, {"sceneGeneration", String(sceneGeneration)}});
        auto other = Field(Invoke(otherRequest), "entity");
        Check(!Field(other, "properties").Find(InfiniteAmmoProperty), "synthetic player properties are not advertised on another entity even with the same interface class");
        Reject([&] { Invoke(ForSnapshot(PlayerCheat(InfiniteAmmoProperty, Boolean(true)), other)); }, "current qualified local");
        Check(scene.objects[1] == otherOriginal, "a caller-selected entity cannot redirect a native player cheat");
        scene.flagVtable[0x120 / sizeof(uintptr_t)] = reinterpret_cast<uintptr_t>(&FixtureGetter);
        Reject([] { Invoke(PlayerCheat(InfiniteAmmoProperty, Boolean(true))); }, "custom-flag getter differs");
        scene.flagVtable[0x120 / sizeof(uintptr_t)] = hitmanFlagGetter;
        Put(scene.objects[0], 0xF8C, static_cast<unsigned char>(2));
        Reject([] { Invoke(PlayerCheat(AiHiddenProperty, Boolean(true))); }, "qualified bool layout");
        Put(scene.objects[0], 0xF8C, static_cast<unsigned char>(0));
        Check(scene.objects[0] == original, "wrong virtual targets and invalid bool layouts fail before native cheat writes");
        authorized = false;
        Reject([] { Invoke(PlayerCheat(InfiniteAmmoProperty, Boolean(true))); }, "authorization expired"); authorized = true;
        Put(scene.context, 0x178, int{7}); Frame(nullptr); Put(scene.context, 0x178, int{8}); Frame(nullptr);
        Reject([&] { Invoke(ForSnapshot(PlayerCheat(AiHiddenProperty, Boolean(true)), snapshot)); }, "runtime session changed");
        Check(scene.objects[0] == original, "cancelled and stale-scene cheat requests preserve the player");
    }
    {
        Scene scene; scene.AddPlayerCheats();
        auto job = MakeJob(PlayerCheat(InfiniteAmmoProperty, Boolean(true))); int calls = 0;
        job->check = [&]
        {
            if (++calls == 3) Put(scene.objects[0], 0x1248, UINT64_MAX ^ uint64_t{0x100});
        };
        { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); } Frame(nullptr);
        Check(job->done && job->error.find("comparison refused") != std::string::npos && Read<uint64_t>(Address(scene.objects[0]) + 0x1248) == (UINT64_MAX ^ uint64_t{0x100}),
            "a concurrent custom-flag change refuses the compare-update without overwriting unrelated bits or retrying");
    }
    {
        Scene scene; scene.AddPlayerCheats();
        auto job = MakeJob(PlayerCheat(AiHiddenProperty, Boolean(true))); int calls = 0;
        job->check = [&] { if (++calls == 4) Fail("Fixture post-write cancellation."); };
        { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); } Frame(nullptr);
        Check(job->done && job->error.find("may have started") != std::string::npos && Read<unsigned char>(Address(scene.objects[0]) + 0xF8C) == 1,
            "cancellation after a native cheat write reports uncertainty without undoing or replaying it");
    }
}
void TestPagedEnumeration()
{
    Scene scene(130);
    Value request = Request("ListEntities"); request.members.emplace_back("count", Numeric(100));
    auto job = MakeJob(request); { std::lock_guard<std::mutex> lock(queueGate); queue.push_back(job); }
    int frames = 0; while (!job->done && frames < 100) { Frame(nullptr); ++frames; }
    Check(job->done && job->error.empty(), "bounded scene enumeration completes");
    Check(frames >= 2, "large page yields across engine frames");
    Check(Field(job->result, "entities").items.size() == 100 && Real(Field(job->result, "total")) == 130, "page count and scene total are accurate");
    Check(!Field(job->result, "entities").items[0].Find("properties"), "list does not read every entity's properties");
    request.members.emplace_back("filter", String("ZSpatialEntity"));
    auto filtered = Invoke(request); Check(Field(filtered, "entities").items.size() == 100 && Real(Field(filtered, "total")) == 130, "filtered count stays accurate across frames");
    std::array<unsigned char, 64> extraType{}, extraId{};
    Put(extraType, 16, reinterpret_cast<uintptr_t>("ZHitman5")); Put(extraType, 8, uint16_t{16}); Put(extraId, 8, Address(extraType));
    std::array<uintptr_t, 4> interfaces{scene.interfaceEntry[0], scene.interfaceEntry[1], Address(extraId), 0};
    scene.interfaceArray = {Address(interfaces), Address(interfaces) + sizeof(interfaces), Address(interfaces) + sizeof(interfaces)};
    for (auto& member : request.members) if (member.first == "filter") member.second = String("zhitman5");
    filtered = Invoke(request);
    Check(Field(filtered, "entities").items.size() == 100 && Real(Field(filtered, "total")) == 130 && Text(Field(Field(filtered, "entities").items[0], "type")) == "ZSpatialEntity",
        "case-insensitive filters match resolved secondary interfaces while retaining page limits and display type");
    interfaces[2] = 0;
    for (auto& member : request.members) if (member.first == "filter") member.second = String("unavailable interface");
    filtered = Invoke(request);
    Check(Field(filtered, "entities").items.empty() && Real(Field(filtered, "total")) == 0, "unresolved-interface diagnostics are not advertised as searchable native types");
}
void TestBuildIdentities()
{
    Check(IsQualifiedBuild(QualifiedHash) && IsQualifiedBuild(UpdatedQualifiedHash) && !IsQualifiedBuild(std::string(64, '0')),
        "only both statically equivalent executable identities qualify");
    for (const char* hash : {QualifiedHash, UpdatedQualifiedHash})
    {
        Scene scene; initializedHash = hash; initialized.store(true);
        RuntimeContext runtime{}; runtime.executableSha256 = hash;
        RequestContext context{runtime, 0, [] {}};
        // Backend initialization is already represented by this owned scene. Repeated initialization
        // accepts only that exact identity; this fixture never registers against an installed image.
        InitializeGlacier(runtime);
        Check(initializedHash == hash, "idempotent initialization preserves the exact old or updated identity");
        auto result = Invoke(SetValue(Numeric(18)));
        Check(Field(result, "confirmed").boolean && scalarWrites == 1, "both qualified identities execute their own matching request");
        std::string other = std::string(hash) == QualifiedHash ? UpdatedQualifiedHash : QualifiedHash;
        auto crossBuild = WithExpectedHash(SetValue(Numeric(19)), other);
        Reject([&] { ExecuteGlacier(crossBuild, context); }, "different HITMAN build");
        { std::lock_guard<std::mutex> lock(queueGate); Check(queue.empty(), "cross-build requests are rejected before queue insertion"); }
        Reject([&] { Invoke(crossBuild); }, "different HITMAN build");
        Check(scalarWrites == 1, "even a queued cross-build request cannot mutate the owned target");
        auto unknown = WithExpectedHash(SetValue(Numeric(20)), std::string(64, '0'));
        Reject([&] { ExecuteGlacier(unknown, context); }, "different HITMAN build");
        auto changed = runtime; changed.executableSha256 = other;
        RequestContext changedContext{changed, 0, [] {}};
        Reject([&] { ExecuteGlacier(WithExpectedHash(Request("Describe"), other), changedContext); }, "identity changed");
        Reject([&] { InitializeGlacier(changed); }, "cannot switch");
        Check(initializedHash == hash && scalarWrites == 1, "other allowlisted identities cannot replace an initialized session");
    }
    initialized.store(false);
}
}
static void TestPresentationQueueLookup()
{
    // The real layout's queue field is about 49 MiB from the device base.
    // Reserve its address range, committing only the two pages we exercise.
    constexpr size_t space = 0x30FB000;
    void* device = VirtualAlloc(nullptr, space, MEM_RESERVE, PAGE_NOACCESS);
    Check(device != nullptr, "reserve synthetic presentation device");
    auto base = reinterpret_cast<uintptr_t>(device);
    try
    {
        for (uintptr_t at : {base + 0x10AA8, base + 0x30FA848})
            Check(VirtualAlloc(reinterpret_cast<void*>(at & ~uintptr_t{0xfff}), 4096, MEM_COMMIT, PAGE_READWRITE) != nullptr,
                "commit synthetic device fields");
        uintptr_t slot = base;
        std::array<uintptr_t, 3> wrapper{0, 0x10001, 0x20002};
        *reinterpret_cast<uintptr_t*>(base + 0x10AA8) = Address(wrapper);
        *reinterpret_cast<uintptr_t*>(base + 0x30FA848) = 0x30003;
        auto observed = ReadPresentation(Address(slot), 0x20002);
        Check(observed.queue == 0x30003 && observed.factory == 0x10001 && observed.wrapper == Address(wrapper), "exact presenting chain resolves creation queue");
        Check(!ReadPresentation(Address(slot), 0x22222).queue, "unrelated presenting chain is rejected");
        slot = 0;
        Check(!ReadPresentation(Address(slot), 0x20002).queue, "missing game device never supplies queue");
        Check(TrainerStudioGlacierPresentQueueV1(reinterpret_cast<void*>(0x20002)) == nullptr,
            "uninitialized game provider never exposes queue");

        // Exercise the exact COM lifetime/identity checks on a software device.
        // The engine fields are owned synthetic memory. No window is displayed.
        using Microsoft::WRL::ComPtr;
        ComPtr<IDXGIFactory4> factory; ComPtr<IDXGIAdapter> warp;
        ComPtr<ID3D12Device> d3d; ComPtr<ID3D12CommandQueue> direct;
        Check(SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) && SUCCEEDED(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp))) &&
            SUCCEEDED(D3D12CreateDevice(warp.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&d3d))), "create WARP presentation device");
        D3D12_COMMAND_QUEUE_DESC desc{};
        Check(SUCCEEDED(d3d->CreateCommandQueue(&desc, IID_PPV_ARGS(&direct))), "create real direct queue");
        // Only the swap-chain interface address participates in ReadPresentation.
        slot = base;
        wrapper[1] = reinterpret_cast<uintptr_t>(factory.Get());
        *reinterpret_cast<uintptr_t*>(base + 0x30FA848) = reinterpret_cast<uintptr_t>(direct.Get());
        const bool wasInitialized = initialized.exchange(true);
        renderDeviceSlot = Address(slot);
        ComPtr<IUnknown> acquired;
        acquired.Attach(TrainerStudioGlacierPresentQueueV1(reinterpret_cast<void*>(wrapper[2])));
        renderDeviceSlot = 0;
        initialized.store(wasInitialized);
        ComPtr<ID3D12CommandQueue> recovered;
        Check(acquired && SUCCEEDED(acquired.As(&recovered)) && recovered.Get() == direct.Get(),
            "qualified lookup retains the same real queue that owns presentation");
    }
    catch (...) { VirtualFree(device, 0, MEM_RELEASE); throw; }
    VirtualFree(device, 0, MEM_RELEASE);
}

int main()
{
    try
    {
        nativegame::imageBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        auto dos = nativegame::Read<IMAGE_DOS_HEADER>(nativegame::imageBase);
        auto pe = nativegame::Read<IMAGE_NT_HEADERS64>(nativegame::imageBase + static_cast<uint32_t>(dos.e_lfanew));
        nativegame::imageSize = pe.OptionalHeader.SizeOfImage;
        TestReflectionAndBounds(); TestScalarWrites(); TestMissingTypeMetadata(); TestTransforms(); TestOwnedStrings(); TestTypedValues(); TestNoPayloadPins(); TestBoundariesAndQueue(); TestLocalEndpointSelectors(); TestQualifiedPlayerCheats(); TestQualifiedItems(); TestQualifiedMagazines(); TestNpcCheats(); TestQualifiedPlayerSpeed(); TestPagedEnumeration(); TestBuildIdentities();
        TestQualifiedWeaponHandling(); TestUnrestrictedCarry(); TestCameraCheat(); TestRecordedEvidence(); TestCombatCheats(); TestNearbyDisguise(); TestNpcEsp(); TestInventoryGrant();
        TestChallengeJournal(); TestPresentationQueueLookup();
        TestDiscoveryEntities(); TestDiscoveryDispatch();
        TestMissionStoryUnlocks();
        TestMissionItems();
        TestChallengeEvents();
        RunGlacierObjectiveTests();
        std::cout << "PASS: " << checks << " native Glacier backend assertions against owned memory/functions only; no installed game executed.\n";
        return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
