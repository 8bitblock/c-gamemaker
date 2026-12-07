#include "AttachRequest.h"
#include <psapi.h>
#include <algorithm>
#include <cerrno>
#include <cstdint>
#include <cwchar>
#include <iomanip>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

constexpr DWORD WaitMilliseconds = 10000;
constexpr uint64_t FileTimeEpochTicks = 504911232000000000ULL;

class WinHandle
{
    HANDLE value = nullptr;
public:
    explicit WinHandle(HANDLE handle = nullptr) : value(handle) { }
    ~WinHandle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    WinHandle(const WinHandle&) = delete;
    WinHandle& operator=(const WinHandle&) = delete;
    HANDLE Get() const { return value; }
};

[[noreturn]] void Fail(const char* operation)
{
    throw std::runtime_error(std::string(operation) + " (Windows error " + std::to_string(GetLastError()) + ").");
}

std::wstring FullPath(const wchar_t* value)
{
    if (!value || !*value || wcslen(value) >= AttachPathCharacters - 1) throw std::runtime_error("An attachment path is missing or too long.");
    std::vector<wchar_t> buffer(AttachPathCharacters);
    DWORD count = GetFullPathNameW(value, static_cast<DWORD>(buffer.size()), buffer.data(), nullptr);
    if (!count || count >= buffer.size()) Fail("Cannot resolve attachment path");
    // No relative paths, device paths, alternate streams, or files on a network share.
    if (wcslen(value) < 3 || value[1] != L':' || (value[2] != L'\\' && value[2] != L'/') ||
        wcschr(value + 2, L':') || wcsncmp(value, L"\\\\", 2) == 0)
        throw std::runtime_error("Attachment paths must be absolute local drive paths.");
    return std::wstring(buffer.data(), count);
}

uint64_t Number(const wchar_t* text)
{
    if (!text || !*text || *text == L'-' || *text == L'+') throw std::runtime_error("Invalid process identity number.");
    wchar_t* end = nullptr; errno = 0;
    const auto value = _wcstoui64(text, &end, 10);
    if (errno == ERANGE || !end || *end) throw std::runtime_error("Invalid process identity number.");
    return value;
}

bool SamePath(const std::wstring& left, const std::wstring& right) { return _wcsicmp(left.c_str(), right.c_str()) == 0; }

void RequireIdentity(HANDLE process, uint64_t started, const std::wstring& executable)
{
    if (WaitForSingleObject(process, 0) != WAIT_TIMEOUT) throw std::runtime_error("The selected process has exited.");
    FILETIME created{}, exited{}, kernel{}, user{};
    if (!GetProcessTimes(process, &created, &exited, &kernel, &user)) Fail("Cannot read process identity");
    ULARGE_INTEGER time{}; time.LowPart = created.dwLowDateTime; time.HighPart = created.dwHighDateTime;
    if (time.QuadPart + FileTimeEpochTicks != started) throw std::runtime_error("The process start time changed. Attach to the current process instance.");
    std::vector<wchar_t> name(AttachPathCharacters); DWORD size = static_cast<DWORD>(name.size());
    if (!QueryFullProcessImageNameW(process, 0, name.data(), &size)) Fail("Cannot read target executable path");
    if (!SamePath(executable, std::wstring(name.data(), size))) throw std::runtime_error("The target executable does not match the attached process.");
    BOOL wow64 = FALSE;
    if (!IsWow64Process(process, &wow64)) Fail("Cannot read target architecture");
    if (!wow64) throw std::runtime_error("This attachment component requires an x86 game running on 64-bit Windows.");
}

struct Module { HMODULE address; DWORD size; std::wstring path; };
std::vector<Module> Modules(HANDLE process)
{
    DWORD required = 0;
    std::vector<HMODULE> handles(256);
    if (!EnumProcessModulesEx(process, handles.data(), static_cast<DWORD>(handles.size() * sizeof(HMODULE)), &required, LIST_MODULES_32BIT))
        Fail("Cannot inspect target modules");
    if (required > 16384 * sizeof(HMODULE)) throw std::runtime_error("The target module list exceeds its supported size.");
    if (required > handles.size() * sizeof(HMODULE))
    {
        handles.resize(required / sizeof(HMODULE));
        if (!EnumProcessModulesEx(process, handles.data(), required, &required, LIST_MODULES_32BIT) || required > handles.size() * sizeof(HMODULE))
            Fail("Target modules changed during attachment");
    }
    handles.resize(required / sizeof(HMODULE));
    std::vector<Module> result;
    for (auto module : handles)
    {
        std::vector<wchar_t> path(AttachPathCharacters);
        const DWORD count = GetModuleFileNameExW(process, module, path.data(), static_cast<DWORD>(path.size()));
        MODULEINFO information{};
        if (!count || count >= path.size() || !GetModuleInformation(process, module, &information, sizeof(information)))
            Fail("Cannot verify target module identity");
        result.push_back({module, information.SizeOfImage, std::wstring(path.data(), count)});
    }
    return result;
}

Module FindModule(HANDLE process, const std::wstring& path, bool optional = false)
{
    const auto modules = Modules(process);
    const auto found = std::find_if(modules.begin(), modules.end(), [&](const Module& item) { return SamePath(item.path, path); });
    if (found != modules.end()) return *found;
    if (optional) return {nullptr, 0, L""};
    throw std::runtime_error("The exact required module is not present in the target process.");
}

void* RemoteSystemFunction(HANDLE process, const char* function)
{
    auto local = GetProcAddress(GetModuleHandleW(L"kernel32.dll"), function);
    if (!local) Fail("Cannot resolve system function");
    HMODULE owner = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<const wchar_t*>(local), &owner)) Fail("Cannot identify system function module");
    std::vector<wchar_t> path(AttachPathCharacters);
    const DWORD count = GetModuleFileNameW(owner, path.data(), static_cast<DWORD>(path.size()));
    if (!count || count >= path.size()) Fail("Cannot identify system module path");
    const auto remote = FindModule(process, std::wstring(path.data(), count));
    const auto offset = reinterpret_cast<uintptr_t>(local) - reinterpret_cast<uintptr_t>(owner);
    if (offset >= remote.size) throw std::runtime_error("The system function is outside the verified target module.");
    return reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(remote.address) + offset);
}

class RemoteMemory
{
    HANDLE process;
    void* address;
    bool release = true;
public:
    RemoteMemory(HANDLE target, const void* data, SIZE_T size) : process(target), address(nullptr)
    {
        address = VirtualAllocEx(process, nullptr, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (!address) Fail("Cannot allocate attachment request");
        SIZE_T written = 0;
        if (!WriteProcessMemory(process, address, data, size, &written) || written != size)
        { VirtualFreeEx(process, address, 0, MEM_RELEASE); address = nullptr; Fail("Cannot copy attachment request"); }
    }
    ~RemoteMemory() { if (address && release) VirtualFreeEx(process, address, 0, MEM_RELEASE); }
    void* Address() const { return address; }
    void Retain() { release = false; }
    void MakeExecutable(SIZE_T size)
    {
        DWORD previous = 0;
        if (!VirtualProtectEx(process, address, size, PAGE_EXECUTE_READ, &previous) || !FlushInstructionCache(process, address, size))
            Fail("Cannot prepare the bounded native loader entry");
    }
    void Read(void* target, SIZE_T size) const
    {
        SIZE_T read = 0;
        if (!ReadProcessMemory(process, address, target, size, &read) || read != size) Fail("Cannot read attachment result");
    }
};

DWORD RunThread(HANDLE process, void* function, RemoteMemory& parameter, uint64_t started, const std::wstring& executable, RemoteMemory* codeMemory = nullptr)
{
    RequireIdentity(process, started, executable);
    WinHandle thread(CreateRemoteThread(process, nullptr, 0, reinterpret_cast<LPTHREAD_START_ROUTINE>(function), parameter.Address(), 0, nullptr));
    if (!thread.Get()) Fail("Cannot start attachment thread");
    const DWORD waited = WaitForSingleObject(thread.Get(), WaitMilliseconds);
    if (waited != WAIT_OBJECT_0)
    {
        // The target may still be executing. Never free its request, terminate its
        // thread, or unload its bridge while the outcome is unknown.
        parameter.Retain();
        if (codeMemory) codeMemory->Retain();
        throw std::runtime_error("Attachment did not finish within 10 seconds; its target thread may still be completing. No automatic retry was performed.");
    }
    DWORD result = 0;
    if (!GetExitCodeThread(thread.Get(), &result)) Fail("Cannot read attachment thread result");
    RequireIdentity(process, started, executable);
    return result;
}

DWORD LoadNativeBridge(HANDLE process, const std::wstring& path, uint64_t started, const std::wstring& executable)
{
    struct LoaderRequest
    {
        uintptr_t loadLibrary, lastError, fileAttributes;
        DWORD module, loaderError, attributes, attributeError;
        wchar_t path[AttachPathCharacters];
    };
    static_assert(offsetof(LoaderRequest, path) == 28, "The loader entry requires the exact x86 request layout.");
    auto request = std::make_unique<LoaderRequest>();
    request->loadLibrary = reinterpret_cast<uintptr_t>(RemoteSystemFunction(process, "LoadLibraryW"));
    request->lastError = reinterpret_cast<uintptr_t>(RemoteSystemFunction(process, "GetLastError"));
    request->fileAttributes = reinterpret_cast<uintptr_t>(RemoteSystemFunction(process, "GetFileAttributesW"));
    wcscpy_s(request->path, path.c_str());
    // Fixed x86 stdcall entry: preserve EBX/EBP, read attributes and their error,
    // call LoadLibraryW, capture GetLastError on that same thread, return HMODULE.
    // No imported addresses or user-provided instructions are embedded in code.
    static const unsigned char loader[] = {
        0x55, 0x8b,0xec, 0x53, 0x8b,0x5d,0x08,
        0x8d,0x43,0x1c, 0x50, 0xff,0x53,0x08, 0x89,0x43,0x14,
        0xff,0x53,0x04, 0x89,0x43,0x18,
        0x8d,0x43,0x1c, 0x50, 0xff,0x13, 0x89,0x43,0x0c,
        0xff,0x53,0x04, 0x89,0x43,0x10, 0x8b,0x43,0x0c,
        0x5b, 0x8b,0xe5, 0x5d, 0xc2,0x04,0x00
    };
    RemoteMemory parameter(process, request.get(), sizeof(LoaderRequest));
    RemoteMemory code(process, loader, sizeof(loader));
    code.MakeExecutable(sizeof(loader));
    const DWORD loaded = RunThread(process, code.Address(), parameter, started, executable, &code);
    parameter.Read(request.get(), sizeof(LoaderRequest));
    if (loaded != request->module) throw std::runtime_error("The native loader did not return a consistent result.");
    if (!loaded) throw std::runtime_error("The target could not load the native attachment bridge (target Windows error " +
        std::to_string(request->loaderError) + "; file attributes " + std::to_string(request->attributes) +
        (request->attributes == INVALID_FILE_ATTRIBUTES ? "; file access error " + std::to_string(request->attributeError) : "") + ").");
    return loaded;
}

int wmain(int argc, wchar_t** argv)
{
    try
    {
        const bool probeBridge = argc == 7 && wcscmp(argv[6], L"--probe-bridge") == 0;
        if (argc != 6 && !probeBridge) throw std::runtime_error("Usage: TrainerStudio.ClrAttach.exe <pid> <startedUtcTicks> <exactExePath> <bootstrapDllPath> <runtimeRoot> [--probe-bridge]");
        const uint64_t processNumber = Number(argv[1]), started = Number(argv[2]);
        if (processNumber == 0 || processNumber > MAXDWORD || started < FileTimeEpochTicks) throw std::runtime_error("Invalid process identity.");
        const DWORD pid = static_cast<DWORD>(processNumber);
        const auto executable = FullPath(argv[3]), bootstrap = FullPath(argv[4]), runtimeRoot = FullPath(argv[5]);
        const DWORD folderAttributes = GetFileAttributesW(runtimeRoot.c_str());
        if (folderAttributes == INVALID_FILE_ATTRIBUTES || !(folderAttributes & FILE_ATTRIBUTE_DIRECTORY)) throw std::runtime_error("The runtime folder does not exist.");
        std::vector<wchar_t> self(AttachPathCharacters);
        const DWORD selfCount = GetModuleFileNameW(nullptr, self.data(), static_cast<DWORD>(self.size()));
        if (!selfCount || selfCount >= self.size()) Fail("Cannot identify attachment executable");
        const std::wstring selfPath(self.data(), selfCount);
        const auto bridgePath = selfPath.substr(0, selfPath.find_last_of(L"\\/")) + L"\\TrainerStudio.ClrAttach.Native.dll";
        // Pin the exact input files against replacement while remote loading runs.
        WinHandle bootstrapFile(CreateFileW(bootstrap.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
        if (bootstrapFile.Get() == INVALID_HANDLE_VALUE) Fail("Cannot pin the managed attachment bootstrap");
        WinHandle bridgeFile(CreateFileW(bridgePath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
        if (bridgeFile.Get() == INVALID_HANDLE_VALUE) Fail("Cannot pin the native attachment bridge");
        WinHandle process(OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ | SYNCHRONIZE, FALSE, pid));
        if (!process.Get()) Fail("Cannot open the selected process for runtime attachment");
        RequireIdentity(process.Get(), started, executable);
        std::vector<wchar_t> windows(AttachPathCharacters);
        const DWORD windowsCount = GetWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
        if (!windowsCount || windowsCount >= windows.size()) Fail("Cannot identify the Windows CLR location");
        // Do not load the bridge into a native process or start a new CLR. The
        // process must already contain the installed 32-bit CLR v4 runtime.
        const auto frameworkPath = std::wstring(windows.data(), windowsCount) + L"\\Microsoft.NET\\Framework\\v4.0.30319\\clr.dll";
        if (!FindModule(process.Get(), frameworkPath, true).address)
            throw std::runtime_error("The selected process does not have the installed x86 CLR v4 runtime loaded.");

        HMODULE localBridge = LoadLibraryExW(bridgePath.c_str(), nullptr, DONT_RESOLVE_DLL_REFERENCES);
        if (!localBridge) Fail("Cannot inspect the native attachment bridge");
        const auto exportAddress = GetProcAddress(localBridge, "Start");
        const auto exportOffset = reinterpret_cast<uintptr_t>(exportAddress) - reinterpret_cast<uintptr_t>(localBridge);
        FreeLibrary(localBridge);
        if (!exportAddress) throw std::runtime_error("The native bridge has no Start export.");

        auto bridge = FindModule(process.Get(), bridgePath, true);
        if (!bridge.address)
        {
            const DWORD loaded = LoadNativeBridge(process.Get(), bridgePath, started, executable);
            bridge = FindModule(process.Get(), bridgePath);
            if (reinterpret_cast<uintptr_t>(bridge.address) != loaded) throw std::runtime_error("The loaded native bridge identity did not match the exact expected module.");
        }
        if (exportOffset >= bridge.size) throw std::runtime_error("The native bridge entry is outside its verified image.");
        if (probeBridge)
        {
            std::cout << "{\"success\":true,\"pid\":" << pid << ",\"bridgeLoaded\":true,\"bootstrapInvoked\":false}" << std::endl;
            return 0;
        }
        auto request = std::make_unique<AttachRequest>();
        request->magic = AttachMagic; request->size = sizeof(AttachRequest); request->result = E_PENDING; request->managedResult = MAXDWORD;
        wcscpy_s(request->bootstrap, bootstrap.c_str()); wcscpy_s(request->runtimeRoot, runtimeRoot.c_str());
        RemoteMemory data(process.Get(), request.get(), sizeof(AttachRequest));
        const DWORD exitCode = RunThread(process.Get(), reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(bridge.address) + exportOffset), data, started, executable);
        data.Read(request.get(), sizeof(AttachRequest));
        const bool success = exitCode == ERROR_SUCCESS && request->stage == 3 && SUCCEEDED(request->result) && request->managedResult == 0;
        std::cout << "{\"success\":" << (success ? "true" : "false") << ",\"pid\":" << pid << ",\"stage\":" << request->stage
            << ",\"hresult\":\"0x" << std::hex << std::setw(8) << std::setfill('0') << static_cast<uint32_t>(request->result)
            << "\",\"managedResult\":" << std::dec << request->managedResult << "}" << std::endl;
        if (!success) throw std::runtime_error("The managed attachment bootstrap refused or failed initialization. Inspect the attachment result and runtime log.");
        return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << std::endl; return 1; }
}
