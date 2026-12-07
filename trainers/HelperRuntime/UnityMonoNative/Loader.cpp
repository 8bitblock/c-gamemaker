// Attach-time Unity Mono helper runtime loader.
// Trainer Studio's worker loads this DLL into an already running x64 Unity Mono game
// and calls Start on a separate thread. It loads Trainer Studio's own managed helper
// runtime through the game's Mono embedding API and runs it only on Unity's main
// (window) thread. It needs no BepInEx, Doorstop or game-folder files.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <stdexcept>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace {
struct MonoDomain; struct MonoAssembly; struct MonoImage; struct MonoClass; struct MonoMethod; struct MonoObject; struct MonoString; struct MonoThread;

#define MONO_API(X) \
    X(MonoDomain*, get_root_domain, ()) \
    X(MonoDomain*, domain_get, ()) \
    X(void, add_internal_call, (const char*, const void*)) \
    X(MonoThread*, thread_attach, (MonoDomain*)) \
    X(void, thread_detach, (MonoThread*)) \
    X(MonoAssembly*, domain_assembly_open, (MonoDomain*, const char*)) \
    X(MonoImage*, assembly_get_image, (MonoAssembly*)) \
    X(MonoClass*, class_from_name, (MonoImage*, const char*, const char*)) \
    X(MonoMethod*, class_get_method_from_name, (MonoClass*, const char*, int)) \
    X(MonoObject*, runtime_invoke, (MonoMethod*, void*, void**, MonoObject**)) \
    X(MonoString*, string_new, (MonoDomain*, const char*)) \
    X(char*, string_to_utf8, (MonoString*))
struct MonoApi
{
#define FIELD(ret, name, args) ret (*name) args = nullptr;
    MONO_API(FIELD)
#undef FIELD
    void (*free)(void*) = nullptr;
    int (*isShuttingDown)() = nullptr;
} mono;

constexpr long long TicksAtUnixFileTimeEpoch = 504911232000000000LL; // .NET ticks at 1601-01-01 UTC.
constexpr const char* EntryNamespace = "TrainerStudio.HelperRuntime.UnityMonoAttach";
constexpr const wchar_t* EntryAssembly = L"TrainerStudio.HelperRuntime.UnityMonoAttach.dll";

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
std::string Utf8(std::wstring_view text)
{
    if (text.empty()) return {};
    int size = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    std::string output(static_cast<size_t>(size), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), output.data(), size, nullptr, nullptr);
    return output;
}
std::wstring Wide(std::string_view text)
{
    if (text.empty()) return {};
    int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (size <= 0) Fail("A runtime configuration value is not valid UTF-8.");
    std::wstring output(static_cast<size_t>(size), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), size);
    return output;
}

// ---------- Unity main-thread dispatch (same mechanism as the attached IL2CPP runtime) ----------
DWORD mainThread = 0;
std::atomic<HWND> gameWindow{ nullptr };
UINT wakeMessage = 0;
HHOOK hook = nullptr;
bool pumping = false;
HANDLE firstPump = nullptr;
std::atomic<bool> verified{ false };
std::string verificationError;
std::atomic<MonoDomain*> gameDomain{ nullptr };
std::atomic<MonoMethod*> pumpMethod{ nullptr };
std::atomic<bool> shutdownStarted{ false };
std::atomic<bool> wakeOutstanding{ false }, pumpFaultLogged{ false };
std::atomic<unsigned long long> wakePosted{ 0 }, wakeHandled{ 0 }, wakes{ 0 };
void WakeHandled() { ++wakes; wakeHandled = GetTickCount64(); wakeOutstanding = false; }

// Called from the player's quitting event or from the bound AppDomain before its metadata is destroyed.
// A pending window message can outlive Mono and must never enter the runtime after this point.
void StopDispatch()
{
    pumpMethod = nullptr;
    if (!shutdownStarted.exchange(true)) Log("Stopped game-thread dispatch before the Mono runtime or script domain closed.");
}

void Pump()
{
    if (pumping || shutdownStarted.load() || GetCurrentThreadId() != mainThread) return;
    if (mono.isShuttingDown && mono.isShuttingDown()) { StopDispatch(); return; }
    pumping = true;
    if (firstPump && !verified.load())
    {
        // Unity runs scripts on this thread; its current domain is the one the runtime must join.
        MonoDomain* domain = mono.domain_get();
        if (!domain) verificationError = "The window thread is not attached to the Mono runtime.";
        else gameDomain = domain;
        verified = true;
        SetEvent(firstPump);
    }
    if (MonoMethod* method = pumpMethod.load(); method && mono.domain_get() == gameDomain.load())
    {
        MonoObject* exception = nullptr;
        mono.runtime_invoke(method, nullptr, nullptr, &exception);
        if (exception && !pumpFaultLogged.exchange(true)) Log("The managed game-thread pump raised an exception; later failures are not logged.");
    }
    pumping = false;
}
LRESULT CALLBACK MessageHook(int code, WPARAM removal, LPARAM parameter)
{
    // PeekMessage may pass PM_REMOVE combined with PM_NOYIELD or queue-status flags.
    if (code == HC_ACTION && (removal & PM_REMOVE) != 0)
    {
        auto message = reinterpret_cast<MSG*>(parameter);
        // Unity filters PeekMessage by its window, so wakes are posted to that window.
        if (message->message == wakeMessage) { message->message = WM_NULL; WakeHandled(); Pump(); }
        else if (firstPump && !verified.load()) Pump();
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
    if (message == wakeMessage) { WakeHandled(); Pump(); return 0; }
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
bool Wake()
{
    HWND window = gameWindow.load();
    if (window && PostMessageW(window, wakeMessage, 0, 0)) return true;
    // The window can be recreated (for example by a display-mode change).
    WindowSearch search{ GetCurrentProcessId(), 0, false, nullptr };
    EnumWindows(FindUnityWindow, reinterpret_cast<LPARAM>(&search));
    if (search.window && search.thread == mainThread) { gameWindow = search.window; Subclass(search.window); if (PostMessageW(search.window, wakeMessage, 0, 0)) return true; }
    return PostThreadMessageW(mainThread, wakeMessage, 0, 0) != FALSE;
}
// The managed transport queues requests without a native signal, so the game thread is offered a
// pump about once per frame: a wake is re-armed 4 ms after the previous one ran, which keeps one
// waiting for the next frame without ever keeping Unity's message loop busy. At most one wake
// waits in the game's queue; a lost one is reposted after a second.
DWORD WINAPI WakeLoop(void*)
{
    while (!shutdownStarted.load())
    {
        Sleep(1);
        unsigned long long now = GetTickCount64();
        if (wakeOutstanding.load() ? now - wakePosted.load() < 1000 : now - wakeHandled.load() < 4) continue;
        wakePosted = now; wakeOutstanding = true;
        if (!Wake()) wakeOutstanding = false;
    }
    return 0;
}

// ---------- Startup ----------
std::mutex startGate;
bool started = false;
MonoMethod* entryStart = nullptr;
MonoMethod* entryPump = nullptr;

std::unordered_map<std::string, std::wstring> ReadConfig(const wchar_t* path)
{
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) Fail("The runtime configuration could not be opened.");
    char buffer[16384]; DWORD read = 0;
    BOOL ok = ReadFile(file, buffer, sizeof(buffer) - 1, &read, nullptr);
    CloseHandle(file);
    if (!ok || read == 0 || read >= sizeof(buffer) - 1) Fail("The runtime configuration is invalid.");
    std::unordered_map<std::string, std::wstring> values;
    std::string_view text(buffer, read);
    while (!text.empty())
    {
        size_t end = text.find('\n');
        std::string_view line = text.substr(0, end);
        text = end == std::string_view::npos ? std::string_view() : text.substr(end + 1);
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        size_t equals = line.find('=');
        if (equals != std::string_view::npos) values[std::string(line.substr(0, equals))] = Wide(line.substr(equals + 1));
    }
    return values;
}
long long ProcessStartTicks()
{
    FILETIME creation{}, exit{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &creation, &exit, &kernel, &user)) Fail("The process start time is unavailable.");
    return static_cast<long long>((static_cast<unsigned long long>(creation.dwHighDateTime) << 32) | creation.dwLowDateTime) + TicksAtUnixFileTimeEpoch;
}
void LoadMono()
{
    // Unity 2017.1+ ships MonoBleedingEdge (bdwgc); older players load the legacy mono.dll.
    for (const wchar_t* name : { L"mono-2.0-bdwgc.dll", L"mono-2.0-sgen.dll", L"mono-2.0.dll", L"mono.dll" })
    {
        HMODULE module = GetModuleHandleW(name);
        if (!module || !GetProcAddress(module, "mono_get_root_domain")) continue;
#define LOAD(ret, name, args) mono.name = reinterpret_cast<ret (*) args>(GetProcAddress(module, "mono_" #name)); if (!mono.name) Fail("The game's Mono runtime does not export mono_" #name ".");
        MONO_API(LOAD)
#undef LOAD
        mono.free = reinterpret_cast<void (*)(void*)>(GetProcAddress(module, "mono_free"));
        mono.isShuttingDown = reinterpret_cast<int (*)()>(GetProcAddress(module, "mono_runtime_is_shutting_down"));
        if (!mono.free) mono.free = reinterpret_cast<void (*)(void*)>(GetProcAddress(module, "g_free"));
        if (!mono.free) Fail("The game's Mono runtime does not export mono_free.");
        Log("Using the game's Mono runtime " + Utf8(name) + ".");
        return;
    }
    Fail("No Mono runtime is loaded; this is not a running Unity Mono game.");
}
std::wstring SelfDirectory()
{
    std::wstring path(32768, L'\0');
    DWORD length = GetModuleFileNameW(selfModule, path.data(), static_cast<DWORD>(path.size()));
    if (length == 0 || length >= path.size()) Fail("The runtime loader path is unavailable.");
    path.resize(length);
    return path.substr(0, path.find_last_of(L"\\/") + 1);
}
// Detaches the loader thread from Mono before it exits, so the collector never waits on it.
struct AttachedThread
{
    MonoThread* thread;
    explicit AttachedThread(MonoDomain* domain) : thread(mono.thread_attach(domain)) { if (!thread) Fail("The loader thread could not join the game's Mono domain."); }
    ~AttachedThread() { mono.thread_detach(thread); }
    AttachedThread(const AttachedThread&) = delete; AttachedThread& operator=(const AttachedThread&) = delete;
};
void LoadEntry(MonoDomain* domain)
{
    std::string path = Utf8(SelfDirectory() + EntryAssembly);
    MonoAssembly* assembly = mono.domain_assembly_open(domain, path.c_str());
    if (!assembly) Fail("The game's Mono runtime could not load " + path + ".");
    MonoImage* image = mono.assembly_get_image(assembly);
    MonoClass* entry = image ? mono.class_from_name(image, EntryNamespace, "Entry") : nullptr;
    entryStart = entry ? mono.class_get_method_from_name(entry, "Start", 1) : nullptr;
    entryPump = entry ? mono.class_get_method_from_name(entry, "Pump", 0) : nullptr;
    if (!entryStart || !entryPump) Fail("The managed runtime entry points are missing.");
}
std::string StartManaged(MonoDomain* domain, const wchar_t* configPath)
{
    std::string argument = Utf8(configPath);
    void* arguments[] = { mono.string_new(domain, argument.c_str()) };
    MonoObject* exception = nullptr;
    auto result = reinterpret_cast<MonoString*>(mono.runtime_invoke(entryStart, nullptr, arguments, &exception));
    if (exception) return "The managed runtime raised an exception during startup.";
    if (!result) return "The managed runtime returned no startup result.";
    char* text = mono.string_to_utf8(result);
    std::string error = text ? text : "The managed runtime startup result is unreadable.";
    if (text) mono.free(text);
    return error;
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
    if (pid != static_cast<int>(GetCurrentProcessId())) Fail("The runtime configuration belongs to another process.");
    if (std::llabs(ProcessStartTicks() - startedTicks) > 10000000LL) Fail("The runtime configuration belongs to a different process start.");
    if (shutdownStarted.load()) Fail("The game's Mono runtime or script domain is shutting down.");
    if (!started)
    {
        LoadMono();
        if (!mono.get_root_domain()) Fail("The Mono domain is not initialized yet. Wait for the game's title screen.");
        WindowSearch search{ GetCurrentProcessId(), 0, false, nullptr };
        EnumWindows(FindUnityWindow, reinterpret_cast<LPARAM>(&search));
        if (!search.thread) Fail("The Unity game window is not available yet. Wait for the game's title screen.");
        mainThread = search.thread; gameWindow = search.window;
        wakeMessage = RegisterWindowMessageW(L"TrainerStudio.MonoRuntime.Wake.v1");
        if (!wakeMessage) Fail("The runtime wake message could not be registered.");
        if (!firstPump) firstPump = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        ResetEvent(firstPump); verified = false; verificationError.clear();
        // A retry after a failed managed start reuses the hook; the pump stays idle until a start succeeds.
        if (!hook) hook = SetWindowsHookExW(WH_GETMESSAGE, MessageHook, selfModule, mainThread);
        if (!hook) Fail("The game-thread message hook could not be installed: " + std::to_string(GetLastError()));
        Subclass(search.window);
        // Prove that Unity's main thread dispatches messages and runs Mono code before loading anything.
        for (int attempt = 0; attempt < 40 && WaitForSingleObject(firstPump, 0) != WAIT_OBJECT_0; ++attempt) { Wake(); WaitForSingleObject(firstPump, 250); }
        if (WaitForSingleObject(firstPump, 0) != WAIT_OBJECT_0 || !verificationError.empty())
        {
            UnhookWindowsHookEx(hook); hook = nullptr;
            Fail(verificationError.empty() ? "The game's main thread did not process the runtime wake message within ten seconds." : verificationError);
        }
    }
    MonoDomain* domain = gameDomain.load();
    std::string error;
    {
        AttachedThread attached(domain);
        if (!entryStart)
        {
            mono.add_internal_call("TrainerStudio.HelperRuntime.UnityMonoAttach.Lifetime::StopDispatch", reinterpret_cast<const void*>(&StopDispatch));
            LoadEntry(domain);
        }
        error = StartManaged(domain, configPath);
    }
    if (!error.empty()) Fail(error);
    if (!started)
    {
        pumpMethod = entryPump;
        HANDLE thread = CreateThread(nullptr, 0, WakeLoop, nullptr, 0, nullptr);
        if (!thread) Fail("The runtime wake thread could not start.");
        CloseHandle(thread);
        started = true;
        Log("Runtime ready on the game's main thread " + std::to_string(mainThread) + ".");
    }
    else Log("Added a helper binding to the running runtime.");
    return ERROR_SUCCESS;
}
}

// Called on a thread created by the worker, never from DllMain.
#ifdef _M_IX86
#pragma comment(linker, "/export:Start=_Start@4")
#endif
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
