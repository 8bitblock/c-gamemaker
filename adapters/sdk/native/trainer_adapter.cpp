#include "trainer_adapter.hpp"
#include <sddl.h>
#include <atomic>
#include <chrono>
#include <cmath>
#include <deque>
#include <fstream>
#include <future>
#include <map>
#include <mutex>
#include <thread>
#include <utility>
#include <vector>

namespace ts {
JsonObject result(bool success, const std::wstring& message, JsonObject values) {
    JsonObject r; r.Insert(L"success", JsonValue::CreateBooleanValue(success));
    r.Insert(L"message", JsonValue::CreateStringValue(message)); r.Insert(L"values", values); return r;
}
static host_api host{};
static JsonObject manifest{nullptr};
static std::atomic_bool stopping{false};
static std::thread worker;
static std::mutex gate;
struct work { JsonObject request{nullptr}; long long deadline{}; std::atomic_bool abandoned{false}; std::promise<JsonObject> completion; };
// The pipe serves one connection at a time, including while the game's update loop is paused.
static std::shared_ptr<work> pending;
static std::shared_ptr<work> polled;
static std::wstring adapterId;
static long long started;
static DWORD processId;
static long long ticks() { FILETIME ft; GetSystemTimeAsFileTime(&ft); ULARGE_INTEGER t{}; t.LowPart=ft.dwLowDateTime; t.HighPart=ft.dwHighDateTime; return static_cast<long long>(t.QuadPart)+504911232000000000LL; }
JsonObject host_call(const std::wstring& command, const JsonObject& arguments) {
    if (!host.call) return result(false, L"This adapter needs a cooperative game host or a game-specific integration.");
    std::vector<char> output(1024*1024);
    auto name=winrt::to_string(command), args=winrt::to_string(arguments.Stringify());
    int length=host.call(name.c_str(),args.c_str(),output.data(),static_cast<int>(output.size()));
    if(length<1 || length>=static_cast<int>(output.size())) return result(false,L"Game callback returned an invalid result.");
    return JsonObject::Parse(winrt::to_hstring(std::string(output.data(),length)));
}
static std::wstring integer_text(std::wstring text) {
    bool negative=!text.empty()&&text[0]==L'-';size_t first=(!text.empty()&&(text[0]==L'+'||negative))?1:0;
    if(first==text.size()||text.empty())throw std::runtime_error("Invalid integer.");
    for(size_t i=first;i<text.size();i++)if(text[i]<L'0'||text[i]>L'9')throw std::runtime_error("Invalid integer.");
    while(first+1<text.size()&&text[first]==L'0')first++;
    auto digits=text.substr(first);return negative&&digits!=L"0"?L"-"+digits:digits;
}
static int compare_integer(std::wstring left,std::wstring right) {
    left=integer_text(left);right=integer_text(right);bool a=left[0]==L'-',b=right[0]==L'-';
    if(a!=b)return a?-1:1;if(a){left.erase(0,1);right.erase(0,1);}
    int order=left.size()==right.size()?(left==right?0:left<right?-1:1):left.size()<right.size()?-1:1;return a?-order:order;
}
static void validate(const JsonObject& request) {
    auto command=request.GetNamedString(L"commandId"); auto args=request.GetNamedObject(L"arguments");
    if(args.Size()>32) throw std::runtime_error("Too many arguments.");
    if(command==L"$describe") { if(args.Size()) throw std::runtime_error("Describe has no arguments."); return; }
    if(command==L"$browse") {
        auto collection=args.GetNamedString(L"collection");
        int offset=std::stoi(std::wstring(args.GetNamedString(L"offset"))),count=std::stoi(std::wstring(args.GetNamedString(L"count")));
        if(collection.empty() || collection.size()>64 || offset<0 || offset>100000 || count<1 || count>100) throw std::runtime_error("Invalid browse range.");
        for(auto pair:args) if(pair.Key()!=L"collection" && pair.Key()!=L"offset" && pair.Key()!=L"count") throw std::runtime_error("Unknown browse argument.");
        return;
    }
    if(command==L"$iterate") {
        auto collection=args.GetNamedString(L"collection");
        int offset=args.HasKey(L"offset") ? std::stoi(std::wstring(args.GetNamedString(L"offset"))) : 0;
        int limit=args.HasKey(L"limit") ? std::stoi(std::wstring(args.GetNamedString(L"limit"))) : 500;
        int pageSize=args.HasKey(L"pageSize") ? std::stoi(std::wstring(args.GetNamedString(L"pageSize"))) : 100;
        auto query=args.HasKey(L"query") ? args.GetNamedString(L"query") : winrt::hstring{};
        if(collection.empty() || collection.size()>64 || offset<0 || offset>100000 || limit<1 || limit>5000 || pageSize<1 || pageSize>100 || query.size()>256)
            throw std::runtime_error("Invalid iterate parameters.");
        for(auto pair:args)
            if(pair.Key()!=L"collection" && pair.Key()!=L"offset" && pair.Key()!=L"limit" && pair.Key()!=L"pageSize" && pair.Key()!=L"query")
                throw std::runtime_error("Unknown iterate argument.");
        return;
    }
    if(command==L"$batch") {
        auto items=args.GetNamedString(L"items");
        if(items.empty() || items.size()>32768) throw std::runtime_error("Invalid batch payload.");
        for(auto pair:args) if(pair.Key()!=L"items" && pair.Key()!=L"continueOnError") throw std::runtime_error("Unknown batch argument.");
        auto parsed=JsonArray::Parse(items);
        if(parsed.Size()==0 || parsed.Size()>64) throw std::runtime_error("Batch must contain 1 to 64 commands.");
        for(auto entry:parsed) {
            auto sub=entry.GetObject();
            auto subCmd=sub.GetNamedString(L"commandId");
            if(subCmd==L"$batch") throw std::runtime_error("Nested batches are not allowed.");
            validate(sub);
        }
        return;
    }
    JsonObject definition{nullptr};
    for(auto item:manifest.GetNamedArray(L"commands")) if(item.GetObject().GetNamedString(L"id")==command) definition=item.GetObject();
    if(!definition) throw std::runtime_error("Unknown command.");
    auto definitions=definition.GetNamedArray(L"arguments");
    if(args.Size()!=definitions.Size()) throw std::runtime_error("Command argument count does not match.");
    for(auto item:definitions) {
        auto arg=item.GetObject(); auto key=arg.GetNamedString(L"key"), kind=arg.GetNamedString(L"kind");
        auto value=args.GetNamedString(key); if(value.size()>4096) throw std::runtime_error("Argument is too long.");
        auto numericValue=arg.GetNamedValue(L"numericType",JsonValue::CreateNullValue());
        std::wstring numericType=numericValue.ValueType()==winrt::Windows::Data::Json::JsonValueType::String?std::wstring(numericValue.GetString()):L"";
        if(kind==L"Integer") {
            std::wstring text=integer_text(std::wstring(value));auto min=arg.GetNamedString(L"minimum",L""),max=arg.GetNamedString(L"maximum",L"");
            if(compare_integer(text,L"-9223372036854775808")<0||compare_integer(text,L"18446744073709551615")>0||
                (!min.empty()&&compare_integer(text,std::wstring(min))<0)||(!max.empty()&&compare_integer(text,std::wstring(max))>0))throw std::runtime_error("Integer exceeds bounds.");
            static const std::map<std::wstring,std::pair<std::wstring,std::wstring>> ranges{
                {L"Int8",{L"-128",L"127"}},{L"UInt8",{L"0",L"255"}},
                {L"Int16",{L"-32768",L"32767"}},{L"UInt16",{L"0",L"65535"}},
                {L"Int32",{L"-2147483648",L"2147483647"}},{L"UInt32",{L"0",L"4294967295"}},
                {L"Int64",{L"-9223372036854775808",L"9223372036854775807"}},{L"UInt64",{L"0",L"18446744073709551615"}}};
            if(!numericType.empty()) {
                auto range=ranges.find(numericType);
                if(range==ranges.end()||compare_integer(text,range->second.first)<0||compare_integer(text,range->second.second)>0)throw std::runtime_error("Integer exceeds its declared numeric type.");
            }
        } else if(kind==L"Number") {
            std::wstring text(value); size_t used=0; long double number=std::stold(text,&used);
            if(used!=text.size() || !std::isfinite(number)) throw std::runtime_error("Invalid numeric argument.");
            if((numericType==L"Float32"&&!std::isfinite(static_cast<float>(number)))||
                (numericType==L"Float64"&&!std::isfinite(static_cast<double>(number)))||
                (!numericType.empty()&&numericType!=L"Float32"&&numericType!=L"Float64"))throw std::runtime_error("Number exceeds its declared numeric type.");
            auto min=arg.GetNamedString(L"minimum",L""), max=arg.GetNamedString(L"maximum",L"");
            if((!min.empty() && number<std::stold(std::wstring(min))) || (!max.empty() && number>std::stold(std::wstring(max)))) throw std::runtime_error("Argument exceeds bounds.");
        } else if(kind==L"Boolean" && value!=L"true" && value!=L"false") throw std::runtime_error("Invalid boolean argument.");
        else if(kind==L"Choice") { bool found=false; for(auto choice:arg.GetNamedArray(L"choices")) if(choice.GetString()==value) found=true; if(!found) throw std::runtime_error("Invalid choice."); }
    }
}
static JsonObject envelope(const JsonObject& request,const JsonObject& value) {
    JsonObject r; r.Insert(L"protocol",JsonValue::CreateNumberValue(1)); r.Insert(L"requestId",request.GetNamedValue(L"requestId"));
    r.Insert(L"adapterId",JsonValue::CreateStringValue(adapterId)); r.Insert(L"processId",JsonValue::CreateNumberValue(processId));
    r.Insert(L"processStartTimeUtcTicks",JsonValue::CreateStringValue(std::to_wstring(started)));
    r.Insert(L"commandId",request.GetNamedValue(L"commandId")); r.Insert(L"result",value); return r;
}
static PSECURITY_DESCRIPTOR descriptor() {
    HANDLE token{}; if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token)) throw std::runtime_error("Token unavailable.");
    DWORD length{}; GetTokenInformation(token,TokenUser,nullptr,0,&length); std::vector<char> bytes(length);
    if(!GetTokenInformation(token,TokenUser,bytes.data(),length,&length)) { CloseHandle(token); throw std::runtime_error("User SID unavailable."); }
    CloseHandle(token); LPWSTR sid{}; if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(bytes.data())->User.Sid,&sid)) throw std::runtime_error("Invalid user SID.");
    std::wstring sddl=L"D:P(A;;GA;;;"+std::wstring(sid)+L")"; LocalFree(sid); PSECURITY_DESCRIPTOR sd{};
    if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(),SDDL_REVISION_1,&sd,nullptr)) throw std::runtime_error("Pipe security unavailable."); return sd;
}
static void serve() {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    auto compact=adapterId; compact.erase(std::remove(compact.begin(),compact.end(),L'-'),compact.end());
    std::wstring pipeName=L"\\\\.\\pipe\\TrainerStudio.Adapter."+compact+L"."+std::to_wstring(processId)+L"."+std::to_wstring(started);
    auto sd=descriptor(); SECURITY_ATTRIBUTES sa{sizeof(SECURITY_ATTRIBUTES),sd,FALSE};
    std::map<std::wstring,std::pair<std::string,std::string>> completed; std::deque<std::wstring> order;
    while(!stopping) {
        HANDLE pipe=CreateNamedPipeW(pipeName.c_str(),PIPE_ACCESS_DUPLEX|FILE_FLAG_FIRST_PIPE_INSTANCE,PIPE_TYPE_BYTE|PIPE_READMODE_BYTE|PIPE_NOWAIT|PIPE_REJECT_REMOTE_CLIENTS,1,65536,65536,0,&sa);
        if(pipe==INVALID_HANDLE_VALUE) break;
        bool connected=false;
        ts::iteration::AdaptiveBackoff connectBackoff;
        while(!stopping && !connected) { connected=ConnectNamedPipe(pipe,nullptr)!=0 || GetLastError()==ERROR_PIPE_CONNECTED; if(!connected) connectBackoff.pause(); }
        std::string raw; auto until=std::chrono::steady_clock::now()+std::chrono::seconds(12); bool ended=false;
        ts::iteration::AdaptiveBackoff readBackoff;
        while(!stopping && !ended && raw.size()<=65536 && std::chrono::steady_clock::now()<until) {
            char buffer[4096]; DWORD count{};
            if(ReadFile(pipe,buffer,sizeof(buffer),&count,nullptr) && count) { raw.append(buffer,count); readBackoff.reset(); ended=raw.find('\n')!=std::string::npos; }
            else if(GetLastError()==ERROR_BROKEN_PIPE) break;
            else readBackoff.pause();
        }
        try {
            const auto newline = raw.find('\n');
            if (!ended || newline > 65536 || newline + 1 != raw.size()) throw std::runtime_error("Invalid request framing.");
            raw.resize(newline);
            auto request=JsonObject::Parse(winrt::to_hstring(raw));
            auto id=std::wstring(request.GetNamedString(L"requestId"));
            if(request.GetNamedNumber(L"protocol")!=1 || request.GetNamedString(L"adapterId")!=adapterId || request.GetNamedNumber(L"processId")!=processId ||
                std::stoll(std::wstring(request.GetNamedString(L"processStartTimeUtcTicks")))!=started || id.size()!=36) throw std::runtime_error("Wrong process identity.");
            std::string output;
            if(auto previous=completed.find(id);previous!=completed.end()) output=previous->second.first==raw ? previous->second.second : winrt::to_string(envelope(request,result(false,L"Request ID content changed.")).Stringify());
            else {
                JsonObject answer{nullptr}; long long deadline=std::stoll(std::wstring(request.GetNamedString(L"deadlineUtcTicks")));
                if(deadline<=ticks() || deadline-ticks()>150000000LL) answer=result(false,L"Request expired.");
                else {
                    try { validate(request); } catch(...) { answer=result(false,L"Adapter arguments do not match the command contract."); }
                    if(!answer) {
                    auto item=std::make_shared<work>(); item->request=request; item->deadline=deadline;
                    auto done=item->completion.get_future(); { std::lock_guard lock(gate); pending=item; }
                    while(!stopping && ticks()<deadline && done.wait_for(std::chrono::milliseconds(10))!=std::future_status::ready) {
                        DWORD available{}; if(!PeekNamedPipe(pipe,nullptr,0,nullptr,&available,nullptr)) { item->abandoned=true; break; }
                    }
                    if(done.wait_for(std::chrono::milliseconds(0))==std::future_status::ready) answer=done.get();
                    else {
                        { std::lock_guard lock(gate); item->abandoned=true; if(pending==item) pending.reset(); }
                        answer=result(false,L"Request expired or disconnected; an action already executing cannot be undone.");
                    }
                    }
                }
                output=winrt::to_string(envelope(request,answer).Stringify()); completed[id]={raw,output}; order.push_back(id);
                if(order.size()>256) {completed.erase(order.front());order.pop_front();}
            }
            output+='\n'; if(output.size()<=1024*1024) {
                // PIPE_NOWAIT can complete a byte write partially. Keep the handle alive until
                // the reader closes it; DisconnectNamedPipe would discard unread response bytes.
                auto until=std::chrono::steady_clock::now()+std::chrono::seconds(2);size_t sent=0;
                ts::iteration::AdaptiveBackoff writeBackoff;
                while(!stopping&&sent<output.size()&&std::chrono::steady_clock::now()<until) {
                    DWORD written{};if(!WriteFile(pipe,output.data()+sent,static_cast<DWORD>(output.size()-sent),&written,nullptr))break;
                    sent+=written;if(!written)writeBackoff.pause(); else writeBackoff.reset();
                }
                ts::iteration::AdaptiveBackoff drainBackoff;
                while(!stopping&&std::chrono::steady_clock::now()<until) {
                    if(!PeekNamedPipe(pipe,nullptr,0,nullptr,nullptr,nullptr))break;
                    drainBackoff.pause();
                }
            }
        } catch(...) { }
        DisconnectNamedPipe(pipe); CloseHandle(pipe);
    }
    LocalFree(sd);
}
static std::shared_ptr<work> take() {
    std::lock_guard lock(gate);
    auto item = std::exchange(pending, {});
    return item && !item->abandoned && ticks()<item->deadline ? item : nullptr;
}
}
extern "C" int __cdecl TS_Start(const ts::host_api* supplied,const wchar_t* manifestPath) {
    try {
        if(ts::worker.joinable() || !manifestPath || (supplied && supplied->version!=1)) return 0;
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        std::ifstream input(manifestPath,std::ios::binary);std::string json((std::istreambuf_iterator<char>(input)),{});
        if(json.empty() || json.size()>4*1024*1024) return 0;
        ts::manifest=ts::JsonObject::Parse(winrt::to_hstring(json));ts::adapterId=ts::manifest.GetNamedString(L"id");ts::processId=GetCurrentProcessId();
        FILETIME creation,exit,kernel,user; if(!GetProcessTimes(GetCurrentProcess(),&creation,&exit,&kernel,&user)) return 0;
        ULARGE_INTEGER time{};time.LowPart=creation.dwLowDateTime;time.HighPart=creation.dwHighDateTime;ts::started=static_cast<long long>(time.QuadPart)+504911232000000000LL;
        ts::host=supplied?*supplied:ts::host_api{};ts::stopping=false;ts::worker=std::thread([] {try {ts::serve();}catch(...) {}}); return 1;
    }catch(...) {return 0;}
}
extern "C" void __cdecl TS_Pump() {
    auto item=ts::take(); if(!item) return;
    try {
        auto name=item->request.GetNamedString(L"commandId"); auto args=item->request.GetNamedObject(L"arguments");
        ts::JsonObject answer{nullptr};
        if(name==L"$iterate") {
            auto collection=args.GetNamedString(L"collection");
            std::size_t startOffset=args.HasKey(L"offset") ? static_cast<std::size_t>(std::stoi(std::wstring(args.GetNamedString(L"offset")))) : 0;
            std::size_t maxItems=args.HasKey(L"limit") ? static_cast<std::size_t>(std::stoi(std::wstring(args.GetNamedString(L"limit")))) : 500;
            std::size_t pageSize=args.HasKey(L"pageSize") ? static_cast<std::size_t>(std::stoi(std::wstring(args.GetNamedString(L"pageSize")))) : 100;
            std::string queryText=args.HasKey(L"query") ? winrt::to_string(args.GetNamedString(L"query")) : std::string{};
            ts::iteration::FilterQuery filter(queryText);
            ts::JsonArray matched;
            ts::iteration::PageCursor cursor{startOffset, pageSize, maxItems};
            auto all=ts::iteration::iterate_pages<ts::JsonObject>([&](std::size_t offset, std::size_t take) {
                ts::JsonObject browseArgs;
                browseArgs.Insert(L"collection", ts::JsonValue::CreateStringValue(collection));
                browseArgs.Insert(L"offset", ts::JsonValue::CreateStringValue(std::to_wstring(offset)));
                browseArgs.Insert(L"count", ts::JsonValue::CreateStringValue(std::to_wstring(take)));
                auto pageRes=ts::execute(L"$browse", browseArgs);
                std::vector<ts::JsonObject> pageItems;
                if(pageRes.GetNamedBoolean(L"success", false) && pageRes.HasKey(L"values")) {
                    auto vals=pageRes.GetNamedObject(L"values");
                    if(vals.HasKey(L"items")) {
                        for(auto elem:vals.GetNamedArray(L"items"))
                            if(elem.ValueType()==winrt::Windows::Data::Json::JsonValueType::Object)
                                pageItems.push_back(elem.GetObject());
                    }
                }
                return pageItems;
            }, cursor);
            for(const auto& obj:all) {
                if(filter.empty() || filter.matches(winrt::to_string(obj.Stringify()))) matched.Append(obj);
            }
            ts::JsonObject values;
            values.Insert(L"collection", ts::JsonValue::CreateStringValue(collection));
            values.Insert(L"totalScanned", ts::JsonValue::CreateNumberValue(static_cast<double>(all.size())));
            values.Insert(L"count", ts::JsonValue::CreateNumberValue(static_cast<double>(matched.Size())));
            values.Insert(L"items", matched);
            answer=ts::result(true, L"Iterated collection.", values);
        } else if(name==L"$batch") {
            bool continueOnError=args.HasKey(L"continueOnError") && args.GetNamedString(L"continueOnError")==L"true";
            auto parsed=ts::JsonArray::Parse(args.GetNamedString(L"items"));
            ts::JsonArray results;
            bool allOk=true;
            for(auto entry:parsed) {
                auto sub=entry.GetObject();
                auto subCmd=std::wstring(sub.GetNamedString(L"commandId"));
                auto subArgs=sub.GetNamedObject(L"arguments");
                auto subRes=ts::execute(subCmd, subArgs);
                bool ok=subRes.GetNamedBoolean(L"success", false);
                results.Append(subRes);
                if(!ok) { allOk=false; if(!continueOnError) break; }
            }
            ts::JsonObject values;
            values.Insert(L"count", ts::JsonValue::CreateNumberValue(static_cast<double>(results.Size())));
            values.Insert(L"results", results);
            answer=ts::result(allOk, allOk ? L"Batch completed." : L"Batch completed with errors.", values);
        } else {
            answer=ts::execute(std::wstring(name),args);
            if(name==L"$describe") answer.Insert(L"commands",ts::manifest.GetNamedArray(L"commands"));
        }
        item->completion.set_value(answer);
    }catch(...) {item->completion.set_value(ts::result(false,L"Native game action failed."));}
}
extern "C" int __cdecl TS_Poll(char* buffer,int capacity) {
    if(ts::polled || !buffer || capacity<1) return 0;
    ts::polled=ts::take(); if(!ts::polled) return 0;
    auto text=winrt::to_string(ts::polled->request.Stringify());
    if(text.size()>=static_cast<size_t>(capacity)) {ts::polled->completion.set_value(ts::result(false,L"Poll buffer is too small."));ts::polled.reset();return -1;}
    memcpy(buffer,text.c_str(),text.size()+1);return static_cast<int>(text.size());
}
extern "C" void __cdecl TS_Reply(const char* value) {
    if(!ts::polled) return;
    try {
        auto answer=ts::JsonObject::Parse(winrt::to_hstring(value));
        if(ts::polled->request.GetNamedString(L"commandId")==L"$describe") answer.Insert(L"commands",ts::manifest.GetNamedArray(L"commands"));
        ts::polled->completion.set_value(answer);
    }catch(...) {ts::polled->completion.set_value(ts::result(false,L"Invalid game result."));}
    ts::polled.reset();
}
extern "C" void __cdecl TS_Stop() {ts::stopping=true;if(ts::worker.joinable())ts::worker.join();ts::polled.reset();std::lock_guard lock(ts::gate);ts::pending.reset();}
