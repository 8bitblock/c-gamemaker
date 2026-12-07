#define BTD6_ADAPTER_SELFTEST
#include "../adapter.cpp"
#include <iostream>

namespace {
int assertions{};
void check(bool value,const char* message) {++assertions;if(!value)throw std::runtime_error(message);}
template<class Work> void rejects(Work&& work,const char* message) {bool threw=false;try{work();}catch(...){threw=true;}check(threw,message);}
struct FakeType {int kind;bool byref;};
struct FakeMethod {const char* name;uint32_t flags;FakeType result;std::vector<FakeType> parameters;};
btd6::Api fake_api() {
    btd6::Api value{};
    value.method_get_name=[](const btd6::Method* method){return reinterpret_cast<const FakeMethod*>(method)->name;};
    value.method_get_flags=[](const btd6::Method* method,uint32_t*){return reinterpret_cast<const FakeMethod*>(method)->flags;};
    value.method_get_param_count=[](const btd6::Method* method){return static_cast<uint32_t>(reinterpret_cast<const FakeMethod*>(method)->parameters.size());};
    value.method_get_return_type=[](const btd6::Method* method){return reinterpret_cast<const btd6::Type*>(&reinterpret_cast<const FakeMethod*>(method)->result);};
    value.method_get_param=[](const btd6::Method* method,uint32_t index){return reinterpret_cast<const btd6::Type*>(&reinterpret_cast<const FakeMethod*>(method)->parameters.at(index));};
    value.type_get_type=[](const btd6::Type* type){return reinterpret_cast<const FakeType*>(type)->kind;};
    value.type_is_byref=[](const btd6::Type* type){return reinterpret_cast<const FakeType*>(type)->byref;};return value;
}
volatile int fixture_adjustment=3;
__declspec(noinline) int fixture(int value) {int result=value*2;result+=fixture_adjustment;if(value<0)result-=fixture_adjustment;return result;}
using Fixture=int(*)(int);Fixture original_fixture{};
__declspec(noinline) int hooked_fixture(int value) {return original_fixture(value)+11;}
}

int main() {
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        check(btd6::hex_bytes("004AFF")==std::vector<unsigned char>{0,74,255},"Hex bytes");rejects([]{btd6::hex_bytes("001");},"Odd hex rejected");rejects([]{btd6::hex_bytes("GG");},"Bad hex rejected");
        ts::JsonObject arguments;btd6::insert(arguments,L"value",L"42.125");check(btd6::argument(arguments,L"value",0,100)==42.125,"Numeric value preserved");
        for(const wchar_t* value:{L"nan",L"inf",L"1x",L"-1",L"101",L""}){btd6::insert(arguments,L"value",value);rejects([&]{btd6::argument(arguments,L"value",0,100);},"Invalid numeric argument rejected");}
        check(btd6::number(1155)==L"1155","Integer-valued double formatting");check(btd6::number(0.5)==L"0.5","Fraction formatting");rejects([]{btd6::number(std::numeric_limits<double>::infinity());},"Infinite result rejected");
        auto api=fake_api();FakeMethod method{"GetCash",0x86,{13,false},{{8,false}}};auto pointer=reinterpret_cast<const btd6::Method*>(&method);
        check(btd6::signature(api,pointer,"GetCash",13,{8},0x86),"Exact signature");
        check(!btd6::signature(api,pointer,"SetCash",13,{8},0x86),"Name mismatch");check(!btd6::signature(api,pointer,"GetCash",12,{8},0x86),"Return type mismatch");
        check(!btd6::signature(api,pointer,"GetCash",13,{},0x86),"Parameter count mismatch");check(!btd6::signature(api,pointer,"GetCash",13,{13},0x86),"Parameter type mismatch");
        check(!btd6::signature(api,pointer,"GetCash",13,{8},0x96),"Static flags mismatch");method.parameters[0].byref=true;check(!btd6::signature(api,pointer,"GetCash",13,{8},0x86),"By-ref parameter mismatch");
        method.parameters[0].byref=false;method.result.byref=true;check(!btd6::signature(api,pointer,"GetCash",13,{8},0x86),"By-ref result mismatch");
        std::filesystem::path temporary=std::filesystem::temp_directory_path()/(L"btd6-adapter-selftest-"+std::to_wstring(GetCurrentProcessId())+L".txt");
        {std::ofstream file(temporary,std::ios::binary);file<<"abc";}
        check(btd6::hash_files({temporary})==L"BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD","Actual SHA-256");
        rejects([&]{btd6::hash_files({temporary,temporary.wstring()+L".missing"});},"Failed hash cleans up live provider buffer");std::filesystem::remove(temporary);
        rejects([]{btd6::read_pointer(nullptr);},"Null metadata pointer rejected");
        auto inspect=ts::execute(L"inspect",ts::JsonObject());check(!inspect.GetNamedBoolean(L"success"),"Inspection outside game update thread fails closed");
        auto describe=ts::execute(L"$describe",ts::JsonObject());check(describe.GetNamedBoolean(L"success"),"Diagnostic result serializes");
        check(MH_Initialize()==MH_OK,"MinHook initializes");check(MH_CreateHook(reinterpret_cast<void*>(&fixture),reinterpret_cast<void*>(&hooked_fixture),reinterpret_cast<void**>(&original_fixture))==MH_OK,"Fixture hook creates");
        check(MH_EnableHook(reinterpret_cast<void*>(&fixture))==MH_OK,"Fixture hook enables");volatile Fixture call=&fixture;check(call(4)==22,"Actual fixture detour and original execute");
        check(MH_DisableHook(reinterpret_cast<void*>(&fixture))==MH_OK,"Fixture hook disables");check(call(4)==11,"Original fixture restored");check(MH_RemoveHook(reinterpret_cast<void*>(&fixture))==MH_OK,"Fixture hook removes");check(MH_Uninitialize()==MH_OK,"MinHook uninitializes");
        std::cout<<assertions<<" assertions passed. Real native hook fixture exercised; no game process attached or modified.\n";return 0;
    }catch(const std::exception& error){std::cerr<<error.what()<<"\n";return 1;}
}
