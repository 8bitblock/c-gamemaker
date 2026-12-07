use std::ffi::CString;
use studio_runtime::{Result, RuntimeError};
use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
macro_rules! api{($($name:ident:($($arg:ty),*)->$ret:ty),*$(,)?)=>{#[derive(Clone,Copy)]pub struct Api{$(pub $name:unsafe extern "C" fn($($arg),*)->$ret,)*}impl Api{pub fn load()->Result<Self>{let module=unsafe{GetModuleHandleW(studio_target_common::windows::wide("GameAssembly.dll").as_ptr())};if module.is_null(){return Err(RuntimeError::invalid("GameAssembly.dll is not loaded."));}Ok(Self{$($name:{let name=CString::new(concat!("il2cpp_",stringify!($name))).unwrap();let address=unsafe{GetProcAddress(module,name.as_ptr().cast())}.ok_or_else(||RuntimeError::invalid(format!("Missing IL2CPP API: {}",name.to_string_lossy())))?;unsafe{std::mem::transmute::<unsafe extern "system" fn()->isize,unsafe extern "C" fn($($arg),*)->$ret>(address)}},)*})}#[cfg(test)]pub fn fixture()->Self{Self{$($name:{unsafe extern "C" fn stub($(_: $arg),*)->$ret{<$ret>::default()}stub},)*}}}};}
api! {
domain_get:()->usize,domain_get_assemblies:(usize,*mut usize)->usize,assembly_get_image:(usize)->usize,image_get_name:(usize)->usize,
class_from_name:(usize,*const u8,*const u8)->usize,class_get_nested_types:(usize,*mut usize)->usize,class_get_name:(usize)->usize,class_get_namespace:(usize)->usize,class_get_declaring_type:(usize)->usize,class_get_fields:(usize,*mut usize)->usize,class_get_methods:(usize,*mut usize)->usize,class_get_type:(usize)->usize,class_is_valuetype:(usize)->bool,class_is_enum:(usize)->bool,class_enum_basetype:(usize)->usize,class_get_element_class:(usize)->usize,class_get_rank:(usize)->i32,class_is_assignable_from:(usize,usize)->bool,class_from_type:(usize)->usize,class_get_static_field_data:(usize)->usize,class_value_size:(usize,*mut u32)->i32,
array_element_size:(usize)->i32,array_length:(usize)->u32,array_object_header_size:()->i32,object_header_size:()->i32,
field_get_flags:(usize)->i32,field_get_name:(usize)->usize,field_get_parent:(usize)->usize,field_get_offset:(usize)->usize,field_get_type:(usize)->usize,
method_get_name:(usize)->usize,method_get_flags:(usize,*mut u32)->u32,method_get_param_count:(usize)->u32,method_get_param:(usize,u32)->usize,method_get_return_type:(usize)->usize,method_is_generic:(usize)->bool,
runtime_invoke:(usize,usize,*mut usize,*mut usize)->usize,runtime_class_init:(usize)->(),object_get_class:(usize)->usize,object_get_virtual_method:(usize,usize)->usize,object_unbox:(usize)->usize,gchandle_new:(usize,bool)->usize,gchandle_get_target:(usize)->usize,gchandle_free:(usize)->(),gc_wbarrier_set_field:(usize,usize,usize)->(),
string_new_utf16:(*const u16,i32)->usize,string_length:(usize)->i32,string_chars:(usize)->usize,type_get_type:(usize)->i32,type_is_byref:(usize)->bool,type_get_name:(usize)->usize,free:(usize)->(),format_exception:(usize,*mut u8,i32)->(),thread_current:()->usize,
}
unsafe extern "C" {
    pub fn ts_il2cpp_invoke(
        function: usize,
        method: usize,
        target: usize,
        arguments: *mut usize,
        exception: *mut usize,
        result: *mut usize,
    ) -> i32;
}
