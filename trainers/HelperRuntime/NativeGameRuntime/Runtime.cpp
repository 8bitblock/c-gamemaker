// First-party native-game transport. No game SDK, mod loader, managed runtime,
// network listener, or game-folder installation is needed by this DLL.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <sddl.h>
#include <bcrypt.h>
#include "NativeGameApi.h"
#include <algorithm>
#include <atomic>
#include <charconv>
#include <chrono>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace nativegame::transport {
constexpr size_t MaximumRequestBytes = 65536;
constexpr size_t MaximumResponseBytes = 4 * 1024 * 1024;
constexpr int64_t FileTimeEpochTicks = 504911232000000000LL;
constexpr int64_t MaximumDeadlineTicks = 15 * 10000000LL;
constexpr uint32_t MaximumActiveWork = 16;

struct Handle
{
    HANDLE value = nullptr;
    explicit Handle(HANDLE handle = nullptr) : value(handle) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    bool Valid() const { return value && value != INVALID_HANDLE_VALUE; }
};
[[noreturn]] void Fail(const std::string& message) { throw std::runtime_error(message); }
int64_t Ticks(FILETIME time)
{
    return static_cast<int64_t>((static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime) + FileTimeEpochTicks;
}
int64_t NowTicks() { FILETIME value{}; GetSystemTimePreciseAsFileTime(&value); return Ticks(value); }
int64_t ProcessTicks()
{
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) Fail("Cannot read the process start time.");
    return Ticks(created);
}
std::string Lower(std::string text)
{
    for (auto& c : text) if (c >= 'A' && c <= 'Z') c = static_cast<char>(c + ('a' - 'A'));
    return text;
}
bool Hex(std::string_view value, size_t length)
{
    return value.size() == length && std::all_of(value.begin(), value.end(), [](char c) {
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    });
}
bool Guid(std::string_view value)
{
    if (value.size() != 36 || value == "00000000-0000-0000-0000-000000000000") return false;
    for (size_t i = 0; i < value.size(); ++i)
        if ((i == 8 || i == 13 || i == 18 || i == 23) ? value[i] != '-' : !Hex(value.substr(i, 1), 1)) return false;
    return true;
}
bool EqualToken(std::string_view left, std::string_view right)
{
    if (left.size() != right.size()) return false;
    unsigned difference = 0;
    for (size_t i = 0; i < left.size(); ++i) difference |= static_cast<unsigned char>(left[i]) ^ static_cast<unsigned char>(right[i]);
    return difference == 0;
}
std::wstring Wide(std::string_view text)
{
    if (text.empty()) return {};
    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (!length) Fail("Invalid UTF-8 in native runtime data.");
    std::wstring output(static_cast<size_t>(length), L'\0');
    if (MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), length) != length) Fail("Invalid UTF-8.");
    return output;
}
std::string Utf8(const std::wstring& text)
{
    if (text.empty()) return {};
    int length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (!length) Fail("Invalid UTF-16 in native runtime data.");
    std::string output(static_cast<size_t>(length), '\0');
    if (WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), length, nullptr, nullptr) != length) Fail("Invalid UTF-16.");
    return output;
}
bool Number(std::string_view text)
{
    size_t i = 0;
    if (i < text.size() && text[i] == '-') ++i;
    if (i == text.size()) return false;
    if (text[i] == '0') ++i;
    else {
        if (text[i] < '1' || text[i] > '9') return false;
        do { ++i; } while (i < text.size() && text[i] >= '0' && text[i] <= '9');
    }
    if (i < text.size() && text[i] == '.') {
        size_t start = ++i;
        while (i < text.size() && text[i] >= '0' && text[i] <= '9') ++i;
        if (i == start) return false;
    }
    if (i < text.size() && (text[i] == 'e' || text[i] == 'E')) {
        ++i;
        if (i < text.size() && (text[i] == '+' || text[i] == '-')) ++i;
        size_t start = i;
        while (i < text.size() && text[i] >= '0' && text[i] <= '9') ++i;
        if (i == start) return false;
    }
    return i == text.size();
}
void ValidateJson(const json::Value& value, int depth = 0)
{
    if (depth > 32) Fail("Native runtime JSON nesting exceeds 32 levels.");
    if (value.kind == json::Kind::Number && !Number(value.text)) Fail("Invalid JSON number.");
    if (value.kind == json::Kind::Object) {
        std::unordered_set<std::string> names;
        for (const auto& member : value.members) {
            if (!names.emplace(Lower(member.first)).second) Fail("Duplicate native runtime JSON property.");
            ValidateJson(member.second, depth + 1);
        }
    }
    if (value.kind == json::Kind::Array) for (const auto& item : value.items) ValidateJson(item, depth + 1);
}
json::Value Parse(const std::string& text)
{
    (void)Wide(text); // The shared parser preserves UTF-8 bytes; validate them first.
    auto document = json::Parse(text);
    ValidateJson(document);
    return document;
}
const json::Value& Property(const json::Value& object, std::string_view name)
{
    if (object.kind != json::Kind::Object) Fail("Expected a native runtime JSON object.");
    for (const auto& member : object.members) if (member.first == name) return member.second;
    Fail("Missing native runtime property: " + std::string(name));
}
std::string Text(const json::Value& object, std::string_view name, size_t maximum = 32768)
{
    const auto& value = Property(object, name);
    if (value.kind != json::Kind::String || value.text.size() > maximum || value.text.find('\0') != std::string::npos) Fail("Invalid native runtime text: " + std::string(name));
    return value.text;
}
int64_t Integer(const json::Value& object, std::string_view name)
{
    const auto& value = Property(object, name);
    int64_t output = 0;
    auto parsed = std::from_chars(value.text.data(), value.text.data() + value.text.size(), output);
    if (value.kind != json::Kind::Number || parsed.ec != std::errc{} || parsed.ptr != value.text.data() + value.text.size()) Fail("Invalid native runtime integer: " + std::string(name));
    return output;
}
void AppendJson(std::string& output, const json::Value& value, int depth = 0)
{
    if (depth > 32 || output.size() > MaximumResponseBytes) Fail("Native runtime response exceeds its bounds.");
    switch (value.kind) {
    case json::Kind::Null: output += "null"; break;
    case json::Kind::Bool: output += value.boolean ? "true" : "false"; break;
    case json::Kind::Number: if (!Number(value.text)) Fail("Backend returned an invalid number."); output += value.text; break;
    case json::Kind::String:
        if (value.text.size() > MaximumResponseBytes) Fail("Native runtime string exceeds its bounds.");
        (void)Wide(value.text);
        json::AppendString(output, value.text); break;
    case json::Kind::Array:
        output += '[';
        for (size_t i = 0; i < value.items.size(); ++i) { if (i) output += ','; AppendJson(output, value.items[i], depth + 1); }
        output += ']'; break;
    case json::Kind::Object:
        output += '{';
        for (size_t i = 0; i < value.members.size(); ++i) {
            if (i) output += ',';
            if (value.members[i].first.size() > MaximumResponseBytes) Fail("Native runtime property name exceeds its bounds.");
            json::AppendString(output, value.members[i].first); output += ':'; AppendJson(output, value.members[i].second, depth + 1);
        }
        output += '}'; break;
    }
    if (output.size() > MaximumResponseBytes) Fail("Native runtime response exceeds 4 MiB.");
}
std::string Serialize(const json::Value& value) { std::string output; AppendJson(output, value); return output; }
std::string Response(const std::string& id, const json::Value* result, std::string error = {})
{
    if (error.size() > 16000) error = "Native backend error exceeded the response limit.";
    std::string output = "{\"protocolVersion\":1,\"requestId\":";
    json::AppendString(output, id);
    output += ",\"result\":";
    if (result) AppendJson(output, *result); else output += "null";
    output += ",\"error\":";
    if (error.empty()) output += "null"; else json::AppendString(output, error);
    output += '}';
    if (output.size() > MaximumResponseBytes) Fail("Native runtime response exceeds 4 MiB.");
    return output;
}

RuntimeContext runtime;
std::wstring pipeName, logPath;
std::string runtimeToken;
std::mutex startGate, logGate;
bool started = false;
bool startupAttempted = false;
std::atomic<uint32_t> activeWork{ 0 };
void Log(const std::string& message)
{
    std::lock_guard<std::mutex> lock(logGate);
    if (logPath.empty()) return;
    Handle file(CreateFileW(logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!file.Valid()) return;
    std::string line = std::to_string(NowTicks()) + " " + message + "\r\n";
    DWORD written = 0;
    WriteFile(file.value, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
}
std::string HexBytes(const unsigned char* bytes, size_t count)
{
    static constexpr char digits[] = "0123456789abcdef";
    std::string output(count * 2, '0');
    for (size_t i = 0; i < count; ++i) { output[i * 2] = digits[bytes[i] >> 4]; output[i * 2 + 1] = digits[bytes[i] & 15]; }
    return output;
}
std::string FileHash(const std::wstring& path)
{
    Handle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr));
    if (!file.Valid()) Fail("Cannot open the executable for build verification.");
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file.value, &size) || size.QuadPart < 1 || size.QuadPart > 256LL * 1024 * 1024) Fail("Native executable exceeds the 256 MiB build-verification limit.");
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) Fail("SHA-256 is unavailable.");
    try {
        if (BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) < 0) Fail("Cannot create SHA-256 state.");
        unsigned char buffer[65536];
        int64_t remaining = size.QuadPart;
        while (remaining > 0) {
            DWORD read = 0, wanted = static_cast<DWORD>(std::min<int64_t>(remaining, sizeof(buffer)));
            if (!ReadFile(file.value, buffer, wanted, &read, nullptr) || read != wanted) Fail("The executable could not be read completely.");
            if (BCryptHashData(hash, buffer, read, 0) < 0) Fail("Cannot hash executable bytes.");
            remaining -= read;
        }
        unsigned char digest[32];
        if (BCryptFinishHash(hash, digest, sizeof(digest), 0) < 0) Fail("Cannot finish executable verification.");
        BCryptDestroyHash(hash); hash = nullptr;
        BCryptCloseAlgorithmProvider(algorithm, 0); algorithm = nullptr;
        return HexBytes(digest, sizeof(digest));
    }
    catch (...) { if (hash) BCryptDestroyHash(hash); if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0); throw; }
}
std::wstring FullPath(const std::wstring& path)
{
    bool driveRoot = path.size() >= 3 && ((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) &&
        path[1] == L':' && (path[2] == L'\\' || path[2] == L'/');
    if (path.empty() || path.size() > 32767 || (!driveRoot && path.substr(0, 2) != L"\\\\")) Fail("Native runtime paths must be absolute.");
    wchar_t full[32768];
    DWORD length = GetFullPathNameW(path.c_str(), static_cast<DWORD>(std::size(full)), full, nullptr);
    if (!length || length >= std::size(full)) Fail("Native runtime path could not be resolved.");
    return { full, length };
}
std::wstring ExecutablePath()
{
    wchar_t path[32768];
    DWORD length = GetModuleFileNameW(nullptr, path, static_cast<DWORD>(std::size(path)));
    if (!length || length >= std::size(path)) Fail("Cannot read this process's executable path.");
    return FullPath({ path, length });
}
json::Value ReadConfig(const wchar_t* path)
{
    Handle file(CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    LARGE_INTEGER size{};
    if (!file.Valid() || !GetFileSizeEx(file.value, &size) || size.QuadPart < 1 || size.QuadPart > static_cast<int64_t>(MaximumRequestBytes)) Fail("Native runtime configuration is missing or exceeds 64 KiB.");
    std::string text(static_cast<size_t>(size.QuadPart), '\0');
    DWORD read = 0;
    if (!ReadFile(file.value, text.data(), static_cast<DWORD>(text.size()), &read, nullptr) || read != text.size()) Fail("Cannot read native runtime configuration.");
    return Parse(text);
}
bool WaitIo(HANDLE pipe, OVERLAPPED& overlapped, DWORD timeout, DWORD& transferred)
{
    if (WaitForSingleObject(overlapped.hEvent, timeout) != WAIT_OBJECT_0) {
        CancelIoEx(pipe, &overlapped);
        GetOverlappedResult(pipe, &overlapped, &transferred, TRUE);
        return false;
    }
    return GetOverlappedResult(pipe, &overlapped, &transferred, FALSE) != FALSE;
}
bool ReadLine(HANDLE pipe, std::string& line, ULONGLONG deadline)
{
    char buffer[4096];
    while (GetTickCount64() < deadline) {
        Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event.Valid()) return false;
        OVERLAPPED io{}; io.hEvent = event.value;
        DWORD read = 0;
        BOOL complete = ReadFile(pipe, buffer, sizeof(buffer), &read, &io);
        if (!complete && GetLastError() != ERROR_IO_PENDING) return false;
        ULONGLONG now = GetTickCount64();
        if (!WaitIo(pipe, io, now >= deadline ? 0 : static_cast<DWORD>(deadline - now), read) || !read) return false;
        std::string_view chunk(buffer, read);
        size_t newline = chunk.find('\n'), length = newline == std::string_view::npos ? chunk.size() : newline;
        if (line.size() + length > MaximumRequestBytes) return false;
        line.append(chunk.data(), length);
        if (newline != std::string_view::npos) return newline == chunk.size() - 1;
    }
    return false;
}
bool WriteAll(HANDLE pipe, const std::string& text)
{
    if (text.size() > MaximumResponseBytes + 1) return false;
    Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!event.Valid()) return false;
    OVERLAPPED io{}; io.hEvent = event.value;
    DWORD written = 0;
    BOOL complete = WriteFile(pipe, text.data(), static_cast<DWORD>(text.size()), &written, &io);
    return (complete || GetLastError() == ERROR_IO_PENDING) && WaitIo(pipe, io, 2000, written) && written == text.size();
}
struct CancellationState
{
    std::atomic<bool> cancelled{ false };
    int64_t deadline = 0;
    ULONGLONG monotonicDeadline = 0;
    Handle disconnected{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
    void Check() const
    {
        if (cancelled.load() || NowTicks() >= deadline || GetTickCount64() >= monotonicDeadline ||
            !disconnected.Valid() || WaitForSingleObject(disconnected.value, 0) != WAIT_TIMEOUT)
            Fail("Native request expired, disconnected, or was cancelled before execution. No retry was made.");
    }
};
struct Work
{
    std::shared_ptr<CancellationState> cancellation;
    Handle done{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
    json::Value request;
    std::string requestId, response;
};
std::unordered_map<std::string, int64_t> accepted;
void Serve(HANDLE pipe)
{
    std::string line, id;
    if (!ReadLine(pipe, line, GetTickCount64() + 5000)) return;
    std::shared_ptr<Work> work;
    try {
        auto envelope = Parse(line);
        id = Text(envelope, "requestId", 36);
        if (!Guid(id)) Fail("A nonempty request GUID is required.");
        int64_t now = NowTicks(), deadline = Integer(envelope, "deadlineUtcTicks");
        if (Integer(envelope, "protocolVersion") != 1 || Integer(envelope, "processId") != runtime.processId ||
            Integer(envelope, "processStartTimeUtcTicks") != runtime.processStartTimeUtcTicks || deadline <= now || deadline - now > MaximumDeadlineTicks)
            Fail("Native request protocol, process identity, or deadline does not match.");
        if (!EqualToken(Text(envelope, "token", 64), runtimeToken)) Fail("Native runtime authorization token does not match.");
        const auto& request = Property(envelope, "request");
        if (request.kind != json::Kind::Object) Fail("A native game request object is required.");
        for (auto item = accepted.begin(); item != accepted.end();) {
            if (item->second <= now) item = accepted.erase(item); else ++item;
        }
        if (accepted.count(Lower(id))) Fail("This native request identity was already accepted; it will not execute again.");
        if (accepted.size() >= 4096 || activeWork.load() >= MaximumActiveWork) Fail("Native runtime has too many unfinished requests.");
        work = std::make_shared<Work>();
        work->cancellation = std::make_shared<CancellationState>();
        if (!work->done.Valid() || !work->cancellation->disconnected.Valid()) Fail("Cannot create native request events.");
        work->request = request; work->requestId = id;
        work->cancellation->deadline = deadline;
        work->cancellation->monotonicDeadline = GetTickCount64() + static_cast<ULONGLONG>((deadline - now + 9999) / 10000);
        accepted.emplace(Lower(id), deadline);
    }
    catch (const std::exception& error) { WriteAll(pipe, Response(id, nullptr, error.what()) + "\n"); return; }

    // The read stays pending while engine work runs. Its event is shared ownership:
    // queued engine callbacks can safely retain check() after this stack unwinds.
    char probe = 0; DWORD transferred = 0;
    OVERLAPPED disconnected{}; disconnected.hEvent = work->cancellation->disconnected.value;
    BOOL immediate = ReadFile(pipe, &probe, 1, &transferred, &disconnected);
    bool pending = !immediate && GetLastError() == ERROR_IO_PENDING;
    if (!pending) { work->cancellation->cancelled = true; return; }
    ++activeWork;
    try {
        std::thread([work] {
            try {
                auto cancellation = work->cancellation;
                RequestContext context{ runtime, cancellation->deadline, [cancellation] { cancellation->Check(); } };
                context.check();
                auto result = ExecuteNativeGame(work->request, context);
                context.check();
                work->response = Response(work->requestId, &result);
            }
            catch (const std::exception& error) { work->response = Response(work->requestId, nullptr, error.what()); }
            catch (...) { work->response = Response(work->requestId, nullptr, "Native backend failed. An operation may have started; no retry was made."); }
            --activeWork;
            SetEvent(work->done.value);
        }).detach();
    }
    catch (...) {
        --activeWork; work->cancellation->cancelled = true;
        CancelIoEx(pipe, &disconnected); GetOverlappedResult(pipe, &disconnected, &transferred, TRUE);
        throw;
    }
    HANDLE waits[] = { work->done.value, work->cancellation->disconnected.value };
    ULONGLONG now = GetTickCount64(), deadline = work->cancellation->monotonicDeadline;
    DWORD outcome = WaitForMultipleObjects(2, waits, FALSE, now >= deadline ? 0 : static_cast<DWORD>(deadline - now));
    // Cancel before draining the probe. A copied callback can never use a closed
    // pipe handle; it sees this atomic flag and its own retained event instead.
    work->cancellation->cancelled = true;
    CancelIoEx(pipe, &disconnected); GetOverlappedResult(pipe, &disconnected, &transferred, TRUE);
    if (outcome == WAIT_OBJECT_0) WriteAll(pipe, work->response + "\n");
    else if (outcome != WAIT_OBJECT_0 + 1) WriteAll(pipe, Response(id, nullptr,
        "Native request deadline elapsed. A started operation may have completed; no retry was made.") + "\n");
}

PSECURITY_DESCRIPTOR PipeSecurity()
{
    Handle token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value)) Fail("Cannot read current-user pipe security.");
    DWORD length = 0;
    GetTokenInformation(token.value, TokenUser, nullptr, 0, &length);
    if (!length || length > 65536) Fail("Invalid current-user token information.");
    std::vector<unsigned char> user(length);
    if (!GetTokenInformation(token.value, TokenUser, user.data(), length, &length)) Fail("Cannot read current-user SID.");
    LPWSTR sid = nullptr;
    if (!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(user.data())->User.Sid, &sid)) Fail("Cannot format current-user SID.");
    std::wstring sddl = L"D:P(A;;GA;;;" + std::wstring(sid) + L")";
    LocalFree(sid);
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &descriptor, nullptr)) Fail("Cannot create current-user pipe security.");
    return descriptor;
}
Handle pipeReady;
std::string pipeStartupError;
std::mutex pipeStartupGate;
DWORD WINAPI PipeLoop(void*)
{
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    try {
        descriptor = PipeSecurity();
        SECURITY_ATTRIBUTES security{ sizeof(security), descriptor, FALSE };
        bool first = true;
        while (true) {
            Handle pipe(CreateNamedPipeW(pipeName.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, &security));
            if (!pipe.Valid()) {
                if (first) Fail("Cannot create the owned native runtime pipe: " + std::to_string(GetLastError()));
                Log("Cannot recreate native runtime pipe; stopping transport."); break;
            }
            if (first) { first = false; SetEvent(pipeReady.value); }
            Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            if (!event.Valid()) Fail("Cannot create pipe connection event.");
            OVERLAPPED connection{}; connection.hEvent = event.value;
            BOOL connected = ConnectNamedPipe(pipe.value, &connection);
            DWORD error = connected ? ERROR_SUCCESS : GetLastError(), transferred = 0;
            if (error == ERROR_IO_PENDING) connected = WaitIo(pipe.value, connection, INFINITE, transferred);
            else connected = connected || error == ERROR_PIPE_CONNECTED;
            if (connected) {
                try { Serve(pipe.value); }
                catch (const std::exception& failure) { Log(std::string("Transport request failed: ") + failure.what()); }
                catch (...) { Log("Transport request failed."); }
            }
            // Closing this instance preserves a buffered reply without waiting for
            // the client to read it and permits the next connection to be accepted.
        }
    }
    catch (const std::exception& failure) {
        { std::lock_guard<std::mutex> lock(pipeStartupGate); pipeStartupError = failure.what(); }
        Log(failure.what()); SetEvent(pipeReady.value);
    }
    if (descriptor) LocalFree(descriptor);
    return 0;
}
DWORD StartRuntime(const wchar_t* configurationPath)
{
    std::lock_guard<std::mutex> lock(startGate);
    auto config = ReadConfig(configurationPath);
    std::string token = Text(config, "runtimeToken", 64), sha = Lower(Text(config, "executableSha256", 64));
    if (!Hex(token, 64) || !Hex(sha, 64)) Fail("Native runtime needs a 64-hex token and executable hash.");
    auto executable = FullPath(Wide(Text(config, "executablePath")));
    auto configuredLog = FullPath(Wide(Text(config, "logPath")));
    int64_t pid = Integer(config, "processId"), processStarted = Integer(config, "processStartTimeUtcTicks");
    if (Integer(config, "protocolVersion") != 1 || pid != GetCurrentProcessId() || processStarted != ProcessTicks()) Fail("Native configuration belongs to another process or protocol.");
    if (_wcsicmp(executable.c_str(), ExecutablePath().c_str()) != 0) Fail("Native configuration executable path differs from this process.");
    if (started) {
        if (!EqualToken(token, runtimeToken) || sha != runtime.executableSha256 || _wcsicmp(configuredLog.c_str(), logPath.c_str()) != 0) Fail("An owned native runtime is already initialized with another configuration/token. Restart the game to update it.");
        return ERROR_SUCCESS;
    }
    if (startupAttempted) Fail("An owned native runtime startup already began in this process. Restart the game before retrying a failed startup.");
    logPath = configuredLog;
    if (FileHash(executable) != sha) Fail("Native configuration executable SHA-256 differs from this process's file.");
    unsigned char random[16];
    if (BCryptGenRandom(nullptr, random, sizeof(random), BCRYPT_USE_SYSTEM_PREFERRED_RNG) < 0) Fail("Cannot create a native runtime session.");
    startupAttempted = true;
    runtime = { static_cast<uint32_t>(pid), processStarted, executable, sha, HexBytes(random, sizeof(random)) };
    runtimeToken = token;
    pipeName = L"\\\\.\\pipe\\TrainerStudio.NativeGame.v1." + std::to_wstring(pid) + L"." + std::to_wstring(processStarted);
    InitializeNativeGame(runtime);
    pipeReady.value = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!pipeReady.Valid()) Fail("Cannot create native pipe startup event.");
    Handle thread(CreateThread(nullptr, 0, PipeLoop, nullptr, 0, nullptr));
    if (!thread.Valid()) Fail("Cannot start native pipe transport.");
    if (WaitForSingleObject(pipeReady.value, 5000) != WAIT_OBJECT_0) Fail("Native runtime pipe did not become ready within five seconds.");
    { std::lock_guard<std::mutex> startupLock(pipeStartupGate); if (!pipeStartupError.empty()) Fail(pipeStartupError); }
    started = true;
    Log("Owned native runtime ready; session " + runtime.runtimeSession + ".");
    return ERROR_SUCCESS;
}
}

extern "C" __declspec(dllexport) DWORD WINAPI Start(void* parameter)
{
    if (!parameter) return ERROR_INVALID_PARAMETER;
    HMODULE pinned = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        reinterpret_cast<LPCWSTR>(&Start), &pinned)) return ERROR_DLL_INIT_FAILED;
    try { return nativegame::transport::StartRuntime(static_cast<const wchar_t*>(parameter)); }
    catch (const std::exception& error) { nativegame::transport::Log(std::string("Start failed: ") + error.what()); return ERROR_DLL_INIT_FAILED; }
    catch (...) { nativegame::transport::Log("Start failed with a native error."); return ERROR_DLL_INIT_FAILED; }
}
BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, void*)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
