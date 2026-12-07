#pragma once
#include <windows.h>

// One bounded request lives in the target until its remote thread has finished.
// The injector and bridge are both x86 and share this exact layout.
constexpr DWORD AttachMagic = 0x54434131;
constexpr size_t AttachPathCharacters = 32768;
struct AttachRequest
{
    DWORD magic;
    DWORD size;
    volatile LONG stage;
    HRESULT result;
    DWORD managedResult;
    wchar_t bootstrap[AttachPathCharacters];
    wchar_t runtimeRoot[AttachPathCharacters];
};
static_assert(sizeof(void*) == 4, "The CLR attachment bridge must be built for x86.");
