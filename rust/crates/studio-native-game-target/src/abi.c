// Direct game ABI calls only. Rust owns identities, selection, validation, queues and every operation policy.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <intrin.h>
typedef struct __declspec(align(16)) { float values[16]; } Matrix;
int ts_call0(uintptr_t fn,uintptr_t* result){__try{*result=((uintptr_t(*)(void))fn)();return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_getter(uintptr_t fn,uintptr_t source,void* target,uint64_t extra){__try{((void(*)(void*,void*,uint64_t))fn)((void*)source,target,extra);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_setter(uintptr_t fn,uintptr_t object,uint32_t id,const void* value,int* result){__try{*result=((unsigned char(*)(uintptr_t,uint32_t,const void*,unsigned char))fn)(object,id,value,1);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_object_call(uintptr_t fn,uintptr_t object){__try{((void(*)(void*))fn)((void*)object);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_matrix_setter(uintptr_t fn,uintptr_t object,const Matrix* matrix){__try{((void(*)(void*,Matrix))fn)((void*)object,*matrix);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_allocate(uintptr_t fn,const char* text,size_t length,uintptr_t* result){__try{*result=((uintptr_t(*)(const char*,size_t))fn)(text,length);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_destroy(uintptr_t fn,void* value){__try{((void(*)(void*))fn)(value);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_pin(uintptr_t fn,uintptr_t object,uint32_t id,const void* value){__try{((void(*)(uintptr_t,uint32_t,const void*))fn)(object,id,value);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_register(uintptr_t fn,uintptr_t container,const void* callback,int priority,unsigned char phase){__try{((void(*)(void*,const void*,int,unsigned char))fn)((void*)container,callback,priority,phase);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_update(uintptr_t fn,uintptr_t object,float delta){__try{((void(*)(void*,float))fn)((void*)object,delta);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_health(uintptr_t fn,uintptr_t object,int16_t desired){__try{((void(*)(void*,int16_t,void*))fn)((void*)object,desired,0);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
int ts_origin(uintptr_t fn,uintptr_t object,uintptr_t* result){__try{*result=(uintptr_t)((const float*(*)(void*))fn)((void*)object);return 1;}__except(EXCEPTION_EXECUTE_HANDLER){return 0;}}
extern void ts_apex_frame(uintptr_t,float,uintptr_t);
extern void ts_enfusion_frame(uintptr_t,float,uintptr_t);
__declspec(noinline) void ts_apex_hook(void* object,float delta){ts_apex_frame((uintptr_t)object,delta,(uintptr_t)_ReturnAddress());}
__declspec(noinline) void ts_enfusion_hook(void* object,float delta){ts_enfusion_frame((uintptr_t)object,delta,(uintptr_t)_ReturnAddress());}
