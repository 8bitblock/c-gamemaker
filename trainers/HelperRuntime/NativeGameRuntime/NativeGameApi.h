#pragma once
#include "../UnityIl2CppNative/Json.hpp"
#include <cstdint>
#include <functional>
#include <string>

namespace nativegame {
// Immutable after Start succeeds. This object remains alive for the DLL's lifetime.
struct RuntimeContext
{
    uint32_t processId = 0;
    int64_t processStartTimeUtcTicks = 0;
    std::wstring executablePath;
    std::string executableSha256;
    std::string runtimeSession;
};

struct RequestContext
{
    const RuntimeContext& runtime;
    int64_t deadlineUtcTicks = 0;
    // Owns shared cancellation state. Safe to copy into a queued engine callback.
    // Call at dispatch and immediately before each mutation. Throws on deadline,
    // disconnected client, extra request bytes, or abandoned transport request.
    std::function<void()> check;
};

// The backend owns and qualifies its engine-thread callback. The transport never
// assumes a window thread is the engine thread and never calls arbitrary addresses.
void InitializeGlacier(const RuntimeContext& context);
json::Value ExecuteGlacier(const json::Value& request, const RequestContext& context);
void InitializeApex(const RuntimeContext& context);
json::Value ExecuteApex(const json::Value& request, const RequestContext& context);
void InitializeEnfusion(const RuntimeContext& context);
json::Value ExecuteEnfusion(const json::Value& request, const RequestContext& context);

// Select a single backend from the verified process image, never from a request's
// operation name. The same wire protocol can carry each typed request family.
enum class NativeGameKind { Glacier, Apex, Enfusion };
NativeGameKind SelectNativeGame(const RuntimeContext& context);
void InitializeNativeGame(const RuntimeContext& context);
json::Value ExecuteNativeGame(const json::Value& request, const RequestContext& context);
}
