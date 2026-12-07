// Only the raw IL2CPP invocation is fault-contained here. Rust owns all runtime policy.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
int ts_il2cpp_invoke(uintptr_t function,uintptr_t method,uintptr_t target,void** arguments,uintptr_t* exception,uintptr_t* result){__try{*result=((uintptr_t(*)(uintptr_t,uintptr_t,void**,uintptr_t*))function)(method,target,arguments,exception);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
