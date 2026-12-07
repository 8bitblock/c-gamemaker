#include "AttachRequest.h"
#include <metahost.h>

template<class T> class ComPointer
{
    T* value = nullptr;
public:
    ~ComPointer() { if (value) value->Release(); }
    T** Put() { return &value; }
    T* operator->() const { return value; }
};

// Called on a separately created thread, never from the loader lock/DllMain.
extern "C" DWORD WINAPI Start(void* parameter)
{
    auto request = static_cast<AttachRequest*>(parameter);
    if (!request || request->magic != AttachMagic || request->size != sizeof(AttachRequest)) return ERROR_INVALID_PARAMETER;
    request->managedResult = MAXDWORD;
    request->result = E_PENDING;
    InterlockedExchange(&request->stage, 1);

    ComPointer<ICLRMetaHost> meta;
    ComPointer<ICLRRuntimeInfo> info;
    ComPointer<ICLRRuntimeHost> host;
    HRESULT hr = CLRCreateInstance(CLSID_CLRMetaHost, IID_ICLRMetaHost, reinterpret_cast<void**>(meta.Put()));
    if (SUCCEEDED(hr)) hr = meta->GetRuntime(L"v4.0.30319", IID_ICLRRuntimeInfo, reinterpret_cast<void**>(info.Put()));
    BOOL loaded = FALSE, started = FALSE;
    DWORD flags = 0;
    if (SUCCEEDED(hr)) hr = info->IsLoaded(GetCurrentProcess(), &loaded);
    if (SUCCEEDED(hr) && !loaded) hr = HRESULT_FROM_WIN32(ERROR_NOT_READY);
    if (SUCCEEDED(hr)) hr = info->IsStarted(&started, &flags);
    if (SUCCEEDED(hr) && !started) hr = HRESULT_FROM_WIN32(ERROR_NOT_READY);
    if (SUCCEEDED(hr)) hr = info->GetInterface(CLSID_CLRRuntimeHost, IID_ICLRRuntimeHost, reinterpret_cast<void**>(host.Put()));
    if (SUCCEEDED(hr))
    {
        InterlockedExchange(&request->stage, 2);
        // This bootstrap queues the long-running provider and returns promptly.
        // Calling the provider's dispatcher loop here would never complete.
        hr = host->ExecuteInDefaultAppDomain(request->bootstrap,
            L"TrainerStudio.ClrAttach.Bootstrap", L"Start", request->runtimeRoot, &request->managedResult);
    }
    request->result = hr;
    InterlockedExchange(&request->stage, 3);
    return SUCCEEDED(hr) && request->managedResult == 0 ? ERROR_SUCCESS : ERROR_DLL_INIT_FAILED;
}

BOOL WINAPI DllMain(HINSTANCE, DWORD, void*) { return TRUE; }
