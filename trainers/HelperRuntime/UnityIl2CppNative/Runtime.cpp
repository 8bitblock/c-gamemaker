// Attach-time Unity IL2CPP helper runtime.
// Trainer Studio's worker loads this DLL into an already running x64 IL2CPP game
// and calls Start on a separate thread. It needs no BepInEx, Doorstop, interop
// assemblies or game-folder files. Requests use the same named-pipe protocol as
// the managed providers and execute only on Unity's main (window) thread.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <sddl.h>
#include <atomic>
#include <cerrno>
#include <cstdlib>
#include <charconv>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <limits>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <unordered_map>
#include <vector>
#include "Json.hpp"

namespace {
struct Il2CppObject; struct Il2CppClass; struct Il2CppType; struct MethodInfo; struct FieldInfo;
struct Il2CppImage; struct Il2CppAssembly; struct Il2CppDomain; struct Il2CppString; struct Il2CppArray; struct Il2CppThread;
using Il2CppException = Il2CppObject;

#define IL2CPP_API(X) \
    X(Il2CppDomain*, domain_get, ()) \
    X(const Il2CppAssembly**, domain_get_assemblies, (const Il2CppDomain*, size_t*)) \
    X(const Il2CppImage*, assembly_get_image, (const Il2CppAssembly*)) \
    X(const char*, image_get_name, (const Il2CppImage*)) \
    X(Il2CppClass*, class_from_name, (const Il2CppImage*, const char*, const char*)) \
    X(Il2CppClass*, class_get_nested_types, (Il2CppClass*, void**)) \
    X(const char*, class_get_name, (Il2CppClass*)) \
    X(const char*, class_get_namespace, (Il2CppClass*)) \
    X(Il2CppClass*, class_get_declaring_type, (Il2CppClass*)) \
    X(FieldInfo*, class_get_fields, (Il2CppClass*, void**)) \
    X(const MethodInfo*, class_get_methods, (Il2CppClass*, void**)) \
    X(const Il2CppType*, class_get_type, (Il2CppClass*)) \
    X(bool, class_is_valuetype, (const Il2CppClass*)) \
    X(bool, class_is_enum, (const Il2CppClass*)) \
    X(const Il2CppType*, class_enum_basetype, (Il2CppClass*)) \
    X(Il2CppClass*, class_get_element_class, (Il2CppClass*)) \
    X(int, class_get_rank, (const Il2CppClass*)) \
    X(bool, class_is_assignable_from, (Il2CppClass*, Il2CppClass*)) \
    X(Il2CppClass*, class_from_type, (const Il2CppType*)) \
    X(void*, class_get_static_field_data, (Il2CppClass*)) \
    X(int32_t, class_value_size, (Il2CppClass*, uint32_t*)) \
    X(int, array_element_size, (const Il2CppClass*)) \
    X(uint32_t, array_length, (Il2CppArray*)) \
    X(int, array_object_header_size, ()) \
    X(int, object_header_size, ()) \
    X(int, field_get_flags, (FieldInfo*)) \
    X(const char*, field_get_name, (FieldInfo*)) \
    X(Il2CppClass*, field_get_parent, (FieldInfo*)) \
    X(size_t, field_get_offset, (FieldInfo*)) \
    X(const Il2CppType*, field_get_type, (FieldInfo*)) \
    X(const char*, method_get_name, (const MethodInfo*)) \
    X(uint32_t, method_get_flags, (const MethodInfo*, uint32_t*)) \
    X(uint32_t, method_get_param_count, (const MethodInfo*)) \
    X(const Il2CppType*, method_get_param, (const MethodInfo*, uint32_t)) \
    X(const Il2CppType*, method_get_return_type, (const MethodInfo*)) \
    X(bool, method_is_generic, (const MethodInfo*)) \
    X(Il2CppObject*, runtime_invoke, (const MethodInfo*, void*, void**, Il2CppException**)) \
    X(void, runtime_class_init, (Il2CppClass*)) \
    X(Il2CppClass*, object_get_class, (Il2CppObject*)) \
    X(const MethodInfo*, object_get_virtual_method, (Il2CppObject*, const MethodInfo*)) \
    X(void*, object_unbox, (Il2CppObject*)) \
    X(void*, gchandle_new, (Il2CppObject*, bool)) \
    X(Il2CppObject*, gchandle_get_target, (void*)) \
    X(void, gchandle_free, (void*)) \
    X(void, gc_wbarrier_set_field, (Il2CppObject*, void**, void*)) \
    X(Il2CppString*, string_new_utf16, (const wchar_t*, int32_t)) \
    X(int32_t, string_length, (Il2CppString*)) \
    X(const wchar_t*, string_chars, (Il2CppString*)) \
    X(int, type_get_type, (const Il2CppType*)) \
    X(bool, type_is_byref, (const Il2CppType*)) \
    X(char*, type_get_name, (const Il2CppType*)) \
    X(void, free, (void*)) \
    X(void, format_exception, (const Il2CppException*, char*, int)) \
    X(Il2CppThread*, thread_current, ())

struct Api
{
#define DECLARE(ret, name, args) ret (*name) args = nullptr;
    IL2CPP_API(DECLARE)
#undef DECLARE
} il2cpp;

enum : int
{
    TVoid = 0x01, TBool = 0x02, TChar = 0x03, TI1 = 0x04, TU1 = 0x05, TI2 = 0x06, TU2 = 0x07, TI4 = 0x08, TU4 = 0x09, TI8 = 0x0a, TU8 = 0x0b,
    TR4 = 0x0c, TR8 = 0x0d, TString = 0x0e, TPtr = 0x0f, TValueType = 0x11, TClass = 0x12, TVar = 0x13, TArray = 0x14, TGenericInst = 0x15,
    TTypedByRef = 0x16, TI = 0x18, TU = 0x19, TFnPtr = 0x1b, TObject = 0x1c, TSzArray = 0x1d, TMVar = 0x1e
};
constexpr int FieldStatic = 0x10, FieldInitOnly = 0x20, FieldLiteral = 0x40;
constexpr uint32_t MethodStatic = 0x10, MethodVirtual = 0x40;
constexpr long long TicksAtUnixFileTimeEpoch = 504911232000000000LL; // .NET ticks at 1601-01-01 UTC.
constexpr int MaximumPage = 64, MaximumArguments = 16, MaximumPath = 12, MaximumHandles = 4096;
enum Operation { Describe, ReadField, WriteField, InvokeMethod, BrowseCollection, ReleaseHandles, ResolveObject, WriteCollectionItem, SetAfterMethod, ClearAfterMethod, RefreshAfterMethods, ClearAfterMethods, ValidateBindings, OperationCount };
const char* OperationNames[] = { "Describe", "ReadField", "WriteField", "InvokeMethod", "BrowseCollection", "ReleaseHandles", "ResolveObject", "WriteCollectionItem", "SetAfterMethod", "ClearAfterMethod", "RefreshAfterMethods", "ClearAfterMethods", "ValidateBindings" };

struct Failure : std::runtime_error { using std::runtime_error::runtime_error; };
[[noreturn]] void Fail(const std::string& message) { throw Failure(message); }

HMODULE selfModule = nullptr;
std::mutex logGate;
std::wstring logPath;
void Log(const std::string& message)
{
    std::lock_guard<std::mutex> lock(logGate);
    if (logPath.empty()) return;
    FILE* file = nullptr;
    if (_wfopen_s(&file, logPath.c_str(), L"ab") != 0 || !file) return;
    SYSTEMTIME now; GetSystemTime(&now);
    fprintf(file, "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ %s\r\n", now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond, now.wMilliseconds, message.c_str());
    fclose(file);
}

long long NowTicks() { FILETIME now; GetSystemTimePreciseAsFileTime(&now); return static_cast<long long>((static_cast<unsigned long long>(now.dwHighDateTime) << 32) | now.dwLowDateTime) + TicksAtUnixFileTimeEpoch; }
std::string Utf8(const wchar_t* text, int length)
{
    if (length <= 0) return {};
    int size = WideCharToMultiByte(CP_UTF8, 0, text, length, nullptr, 0, nullptr, nullptr);
    std::string output(static_cast<size_t>(size), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text, length, output.data(), size, nullptr, nullptr);
    return output;
}
std::wstring Wide(std::string_view text)
{
    if (text.empty()) return {};
    int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (size <= 0) Fail("A runtime string is not valid UTF-8.");
    std::wstring output(static_cast<size_t>(size), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), size);
    return output;
}
std::string RandomHex(size_t bytes)
{
    std::vector<unsigned char> buffer(bytes);
    if (BCryptGenRandom(nullptr, buffer.data(), static_cast<ULONG>(bytes), BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) Fail("Secure random generation failed.");
    static const char* digits = "0123456789abcdef";
    std::string output;
    for (unsigned char value : buffer) { output += digits[value >> 4]; output += digits[value & 15]; }
    return output;
}
bool IsHash(std::string_view value)
{
    if (value.size() != 64) return false;
    for (char c : value) if (!std::isxdigit(static_cast<unsigned char>(c))) return false;
    return true;
}
bool EqualsIgnoreCase(std::string_view left, std::string_view right)
{
    if (left.size() != right.size()) return false;
    for (size_t i = 0; i < left.size(); ++i) if (std::tolower(static_cast<unsigned char>(left[i])) != std::tolower(static_cast<unsigned char>(right[i]))) return false;
    return true;
}
std::string Lower(std::string value) { for (char& c : value) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c))); return value; }

// ---------- Exact binding catalog (written by the worker after verifying its hash) ----------
struct Member
{
    std::string id, module, declaringType, name, valueType;
    bool field = false, isStatic = false, readOnly = false;
    std::vector<std::string> parameters;
};
struct Catalog
{
    std::string bindingId;
    std::string text;
    std::unordered_map<std::string_view, std::string_view> lines;
    std::unordered_map<std::string_view, std::unique_ptr<Member>> parsed;
};
std::mutex catalogGate;
std::vector<std::unique_ptr<Catalog>> catalogs;

std::vector<std::string_view> Split(std::string_view line, char separator)
{
    std::vector<std::string_view> parts;
    size_t start = 0;
    while (true)
    {
        size_t next = line.find(separator, start);
        parts.push_back(line.substr(start, next == std::string_view::npos ? std::string_view::npos : next - start));
        if (next == std::string_view::npos) return parts;
        start = next + 1;
    }
}
std::unique_ptr<Catalog> LoadCatalog(const std::wstring& path)
{
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) Fail("The runtime catalog could not be opened.");
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart <= 0 || size.QuadPart > 512LL * 1024 * 1024) { CloseHandle(file); Fail("The runtime catalog size is invalid."); }
    auto catalog = std::make_unique<Catalog>();
    catalog->text.resize(static_cast<size_t>(size.QuadPart));
    size_t total = 0;
    while (total < catalog->text.size())
    {
        DWORD read = 0, chunk = static_cast<DWORD>(std::min<size_t>(catalog->text.size() - total, 1 << 24));
        if (!ReadFile(file, catalog->text.data() + total, chunk, &read, nullptr) || read == 0) { CloseHandle(file); Fail("The runtime catalog could not be read."); }
        total += read;
    }
    CloseHandle(file);
    std::string_view text = catalog->text;
    size_t end = text.find('\n');
    if (end == std::string_view::npos) Fail("The runtime catalog is empty.");
    auto header = Split(text.substr(0, end), '\t');
    if (header.size() != 3 || header[0] != "TrainerStudio.Il2CppCatalog.v1" || !IsHash(header[1])) Fail("The runtime catalog header is invalid.");
    catalog->bindingId = std::string(header[1]);
    size_t expected = std::strtoull(std::string(header[2]).c_str(), nullptr, 10);
    catalog->lines.reserve(expected + 16);
    size_t position = end + 1;
    while (position < text.size())
    {
        size_t next = text.find('\n', position);
        std::string_view line = text.substr(position, next == std::string_view::npos ? std::string_view::npos : next - position);
        position = next == std::string_view::npos ? text.size() : next + 1;
        if (line.empty()) continue;
        if (line.size() < 65 || line[64] != '\t' || !IsHash(line.substr(0, 64))) Fail("The runtime catalog contains an invalid member line.");
        catalog->lines.emplace(line.substr(0, 64), line);
    }
    if (catalog->lines.size() != expected) Fail("The runtime catalog member count does not match its header.");
    return catalog;
}
// Main thread only after start; the gate protects additions from Start.
const Member& RequireMember(const std::string& bindingId, const std::string& id)
{
    std::lock_guard<std::mutex> lock(catalogGate);
    for (auto& catalog : catalogs)
    {
        if (!EqualsIgnoreCase(catalog->bindingId, bindingId)) continue;
        std::string key = id;
        for (char& c : key) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
        auto found = catalog->lines.find(key);
        if (found == catalog->lines.end()) Fail("The member is not declared by this binding catalog.");
        auto cached = catalog->parsed.find(found->first);
        if (cached != catalog->parsed.end()) return *cached->second;
        auto parts = Split(found->second, '\t');
        if (parts.size() < 9) Fail("The runtime catalog member line is incomplete.");
        auto member = std::make_unique<Member>();
        member->id = std::string(parts[0]); member->module = std::string(parts[1]); member->declaringType = std::string(parts[2]);
        member->name = std::string(parts[3]); member->field = parts[4] == "F"; member->isStatic = parts[5] == "1"; member->readOnly = parts[6] == "1";
        member->valueType = std::string(parts[7]);
        size_t count = std::strtoull(std::string(parts[8]).c_str(), nullptr, 10);
        if (count > MaximumArguments || parts.size() != 9 + count) Fail("The runtime catalog parameter list is invalid.");
        for (size_t i = 0; i < count; ++i) member->parameters.emplace_back(parts[9 + i]);
        auto& stored = catalog->parsed[found->first];
        stored = std::move(member);
        return *stored;
    }
    Fail("This runtime has no matching helper binding. Run the control again so Trainer Studio can load this helper's catalog.");
}
bool HasBinding(const std::string& bindingId)
{
    std::lock_guard<std::mutex> lock(catalogGate);
    for (auto& catalog : catalogs) if (EqualsIgnoreCase(catalog->bindingId, bindingId)) return true;
    return false;
}

// ---------- IL2CPP metadata helpers (main thread) ----------
std::unordered_map<const Il2CppType*, std::string> typeNames;
std::unordered_map<std::string, const Il2CppImage*> images;
std::unordered_map<std::string, Il2CppClass*> classes;

struct GenericInstance { uint32_t count; const Il2CppType** arguments; };
struct GenericClass { const void* definition; const GenericInstance* classInstance; const GenericInstance* methodInstance; };
struct RawType { const void* data; uint32_t bits; };
bool ReadGenericArguments(const Il2CppType* type, const Il2CppType** output, uint32_t* count)
{
    __try
    {
        auto generic = static_cast<const GenericClass*>(reinterpret_cast<const RawType*>(type)->data);
        if (!generic || !generic->classInstance) return false;
        uint32_t total = generic->classInstance->count;
        if (total == 0 || total > 16 || !generic->classInstance->arguments) return false;
        for (uint32_t i = 0; i < total; ++i) { output[i] = generic->classInstance->arguments[i]; if (!output[i]) return false; }
        *count = total; return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
std::string TypeName(const Il2CppType* type);
std::string ClassName(Il2CppClass* klass)
{
    std::string name = il2cpp.class_get_name(klass);
    Il2CppClass* outer = klass;
    for (Il2CppClass* declaring = il2cpp.class_get_declaring_type(klass); declaring; declaring = il2cpp.class_get_declaring_type(declaring))
    { name = std::string(il2cpp.class_get_name(declaring)) + "+" + name; outer = declaring; }
    const char* space = il2cpp.class_get_namespace(outer);
    return space && *space ? std::string(space) + "." + name : name;
}
std::string TypeName(const Il2CppType* type)
{
    if (!type) Fail("A runtime type is unavailable.");
    auto cached = typeNames.find(type);
    if (cached != typeNames.end()) return cached->second;
    std::string name;
    switch (il2cpp.type_get_type(type))
    {
    case TVoid: name = "System.Void"; break; case TBool: name = "System.Boolean"; break; case TChar: name = "System.Char"; break;
    case TI1: name = "System.SByte"; break; case TU1: name = "System.Byte"; break; case TI2: name = "System.Int16"; break; case TU2: name = "System.UInt16"; break;
    case TI4: name = "System.Int32"; break; case TU4: name = "System.UInt32"; break; case TI8: name = "System.Int64"; break; case TU8: name = "System.UInt64"; break;
    case TR4: name = "System.Single"; break; case TR8: name = "System.Double"; break; case TString: name = "System.String"; break;
    case TObject: name = "System.Object"; break; case TI: name = "System.IntPtr"; break; case TU: name = "System.UIntPtr"; break; case TTypedByRef: name = "System.TypedReference"; break;
    case TSzArray: case TArray:
        name = TypeName(il2cpp.class_get_type(il2cpp.class_get_element_class(il2cpp.class_from_type(type)))) + "[]"; break;
    case TPtr: name = TypeName(static_cast<const Il2CppType*>(reinterpret_cast<const RawType*>(type)->data)) + "*"; break;
    case TVar: case TMVar: { char* raw = il2cpp.type_get_name(type); name = raw ? raw : "T"; if (raw) il2cpp.free(raw); break; }
    case TGenericInst:
    {
        name = ClassName(il2cpp.class_from_type(type));
        const Il2CppType* arguments[16]; uint32_t count = 0;
        if (!ReadGenericArguments(type, arguments, &count)) Fail("A generic runtime type has an unsupported layout.");
        name += "<";
        for (uint32_t i = 0; i < count; ++i) { if (i) name += ","; name += TypeName(arguments[i]); }
        name += ">"; break;
    }
    default: name = ClassName(il2cpp.class_from_type(type)); break;
    }
    if (il2cpp.type_is_byref(type)) name += "&";
    typeNames.emplace(type, name);
    return name;
}
const Il2CppImage* FindImage(const std::string& name)
{
    if (images.empty())
    {
        size_t count = 0;
        auto assemblies = il2cpp.domain_get_assemblies(il2cpp.domain_get(), &count);
        for (size_t i = 0; i < count; ++i)
            if (auto image = il2cpp.assembly_get_image(assemblies[i])) if (const char* imageName = il2cpp.image_get_name(image)) images.emplace(Lower(imageName), image);
    }
    auto found = images.find(Lower(name));
    if (found == images.end()) Fail("The declaring module is not loaded in the game: " + name);
    return found->second;
}
Il2CppClass* FindClass(const Member& member)
{
    std::string key = member.module + "|" + member.declaringType;
    auto cached = classes.find(key);
    if (cached != classes.end()) return cached->second;
    auto image = FindImage(member.module);
    auto parts = Split(member.declaringType, '+');
    std::string outer(parts[0]);
    size_t dot = outer.rfind('.');
    std::string space = dot == std::string::npos ? "" : outer.substr(0, dot), name = dot == std::string::npos ? outer : outer.substr(dot + 1);
    Il2CppClass* klass = il2cpp.class_from_name(image, space.c_str(), name.c_str());
    for (size_t i = 1; klass && i < parts.size(); ++i)
    {
        Il2CppClass* nested = nullptr; void* iterator = nullptr;
        while (Il2CppClass* candidate = il2cpp.class_get_nested_types(klass, &iterator))
            if (parts[i] == il2cpp.class_get_name(candidate)) { nested = candidate; break; }
        klass = nested;
    }
    if (!klass) Fail("The declaring module/type is missing: " + member.declaringType);
    classes.emplace(key, klass);
    return klass;
}
bool IsReference(const Il2CppType* type)
{
    switch (il2cpp.type_get_type(type))
    {
    case TString: case TClass: case TObject: case TSzArray: case TArray: return true;
    case TGenericInst: return !il2cpp.class_is_valuetype(il2cpp.class_from_type(type));
    default: return false;
    }
}
bool IsInstance(Il2CppObject* value, Il2CppClass* klass) { return value && il2cpp.class_is_assignable_from(klass, il2cpp.object_get_class(value)); }

struct ResolvedField { FieldInfo* field; Il2CppClass* owner; const Il2CppType* type; bool isStatic; bool readOnly; size_t offset; };
struct ResolvedMethod { const MethodInfo* method; Il2CppClass* owner; std::vector<const Il2CppType*> parameters; const Il2CppType* result; bool isStatic; bool isVirtual; };
std::unordered_map<std::string, ResolvedField> fields;
std::unordered_map<std::string, ResolvedMethod> methods;

const ResolvedField& ResolveField(const Member& member)
{
    auto cached = fields.find(member.id);
    if (cached != fields.end()) return cached->second;
    if (!member.field) Fail("This binding is not a field.");
    Il2CppClass* klass = FindClass(member);
    void* iterator = nullptr; FieldInfo* match = nullptr; size_t matches = 0;
    while (FieldInfo* candidate = il2cpp.class_get_fields(klass, &iterator))
        if (member.name == il2cpp.field_get_name(candidate)) { match = candidate; ++matches; }
    if (matches != 1) Fail("The field is missing or ambiguous in " + member.declaringType + ": " + member.name);
    int flags = il2cpp.field_get_flags(match);
    size_t offset = il2cpp.field_get_offset(match);
    const Il2CppType* type = il2cpp.field_get_type(match);
    bool isStatic = (flags & FieldStatic) != 0;
    if (isStatic != member.isStatic || (flags & FieldLiteral) != 0 || offset == static_cast<size_t>(-1) || TypeName(type) != member.valueType)
        Fail("The field's current signature no longer matches the helper.");
    return fields.emplace(member.id, ResolvedField{ match, klass, type, isStatic, (flags & FieldInitOnly) != 0, offset }).first->second;
}
const ResolvedMethod& ResolveMethod(const Member& member)
{
    auto cached = methods.find(member.id);
    if (cached != methods.end()) return cached->second;
    if (member.field) Fail("This binding is not an invocable method.");
    Il2CppClass* klass = FindClass(member);
    void* iterator = nullptr; std::vector<ResolvedMethod> matches;
    while (const MethodInfo* candidate = il2cpp.class_get_methods(klass, &iterator))
    {
        if (member.name != il2cpp.method_get_name(candidate) || il2cpp.method_is_generic(candidate)) continue;
        uint32_t implementation = 0, flags = il2cpp.method_get_flags(candidate, &implementation);
        bool isStatic = (flags & MethodStatic) != 0;
        if (isStatic != member.isStatic || il2cpp.method_get_param_count(candidate) != member.parameters.size()) continue;
        const Il2CppType* result = il2cpp.method_get_return_type(candidate);
        if (TypeName(result) != member.valueType) continue;
        ResolvedMethod resolved{ candidate, klass, {}, result, isStatic, (flags & MethodVirtual) != 0 };
        bool same = true;
        for (uint32_t i = 0; i < member.parameters.size() && same; ++i)
        {
            const Il2CppType* parameter = il2cpp.method_get_param(candidate, i);
            same = parameter && TypeName(parameter) == member.parameters[i];
            resolved.parameters.push_back(parameter);
        }
        if (same) matches.push_back(resolved);
    }
    if (matches.size() != 1) Fail("The exact method signature is missing or ambiguous: " + member.declaringType + "." + member.name);
    auto& method = matches[0];
    if (il2cpp.type_is_byref(method.result) || il2cpp.type_get_type(method.result) == TPtr)
        Fail("This method uses an unsupported pointer or by-reference return.");
    for (auto parameter : method.parameters)
    {
        int kind = il2cpp.type_get_type(parameter);
        if (il2cpp.type_is_byref(parameter) || kind == TPtr || kind == TFnPtr) Fail("This method uses an unsupported pointer or by-reference parameter.");
    }
    std::string result = TypeName(method.result);
    if (result == "UnityEngine.Coroutine" || result.rfind("System.Threading.Tasks.", 0) == 0 || result == "System.Collections.IEnumerator")
        Fail("Asynchronous and coroutine methods are not supported.");
    if (il2cpp.class_is_valuetype(klass) && !method.isStatic) Fail("Instance methods on value structs are not supported.");
    return methods.emplace(member.id, method).first->second;
}

// ---------- Values ----------
struct OutValue
{
    std::string typeName, text, handle;
    bool isNull = false;
    std::vector<std::pair<std::string, std::string>> components;
};
struct alignas(16) Slot { unsigned char bytes[64]{}; };
struct Decoded { bool reference = false; Il2CppObject* object = nullptr; Slot slot; size_t size = 0; };
// Unity 6 uses pointer-sized Il2CppGCHandle values; a 32-bit handle is truncated.
struct HandleEntry { std::string lease; void* gc; ULONGLONG expires; };
std::unordered_map<std::string, HandleEntry> handles;
std::string session;

const char* VectorFields(const std::string& name, size_t& count)
{
    if (name == "UnityEngine.Vector2") { count = 2; return "xyzw"; }
    if (name == "UnityEngine.Vector3") { count = 3; return "xyzw"; }
    if (name == "UnityEngine.Vector4" || name == "UnityEngine.Quaternion") { count = 4; return "xyzw"; }
    if (name == "UnityEngine.Color") { count = 4; return "rgba"; }
    count = 0; return nullptr;
}
size_t ComponentOffset(Il2CppClass* klass, char name)
{
    void* iterator = nullptr;
    while (FieldInfo* field = il2cpp.class_get_fields(klass, &iterator))
    {
        const char* fieldName = il2cpp.field_get_name(field);
        if ((il2cpp.field_get_flags(field) & FieldStatic) == 0 && fieldName && fieldName[0] == name && fieldName[1] == 0)
        {
            if (il2cpp.type_get_type(il2cpp.field_get_type(field)) != TR4) Fail("The value struct layout changed.");
            return il2cpp.field_get_offset(field) - static_cast<size_t>(il2cpp.object_header_size());
        }
    }
    Fail("The value struct layout changed.");
}
struct FlatField { std::string name; const Il2CppType* type; int kind; size_t offset; };
std::unordered_map<Il2CppClass*, std::vector<FlatField>> flatLayouts;
// Matches the helper generator: one to four numeric or Boolean instance fields, addressed by name.
const std::vector<FlatField>& FlatFields(Il2CppClass* klass)
{
    auto cached = flatLayouts.find(klass);
    if (cached != flatLayouts.end()) return cached->second;
    std::vector<FlatField> layout; bool flat = true;
    void* iterator = nullptr;
    while (FieldInfo* field = il2cpp.class_get_fields(klass, &iterator))
    {
        if ((il2cpp.field_get_flags(field) & FieldStatic) != 0) continue;
        const Il2CppType* type = il2cpp.field_get_type(field);
        int kind = il2cpp.type_get_type(type);
        const char* name = il2cpp.field_get_name(field);
        if (kind < TBool || kind > TR8 || kind == TChar || il2cpp.type_is_byref(type) || !name || strlen(name) > 32) { flat = false; break; }
        layout.push_back(FlatField{ name, type, kind, il2cpp.field_get_offset(field) - static_cast<size_t>(il2cpp.object_header_size()) });
    }
    if (!flat || layout.size() > 4) layout.clear();
    return flatLayouts.emplace(klass, std::move(layout)).first->second;
}
template<class T> std::string Number(T value)
{
    if constexpr (std::is_floating_point_v<T>)
    {
        if (std::isnan(value)) return "NaN";
        if (std::isinf(value)) return value > 0 ? "Infinity" : "-Infinity";
    }
    char buffer[64];
    auto result = std::to_chars(buffer, buffer + sizeof(buffer), value);
    return std::string(buffer, result.ptr);
}
std::string StringText(Il2CppString* value)
{
    int32_t length = il2cpp.string_length(value);
    if (length > 4096) Fail("The string exceeds the 4096-character runtime value limit.");
    return Utf8(il2cpp.string_chars(value), length);
}
std::string NewHandle(const std::string& lease, Il2CppObject* value)
{
    if (handles.size() >= MaximumHandles) Fail("This runtime has reached its object handle limit. Finish or stop the script to release its handles.");
    std::string id = session + ":" + RandomHex(16);
    handles.emplace(id, HandleEntry{ lease, il2cpp.gchandle_new(value, false), GetTickCount64() + 120000 });
    return id;
}
Il2CppObject* GetHandle(const std::string& lease, const std::string& id)
{
    auto found = handles.find(id);
    if (found == handles.end() || found->second.lease != lease || found->second.expires <= GetTickCount64()) Fail("The object handle expired or belongs to another script/runtime session.");
    found->second.expires = GetTickCount64() + 120000;
    Il2CppObject* value = il2cpp.gchandle_get_target(found->second.gc);
    if (!value) Fail("The object handle's game object was released.");
    return value;
}
void ReleaseLease(const std::string& lease)
{
    for (auto it = handles.begin(); it != handles.end();)
        if (it->second.lease == lease) { il2cpp.gchandle_free(it->second.gc); it = handles.erase(it); } else ++it;
}
void ExpireHandles()
{
    ULONGLONG now = GetTickCount64();
    for (auto it = handles.begin(); it != handles.end();)
        if (it->second.expires <= now) { il2cpp.gchandle_free(it->second.gc); it = handles.erase(it); } else ++it;
}

// Reads one value stored at data using its declared type.
OutValue Encode(const std::string& lease, const void* data, const Il2CppType* type)
{
    OutValue value; value.typeName = TypeName(type);
    int kind = il2cpp.type_get_type(type);
    if (IsReference(type))
    {
        auto object = *static_cast<Il2CppObject* const*>(data);
        if (!object) { value.isNull = true; return value; }
        if (kind == TString) value.text = StringText(reinterpret_cast<Il2CppString*>(object));
        else value.handle = NewHandle(lease, object);
        return value;
    }
    switch (kind)
    {
    case TBool: value.text = *static_cast<const uint8_t*>(data) ? "true" : "false"; return value;
    case TI1: value.text = Number(*static_cast<const int8_t*>(data)); return value;
    case TU1: value.text = Number(*static_cast<const uint8_t*>(data)); return value;
    case TI2: value.text = Number(*static_cast<const int16_t*>(data)); return value;
    case TU2: value.text = Number(*static_cast<const uint16_t*>(data)); return value;
    case TI4: value.text = Number(*static_cast<const int32_t*>(data)); return value;
    case TU4: value.text = Number(*static_cast<const uint32_t*>(data)); return value;
    case TI8: value.text = Number(*static_cast<const int64_t*>(data)); return value;
    case TU8: value.text = Number(*static_cast<const uint64_t*>(data)); return value;
    case TR4: value.text = Number(*static_cast<const float*>(data)); return value;
    case TR8: value.text = Number(*static_cast<const double*>(data)); return value;
    case TValueType:
    {
        Il2CppClass* klass = il2cpp.class_from_type(type);
        if (il2cpp.class_is_enum(klass))
        {
            OutValue underlying = Encode(lease, data, il2cpp.class_enum_basetype(klass));
            value.text = underlying.text; return value;
        }
        size_t count = 0; const char* names = VectorFields(value.typeName, count);
        if (names)
        {
            for (size_t i = 0; i < count; ++i)
                value.components.emplace_back(std::string(1, names[i]), Number(*reinterpret_cast<const float*>(static_cast<const unsigned char*>(data) + ComponentOffset(klass, names[i]))));
            return value;
        }
        const auto& flat = FlatFields(klass);
        if (flat.empty()) break;
        for (const auto& field : flat) value.components.emplace_back(field.name, Encode(lease, static_cast<const unsigned char*>(data) + field.offset, field.type).text);
        return value;
    }
    default: break;
    }
    Fail("This value struct is not supported by the helper runtime: " + value.typeName);
}

const json::Value* Property(const json::Value& value, const char* name) { return value.Find(name); }
std::string TextProperty(const json::Value& value, const char* name)
{
    auto found = Property(value, name);
    if (!found || found->kind == json::Kind::Null) return {};
    if (found->kind != json::Kind::String) Fail(std::string("Runtime property ") + name + " must be text.");
    return found->text;
}
bool BoolProperty(const json::Value& value, const char* name)
{
    auto found = Property(value, name);
    return found && found->kind == json::Kind::Bool && found->boolean;
}
long long IntegerProperty(const json::Value& value, const char* name, long long fallback = 0)
{
    auto found = Property(value, name);
    if (!found || found->kind == json::Kind::Null) return fallback;
    if (found->kind != json::Kind::Number && found->kind != json::Kind::String) Fail(std::string("Runtime property ") + name + " must be numeric.");
    char* end = nullptr; errno = 0;
    long long parsed = std::strtoll(found->text.c_str(), &end, 10);
    if (errno != 0 || !end || *end != 0 || found->text.empty()) Fail(std::string("Runtime property ") + name + " is not an integer.");
    return parsed;
}
std::string Trim(std::string text)
{
    size_t start = text.find_first_not_of(" \t\r\n"), end = text.find_last_not_of(" \t\r\n");
    return start == std::string::npos ? std::string() : text.substr(start, end - start + 1);
}
template<class T> T ParseInteger(const std::string& source)
{
    std::string text = Trim(source);
    if (!text.empty() && text[0] == '+') text.erase(0, 1);
    char* end = nullptr; errno = 0;
    if constexpr (std::is_signed_v<T>)
    {
        long long parsed = std::strtoll(text.c_str(), &end, 10);
        if (text.empty() || errno != 0 || *end != 0 || parsed < std::numeric_limits<T>::min() || parsed > std::numeric_limits<T>::max()) Fail("The runtime argument is not a valid integer in its declared range.");
        return static_cast<T>(parsed);
    }
    else
    {
        if (!text.empty() && text[0] == '-') Fail("The runtime argument must not be negative.");
        unsigned long long parsed = std::strtoull(text.c_str(), &end, 10);
        if (text.empty() || errno != 0 || *end != 0 || parsed > std::numeric_limits<T>::max()) Fail("The runtime argument is outside its numeric range.");
        return static_cast<T>(parsed);
    }
}
double ParseFloating(const std::string& source, bool single)
{
    std::string text = Trim(source);
    char* end = nullptr; errno = 0;
    double parsed = std::strtod(text.c_str(), &end);
    if (text.empty() || *end != 0 || !std::isfinite(parsed) || single && std::isinf(static_cast<float>(parsed))) Fail("Use a finite numeric argument.");
    return parsed;
}
void Store(Slot& slot, int kind, const std::string& text)
{
    switch (kind)
    {
    case TBool:
    {
        std::string flag = Lower(Trim(text));
        if (flag != "true" && flag != "false") Fail("The runtime argument is not a Boolean value.");
        slot.bytes[0] = flag == "true"; return;
    }
    case TI1: { auto v = ParseInteger<int8_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TU1: { auto v = ParseInteger<uint8_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TI2: { auto v = ParseInteger<int16_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TU2: { auto v = ParseInteger<uint16_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TI4: { auto v = ParseInteger<int32_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TU4: { auto v = ParseInteger<uint32_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TI8: { auto v = ParseInteger<int64_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TU8: { auto v = ParseInteger<uint64_t>(text); memcpy(slot.bytes, &v, sizeof v); return; }
    case TR4: { float v = static_cast<float>(ParseFloating(text, true)); memcpy(slot.bytes, &v, sizeof v); return; }
    case TR8: { double v = ParseFloating(text, false); memcpy(slot.bytes, &v, sizeof v); return; }
    default: Fail("Unsupported scalar runtime argument.");
    }
}
size_t ScalarSize(int kind)
{
    switch (kind)
    {
    case TBool: case TI1: case TU1: return 1; case TI2: case TU2: return 2;
    case TI4: case TU4: case TR4: return 4; case TI8: case TU8: case TR8: return 8;
    default: return 0;
    }
}
void ValidateValue(const json::Value& value)
{
    if (value.kind != json::Kind::Object) Fail("Invalid runtime argument or result value.");
    std::string text = TextProperty(value, "text"), handle = TextProperty(value, "handle"), typeName = TextProperty(value, "typeName");
    auto components = Property(value, "components");
    size_t componentCount = components && components->kind == json::Kind::Object ? components->members.size() : 0;
    bool isNull = BoolProperty(value, "isNull");
    if (typeName.size() > 4096 || text.size() > 4096 * 3 || handle.size() > 96 || componentCount > 4 ||
        (isNull ? !text.empty() || !handle.empty() || componentCount != 0 : !handle.empty() && (!text.empty() || componentCount != 0)))
        Fail("Invalid runtime argument or result value.");
}
Decoded Decode(const std::string& lease, const json::Value& value, const Il2CppType* type)
{
    ValidateValue(value);
    Decoded decoded;
    std::string typeName = TypeName(type);
    int kind = il2cpp.type_get_type(type);
    decoded.reference = IsReference(type);
    if (BoolProperty(value, "isNull"))
    {
        if (!decoded.reference) Fail("A value type cannot be null.");
        return decoded;
    }
    std::string handle = TextProperty(value, "handle");
    if (!handle.empty())
    {
        Il2CppObject* target = GetHandle(lease, handle);
        if (!decoded.reference || !IsInstance(target, il2cpp.class_from_type(type))) Fail("The object argument has a different runtime type.");
        decoded.object = target; return decoded;
    }
    std::string declared = TextProperty(value, "typeName");
    if (!declared.empty() && declared != typeName) Fail("The runtime argument type differs from the exact signature.");
    std::string text = TextProperty(value, "text");
    if (kind == TString)
    {
        std::wstring wide = Wide(text);
        if (wide.size() > 4096) Fail("The string exceeds the 4096-character runtime value limit.");
        decoded.object = reinterpret_cast<Il2CppObject*>(il2cpp.string_new_utf16(wide.c_str(), static_cast<int32_t>(wide.size())));
        return decoded;
    }
    if (size_t size = ScalarSize(kind)) { Store(decoded.slot, kind, text); decoded.size = size; return decoded; }
    if (kind == TValueType)
    {
        Il2CppClass* klass = il2cpp.class_from_type(type);
        if (il2cpp.class_is_enum(klass))
        {
            int underlying = il2cpp.type_get_type(il2cpp.class_enum_basetype(klass));
            Store(decoded.slot, underlying, text); decoded.size = ScalarSize(underlying); return decoded;
        }
        size_t count = 0; const char* names = VectorFields(typeName, count);
        auto components = Property(value, "components");
        if (names)
        {
            if (!components || components->kind != json::Kind::Object || components->members.size() != count) Fail("The value struct requires its exact components.");
            uint32_t alignment = 0;
            decoded.size = static_cast<size_t>(il2cpp.class_value_size(klass, &alignment));
            if (decoded.size == 0 || decoded.size > sizeof(decoded.slot.bytes)) Fail("The value struct layout changed.");
            for (size_t i = 0; i < count; ++i)
            {
                auto part = components->Find(std::string(1, names[i]));
                if (!part || part->kind != json::Kind::String) Fail("The value struct requires its exact components.");
                float number = static_cast<float>(ParseFloating(part->text, true));
                memcpy(decoded.slot.bytes + ComponentOffset(klass, names[i]), &number, sizeof number);
            }
            return decoded;
        }
        const auto& flat = FlatFields(klass);
        if (!flat.empty())
        {
            if (!components || components->kind != json::Kind::Object || components->members.size() != flat.size()) Fail("The value struct requires its exact components.");
            uint32_t alignment = 0;
            decoded.size = static_cast<size_t>(il2cpp.class_value_size(klass, &alignment));
            if (decoded.size == 0 || decoded.size > sizeof(decoded.slot.bytes)) Fail("The value struct layout changed.");
            for (const auto& field : flat)
            {
                const json::Value* part = nullptr;
                for (const auto& member : components->members) if (member.first == field.name) part = &member.second;
                if (!part || part->kind != json::Kind::String) Fail("The value struct requires its exact components.");
                Slot scalar; Store(scalar, field.kind, part->text);
                size_t size = ScalarSize(field.kind);
                if (field.offset + size > decoded.size) Fail("The value struct layout changed.");
                memcpy(decoded.slot.bytes + field.offset, scalar.bytes, size);
            }
            return decoded;
        }
    }
    Fail("Pass an existing generated object reference for this parameter; constructing arbitrary game objects is unsupported.");
}

// ---------- Field and collection access ----------
void* FieldAddress(const ResolvedField& field, Il2CppObject* target)
{
    if (field.isStatic)
    {
        il2cpp.runtime_class_init(field.owner);
        auto data = static_cast<unsigned char*>(il2cpp.class_get_static_field_data(field.owner));
        if (!data) Fail("The field's static storage is unavailable.");
        return data + field.offset;
    }
    if (!target) Fail("The target is null, expired, or has a different runtime type.");
    return reinterpret_cast<unsigned char*>(target) + field.offset;
}
void WriteValue(Il2CppObject* owner, void* destination, const Decoded& value, const Il2CppType* type)
{
    if (value.reference) il2cpp.gc_wbarrier_set_field(owner, static_cast<void**>(destination), value.object);
    else
    {
        size_t size = value.size;
        if (size == 0) Fail("The value has no supported storage size.");
        if (il2cpp.type_get_type(type) == TValueType && !il2cpp.class_is_enum(il2cpp.class_from_type(type)))
        { uint32_t alignment = 0; if (static_cast<size_t>(il2cpp.class_value_size(il2cpp.class_from_type(type), &alignment)) != size) Fail("The value struct layout changed."); }
        memcpy(destination, value.slot.bytes, size);
    }
}
struct Collection { Il2CppObject* owner; Il2CppArray* array; uint32_t count; const Il2CppType* element; size_t elementSize; Il2CppObject* list; FieldInfo* version; };
FieldInfo* FindInstanceField(Il2CppClass* klass, const char* name)
{
    void* iterator = nullptr;
    while (FieldInfo* field = il2cpp.class_get_fields(klass, &iterator))
        if ((il2cpp.field_get_flags(field) & FieldStatic) == 0 && strcmp(il2cpp.field_get_name(field), name) == 0) return field;
    return nullptr;
}
Collection OpenCollection(Il2CppObject* value)
{
    if (!value) Fail("The collection is null or unavailable.");
    Il2CppClass* klass = il2cpp.object_get_class(value);
    int rank = il2cpp.class_get_rank(klass);
    Collection collection{ value, nullptr, 0, nullptr, 0, nullptr, nullptr };
    if (rank > 1) Fail("Only one-dimensional arrays are supported.");
    if (rank != 1)
    {
        const char* space = il2cpp.class_get_namespace(klass); const char* name = il2cpp.class_get_name(klass);
        if (!space || !name || strcmp(space, "System.Collections.Generic") != 0 || strcmp(name, "List`1") != 0)
            Fail("Only one-dimensional arrays and List<T> collections are supported.");
        FieldInfo* items = FindInstanceField(klass, "_items"); FieldInfo* size = FindInstanceField(klass, "_size");
        if (!items || !size) Fail("The projected collection has no supported size accessor.");
        collection.list = value; collection.version = FindInstanceField(klass, "_version");
        int32_t count = *reinterpret_cast<int32_t*>(reinterpret_cast<unsigned char*>(value) + il2cpp.field_get_offset(size));
        collection.array = *reinterpret_cast<Il2CppArray**>(reinterpret_cast<unsigned char*>(value) + il2cpp.field_get_offset(items));
        if (!collection.array || count < 0 || static_cast<uint32_t>(count) > il2cpp.array_length(collection.array)) Fail("The list storage is unavailable.");
        collection.count = static_cast<uint32_t>(count);
        klass = il2cpp.object_get_class(reinterpret_cast<Il2CppObject*>(collection.array));
    }
    else { collection.array = reinterpret_cast<Il2CppArray*>(value); collection.count = il2cpp.array_length(collection.array); }
    collection.element = il2cpp.class_get_type(il2cpp.class_get_element_class(klass));
    collection.elementSize = static_cast<size_t>(il2cpp.array_element_size(klass));
    return collection;
}
void* Element(const Collection& collection, uint32_t index)
{
    if (index >= collection.count) Fail("The collection slot is unavailable.");
    return reinterpret_cast<unsigned char*>(collection.array) + il2cpp.array_object_header_size() + static_cast<size_t>(index) * collection.elementSize;
}
Il2CppObject* ElementObject(const Collection& collection, uint32_t index)
{
    if (!IsReference(collection.element)) Fail("Target paths may only traverse object references.");
    return *static_cast<Il2CppObject**>(Element(collection, index));
}

// ---------- Requests ----------
struct PathStep { std::string memberId, indexMemberId, keyMemberId; bool hasIndex = false; int index = 0; const json::Value* keyValue = nullptr; };
struct Request
{
    std::string bindingId, memberId, hookMemberId, targetHandle;
    int operation = 0; bool hasTarget = false; int offset = 0, count = MaximumPage;
    std::vector<PathStep> path;
    std::vector<const json::Value*> arguments;
};
struct Result
{
    bool success = false; std::string message;
    std::optional<OutValue> value; std::vector<OutValue> items;
    int total = 0; bool hasMore = false;
};
Request ReadRequest(const json::Value& source)
{
    if (source.kind != json::Kind::Object) Fail("Invalid helper runtime request.");
    Request request;
    request.bindingId = TextProperty(source, "bindingId");
    request.memberId = TextProperty(source, "memberId");
    request.hookMemberId = TextProperty(source, "hookMemberId");
    auto operation = Property(source, "operation");
    request.operation = -1;
    if (operation && operation->kind == json::Kind::String) { for (int i = 0; i < OperationCount; ++i) if (operation->text == OperationNames[i]) request.operation = i; }
    else if (operation && operation->kind == json::Kind::Number) request.operation = static_cast<int>(IntegerProperty(source, "operation", -1));
    request.offset = static_cast<int>(IntegerProperty(source, "offset", 0));
    request.count = static_cast<int>(IntegerProperty(source, "count", MaximumPage));
    if (!IsHash(request.bindingId) || request.operation < 0 || request.operation >= OperationCount || request.offset < 0 || request.offset > 1000000 || request.count < 1 || request.count > MaximumPage)
        Fail("Invalid helper runtime request.");
    bool needsMember = request.operation == ReadField || request.operation == WriteField || request.operation == InvokeMethod || request.operation == SetAfterMethod || request.operation == ClearAfterMethod;
    if (needsMember && !IsHash(request.memberId)) Fail("Choose an exact catalog member.");
    if (auto arguments = Property(source, "arguments"); arguments && arguments->kind == json::Kind::Array)
    {
        if (arguments->items.size() > MaximumArguments) Fail("Invalid helper runtime request.");
        for (auto& argument : arguments->items) { ValidateValue(argument); request.arguments.push_back(&argument); }
    }
    if (auto target = Property(source, "target"); target && target->kind == json::Kind::Object)
    {
        request.hasTarget = true;
        request.targetHandle = TextProperty(*target, "handle");
        if (request.targetHandle.size() > 96) Fail("Use a runtime handle and a bounded field path.");
        if (auto path = Property(*target, "path"); path && path->kind == json::Kind::Array)
        {
            if (path->items.size() > MaximumPath) Fail("Use a runtime handle and a bounded field path.");
            for (auto& item : path->items)
            {
                if (item.kind != json::Kind::Object) Fail("Choose exactly one field, slot, dynamic index, or key selector per path step.");
                PathStep step;
                step.memberId = TextProperty(item, "memberId"); step.indexMemberId = TextProperty(item, "indexMemberId"); step.keyMemberId = TextProperty(item, "keyMemberId");
                auto index = Property(item, "index");
                if (index && index->kind != json::Kind::Null) { step.hasIndex = true; step.index = static_cast<int>(IntegerProperty(item, "index")); }
                auto key = Property(item, "keyValue");
                if (key && key->kind != json::Kind::Null) { ValidateValue(*key); step.keyValue = key; }
                int selectors = (step.memberId.empty() ? 0 : 1) + (step.hasIndex ? 1 : 0) + (step.indexMemberId.empty() ? 0 : 1) + (step.keyMemberId.empty() ? 0 : 1);
                if (selectors != 1 || step.index < 0 || !step.memberId.empty() && !IsHash(step.memberId) || !step.indexMemberId.empty() && !IsHash(step.indexMemberId) ||
                    !step.keyMemberId.empty() && (!IsHash(step.keyMemberId) || !step.keyValue) || step.keyMemberId.empty() && step.keyValue)
                    Fail("Choose exactly one field, slot, dynamic index, or key selector per path step.");
                request.path.push_back(step);
            }
        }
    }
    return request;
}

using CheckFunction = void (*)(void*);
struct Checker { CheckFunction function; void* state; void operator()() const { function(state); } };

int32_t ReadInt32Field(const ResolvedField& field, Il2CppObject* target) { return *static_cast<int32_t*>(FieldAddress(field, target)); }
bool KeyMatches(const ResolvedField& keyField, Il2CppObject* item, const Decoded& wanted)
{
    void* address = FieldAddress(keyField, item);
    if (il2cpp.type_get_type(keyField.type) == TString)
    {
        auto actual = *static_cast<Il2CppString**>(address); auto expected = reinterpret_cast<Il2CppString*>(wanted.object);
        if (!actual || !expected) return actual == expected;
        int32_t length = il2cpp.string_length(actual);
        return length == il2cpp.string_length(expected) && memcmp(il2cpp.string_chars(actual), il2cpp.string_chars(expected), static_cast<size_t>(length) * sizeof(wchar_t)) == 0;
    }
    return memcmp(address, wanted.slot.bytes, wanted.size) == 0;
}
Il2CppObject* ResolveTarget(const Request& request, const std::string& lease, const Checker& check)
{
    if (!request.hasTarget) return nullptr;
    Il2CppObject* current = request.targetHandle.empty() ? nullptr : GetHandle(lease, request.targetHandle);
    bool first = true;
    for (auto& step : request.path)
    {
        check();
        if (!step.indexMemberId.empty())
        {
            const Member& member = RequireMember(request.bindingId, step.indexMemberId);
            if (!member.isStatic || !member.field || member.valueType != "System.Int32") Fail("The current collection index must be a declared static Int32 field.");
            int32_t slot = ReadInt32Field(ResolveField(member), nullptr);
            Collection collection = OpenCollection(current);
            if (slot < 0 || static_cast<uint32_t>(slot) >= collection.count) Fail("The current player slot is unavailable.");
            current = ElementObject(collection, static_cast<uint32_t>(slot));
        }
        else if (!step.keyMemberId.empty())
        {
            if (!current) Fail("The collection is null.");
            Collection collection = OpenCollection(current);
            if (collection.count > 1024) Fail("Key selection is limited to collections of at most 1024 elements.");
            const Member& member = RequireMember(request.bindingId, step.keyMemberId);
            if (member.isStatic || !member.field) Fail("A key must be an instance field.");
            const ResolvedField& keyField = ResolveField(member);
            int keyKind = il2cpp.type_get_type(keyField.type);
            bool enumKey = keyKind == TValueType && il2cpp.class_is_enum(il2cpp.class_from_type(keyField.type));
            if (keyKind != TString && !enumKey && (keyKind < TI1 || keyKind > TU8)) Fail("Use an integer, enum or string key field.");
            Decoded wanted = Decode(lease, *step.keyValue, keyField.type);
            Il2CppObject* selected = nullptr; int matches = 0;
            for (uint32_t i = 0; i < collection.count; ++i)
            {
                check();
                Il2CppObject* item = ElementObject(collection, i);
                if (item && IsInstance(item, keyField.owner) && KeyMatches(keyField, item, wanted)) { selected = item; ++matches; }
            }
            if (matches != 1) Fail("Collection key is missing or ambiguous; exactly one match is required.");
            current = selected;
        }
        else if (step.hasIndex)
        {
            if (!current) Fail("The collection slot is unavailable.");
            Collection collection = OpenCollection(current);
            current = ElementObject(collection, static_cast<uint32_t>(step.index));
        }
        else
        {
            const Member& member = RequireMember(request.bindingId, step.memberId);
            if (!member.field) Fail("Automatic target paths may only read fields; methods require an explicit invocation.");
            const ResolvedField& field = ResolveField(member);
            if (!field.isStatic && !IsInstance(current, field.owner)) Fail("A target path contains a null or incompatible object.");
            if (field.isStatic && (current || !first)) Fail("Only the first path step may be static.");
            if (!IsReference(field.type)) Fail("Target paths may only traverse object references.");
            current = *static_cast<Il2CppObject**>(FieldAddress(field, current));
        }
        first = false;
    }
    return current;
}

std::string FormatException(Il2CppException* exception)
{
    char buffer[4096]{};
    il2cpp.format_exception(exception, buffer, sizeof(buffer) - 1);
    return buffer[0] ? buffer : "The game raised an exception.";
}
int FaultFilter(unsigned int code, DWORD* fault) { if (code == EXCEPTION_ACCESS_VIOLATION) { *fault = code; return EXCEPTION_EXECUTE_HANDLER; } return EXCEPTION_CONTINUE_SEARCH; }
Il2CppObject* GuardedInvoke(const MethodInfo* method, void* target, void** arguments, Il2CppException** exception, DWORD* fault)
{
    __try { return il2cpp.runtime_invoke(method, target, arguments, exception); }
    __except (FaultFilter(GetExceptionCode(), fault)) { return nullptr; }
}
bool HasBody(const MethodInfo* method)
{
    __try { return method && *reinterpret_cast<void* const*>(method) != nullptr; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

Result Success(std::string message) { Result result; result.success = true; result.message = std::move(message); return result; }
Result Execute(const std::string& lease, const Request& request, const Checker& check)
{
    check();
    if (!HasBinding(request.bindingId)) Fail("This runtime has no matching helper binding. Run the control again so Trainer Studio can load this helper's catalog.");
    ExpireHandles();
    switch (request.operation)
    {
    case ValidateBindings:
    {
        if (!request.memberId.empty() || !request.hookMemberId.empty() || request.hasTarget || !request.arguments.empty())
            Fail("Binding validation only accepts a catalog identity.");
        // Copy IDs while holding the catalog lock; metadata resolution can then safely call RequireMember.
        std::vector<std::string> ids;
        {
            std::lock_guard<std::mutex> lock(catalogGate);
            for (auto& catalog : catalogs) if (EqualsIgnoreCase(catalog->bindingId, request.bindingId))
            { ids.reserve(catalog->lines.size()); for (const auto& line : catalog->lines) ids.emplace_back(line.first); break; }
        }
        for (const auto& id : ids)
        {
            check();
            const Member& member = RequireMember(request.bindingId, id);
            if (member.module == "TrainerStudio.Runtime") continue;
            if (member.field)
            {
                if (ResolveField(member).readOnly != member.readOnly) Fail("The field's readonly contract changed: " + member.declaringType + "." + member.name);
            }
            else ResolveMethod(member);
        }
        return Success("All required binding signatures were verified without running game code.");
    }
    case ReleaseHandles: ReleaseLease(lease); return Success("Released this script's object handles.");
    case RefreshAfterMethods: case ClearAfterMethods: return Success("No persistent rules are active in the attached IL2CPP runtime.");
    case ClearAfterMethod: return Success("No persistent rule was active.");
    case SetAfterMethod: Fail("After-method rules are not available in the attached IL2CPP runtime. Run the field write from a control instead.");
    case Describe: return Success("Runtime ready; game-thread dispatcher and exact binding are active.");
    default: break;
    }
    Il2CppObject* target = ResolveTarget(request, lease, check);
    if (request.operation == ResolveObject)
    {
        Result result = Success("Target resolved.");
        OutValue value;
        if (!target) { value.typeName = "System.Object"; value.isNull = true; }
        else value = Encode(lease, &target, il2cpp.class_get_type(il2cpp.object_get_class(target)));
        result.value = value; return result;
    }
    if (request.operation == BrowseCollection)
    {
        Collection collection = OpenCollection(target);
        Result result = Success("Collection page read.");
        result.total = static_cast<int>(collection.count);
        for (uint32_t i = static_cast<uint32_t>(request.offset); i < collection.count && result.items.size() < static_cast<size_t>(request.count); ++i)
        { check(); result.items.push_back(Encode(lease, Element(collection, i), collection.element)); }
        result.hasMore = static_cast<size_t>(request.offset) + result.items.size() < collection.count;
        return result;
    }
    if (request.operation == WriteCollectionItem)
    {
        Collection collection = OpenCollection(target);
        if (request.arguments.size() != 1) Fail("Writing a collection item requires exactly one value.");
        if (static_cast<uint32_t>(request.offset) >= collection.count) Fail("The collection slot is unavailable.");
        Decoded value = Decode(lease, *request.arguments[0], collection.element);
        if (value.reference && value.object && !IsInstance(value.object, il2cpp.class_from_type(collection.element))) Fail("The collection item has a different runtime type.");
        check();
        void* slot = Element(collection, static_cast<uint32_t>(request.offset));
        WriteValue(reinterpret_cast<Il2CppObject*>(collection.array), slot, value, collection.element);
        if (collection.list && collection.version) ++*reinterpret_cast<int32_t*>(reinterpret_cast<unsigned char*>(collection.list) + il2cpp.field_get_offset(collection.version));
        Result result = Success("Collection item written and read back.");
        result.value = Encode(lease, slot, collection.element); return result;
    }
    const Member& member = RequireMember(request.bindingId, request.memberId);
    Il2CppClass* owner = FindClass(member);
    if (!member.isStatic && (!target || !IsInstance(target, owner))) Fail("The target is null, expired, or has a different runtime type.");
    if (member.isStatic && target) Fail("A static member does not accept an object target.");
    check();
    if (request.operation == ReadField || request.operation == WriteField)
    {
        if (!member.field) Fail("This binding is not a field.");
        const ResolvedField& field = ResolveField(member);
        if (request.operation == ReadField)
        {
            if (!request.arguments.empty()) Fail("Reading a field takes no arguments.");
            Result result = Success("Field read.");
            result.value = Encode(lease, FieldAddress(field, target), field.type); return result;
        }
        if (member.readOnly || field.readOnly) Fail("The field is readonly.");
        if (request.arguments.size() != 1) Fail("Writing a field needs exactly one value.");
        Decoded value = Decode(lease, *request.arguments[0], field.type);
        check();
        void* address = FieldAddress(field, target);
        WriteValue(field.isStatic ? nullptr : target, address, value, field.type);
        Result result = Success("Field written and read back.");
        result.value = Encode(lease, address, field.type); return result;
    }
    if (request.operation != InvokeMethod || member.field) Fail("This binding is not an invocable method.");
    const ResolvedMethod& method = ResolveMethod(member);
    if (request.arguments.size() != method.parameters.size()) Fail("Method argument count does not match the exact signature.");
    // Values stay on this (GC-scanned) main-thread stack until the call returns.
    Decoded decoded[MaximumArguments];
    void* arguments[MaximumArguments + 1]{};
    for (size_t i = 0; i < method.parameters.size(); ++i)
    {
        decoded[i] = Decode(lease, *request.arguments[i], method.parameters[i]);
        arguments[i] = decoded[i].reference ? static_cast<void*>(decoded[i].object) : static_cast<void*>(decoded[i].slot.bytes);
    }
    const MethodInfo* call = method.method;
    if (!method.isStatic && method.isVirtual) call = il2cpp.object_get_virtual_method(target, call);
    if (!HasBody(call)) Fail("This method has no compiled body in the game (it may be abstract or stripped).");
    check();
    Il2CppException* exception = nullptr; DWORD fault = 0;
    Il2CppObject* returned = GuardedInvoke(call, method.isStatic ? nullptr : target, arguments, &exception, &fault);
    if (fault) Fail("The game method faulted (access violation). It may have partially changed the game; no retry or rollback was made.");
    if (exception) Fail(FormatException(exception) + " The method may have partially changed the game; no retry or rollback was made.");
    Result result = Success("Method completed.");
    if (il2cpp.type_get_type(method.result) == TVoid) { OutValue none; none.typeName = "System.Void"; none.isNull = true; result.value = none; return result; }
    if (IsReference(method.result)) result.value = Encode(lease, &returned, method.result);
    else
    {
        if (!returned) Fail("The method returned no value.");
        result.value = Encode(lease, il2cpp.object_unbox(returned), method.result);
    }
    return result;
}

void AppendValue(std::string& output, const OutValue& value)
{
    output += "{\"typeName\":"; json::AppendString(output, value.typeName);
    output += ",\"text\":"; json::AppendString(output, value.text);
    output += ",\"handle\":"; json::AppendString(output, value.handle);
    output += ",\"isNull\":"; output += value.isNull ? "true" : "false";
    output += ",\"components\":{";
    for (size_t i = 0; i < value.components.size(); ++i)
    {
        if (i) output += ",";
        json::AppendString(output, value.components[i].first); output += ":"; json::AppendString(output, value.components[i].second);
    }
    output += "}}";
}
std::string ResultJson(const Result& result)
{
    std::string output = "{\"success\":"; output += result.success ? "true" : "false";
    std::string message = result.message.size() <= 16000 ? result.message : result.message.substr(0, 16000);
    output += ",\"message\":"; json::AppendString(output, message);
    output += ",\"value\":"; if (result.value) AppendValue(output, *result.value); else output += "null";
    output += ",\"items\":[";
    for (size_t i = 0; i < result.items.size(); ++i) { if (i) output += ","; AppendValue(output, result.items[i]); }
    output += "],\"total\":" + std::to_string(result.total) + ",\"hasMore\":" + (result.hasMore ? "true" : "false");
    output += ",\"runtimeSession\":"; json::AppendString(output, result.success ? session : "");
    output += "}";
    return output;
}
std::string FailureJson(const std::string& message) { Result result; result.message = message; return ResultJson(result); }

// ---------- Main-thread dispatch ----------
struct Work
{
    std::string lease, requestId;
    json::Value document;
    long long deadline = 0;
    std::atomic<bool> cancelled{ false };
    HANDLE done = nullptr;
    std::string result;
    ~Work() { if (done) CloseHandle(done); }
};
std::mutex queueGate;
std::deque<std::shared_ptr<Work>> pending;
std::deque<std::string> abandoned;
DWORD mainThread = 0;
std::atomic<HWND> gameWindow{ nullptr };
UINT wakeMessage = 0;
HHOOK hook = nullptr;
bool pumping = false;
ULONGLONG nextCleanup = 0;
HANDLE firstPump = nullptr;
std::atomic<bool> verified{ false };
std::string verificationError;

void CheckWork(void* state)
{
    auto work = static_cast<Work*>(state);
    if (work->cancelled.load() || NowTicks() >= work->deadline) Fail("The runtime request expired or its client disconnected before execution.");
}
void Run(const std::shared_ptr<Work>& work)
{
    std::string output;
    try
    {
        auto request = ReadRequest(*work->document.Find("request"));
        output = ResultJson(Execute(work->lease, request, Checker{ CheckWork, work.get() }));
    }
    catch (const std::exception& error) { output = FailureJson(error.what()); }
    catch (...) { output = FailureJson("The game raised a native exception while handling this request. It may have partially changed the game; no retry or rollback was made."); }
    // A method may finish after its connection or deadline was lost. Release its
    // handles before publishing: the pipe thread has already given up on it.
    if (work->cancelled.load() || NowTicks() >= work->deadline)
    {
        try { ReleaseLease(work->lease); } catch (...) {}
    }
    work->result = std::move(output);
    SetEvent(work->done);
}
void Pump()
{
    if (pumping || GetCurrentThreadId() != mainThread) return;
    pumping = true;
    if (firstPump && !verified.load())
    {
        if (!il2cpp.thread_current()) verificationError = "The window thread is not attached to the IL2CPP runtime.";
        else if (!il2cpp.domain_get()) verificationError = "The IL2CPP domain is unavailable.";
        verified = true;
        SetEvent(firstPump);
    }
    for (int processed = 0; processed < 32; ++processed)
    {
        std::shared_ptr<Work> work; std::string lease;
        {
            std::lock_guard<std::mutex> lock(queueGate);
            if (!abandoned.empty()) { lease = abandoned.front(); abandoned.pop_front(); }
            else if (!pending.empty()) { work = pending.front(); pending.pop_front(); }
        }
        if (!lease.empty()) { try { ReleaseLease(lease); } catch (...) {} continue; }
        if (!work) break;
        Run(work);
    }
    if (GetTickCount64() >= nextCleanup) { try { ExpireHandles(); } catch (...) {} nextCleanup = GetTickCount64() + 10000; }
    pumping = false;
}
bool HasPending() { std::lock_guard<std::mutex> lock(queueGate); return !pending.empty() || !abandoned.empty(); }
std::atomic<unsigned long long> hookCalls{ 0 }, hookRemovals{ 0 }, hookWakes{ 0 };
LRESULT CALLBACK MessageHook(int code, WPARAM removal, LPARAM parameter)
{
    ++hookCalls;
    // PeekMessage may pass PM_REMOVE combined with PM_NOYIELD or queue-status flags.
    if (code == HC_ACTION && (removal & PM_REMOVE) != 0)
    {
        ++hookRemovals;
        auto message = reinterpret_cast<MSG*>(parameter);
        // Unity filters PeekMessage by its window, so wakes are posted to that window.
        bool wake = message->message == wakeMessage;
        if (wake) { message->message = WM_NULL; ++hookWakes; }
        if (wake || HasPending() || firstPump && !verified.load() || GetTickCount64() >= nextCleanup) Pump();
    }
    return CallNextHookEx(nullptr, code, removal, parameter);
}
struct WindowSearch { DWORD process; DWORD thread; bool visible; HWND window; };
BOOL CALLBACK FindUnityWindow(HWND window, LPARAM parameter)
{
    auto search = reinterpret_cast<WindowSearch*>(parameter);
    DWORD process = 0, thread = GetWindowThreadProcessId(window, &process);
    if (process != search->process) return TRUE;
    wchar_t name[64]{};
    GetClassNameW(window, name, 64);
    if (wcscmp(name, L"UnityWndClass") != 0) return TRUE;
    bool visible = IsWindowVisible(window) != FALSE;
    if (!search->thread || visible && !search->visible) { search->thread = thread; search->visible = visible; search->window = window; }
    return TRUE;
}
// Second dispatch path: Unity dispatches its window's messages on the main thread,
// whichever PeekMessage flags its loop uses.
std::atomic<WNDPROC> originalProcedure{ nullptr };
std::atomic<HWND> subclassedWindow{ nullptr };
LRESULT CALLBACK WakeProcedure(HWND window, UINT message, WPARAM first, LPARAM second)
{
    if (message == wakeMessage) { ++hookWakes; Pump(); return 0; }
    return CallWindowProcW(originalProcedure.load(), window, message, first, second);
}
void Subclass(HWND window)
{
    if (!window || subclassedWindow.load() == window) return;
    SetLastError(0);
    auto previous = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(window, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(WakeProcedure)));
    if (!previous && GetLastError() != 0) { Log("Window subclassing failed: " + std::to_string(GetLastError())); return; }
    if (previous != WakeProcedure) originalProcedure = previous;
    subclassedWindow = window;
}
void Wake()
{
    HWND window = gameWindow.load();
    if (window && PostMessageW(window, wakeMessage, 0, 0)) return;
    // The window can be recreated (for example by a display-mode change).
    WindowSearch search{ GetCurrentProcessId(), 0, false, nullptr };
    EnumWindows(FindUnityWindow, reinterpret_cast<LPARAM>(&search));
    if (search.window && search.thread == mainThread) { gameWindow = search.window; Subclass(search.window); if (PostMessageW(search.window, wakeMessage, 0, 0)) return; }
    PostThreadMessageW(mainThread, wakeMessage, 0, 0);
}

// ---------- Pipe transport (worker thread, never touches IL2CPP) ----------
std::wstring pipeName;
int processId = 0;
long long processStarted = 0;
std::mutex completedGate;
std::unordered_map<std::string, std::pair<std::string, std::string>> completed;
std::deque<std::string> completedOrder;
bool IsGuid(const std::string& text)
{
    if (text.size() != 36) return false;
    for (size_t i = 0; i < text.size(); ++i)
    {
        bool dash = i == 8 || i == 13 || i == 18 || i == 23;
        if (dash ? text[i] != '-' : !std::isxdigit(static_cast<unsigned char>(text[i]))) return false;
    }
    return text != "00000000-0000-0000-0000-000000000000";
}
bool WaitIo(HANDLE pipe, OVERLAPPED& overlapped, DWORD timeout, DWORD& transferred)
{
    if (WaitForSingleObject(overlapped.hEvent, timeout) != WAIT_OBJECT_0) { CancelIoEx(pipe, &overlapped); GetOverlappedResult(pipe, &overlapped, &transferred, TRUE); return false; }
    return GetOverlappedResult(pipe, &overlapped, &transferred, FALSE) != FALSE;
}
bool ReadLine(HANDLE pipe, std::string& line, ULONGLONG deadline)
{
    char buffer[4096];
    while (true)
    {
        ULONGLONG now = GetTickCount64();
        if (now >= deadline) return false;
        OVERLAPPED overlapped{}; overlapped.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        DWORD read = 0;
        BOOL ok = ReadFile(pipe, buffer, sizeof(buffer), &read, &overlapped);
        if (!ok && GetLastError() != ERROR_IO_PENDING) { CloseHandle(overlapped.hEvent); return false; }
        bool completedRead = WaitIo(pipe, overlapped, static_cast<DWORD>(deadline - now), read);
        CloseHandle(overlapped.hEvent);
        if (!completedRead || read == 0) return false;
        std::string_view chunk(buffer, read);
        size_t newline = chunk.find('\n');
        size_t length = newline == std::string_view::npos ? chunk.size() : newline;
        if (line.size() + length > 64 * 1024) return false;
        line.append(chunk.data(), length);
        if (newline != std::string_view::npos) return newline == chunk.size() - 1;
    }
}
bool WriteAll(HANDLE pipe, const std::string& text)
{
    OVERLAPPED overlapped{}; overlapped.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DWORD written = 0;
    BOOL ok = WriteFile(pipe, text.data(), static_cast<DWORD>(text.size()), &written, &overlapped);
    bool success = (ok || GetLastError() == ERROR_IO_PENDING) && WaitIo(pipe, overlapped, 5000, written) && written == text.size();
    CloseHandle(overlapped.hEvent);
    return success;
}
std::string Response(const json::Value& wire, const std::string& result)
{
    std::string output = "{\"protocol\":1,\"requestId\":";
    json::AppendString(output, TextProperty(wire, "requestId"));
    output += ",\"leaseId\":"; json::AppendString(output, TextProperty(wire, "leaseId"));
    output += ",\"processId\":" + std::to_string(processId) + ",\"processStartTimeUtcTicks\":" + std::to_string(processStarted) + ",\"result\":" + result + "}";
    return output;
}
void Serve(HANDLE pipe)
{
    std::string line;
    if (!ReadLine(pipe, line, GetTickCount64() + 18000)) return;
    json::Value wire;
    try { wire = json::Parse(line); }
    catch (const std::exception&) { return; }
    std::string requestId, lease;
    try
    {
        requestId = Lower(TextProperty(wire, "requestId")); lease = Lower(TextProperty(wire, "leaseId"));
        long long now = NowTicks(), deadline = IntegerProperty(wire, "deadlineUtcTicks");
        auto request = wire.Find("request");
        if (IntegerProperty(wire, "protocol") != 1 || !IsGuid(requestId) || !IsGuid(lease) || IntegerProperty(wire, "processId") != processId ||
            IntegerProperty(wire, "processStartTimeUtcTicks") != processStarted || deadline <= now || deadline - now > 150000000LL || !request)
            Fail("The runtime request version, process identity, lease, or deadline is invalid.");
        ReadRequest(*request);
    }
    catch (const std::exception& error) { WriteAll(pipe, Response(wire, FailureJson(error.what())) + "\n"); return; }
    {
        std::lock_guard<std::mutex> lock(completedGate);
        auto previous = completed.find(requestId);
        if (previous != completed.end())
        {
            std::string response = previous->second.first == line ? previous->second.second : Response(wire, FailureJson("A runtime request identity was reused with different contents."));
            WriteAll(pipe, response + "\n"); return;
        }
    }
    auto work = std::make_shared<Work>();
    work->lease = lease; work->requestId = requestId; work->deadline = IntegerProperty(wire, "deadlineUtcTicks");
    work->done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    work->document = wire;
    {
        std::lock_guard<std::mutex> lock(queueGate);
        if (pending.size() >= 32) { WriteAll(pipe, Response(wire, FailureJson("The game-thread runtime queue is full.")) + "\n"); return; }
        pending.push_back(work);
    }
    Wake();
    // Observe a client disconnect while the game thread works.
    char probe = 0; DWORD transferred = 0;
    OVERLAPPED overlapped{}; overlapped.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    BOOL immediate = ReadFile(pipe, &probe, 1, &transferred, &overlapped);
    bool disconnected = immediate || GetLastError() != ERROR_IO_PENDING;
    bool finished = false;
    if (!disconnected)
    {
        HANDLE waits[] = { work->done, overlapped.hEvent };
        long long remaining = (work->deadline - NowTicks()) / 10000;
        DWORD outcome = WaitForMultipleObjects(2, waits, FALSE, remaining <= 0 ? 0 : static_cast<DWORD>(std::min<long long>(remaining, 20000)));
        finished = outcome == WAIT_OBJECT_0;
        disconnected = outcome == WAIT_OBJECT_0 + 1;
        CancelIoEx(pipe, &overlapped);
        GetOverlappedResult(pipe, &overlapped, &transferred, TRUE);
    }
    CloseHandle(overlapped.hEvent);
    if (!finished)
    {
        work->cancelled = true;
        size_t queued = 0; { std::lock_guard<std::mutex> lock(queueGate); queued = pending.size(); }
        Log(std::string(disconnected ? "Client disconnected" : "Deadline elapsed") + " before the game thread finished request " + requestId + "; queued " + std::to_string(queued) +
            "; hook calls " + std::to_string(hookCalls.load()) + ", removals " + std::to_string(hookRemovals.load()) + ", wakes " + std::to_string(hookWakes.load()) + ".");
    }
    std::string response = finished ? Response(wire, work->result)
        : Response(wire, FailureJson("The runtime deadline elapsed. An operation that had already started may have completed; do not retry automatically."));
    {
        std::lock_guard<std::mutex> lock(completedGate);
        completed[requestId] = { line, response }; completedOrder.push_back(requestId);
        while (completedOrder.size() > 256) { completed.erase(completedOrder.front()); completedOrder.pop_front(); }
    }
    bool written = !disconnected && WriteAll(pipe, response + "\n");
    if (!finished || !written) { std::lock_guard<std::mutex> lock(queueGate); abandoned.push_back(lease); }
}
DWORD WINAPI PipeLoop(void*)
{
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    {
        HANDLE token = nullptr; std::vector<unsigned char> user; DWORD length = 0; LPWSTR sid = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) { Log("Pipe security: token unavailable."); return 1; }
        GetTokenInformation(token, TokenUser, nullptr, 0, &length);
        user.resize(length);
        bool ok = length > 0 && GetTokenInformation(token, TokenUser, user.data(), length, &length) && ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(user.data())->User.Sid, &sid);
        CloseHandle(token);
        if (!ok) { Log("Pipe security: user SID unavailable."); return 1; }
        std::wstring sddl = L"D:P(A;;GA;;;" + std::wstring(sid) + L")";
        LocalFree(sid);
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &descriptor, nullptr)) { Log("Pipe security descriptor failed."); return 1; }
    }
    SECURITY_ATTRIBUTES attributes{ sizeof(attributes), descriptor, FALSE };
    while (true)
    {
        HANDLE pipe = CreateNamedPipeW(pipeName.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, &attributes);
        if (pipe == INVALID_HANDLE_VALUE) { Log("CreateNamedPipe failed: " + std::to_string(GetLastError())); Sleep(500); continue; }
        OVERLAPPED overlapped{}; overlapped.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        BOOL connected = ConnectNamedPipe(pipe, &overlapped);
        DWORD error = connected ? ERROR_SUCCESS : GetLastError(), transferred = 0;
        if (error == ERROR_IO_PENDING) connected = WaitForSingleObject(overlapped.hEvent, INFINITE) == WAIT_OBJECT_0 && GetOverlappedResult(pipe, &overlapped, &transferred, FALSE);
        else connected = connected || error == ERROR_PIPE_CONNECTED;
        CloseHandle(overlapped.hEvent);
        if (connected)
        {
            try { Serve(pipe); }
            catch (const std::exception& failure) { Log(std::string("Transport failure: ") + failure.what()); }
            catch (...) { Log("Transport failure."); }
        }
        // Each connection owns a fresh instance. Closing it preserves a buffered reply for
        // the client and releases the server name even if that client stops reading.
        CloseHandle(pipe);
    }
}

// ---------- Startup ----------
std::mutex startGate;
bool started = false;

std::unordered_map<std::string, std::wstring> ReadConfig(const wchar_t* path)
{
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) Fail("The runtime configuration could not be opened.");
    char buffer[16384]; DWORD read = 0;
    BOOL ok = ReadFile(file, buffer, sizeof(buffer) - 1, &read, nullptr);
    CloseHandle(file);
    if (!ok || read == 0 || read >= sizeof(buffer) - 1) Fail("The runtime configuration is invalid.");
    std::unordered_map<std::string, std::wstring> values;
    for (auto line : Split(std::string_view(buffer, read), '\n'))
    {
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        size_t equals = line.find('=');
        if (equals == std::string_view::npos) continue;
        values[std::string(line.substr(0, equals))] = Wide(line.substr(equals + 1));
    }
    return values;
}
long long ProcessStartTicks()
{
    FILETIME creation{}, exit{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &creation, &exit, &kernel, &user)) Fail("The process start time is unavailable.");
    return static_cast<long long>((static_cast<unsigned long long>(creation.dwHighDateTime) << 32) | creation.dwLowDateTime) + TicksAtUnixFileTimeEpoch;
}
DWORD StartRuntime(const wchar_t* configPath)
{
    std::lock_guard<std::mutex> lock(startGate);
    auto config = ReadConfig(configPath);
    auto value = [&](const char* key) -> std::wstring { auto found = config.find(key); if (found == config.end() || found->second.empty()) Fail(std::string("The runtime configuration is missing ") + key + "."); return found->second; };
    std::wstring log = value("log");
    if (logPath.empty()) { std::lock_guard<std::mutex> logLock(logGate); logPath = log; }
    int pid = std::stoi(value("pid"));
    long long startedTicks = std::stoll(value("started"));
    std::wstring name = value("pipe");
    if (pid != static_cast<int>(GetCurrentProcessId())) Fail("The runtime configuration belongs to another process.");
    if (std::llabs(ProcessStartTicks() - startedTicks) > 10000000LL) Fail("The runtime configuration belongs to a different process start.");
    auto catalog = LoadCatalog(value("catalog"));
    Log("Loaded catalog " + catalog->bindingId + " with " + std::to_string(catalog->lines.size()) + " members.");
    if (started)
    {
        if (name != pipeName || startedTicks != processStarted) Fail("The runtime is already serving a different pipe.");
        std::lock_guard<std::mutex> catalogLock(catalogGate);
        bool present = false;
        for (auto& existing : catalogs) present = present || EqualsIgnoreCase(existing->bindingId, catalog->bindingId);
        if (!present) catalogs.push_back(std::move(catalog));
        return ERROR_SUCCESS;
    }
    HMODULE game = GetModuleHandleW(L"GameAssembly.dll");
    if (!game) Fail("GameAssembly.dll is not loaded; this is not a running IL2CPP game.");
#define LOAD(ret, name, args) il2cpp.name = reinterpret_cast<ret (*) args>(GetProcAddress(game, "il2cpp_" #name)); if (!il2cpp.name) Fail("GameAssembly.dll does not export il2cpp_" #name ".");
    IL2CPP_API(LOAD)
#undef LOAD
    if (!il2cpp.domain_get()) Fail("The IL2CPP domain is not initialized yet. Wait for the game's title screen.");
    WindowSearch search{ GetCurrentProcessId(), 0, false, nullptr };
    EnumWindows(FindUnityWindow, reinterpret_cast<LPARAM>(&search));
    if (!search.thread) Fail("The Unity game window is not available yet. Wait for the game's title screen.");
    mainThread = search.thread; gameWindow = search.window;
    wakeMessage = RegisterWindowMessageW(L"TrainerStudio.Il2CppRuntime.Wake.v1");
    if (!wakeMessage) Fail("The runtime wake message could not be registered.");
    session = RandomHex(16);
    {
        std::lock_guard<std::mutex> catalogLock(catalogGate);
        catalogs.push_back(std::move(catalog));
    }
    firstPump = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    hook = SetWindowsHookExW(WH_GETMESSAGE, MessageHook, selfModule, mainThread);
    if (!hook) Fail("The game-thread message hook could not be installed: " + std::to_string(GetLastError()));
    Subclass(search.window);
    // Prove that Unity's main thread dispatches requests before accepting any.
    for (int attempt = 0; attempt < 40 && WaitForSingleObject(firstPump, 0) != WAIT_OBJECT_0; ++attempt) { Wake(); WaitForSingleObject(firstPump, 250); }
    if (WaitForSingleObject(firstPump, 0) != WAIT_OBJECT_0 || !verificationError.empty())
    {
        UnhookWindowsHookEx(hook); hook = nullptr;
        std::string reason = verificationError.empty() ? "The game's main thread did not process the runtime wake message within ten seconds." : verificationError;
        verificationError.clear(); verified = false;
        { std::lock_guard<std::mutex> catalogLock(catalogGate); catalogs.clear(); }
        Fail(reason);
    }
    pipeName = name; processId = pid; processStarted = startedTicks;
    HANDLE thread = CreateThread(nullptr, 0, PipeLoop, nullptr, 0, nullptr);
    if (!thread) Fail("The runtime transport thread could not start.");
    CloseHandle(thread);
    started = true;
    Log("Runtime ready on the game's main thread " + std::to_string(mainThread) + "; session " + session + ".");
    return ERROR_SUCCESS;
}
}

// Called on a thread created by the worker, never from DllMain.
extern "C" __declspec(dllexport) DWORD WINAPI Start(void* parameter)
{
    HMODULE pinned = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&Start), &pinned);
    if (!parameter) return ERROR_INVALID_PARAMETER;
    try { return StartRuntime(static_cast<const wchar_t*>(parameter)); }
    catch (const std::exception& error) { Log(std::string("Start failed: ") + error.what()); return ERROR_DLL_INIT_FAILED; }
    catch (...) { Log("Start failed with an unknown native exception."); return ERROR_DLL_INIT_FAILED; }
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, void*)
{
    if (reason == DLL_PROCESS_ATTACH) { selfModule = instance; DisableThreadLibraryCalls(instance); }
    return TRUE;
}
