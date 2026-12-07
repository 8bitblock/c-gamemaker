// Owned stand-in for a Unity Mono player, used only by the attached Mono runtime test.
// It embeds a Unity MonoBleedingEdge runtime read-only from a given folder, loads an owned
// fixture assembly, and runs its Update on the thread that owns a "UnityWndClass" window,
// pumping that window's messages between frames the way Unity's player loop does.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <string>

namespace {
struct MonoDomain; struct MonoAssembly; struct MonoImage; struct MonoClass; struct MonoMethod; struct MonoObject;
std::string Utf8(const wchar_t* text)
{
    int size = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
    std::string output(static_cast<size_t>(size > 0 ? size - 1 : 0), '\0');
    if (size > 1) WideCharToMultiByte(CP_UTF8, 0, text, -1, output.data(), size, nullptr, nullptr);
    return output;
}
template <typename T> T Export(HMODULE module, const char* name)
{
    auto address = reinterpret_cast<T>(GetProcAddress(module, name));
    if (!address) ExitProcess(10);
    return address;
}
LRESULT CALLBACK Procedure(HWND window, UINT message, WPARAM first, LPARAM second) { return DefWindowProcW(window, message, first, second); }
}

// Host.exe <mono runtime dll> <Managed folder> <Mono etc folder> <fixture assembly> <ready file>
// The host exits when the test deletes the ready file.
int wmain(int argc, wchar_t** argv)
{
    if (argc != 6) return 2;
    HMODULE mono = LoadLibraryW(argv[1]);
    if (!mono) return 3;
    auto setDirs = Export<void (*)(const char*, const char*)>(mono, "mono_set_dirs");
    auto setAssembliesPath = Export<void (*)(const char*)>(mono, "mono_set_assemblies_path");
    auto jitInit = Export<MonoDomain* (*)(const char*, const char*)>(mono, "mono_jit_init_version");
    auto jitCleanup = Export<void (*)(MonoDomain*)>(mono, "mono_jit_cleanup");
    auto open = Export<MonoAssembly* (*)(MonoDomain*, const char*)>(mono, "mono_domain_assembly_open");
    auto image = Export<MonoImage* (*)(MonoAssembly*)>(mono, "mono_assembly_get_image");
    auto classFromName = Export<MonoClass* (*)(MonoImage*, const char*, const char*)>(mono, "mono_class_from_name");
    auto method = Export<MonoMethod* (*)(MonoClass*, const char*, int)>(mono, "mono_class_get_method_from_name");
    auto invoke = Export<MonoObject* (*)(MonoMethod*, void*, void**, MonoObject**)>(mono, "mono_runtime_invoke");
    std::string managed = Utf8(argv[2]), etc = Utf8(argv[3]), fixture = Utf8(argv[4]);
    setDirs(managed.c_str(), etc.c_str());
    setAssembliesPath(managed.c_str());
    MonoDomain* domain = jitInit("Unity Root Domain", "v4.0.30319");
    if (!domain) return 4;
    MonoAssembly* assembly = open(domain, fixture.c_str());
    if (!assembly) return 5;
    MonoClass* game = classFromName(image(assembly), "Fixture", "Game");
    MonoMethod* initialize = game ? method(game, "Initialize", 0) : nullptr;
    MonoMethod* update = game ? method(game, "Update", 0) : nullptr;
    if (!initialize || !update) return 6;
    MonoObject* exception = nullptr;
    invoke(initialize, nullptr, nullptr, &exception);
    if (exception) return 7;

    WNDCLASSW type{};
    type.lpfnWndProc = Procedure; type.hInstance = GetModuleHandleW(nullptr); type.lpszClassName = L"UnityWndClass";
    if (!RegisterClassW(&type)) return 8;
    // Never shown, so the test does not take focus or appear on screen.
    HWND window = CreateWindowExW(0, L"UnityWndClass", L"Trainer Studio Mono attach fixture", WS_OVERLAPPEDWINDOW, 0, 0, 320, 240, nullptr, nullptr, type.hInstance, nullptr);
    if (!window) return 9;
    HANDLE ready = CreateFileW(argv[5], GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (ready == INVALID_HANDLE_VALUE) return 11;
    CloseHandle(ready);
    while (GetFileAttributesW(argv[5]) != INVALID_FILE_ATTRIBUTES)
    {
        MSG message;
        while (PeekMessageW(&message, window, 0, 0, PM_REMOVE)) { TranslateMessage(&message); DispatchMessageW(&message); }
        invoke(update, nullptr, nullptr, &exception);
        if (exception) return 12;
        Sleep(16);
    }
    // Real players keep dispatching window messages after destroying the script domain.
    // A loader that calls a stale MonoMethod here crashes the host during ordinary shutdown.
    jitCleanup(domain);
    ULONGLONG deadline = GetTickCount64() + 250;
    while (GetTickCount64() < deadline)
    {
        MSG message;
        while (PeekMessageW(&message, window, 0, 0, PM_REMOVE)) { TranslateMessage(&message); DispatchMessageW(&message); }
        Sleep(4);
    }
    return 0;
}
