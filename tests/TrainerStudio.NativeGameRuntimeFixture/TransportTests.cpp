// Exercises the actual DLL's Start export and production transport in this owned
// executable. No installed game is opened, launched, attached, or changed.
#include "../../trainers/HelperRuntime/NativeGameRuntime/Runtime.cpp"
#include <cstdio>

// Runtime.cpp is also included here for the exact framing/JSON/identity helpers.
// Backend calls in these tests use the separately loaded fixture DLL instead.
namespace nativegame {
void InitializeNativeGame(const RuntimeContext&) { throw std::runtime_error("Unexpected local fixture startup."); }
json::Value ExecuteNativeGame(const json::Value&, const RequestContext&) { throw std::runtime_error("Unexpected local fixture dispatch."); }
}
namespace {
using namespace nativegame::transport;
unsigned checks = 0;
void Check(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
    ++checks;
}
void Pass(const char* message) { std::printf("PASS %s\n", message); }
std::string String(std::string_view text) { std::string result; json::AppendString(result, text); return result; }
std::string Id()
{
    static unsigned sequence = 1;
    char buffer[64]; std::snprintf(buffer, sizeof(buffer), "a0000000-0000-4000-8000-%012u", sequence++);
    return buffer;
}
std::wstring OwnedPipe()
{
    return L"\\\\.\\pipe\\TrainerStudio.NativeGame.v1." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(ProcessTicks());
}
HANDLE Connect()
{
    auto name = OwnedPipe();
    ULONGLONG until = GetTickCount64() + 5000;
    do {
        HANDLE pipe = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE) return pipe;
        DWORD error = GetLastError();
        if (error != ERROR_PIPE_BUSY && error != ERROR_FILE_NOT_FOUND) throw std::runtime_error("Fixture could not connect to its native pipe.");
        WaitNamedPipeW(name.c_str(), 50); Sleep(1);
    } while (GetTickCount64() < until);
    throw std::runtime_error("Fixture pipe connection timed out.");
}
std::string Envelope(std::string request = "{\"operation\":\"Describe\"}", std::string id = {}, int milliseconds = 3000,
    std::string token = std::string(64, 'a'), int64_t pid = GetCurrentProcessId(), int64_t startedTicks = ProcessTicks(), int protocol = 1)
{
    if (id.empty()) id = Id();
    return "{\"protocolVersion\":" + std::to_string(protocol) + ",\"requestId\":" + String(id) + ",\"processId\":" + std::to_string(pid) +
        ",\"processStartTimeUtcTicks\":" + std::to_string(startedTicks) + ",\"deadlineUtcTicks\":" + std::to_string(NowTicks() + milliseconds * 10000LL) +
        ",\"token\":" + String(token) + ",\"request\":" + request + "}";
}
json::Value ReadReply(HANDLE pipe)
{
    std::string response;
    if (!ReadLine(pipe, response, GetTickCount64() + 5000)) throw std::runtime_error("Fixture received no complete reply.");
    return Parse(response);
}
json::Value Exchange(const std::string& payload, size_t split = 0)
{
    Handle pipe(Connect());
    if (split) {
        Check(WriteAll(pipe.value, payload.substr(0, split)), "Fragmented fixture write failed.");
        Check(WriteAll(pipe.value, payload.substr(split) + "\n"), "Fragmented fixture remainder failed.");
    }
    else Check(WriteAll(pipe.value, payload + "\n"), "Fixture request write failed.");
    return ReadReply(pipe.value);
}
bool Error(const json::Value& reply) { return Property(reply, "error").kind == json::Kind::String; }
void NoReply(const std::string& payload)
{
    Handle pipe(Connect());
    (void)WriteAll(pipe.value, payload);
    std::string response;
    Check(!ReadLine(pipe.value, response, GetTickCount64() + 2000), "Invalid frame unexpectedly received a reply.");
}
void WriteFileText(const std::wstring& path, const std::string& text)
{
    Handle file(CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
    DWORD written = 0;
    Check(file.Valid() && WriteFile(file.value, text.data(), static_cast<DWORD>(text.size()), &written, nullptr) && written == text.size(), "Cannot write owned fixture config.");
}
}

int wmain(int argc, wchar_t** argv)
{
    try {
        using namespace nativegame::transport;
        if (argc != 2) throw std::runtime_error("Provide the fixture artifact directory.");
        auto folder = FullPath(argv[1]);
        auto dll = folder + L"\\TrainerStudio.NativeGameRuntime.Fixture.dll";
        HMODULE loaded = LoadLibraryW(dll.c_str());
        Check(loaded != nullptr, "Cannot load the owned fixture DLL.");
        using StartFunction = DWORD(WINAPI*)(void*);
        using Counter = DWORD(WINAPI*)();
        auto start = reinterpret_cast<StartFunction>(GetProcAddress(loaded, "Start"));
        auto writes = reinterpret_cast<Counter>(GetProcAddress(loaded, "FixtureWrites"));
        auto inits = reinterpret_cast<Counter>(GetProcAddress(loaded, "FixtureInitializations"));
        auto retained = reinterpret_cast<Counter>(GetProcAddress(loaded, "FixtureRetainedChecks"));
        Check(start && writes && inits && retained, "Owned fixture DLL exports missing.");
        std::string hash = FileHash(ExecutablePath());
        auto config = [&](std::string suffix, int64_t pid, int64_t ticks, std::string wantedHash, std::string token = std::string(64, 'a')) {
            auto path = folder + L"\\transport-fixture-" + std::to_wstring(GetCurrentProcessId()) + L"-" + Wide(suffix) + L".json";
            auto text = "{\"protocolVersion\":1,\"processId\":" + std::to_string(pid) + ",\"processStartTimeUtcTicks\":" + std::to_string(ticks) +
                ",\"executablePath\":" + String(Utf8(ExecutablePath())) + ",\"executableSha256\":" + String(wantedHash) +
                ",\"runtimeToken\":" + String(token) + ",\"logPath\":" + String(Utf8(folder + L"\\transport-fixture-" + std::to_wstring(GetCurrentProcessId()) + L".log")) + "}";
            WriteFileText(path, text);
            return path;
        };
        auto wrongPid = config("wrong-pid", GetCurrentProcessId() + 1LL, ProcessTicks(), hash);
        auto wrongTime = config("wrong-time", GetCurrentProcessId(), ProcessTicks() - 1, hash);
        auto wrongHash = config("wrong-hash", GetCurrentProcessId(), ProcessTicks(), std::string(64, '0'));
        Check(start(wrongPid.data()) != 0 && start(wrongTime.data()) != 0 && start(wrongHash.data()) != 0, "Invalid fixture identity was accepted.");
        Check(inits() == 0, "Backend initialized before executable identity passed.");
        auto correct = config("valid", GetCurrentProcessId(), ProcessTicks(), hash);
        Check(start(correct.data()) == 0 && start(correct.data()) == 0 && inits() == 1, "Start is not idempotent for the same configuration.");
        auto otherToken = config("other-token", GetCurrentProcessId(), ProcessTicks(), hash, std::string(64, 'b'));
        Check(start(otherToken.data()) != 0 && inits() == 1, "Changed configuration started a duplicate backend.");
        Pass("actual DLL Start validates identity and initializes once");

        Check(!Error(Exchange(Envelope())), "Valid describe failed.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\"}", {}, 3000, std::string(64, 'b')))), "Wrong token accepted.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\"}", {}, 3000, std::string(64, 'a'), GetCurrentProcessId() + 1LL))), "Wrong PID accepted.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\"}", {}, 3000, std::string(64, 'a'), GetCurrentProcessId(), ProcessTicks() - 1))), "Stale process start accepted.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\"}", {}, -1))), "Expired request accepted.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\"}", {}, 3000, std::string(64, 'a'), GetCurrentProcessId(), ProcessTicks(), 2))), "Unknown protocol accepted.");
        Pass("token, process generation, protocol and deadline checks");

        auto mutation = Envelope("{\"operation\":\"SetProperty\"}");
        Check(!Error(Exchange(mutation)) && writes() == 1, "Owned fixture mutation failed.");
        Check(Error(Exchange(mutation)) && writes() == 1, "Duplicate request replayed a mutation.");
        Pass("request replay rejected without repeating mutation");

        auto fragmented = Envelope("{\"operation\":\"Describe\",\"filter\":\"a\xe2\x82\xac" "b\"}");
        Check(!Error(Exchange(fragmented, fragmented.find('\xe2') + 1)), "Fragmented UTF-8 rejected.");
        auto exact = Envelope("{\"operation\":\"Describe\",\"padding\":\"\"}");
        exact.insert(exact.size() - 3, MaximumRequestBytes - exact.size(), 'x');
        Check(exact.size() == MaximumRequestBytes && !Error(Exchange(exact)), "64 KiB request boundary failed.");
        NoReply(exact + "x\n");
        NoReply(Envelope() + "\n" + Envelope() + "\n");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\",\"Operation\":\"SetProperty\"}"))), "Duplicate case-ambiguous property accepted.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\",\"invalid\":1+2}"))), "Malformed JSON number accepted.");
        Pass("UTF-8 fragmentation, exact frame boundary and malformed frames");

        Check(Error(Exchange(Envelope("{\"operation\":\"SetProperty\",\"fixtureDelayMs\":200}", {}, 60))), "Delayed request did not expire.");
        Sleep(250); Check(writes() == 1, "Expired delayed mutation executed.");
        {
            Handle pipe(Connect());
            Check(WriteAll(pipe.value, Envelope("{\"operation\":\"SetProperty\",\"fixtureDelayMs\":200}") + "\n"), "Disconnect test request failed.");
            Sleep(30);
        }
        Sleep(250); Check(writes() == 1, "Disconnected delayed mutation executed.");
        {
            Handle pipe(Connect());
            Check(WriteAll(pipe.value, Envelope("{\"operation\":\"SetProperty\",\"fixtureDelayMs\":200}") + "\n"), "Pipelined test request failed.");
            Sleep(30); (void)WriteAll(pipe.value, "x");
        }
        Sleep(250); Check(writes() == 1, "Extra request bytes did not cancel delayed mutation.");
        Pass("deadlines and disconnected/pipelined clients prevent queued mutations");

        Check(!Error(Exchange(Envelope("{\"operation\":\"Describe\",\"fixtureRetainCheck\":true}"))), "Retained-check fixture request failed.");
        Sleep(300); Check(retained() == 1, "Copied cancellation check failed after transport returned.");
        Check(Error(Exchange(Envelope("{\"operation\":\"Describe\",\"fixtureOversizeResponse\":true}"))), "Oversized backend response accepted.");
        Pass("retained cancellation lifetime and 4 MiB response bound");

        {
            Handle unread(Connect());
            Check(WriteAll(unread.value, Envelope() + "\n"), "Unread reply request failed.");
            Sleep(50);
            Check(!Error(Exchange(Envelope())), "Unread response blocked the next connection.");
            Check(!Error(ReadReply(unread.value)), "Buffered unread response was lost.");
        }
        Pass("unread replies preserve response and release the server instance");
        std::printf("PASS %u assertions; actual owned DLL, no game access\n", checks);
        std::fflush(stdout);
        // The DLL is intentionally pinned until process exit. End this owned
        // fixture without racing C++ global destruction against its pipe thread.
        ExitProcess(0);
    }
    catch (const std::exception& error) { std::fprintf(stderr, "FAIL %s\n", error.what()); std::fflush(stderr); ExitProcess(1); }
}
