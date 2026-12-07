#![cfg(windows)]
use std::ffi::c_void;
unsafe extern "C" {
    pub fn ts_call0(function: usize, result: *mut usize) -> i32;
    pub fn ts_getter(function: usize, source: usize, target: *mut c_void, extra: u64) -> i32;
    pub fn ts_setter(
        function: usize,
        object: usize,
        id: u32,
        value: *const c_void,
        result: *mut i32,
    ) -> i32;
    pub fn ts_object_call(function: usize, object: usize) -> i32;
    pub fn ts_matrix_setter(function: usize, object: usize, matrix: *const c_void) -> i32;
    pub fn ts_allocate(function: usize, text: *const u8, length: usize, result: *mut usize) -> i32;
    pub fn ts_destroy(function: usize, value: *mut c_void) -> i32;
    pub fn ts_pin(function: usize, object: usize, id: u32, value: *const c_void) -> i32;
    pub fn ts_register(
        function: usize,
        container: usize,
        callback: *const c_void,
        priority: i32,
        phase: u8,
    ) -> i32;
    pub fn ts_update(function: usize, object: usize, delta: f32) -> i32;
    pub fn ts_health(function: usize, object: usize, desired: i16) -> i32;
    pub fn ts_origin(function: usize, object: usize, result: *mut usize) -> i32;
    pub fn ts_apex_hook(object: usize, delta: f32);
    pub fn ts_enfusion_hook(object: usize, delta: f32);
}
