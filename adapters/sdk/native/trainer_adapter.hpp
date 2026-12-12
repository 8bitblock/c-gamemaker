#pragma once
#include <windows.h>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Data.Json.h>
#include <string>
#include <algorithm>
#include "ts_iteration_engine.hpp"

namespace ts {
using winrt::Windows::Data::Json::JsonObject;
using winrt::Windows::Data::Json::JsonArray;
using winrt::Windows::Data::Json::JsonValue;
// The host owns the update thread and implements game-specific actions. Buffers are UTF-8.
using host_callback = int(__cdecl*)(const char* command, const char* arguments, char* result, int capacity);
struct host_api { unsigned int version; host_callback call; };
JsonObject result(bool success, const std::wstring& message, JsonObject values = JsonObject());
JsonObject host_call(const std::wstring& command, const JsonObject& arguments);
JsonObject execute(const std::wstring& command, const JsonObject& arguments); // Implement in adapter.cpp.
}

extern "C" {
__declspec(dllexport) int __cdecl TS_Start(const ts::host_api* host, const wchar_t* manifestPath);
__declspec(dllexport) void __cdecl TS_Pump();
// Unity's compiled C# bootstrap can poll/complete commands on Update instead of supplying callbacks.
__declspec(dllexport) int __cdecl TS_Poll(char* request, int capacity);
__declspec(dllexport) void __cdecl TS_Reply(const char* result);
__declspec(dllexport) void __cdecl TS_Stop();
}
