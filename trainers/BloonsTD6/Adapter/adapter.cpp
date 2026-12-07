#include "trainer_adapter.hpp"
#include "il2cpp.hpp"
#include "build_profile.hpp"
#include <MinHook.h>
#include <bcrypt.h>
#include <roapi.h>
#include <atomic>
#include <array>
#include <charconv>
#include <cmath>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <limits>
#include <mutex>
#include <sstream>

namespace btd6 {
using ts::JsonObject; using ts::JsonArray; using ts::JsonValue;
static HMODULE own_module{},game_module{};
static Api api{};
static Class *ingame_class{},*bridge_class{},*simulation_class{};
static Field *instance_field{},*bridge_field{},*coop_field{},*simulation_field{};
static const Method *update_method{},*cash_method{},*health_method{},*shield_method{},*set_cash_method{},*set_health_method{};
using update_function=void(__fastcall*)(Object*,const Method*);
static update_function original_update{};
static std::atomic<DWORD> update_thread{};
static std::atomic_bool transport_ready{},hook_ready{};
static std::filesystem::path own_directory,status_path;
static std::mutex status_mutex;
static JsonObject verified_metadata{nullptr};

static std::wstring module_path(HMODULE module) {
    std::wstring path(32768,L'\0'); auto count=GetModuleFileNameW(module,path.data(),static_cast<DWORD>(path.size()));
    if(!count||count==path.size())throw std::runtime_error("Unable to read the loaded module path.");path.resize(count);return path;
}
static std::wstring hash_files(const std::vector<std::filesystem::path>& files) {
    BCRYPT_ALG_HANDLE algorithm{};BCRYPT_HASH_HANDLE hash{};std::vector<unsigned char> state;
    if(BCryptOpenAlgorithmProvider(&algorithm,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0)throw std::runtime_error("SHA-256 provider unavailable.");
    try {
        DWORD size{},read{};if(BCryptGetProperty(algorithm,BCRYPT_OBJECT_LENGTH,reinterpret_cast<PUCHAR>(&size),sizeof(size),&read,0)<0)throw std::runtime_error("SHA-256 size unavailable.");
        state.resize(size);std::array<unsigned char,32> digest{};std::array<char,65536> buffer{};
        if(BCryptCreateHash(algorithm,&hash,state.data(),size,nullptr,0,0)<0)throw std::runtime_error("SHA-256 creation failed.");
        for(const auto& path:files) {
            std::ifstream input(path,std::ios::binary);if(!input)throw std::runtime_error("A required target module cannot be read.");
            while(input) {input.read(buffer.data(),buffer.size());auto count=input.gcount();if(count>0&&BCryptHashData(hash,reinterpret_cast<PUCHAR>(buffer.data()),static_cast<ULONG>(count),0)<0)throw std::runtime_error("SHA-256 read failed.");}
            if(!input.eof())throw std::runtime_error("A target module changed or became unreadable during verification.");
        }
        if(BCryptFinishHash(hash,digest.data(),static_cast<ULONG>(digest.size()),0)<0)throw std::runtime_error("SHA-256 finalization failed.");
        BCryptDestroyHash(hash);hash=nullptr;BCryptCloseAlgorithmProvider(algorithm,0);algorithm=nullptr;
        const wchar_t* hex=L"0123456789ABCDEF";std::wstring text;for(auto value:digest){text+=hex[value>>4];text+=hex[value&15];}return text;
    }catch(...){if(hash)BCryptDestroyHash(hash);if(algorithm)BCryptCloseAlgorithmProvider(algorithm,0);throw;}
}
static void verify_build() {
    std::filesystem::path executable=module_path(nullptr),assembly=module_path(game_module),unity=module_path(GetModuleHandleW(L"UnityPlayer.dll"));
    if(_wcsicmp(executable.filename().c_str(),L"BloonsTD6.exe")!=0)throw std::runtime_error("This adapter only supports BloonsTD6.exe.");
    if(!std::filesystem::equivalent(executable.parent_path(),assembly.parent_path())||!std::filesystem::equivalent(executable.parent_path(),unity.parent_path()))throw std::runtime_error("Game modules are not beside the target executable.");
    auto companion=executable;companion.replace_extension(L".dll");if(std::filesystem::exists(companion))throw std::runtime_error("This build unexpectedly contains a same-name companion assembly.");
    if(hash_files({executable})!=executable_hash||hash_files({unity})!=unity_hash||hash_files({assembly})!=assembly_hash||hash_files({executable,unity,assembly})!=target_hash)
        throw std::runtime_error("This adapter was built for a different game build. No hook was installed.");
}
static void* read_pointer(const void* address) {
    MEMORY_BASIC_INFORMATION region{};
    if(!address||!VirtualQuery(address,&region,sizeof(region))||region.State!=MEM_COMMIT||(region.Protect&(PAGE_GUARD|PAGE_NOACCESS))||
        reinterpret_cast<uintptr_t>(address)+sizeof(void*)>reinterpret_cast<uintptr_t>(region.BaseAddress)+region.RegionSize)throw std::runtime_error("Runtime metadata pointer is unreadable.");
    void* value{};std::memcpy(&value,address,sizeof(value));return value;
}
static std::vector<unsigned char> hex_bytes(const std::string& text) {
    if(text.size()%2)throw std::runtime_error("Invalid expected code bytes.");std::vector<unsigned char> bytes;
    for(size_t index=0;index<text.size();index+=2) {unsigned int value{};auto parsed=std::from_chars(text.data()+index,text.data()+index+2,value,16);if(parsed.ec!=std::errc()||parsed.ptr!=text.data()+index+2)throw std::runtime_error("Invalid expected code bytes.");bytes.push_back(static_cast<unsigned char>(value));}return bytes;
}
static void verify_code(void* pointer,unsigned long long rva,const char* prologue) {
    if(pointer!=reinterpret_cast<unsigned char*>(game_module)+rva)throw std::runtime_error("The resolved method address differs from the inspected build.");
    auto expected=hex_bytes(prologue);MEMORY_BASIC_INFORMATION region{};
    if(!VirtualQuery(pointer,&region,sizeof(region))||region.State!=MEM_COMMIT||!(region.Protect&(PAGE_EXECUTE|PAGE_EXECUTE_READ|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY))||
        (region.Protect&PAGE_GUARD)||reinterpret_cast<uintptr_t>(pointer)+expected.size()>reinterpret_cast<uintptr_t>(region.BaseAddress)+region.RegionSize||
        std::memcmp(pointer,expected.data(),expected.size())!=0)throw std::runtime_error("The inspected method prologue changed or is not executable.");
}
static Class* find_class(const char* space,const char* name) {
    auto domain=api.domain_get();if(!domain)throw std::runtime_error("The IL2CPP domain is not initialized.");
    size_t count{};auto assemblies=api.domain_get_assemblies(domain,&count);if(!assemblies||count>4096)throw std::runtime_error("Unexpected IL2CPP assembly list.");Class* found{};
    for(size_t index=0;index<count;++index)if(auto klass=api.class_from_name(api.assembly_get_image(assemblies[index]),space,name)) {
        if(found&&found!=klass)throw std::runtime_error("The runtime contains ambiguous game classes.");found=klass;
    }
    if(!found)throw std::runtime_error(std::string("Required game class is unavailable: ")+space+"."+name);return found;
}
static Field* find_field(Class* klass,const char* name,size_t expectedOffset,bool isStatic) {
    auto field=api.class_get_field_from_name(klass,name);
    if(!field||api.field_get_offset(field)!=expectedOffset||((api.field_get_flags(field)&0x10)!=0)!=isStatic)throw std::runtime_error(std::string("The required game field changed: ")+name);return field;
}
static const Method* find_method(Class* klass,const char* name,int result,const std::vector<int>& parameters,uint32_t flags,unsigned long long rva,const char* prologue) {
    void* iterator{};const Method* found{};unsigned int count{};
    while(auto method=api.class_get_methods(klass,&iterator)) {
        if(++count>4096)throw std::runtime_error("Unexpected method count.");
        if(signature(api,method,name,result,parameters,flags)) {if(found)throw std::runtime_error(std::string("Ambiguous game method: ")+name);found=method;}
    }
    if(!found)throw std::runtime_error(std::string("The expected game method signature is unavailable: ")+name);
    verify_code(read_pointer(found),rva,prologue);return found;
}
static void insert(JsonObject& object,std::wstring_view key,std::wstring_view value) {object.Insert(key,JsonValue::CreateStringValue(value));}
static std::wstring number(double value) {
    if(!std::isfinite(value))throw std::runtime_error("The game returned a non-finite number.");std::array<char,64> text{};
    auto result=std::to_chars(text.data(),text.data()+text.size(),value,std::chars_format::general,std::numeric_limits<double>::max_digits10);
    if(result.ec!=std::errc())throw std::runtime_error("Numeric formatting failed.");return std::wstring(winrt::to_hstring(std::string_view(text.data(),result.ptr-text.data())));
}
static double argument(const JsonObject& values,const wchar_t* name,double minimum,double maximum) {
    auto text=winrt::to_string(values.GetNamedString(name));double value{};auto parsed=std::from_chars(text.data(),text.data()+text.size(),value);
    if(parsed.ec!=std::errc()||parsed.ptr!=text.data()+text.size()||!std::isfinite(value)||value<minimum||value>maximum)throw std::runtime_error("The action input is outside its allowed range.");return value;
}
static long long process_ticks() {
    FILETIME creation{},exit{},kernel{},user{};if(!GetProcessTimes(GetCurrentProcess(),&creation,&exit,&kernel,&user))throw std::runtime_error("Process identity unavailable.");
    ULARGE_INTEGER value{};value.LowPart=creation.dwLowDateTime;value.HighPart=creation.dwHighDateTime;return static_cast<long long>(value.QuadPart)+504911232000000000LL;
}
static const Method* active_player_method(Class* klass) {
    auto code=read_pointer(reinterpret_cast<unsigned char*>(klass)+0x4E8);
    auto method=reinterpret_cast<const Method*>(read_pointer(reinterpret_cast<unsigned char*>(klass)+0x4F0));
    if(!method||!code)throw std::runtime_error("The inspected active-player method is unavailable.");
    auto name=api.method_get_name(method);uint32_t ignored{};auto flags=api.method_get_flags(method,&ignored);
    bool ownerMatches=false;auto owner=api.method_get_class(method);
    for(auto parent=klass;parent;parent=api.class_get_parent(parent))if(parent==owner){ownerMatches=true;break;}
    if(!name||!ownerMatches||!signature(api,method,name,8,{},flags)||(flags&0x10)||read_pointer(method)!=code)
        throw std::runtime_error("The inspected active-player method could not be verified; no cash setter ran.");
    MEMORY_BASIC_INFORMATION region{};if(!VirtualQuery(code,&region,sizeof(region))||region.AllocationBase!=game_module||!(region.Protect&(PAGE_EXECUTE|PAGE_EXECUTE_READ|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY)))throw std::runtime_error("The active-player method is outside the verified game module.");
    return method;
}
static void status(const wchar_t* state,const std::wstring& message) noexcept {
    try {
        std::lock_guard lock(status_mutex);JsonObject output;insert(output,L"adapterId",adapter_id);insert(output,L"state",state);insert(output,L"message",message);
        insert(output,L"processId",std::to_wstring(GetCurrentProcessId()));insert(output,L"processStartTimeUtcTicks",std::to_wstring(process_ticks()));
        insert(output,L"expectedTargetSha256",target_hash);insert(output,L"expectedGameAssemblySha256",assembly_hash);insert(output,L"updateThread",std::to_wstring(update_thread.load()));
        output.Insert(L"hookReady",JsonValue::CreateBooleanValue(hook_ready));output.Insert(L"gameActionsExecutedAtStartup",JsonValue::CreateBooleanValue(false));
        if(verified_metadata)output.Insert(L"metadata",verified_metadata);
        auto temporary=status_path;temporary+=L".tmp";std::ofstream file(temporary,std::ios::binary|std::ios::trunc);file<<winrt::to_string(output.Stringify());file.close();
        if(!file||!MoveFileExW(temporary.c_str(),status_path.c_str(),MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH))OutputDebugStringW(L"Bloons adapter could not write its startup status.\n");
    }catch(...) {OutputDebugStringW(L"Bloons adapter status serialization failed.\n");}
}
static void metadata() {
    ingame_class=find_class("Assets.Scripts.Unity.UI_New.InGame","InGame");bridge_class=find_class("Assets.Scripts.Unity.Bridge","UnityToSimulation");simulation_class=find_class("Assets.Scripts.Simulation","Simulation");
    instance_field=find_field(ingame_class,"instance",0,true);bridge_field=find_field(ingame_class,"bridge",192,false);coop_field=find_field(ingame_class,"coopGame",224,false);simulation_field=find_field(bridge_class,"simulation",40,false);
    update_method=find_method(ingame_class,"Update",1,{},0x81,update_rva,update_prologue);
    cash_method=find_method(bridge_class,"GetCash",13,{8},0x86,0x1587AB0,"40534883EC208BC2488BD983FAFF7513488B11488B82E8040000488B92F00400");
    health_method=find_method(bridge_class,"GetHealth",12,{},0x86,0x15884B0,"4883EC28488B49284885C9741033D2E83CAA5CFF4883C428E97334F0FEE8FE9E");
    shield_method=find_method(bridge_class,"GetShield",12,{},0x86,0x1589D30,"4883EC28488B49284885C9741033D2E88C965CFF4883C428E9F31BF0FEE87E86");
    set_cash_method=find_method(bridge_class,"SetCash",1,{13,8},0x86,0x1592FE0,"4883EC28488B49284885C9740C4533C94883C428E9D7A55BFFE8D2F3E5FECCCC");
    set_health_method=find_method(bridge_class,"SetSandboxHealth",1,{12},0x86,0x15935E0,"40534883EC30488BD90F29742420488B49280F28F14885C9746C488B89980100");
    verified_metadata=JsonObject();insert(verified_metadata,L"update",L"InGame.Update(): Void; instance; RVA 0xA8E250; inspected prologue matched");
    insert(verified_metadata,L"getters",L"GetCash(Int32): Double; GetHealth(): Single; GetShield(): Single");
    insert(verified_metadata,L"setters",L"SetCash(Double,Int32): Void; SetSandboxHealth(Single): Void");
    insert(verified_metadata,L"resolution",L"Current InGame.instance -> bridge -> simulation is resolved again for each command; co-op is rejected.");
    auto player=active_player_method(bridge_class);insert(verified_metadata,L"activePlayerMethod",winrt::to_hstring(api.method_get_name(player)));
    insert(verified_metadata,L"activePlayerMethodRva",std::to_wstring(reinterpret_cast<uintptr_t>(read_pointer(player))-reinterpret_cast<uintptr_t>(game_module)));
}
struct Match {Object* game{};Object* bridge{};Object* simulation{};};
static Match current_match() {
    if(GetCurrentThreadId()!=update_thread.load())throw std::runtime_error("Game commands require the verified update thread.");
    Match match;api.field_static_get_value(instance_field,&match.game);if(!match.game||api.object_get_class(match.game)!=ingame_class)throw std::runtime_error("No active match is available.");
    Object* coop{};api.field_get_value(match.game,coop_field,&coop);if(coop)throw std::runtime_error("This adapter rejects co-op matches.");
    api.field_get_value(match.game,bridge_field,&match.bridge);if(!match.bridge||api.object_get_class(match.bridge)!=bridge_class)throw std::runtime_error("The active match bridge is unavailable or has an unexpected type.");
    api.field_get_value(match.bridge,simulation_field,&match.simulation);if(!match.simulation||api.object_get_class(match.simulation)!=simulation_class)throw std::runtime_error("The active simulation is unavailable.");return match;
}
static Object* invoke(const Method* method,Object* instance,void** arguments) {
    Object* exception{};Object* result=api.runtime_invoke(method,instance,arguments,&exception);
    if(exception)throw std::runtime_error(std::string("The game raised ")+api.class_get_name(api.object_get_class(exception))+". An action may already have started; inspect state before retrying.");return result;
}
template<typename T> static T unbox(Object* boxed,const char* expectedType) {
    if(!boxed)throw std::runtime_error("The game method returned no numeric result.");auto klass=api.object_get_class(boxed);
    if(!same(api.class_get_namespace(klass),"System")||!same(api.class_get_name(klass),expectedType))throw std::runtime_error("The game method returned an unexpected numeric type.");
    auto pointer=api.object_unbox(boxed);if(!pointer)throw std::runtime_error("The numeric result cannot be unboxed.");T value{};std::memcpy(&value,pointer,sizeof(value));return value;
}
static double cash(Object* bridge,int player=-1) {void* values[]{&player};return unbox<double>(invoke(cash_method,bridge,values),"Double");}
static double health(Object* bridge) {return static_cast<double>(unbox<float>(invoke(health_method,bridge,nullptr),"Single"));}
static double shield(Object* bridge) {return static_cast<double>(unbox<float>(invoke(shield_method,bridge,nullptr),"Single"));}
static int active_player(Object* bridge) {
    // GetCash(-1)'s inspected code obtains this exact virtual method. Never pass -1 to SetCash.
    auto method=active_player_method(api.object_get_class(bridge));
    int player=unbox<int>(invoke(method,bridge,nullptr),"Int32");if(player<0||player>255)throw std::runtime_error("The active player ID is invalid; no cash setter ran.");return player;
}
static JsonObject observation(const Match& match) {
    JsonObject values;insert(values,L"cash",number(cash(match.bridge)));insert(values,L"lives",number(health(match.bridge)));insert(values,L"shield",number(shield(match.bridge)));return values;
}
static void __fastcall update_hook(Object* instance,const Method* method) {
    original_update(instance,method);
    if(!transport_ready.load(std::memory_order_acquire))return;
    DWORD current=GetCurrentThreadId(),expected=0;
    if(update_thread.compare_exchange_strong(expected,current)) {
        HRESULT initialized=RoInitialize(RO_INIT_MULTITHREADED);
        if(FAILED(initialized)&&initialized!=RPC_E_CHANGED_MODE){transport_ready=false;status(L"failed",L"WinRT initialization on the game update thread failed.");return;}
        status(L"ready",L"Verified Update hook is pumping. No game action ran during startup.");
    }
    if(update_thread.load()!=current)return;
    // Preserve the game's normal exception behavior; only adapter dispatch is contained here.
    try {TS_Pump();}catch(...) {OutputDebugStringW(L"Bloons adapter dispatch failed.\n");}
}
static void verify_manifest() {
    std::ifstream input(own_directory/L"adapter.json",std::ios::binary);std::string raw((std::istreambuf_iterator<char>(input)),{});
    if(raw.empty()||raw.size()>4*1024*1024)throw std::runtime_error("The adapter manifest is missing or too large.");auto manifest=JsonObject::Parse(winrt::to_hstring(raw));
    if(manifest.GetNamedString(L"id")!=adapter_id||manifest.GetNamedString(L"expectedTargetSha256")!=target_hash)throw std::runtime_error("The adapter manifest identity or target build does not match this DLL.");
}
static DWORD WINAPI initialize(void*) noexcept {
    bool initializedHook=false,createdHook=false,startedSdk=false;Thread* attached{};
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);own_directory=std::filesystem::path(module_path(own_module)).parent_path();
        status_path=own_directory/(L"btd6-status."+std::to_wstring(GetCurrentProcessId())+L"."+std::to_wstring(process_ticks())+L".json");
        HMODULE pinned{};if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,reinterpret_cast<LPCWSTR>(&initialize),&pinned))throw std::runtime_error("Unable to retain the adapter for the process lifetime.");
        game_module=GetModuleHandleW(L"GameAssembly.dll");if(!game_module||!GetModuleHandleW(L"UnityPlayer.dll"))throw std::runtime_error("The required IL2CPP game modules are not loaded.");
        verify_build();verify_manifest();api.load(game_module);auto domain=api.domain_get();if(!domain)throw std::runtime_error("IL2CPP is not initialized.");attached=api.thread_attach(domain);if(!attached)throw std::runtime_error("The diagnostic thread could not attach to IL2CPP.");
        metadata();status(L"verified",L"Build, exported APIs, field metadata, method signatures, addresses, and code bytes match. No game methods have been invoked.");
        api.thread_detach(attached);attached=nullptr;
        if(MH_Initialize()!=MH_OK)throw std::runtime_error("MinHook initialization failed.");initializedHook=true;
        if(MH_CreateHook(read_pointer(update_method),reinterpret_cast<void*>(&update_hook),reinterpret_cast<void**>(&original_update))!=MH_OK)throw std::runtime_error("The verified Update function could not be hooked.");createdHook=true;
        if(!TS_Start(nullptr,(own_directory/L"adapter.json").c_str()))throw std::runtime_error("Adapter transport initialization failed.");startedSdk=true;
        transport_ready.store(true,std::memory_order_release);
        status(L"waiting-for-update",L"The verified hook is being enabled. Readiness requires an InGame.Update callback; no action ran automatically.");
        hook_ready=true;if(MH_EnableHook(read_pointer(update_method))!=MH_OK){hook_ready=false;throw std::runtime_error("The verified Update hook could not be enabled.");}
    }catch(const std::exception& error) {
        transport_ready=false;if(attached)api.thread_detach(attached);if(createdHook)MH_RemoveHook(read_pointer(update_method));if(initializedHook)MH_Uninitialize();if(startedSdk)TS_Stop();status(L"failed",std::wstring(winrt::to_hstring(error.what())));
    }catch(...) {transport_ready=false;if(attached)api.thread_detach(attached);if(createdHook)MH_RemoveHook(read_pointer(update_method));if(initializedHook)MH_Uninitialize();if(startedSdk)TS_Stop();status(L"failed",L"Adapter initialization failed; no game action ran.");}
    return 0;
}
}

namespace ts {
JsonObject execute(const std::wstring& command,const JsonObject& arguments) {
    try {
        if(command==L"$describe"||command==L"diagnostics") {
            JsonObject values;btd6::insert(values,L"state",btd6::hook_ready?L"ready":L"waiting-for-update");btd6::insert(values,L"build",btd6::target_hash);btd6::insert(values,L"mainThread",std::to_wstring(btd6::update_thread.load()));
            auto answer=result(true,L"Exact-build IL2CPP adapter; commands run on the verified game update thread.",values);JsonArray collections;JsonObject collection;btd6::insert(collection,L"id",L"match");btd6::insert(collection,L"name",L"Current single-player match");collections.Append(collection);answer.Insert(L"collections",collections);return answer;
        }
        auto match=btd6::current_match();
        if(command==L"inspect")return result(true,L"Observed the current single-player match through game getters.",btd6::observation(match));
        if(command==L"$browse") {
            if(arguments.GetNamedString(L"collection")!=L"match")return result(false,L"Unknown collection.");JsonArray entities;
            if(arguments.GetNamedString(L"offset")==L"0") {JsonObject entity;btd6::insert(entity,L"id",L"current");btd6::insert(entity,L"name",L"Current single-player match");entity.Insert(L"values",btd6::observation(match));entities.Append(entity);}
            auto answer=result(true,L"Observed current match.");answer.Insert(L"entities",entities);answer.Insert(L"hasMore",JsonValue::CreateBooleanValue(false));return answer;
        }
        JsonObject values;
        if(command==L"add-cash"||command==L"set-cash") {
            int player=btd6::active_player(match.bridge);double next=command==L"add-cash"?btd6::cash(match.bridge,player)+btd6::argument(arguments,L"amount",0,100000):btd6::argument(arguments,L"cash",0,1000000);
            if(!std::isfinite(next)||next<0||next>1000000)throw std::runtime_error("The resulting cash would exceed the supported 0..1000000 range; no setter ran.");
            void* input[]{&next,&player};btd6::invoke(btd6::set_cash_method,match.bridge,input);double observed=btd6::cash(match.bridge,player);
            if(observed!=next)throw std::runtime_error("The cash setter ran, but its readback differs from the requested value. Inspect the match before retrying; no automatic retry was made.");
            btd6::insert(values,L"cash",btd6::number(observed));
            return result(true,L"Updated the active player's match cash through the game API.",values);
        }
        if(command==L"set-lives") {
            float next=static_cast<float>(btd6::argument(arguments,L"lives",1,10000));void* input[]{&next};btd6::invoke(btd6::set_health_method,match.bridge,input);double observed=btd6::health(match.bridge);
            if(observed!=static_cast<double>(next))throw std::runtime_error("The lives setter ran, but its readback differs from the requested value. Inspect the match before retrying; no automatic retry was made.");
            btd6::insert(values,L"lives",btd6::number(observed));
            return result(true,L"Updated match lives through SetSandboxHealth. Values above the previous maximum also raise the match's maximum health.",values);
        }
        return result(false,L"Unknown game command.");
    }catch(const std::exception& error){return result(false,std::wstring(winrt::to_hstring(error.what())));}
    catch(...){return result(false,L"The game action failed; inspect the current state before retrying.");}
}
}

#ifndef BTD6_ADAPTER_SELFTEST
BOOL WINAPI DllMain(HINSTANCE instance,DWORD reason,LPVOID) {
    if(reason==DLL_PROCESS_ATTACH) {
        btd6::own_module=instance;DisableThreadLibraryCalls(instance);
        HANDLE thread=CreateThread(nullptr,0,btd6::initialize,nullptr,0,nullptr);if(thread)CloseHandle(thread);
    }
    // The DLL is pinned. Never join threads, call IL2CPP, or remove hooks under the loader lock.
    return TRUE;
}
#endif
