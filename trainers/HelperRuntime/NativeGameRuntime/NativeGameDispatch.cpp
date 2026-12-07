#include "NativeGameApi.h"
#include "EnfusionBuilds.h"
#include <mutex>
#include <optional>

namespace nativegame {
namespace {
constexpr char GlacierModule[] = "HITMAN3.exe";
constexpr char GlacierHash[] = "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF";
constexpr char UpdatedGlacierHash[] = "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52";
constexpr char ApexModule[] = "theHunterCotW_F.exe";
constexpr char ApexHash[] = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
constexpr char EnfusionModule[] = "ArmaReforgerSteam.exe";

std::string Upper(std::string value)
{
    for (char& c : value) if (c >= 'a' && c <= 'z') c = static_cast<char>(c - ('a' - 'A'));
    return value;
}
std::wstring Upper(std::wstring value)
{
    for (wchar_t& c : value) if (c >= L'a' && c <= L'z') c = static_cast<wchar_t>(c - (L'a' - L'A'));
    return value;
}
std::wstring FileName(const std::wstring& path)
{
    size_t slash = path.find_last_of(L"\\/");
    return path.substr(slash == std::wstring::npos ? 0 : slash + 1);
}
std::string Text(const json::Value& object, const char* property)
{
    const auto* value = object.Find(property);
    if (object.kind != json::Kind::Object || !value || value->kind != json::Kind::String)
        throw std::runtime_error(std::string("Native request is missing ") + property + ".");
    return value->text;
}
struct SelectedBackend
{
    NativeGameKind kind;
    uint32_t processId;
    int64_t started;
    std::wstring executable;
    std::string hash;
    std::string session;
};
std::mutex selectionGate;
std::optional<SelectedBackend> selected;
bool SameIdentity(const SelectedBackend& backend, const RuntimeContext& context, NativeGameKind kind)
{
    return backend.kind == kind && backend.processId == context.processId && backend.started == context.processStartTimeUtcTicks &&
        backend.executable == context.executablePath && backend.hash == Upper(context.executableSha256) && backend.session == context.runtimeSession;
}
}

NativeGameKind SelectNativeGame(const RuntimeContext& context)
{
    auto module = Upper(FileName(context.executablePath));
    auto hash = Upper(context.executableSha256);
    if (module == L"HITMAN3.EXE" && (hash == GlacierHash || hash == UpdatedGlacierHash)) return NativeGameKind::Glacier;
    if (module == L"THEHUNTERCOTW_F.EXE" && hash == ApexHash) return NativeGameKind::Apex;
    if (module == L"ARMAREFORGERSTEAM.EXE" && enfusion::FindBuild(hash)) return NativeGameKind::Enfusion;
    throw std::runtime_error("This executable name and SHA-256 do not match a qualified native game backend.");
}

void InitializeNativeGame(const RuntimeContext& context)
{
    auto kind = SelectNativeGame(context);
    std::lock_guard<std::mutex> lock(selectionGate);
    if (selected) {
        if (!SameIdentity(*selected, context, kind)) throw std::runtime_error("The native runtime cannot switch its initialized game or process identity.");
        return;
    }
    if (kind == NativeGameKind::Glacier) InitializeGlacier(context);
    else if (kind == NativeGameKind::Apex) InitializeApex(context);
    else InitializeEnfusion(context);
    selected = SelectedBackend{ kind, context.processId, context.processStartTimeUtcTicks,
        context.executablePath, Upper(context.executableSha256), context.runtimeSession };
}

json::Value ExecuteNativeGame(const json::Value& request, const RequestContext& context)
{
    NativeGameKind kind;
    {
        std::lock_guard<std::mutex> lock(selectionGate);
        if (!selected) throw std::runtime_error("The native game backend has not initialized.");
        kind = SelectNativeGame(context.runtime);
        if (!SameIdentity(*selected, context.runtime, kind)) throw std::runtime_error("This native request belongs to an earlier runtime identity.");
    }
    context.check();
    const char* module = kind == NativeGameKind::Glacier ? GlacierModule : kind == NativeGameKind::Apex ? ApexModule : EnfusionModule;
    const auto hash = Upper(context.runtime.executableSha256);
    if (Upper(Text(request, "expectedModule")) != Upper(module) || Upper(Text(request, "expectedSha256")) != hash)
        throw std::runtime_error("This request belongs to a different native game or build than the initialized runtime.");
    return kind == NativeGameKind::Glacier ? ExecuteGlacier(request, context) : kind == NativeGameKind::Apex ? ExecuteApex(request, context) : ExecuteEnfusion(request, context);
}
}
