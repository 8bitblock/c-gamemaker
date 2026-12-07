#include "trainer_adapter.hpp"
#include <filesystem>
#include <iostream>
#include <vector>
#include <chrono>
#include <thread>

static DWORD mainThread;
static int money=100;
struct entity {std::wstring id,name;double x{},y{},z{};};
static std::vector<entity> entities{{L"player",L"Example player"}};
static int __cdecl action(const char* command,const char* arguments,char* output,int capacity) {
    using namespace ts;
    try {
        if(GetCurrentThreadId()!=mainThread)throw std::runtime_error("Wrong game thread.");
        std::string name(command);auto args=JsonObject::Parse(winrt::to_hstring(arguments));
        JsonObject values,r; r.Insert(L"success",JsonValue::CreateBooleanValue(true));r.Insert(L"message",JsonValue::CreateStringValue(L"Game action completed"));
        if(name=="addMoney") money+=std::stoi(std::wstring(args.GetNamedString(L"amount")));
        else if(name=="spawn") {int count=std::stoi(std::wstring(args.GetNamedString(L"count")));if(count<1||count>20)throw std::runtime_error("Invalid count.");for(int i=0;i<count;i++)entities.push_back({L"entity-"+std::to_wstring(entities.size()),L"Example item"});}
        else if(name=="teleport") {bool found=false;for(auto& e:entities)if(e.id==args.GetNamedString(L"entity")){e.x=std::stod(std::wstring(args.GetNamedString(L"x")));e.y=std::stod(std::wstring(args.GetNamedString(L"y")));e.z=std::stod(std::wstring(args.GetNamedString(L"z")));found=true;}if(!found)throw std::runtime_error("Entity missing.");}
        else if(name=="$describe") {JsonArray collections;JsonObject collection;collection.Insert(L"id",JsonValue::CreateStringValue(L"entities"));collection.Insert(L"name",JsonValue::CreateStringValue(L"Example entities"));collections.Append(collection);r.Insert(L"collections",collections);}
        else if(name=="$browse") {
            if(args.GetNamedString(L"collection")!=L"entities")throw std::runtime_error("Unknown collection.");
            int offset=std::stoi(std::wstring(args.GetNamedString(L"offset"))),count=std::stoi(std::wstring(args.GetNamedString(L"count")));JsonArray items;
            for(int i=offset;i<static_cast<int>(entities.size())&&i<offset+count;i++){auto& e=entities[i];JsonObject item,v;item.Insert(L"id",JsonValue::CreateStringValue(e.id));item.Insert(L"name",JsonValue::CreateStringValue(e.name));v.Insert(L"x",JsonValue::CreateStringValue(std::to_wstring(e.x)));v.Insert(L"y",JsonValue::CreateStringValue(std::to_wstring(e.y)));v.Insert(L"z",JsonValue::CreateStringValue(std::to_wstring(e.z)));item.Insert(L"values",v);items.Append(item);}
            r.Insert(L"entities",items);r.Insert(L"hasMore",JsonValue::CreateBooleanValue(entities.size()>static_cast<size_t>(offset+count)));
        } else if(name!="inspect")throw std::runtime_error("Unknown action.");
        values.Insert(L"money",JsonValue::CreateStringValue(std::to_wstring(money)));values.Insert(L"entityCount",JsonValue::CreateStringValue(std::to_wstring(entities.size())));
        values.Insert(L"x",JsonValue::CreateStringValue(std::to_wstring(entities[0].x)));values.Insert(L"y",JsonValue::CreateStringValue(std::to_wstring(entities[0].y)));values.Insert(L"z",JsonValue::CreateStringValue(std::to_wstring(entities[0].z)));r.Insert(L"values",values);
        auto text=winrt::to_string(r.Stringify());if(text.size()>=static_cast<size_t>(capacity))return 0;memcpy(output,text.c_str(),text.size()+1);return static_cast<int>(text.size());
    }catch(...){return 0;}
}
int wmain() {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);mainThread=GetCurrentThreadId();
    wchar_t path[32768];DWORD length=GetEnvironmentVariableW(L"TRAINERSTUDIO_ADAPTER_PATH",path,32768);
    if(!length || length>=32768){std::cerr<<"Launch this cooperative fixture with its adapter.\n";return 2;}
    auto library=LoadLibraryExW(path,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);if(!library)return 3;
    auto start=reinterpret_cast<int(__cdecl*)(const ts::host_api*,const wchar_t*)>(GetProcAddress(library,"TS_Start"));
    auto pump=reinterpret_cast<void(__cdecl*)()>(GetProcAddress(library,"TS_Pump"));
    ts::host_api host{1,action};auto manifest=std::filesystem::path(path).parent_path()/L"adapter.json";
    if(!start||!pump||!start(&host,manifest.c_str()))return 4;
    std::cout<<"READY\n"<<std::flush;
    wchar_t pauseFile[32768]{};GetEnvironmentVariableW(L"TRAINERSTUDIO_FIXTURE_PAUSE_FILE",pauseFile,32768);
    while(true){if(!pauseFile[0]||GetFileAttributesW(pauseFile)==INVALID_FILE_ATTRIBUTES)pump();std::this_thread::sleep_for(std::chrono::milliseconds(16));}
}
