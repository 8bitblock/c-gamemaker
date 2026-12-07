#pragma once
#include <windows.h>
#include <cstdint>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace btd6 {
struct Domain; struct Assembly; struct Image; struct Class; struct Method; struct Field; struct Type; struct Object; struct Thread;
struct Api {
    Domain* (__cdecl* domain_get)();
    const Assembly** (__cdecl* domain_get_assemblies)(Domain*,size_t*);
    const Image* (__cdecl* assembly_get_image)(const Assembly*);
    const char* (__cdecl* image_get_name)(const Image*);
    Class* (__cdecl* class_from_name)(const Image*,const char*,const char*);
    const char* (__cdecl* class_get_name)(Class*);
    const char* (__cdecl* class_get_namespace)(Class*);
    Class* (__cdecl* class_get_parent)(Class*);
    const Method* (__cdecl* class_get_methods)(Class*,void**);
    Field* (__cdecl* class_get_field_from_name)(Class*,const char*);
    int (__cdecl* field_get_flags)(Field*);
    size_t (__cdecl* field_get_offset)(Field*);
    void (__cdecl* field_static_get_value)(Field*,void*);
    void (__cdecl* field_get_value)(Object*,Field*,void*);
    const char* (__cdecl* method_get_name)(const Method*);
    Class* (__cdecl* method_get_class)(const Method*);
    uint32_t (__cdecl* method_get_flags)(const Method*,uint32_t*);
    uint32_t (__cdecl* method_get_param_count)(const Method*);
    const Type* (__cdecl* method_get_param)(const Method*,uint32_t);
    const Type* (__cdecl* method_get_return_type)(const Method*);
    int (__cdecl* type_get_type)(const Type*);
    bool (__cdecl* type_is_byref)(const Type*);
    Object* (__cdecl* runtime_invoke)(const Method*,void*,void**,Object**);
    Class* (__cdecl* object_get_class)(Object*);
    void* (__cdecl* object_unbox)(Object*);
    Thread* (__cdecl* thread_attach)(Domain*);
    void (__cdecl* thread_detach)(Thread*);

    template<class T> static void load(HMODULE module,T& destination,const char* name) {
        destination=reinterpret_cast<T>(GetProcAddress(module,name));
        if(!destination)throw std::runtime_error(std::string("Missing required IL2CPP export: ")+name);
    }
    void load(HMODULE module) {
#define BTD6_API(name) load(module,name,"il2cpp_" #name)
        BTD6_API(domain_get);BTD6_API(domain_get_assemblies);BTD6_API(assembly_get_image);BTD6_API(image_get_name);
        BTD6_API(class_from_name);BTD6_API(class_get_name);BTD6_API(class_get_namespace);BTD6_API(class_get_parent);BTD6_API(class_get_methods);BTD6_API(class_get_field_from_name);
        BTD6_API(field_get_flags);BTD6_API(field_get_offset);BTD6_API(field_static_get_value);BTD6_API(field_get_value);
        BTD6_API(method_get_name);BTD6_API(method_get_class);BTD6_API(method_get_flags);BTD6_API(method_get_param_count);BTD6_API(method_get_param);BTD6_API(method_get_return_type);
        BTD6_API(type_get_type);BTD6_API(type_is_byref);BTD6_API(runtime_invoke);BTD6_API(object_get_class);BTD6_API(object_unbox);BTD6_API(thread_attach);BTD6_API(thread_detach);
#undef BTD6_API
    }
};
inline bool same(const char* actual,const char* expected) {return actual&&std::string_view(actual)==expected;}
inline bool signature(Api& api,const Method* method,const char* name,int result,const std::vector<int>& parameters,uint32_t expectedFlags) {
    uint32_t implementationFlags{};
    if(!same(api.method_get_name(method),name)||api.method_get_flags(method,&implementationFlags)!=expectedFlags||
        api.method_get_param_count(method)!=parameters.size()||api.type_get_type(api.method_get_return_type(method))!=result||
        api.type_is_byref(api.method_get_return_type(method)))return false;
    for(uint32_t index=0;index<parameters.size();++index) {
        auto type=api.method_get_param(method,index);
        if(!type||api.type_is_byref(type)||api.type_get_type(type)!=parameters[index])return false;
    }
    return true;
}
}
