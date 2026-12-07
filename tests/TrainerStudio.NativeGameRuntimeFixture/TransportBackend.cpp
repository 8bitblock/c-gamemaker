// Owned fixture backend only. This file is never linked into the shipped runtime.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include "../../trainers/HelperRuntime/NativeGameRuntime/NativeGameApi.h"
#include <atomic>
#include <thread>

namespace {
std::atomic<unsigned> writes{ 0 }, initialized{ 0 }, retainedChecks{ 0 };
int Delay(const json::Value& request)
{
    auto value = request.Find("fixtureDelayMs");
    return value && value->kind == json::Kind::Number ? std::stoi(value->text) : 0;
}
}
namespace nativegame {
void InitializeNativeGame(const RuntimeContext& context)
{
    size_t slash = context.executablePath.find_last_of(L"\\/");
    if (context.executablePath.substr(slash == std::wstring::npos ? 0 : slash + 1) != L"NativeGameTransportTests.exe")
        throw std::runtime_error("The transport fixture backend accepts only its owned test executable.");
    ++initialized;
}
json::Value ExecuteNativeGame(const json::Value& request, const RequestContext& context)
{
    context.check();
    int delay = Delay(request);
    if (delay < 0 || delay > 1000) throw std::runtime_error("Invalid owned fixture delay.");
    if (delay) Sleep(static_cast<DWORD>(delay));
    if (request.Find("fixtureRetainCheck")) {
        auto check = context.check;
        std::thread([check] {
            Sleep(200);
            try { check(); }
            catch (const std::exception&) { ++retainedChecks; }
        }).detach();
    }
    auto operation = request.Find("operation");
    if (!operation || operation->kind != json::Kind::String) throw std::runtime_error("Fixture operation missing.");
    if (operation->text == "SetProperty") { context.check(); ++writes; }
    auto result = json::Parse("{\"ready\":true,\"confirmed\":true,\"message\":\"Owned native fixture\",\"entities\":[],\"total\":" + std::to_string(writes.load()) + "}");
    if (request.Find("fixtureOversizeResponse")) result.members.emplace_back("oversize", json::Value{ json::Kind::String, false, std::string(4 * 1024 * 1024, 'x'), {}, {} });
    return result;
}
}
extern "C" __declspec(dllexport) DWORD WINAPI FixtureWrites() { return writes.load(); }
extern "C" __declspec(dllexport) DWORD WINAPI FixtureInitializations() { return initialized.load(); }
extern "C" __declspec(dllexport) DWORD WINAPI FixtureRetainedChecks() { return retainedChecks.load(); }
