use serde_json::{Value, json};
use std::{
    ffi::c_void,
    panic::{AssertUnwindSafe, catch_unwind},
    ptr,
};
use studio_runtime::{Broker, Result, RuntimeError};
const MAX_MESSAGE: usize = 128 * 1024 * 1024;
type Callback =
    unsafe extern "C" fn(*mut c_void, *const u8, usize, *mut *mut u8, *mut usize) -> i32;
type Release = unsafe extern "C" fn(*mut c_void, *mut u8, usize);
struct CallbackBroker {
    callback: Option<Callback>,
    release: Option<Release>,
    context: *mut c_void,
}
impl Broker for CallbackBroker {
    fn call(&mut self, request: Value) -> Result<Value> {
        let callback = self
            .callback
            .ok_or_else(|| RuntimeError::invalid("The CLR primitive callback is unavailable."))?;
        let release = self
            .release
            .ok_or_else(|| RuntimeError::invalid("The CLR allocator is unavailable."))?;
        let input =
            serde_json::to_vec(&request).map_err(|e| RuntimeError::argument(e.to_string()))?;
        let (mut output, mut length) = (ptr::null_mut(), 0);
        let status = unsafe {
            callback(
                self.context,
                input.as_ptr(),
                input.len(),
                &mut output,
                &mut length,
            )
        };
        if output.is_null() {
            return Err(RuntimeError::invalid("CLR primitive returned no response."));
        }
        let response = if length > MAX_MESSAGE {
            Err(RuntimeError::invalid(
                "CLR primitive result exceeds its bound.",
            ))
        } else {
            serde_json::from_slice::<Value>(unsafe { std::slice::from_raw_parts(output, length) })
                .map_err(|e| RuntimeError::invalid(e.to_string()))
        };
        unsafe { release(self.context, output, length) };
        let response = response?;
        if status != 0 || response["ok"] != true {
            return Err(serde_json::from_value(response["error"].clone())
                .unwrap_or_else(|_| RuntimeError::invalid("CLR primitive failed.")));
        }
        Ok(response["value"].clone())
    }
}
/// Executes a synchronous request. The callback only runs on the calling thread.
/// # Safety
/// Input and output spans must be valid; callback delegates remain rooted until return.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn studio_managed_target_call(
    input: *const u8,
    length: usize,
    callback: Option<Callback>,
    release: Option<Release>,
    context: *mut c_void,
    output: *mut *mut u8,
    output_length: *mut usize,
) -> i32 {
    if output.is_null() || output_length.is_null() {
        return 1;
    }
    unsafe {
        *output = ptr::null_mut();
        *output_length = 0;
    }
    let result = catch_unwind(AssertUnwindSafe(|| {
        if input.is_null() || length == 0 || length > MAX_MESSAGE {
            return Err(RuntimeError::argument(
                "Invalid managed target request span.",
            ));
        }
        let request: Value =
            serde_json::from_slice(unsafe { std::slice::from_raw_parts(input, length) })
                .map_err(|e| RuntimeError::argument(format!("Invalid managed target JSON: {e}")))?;
        crate::global().dispatch(
            crate::canonical(request),
            &mut CallbackBroker {
                callback,
                release,
                context,
            },
        )
    }))
    .unwrap_or_else(|_| {
        Err(RuntimeError::invalid(
            "The native managed target interrupted this operation.",
        ))
    });
    let status = i32::from(result.is_err());
    let envelope = match result {
        Ok(value) => json!({"ok":true,"value":value}),
        Err(error) => json!({"ok":false,"error":error}),
    };
    let mut bytes = serde_json::to_vec(&envelope)
        .expect("JSON values")
        .into_boxed_slice();
    unsafe {
        *output_length = bytes.len();
        *output = bytes.as_mut_ptr()
    };
    std::mem::forget(bytes);
    status
}
/// # Safety
/// The allocation must be an unmodified pointer/length returned by this library.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn studio_managed_target_free(pointer: *mut u8, length: usize) {
    if !pointer.is_null() {
        unsafe {
            drop(Box::from_raw(ptr::slice_from_raw_parts_mut(
                pointer, length,
            )))
        }
    }
}

/// Qualify the CLR bootstrap location before loading any managed dependency.
/// # Safety
/// Every input pointer must span exactly its supplied number of UTF-16 units.
#[cfg(windows)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn studio_managed_target_bootstrap(
    executable: *const u16,
    executable_length: usize,
    configured: *const u16,
    configured_length: usize,
    bootstrap: *const u16,
    bootstrap_length: usize,
) -> i32 {
    let read = |pointer: *const u16, length: usize| -> Option<String> {
        if pointer.is_null() || length == 0 || length > 32767 {
            return None;
        }
        String::from_utf16(unsafe { std::slice::from_raw_parts(pointer, length) })
            .ok()
            .filter(|value| !value.contains('\0'))
    };
    catch_unwind(AssertUnwindSafe(|| {
        let Some(executable) = read(executable, executable_length) else {
            return 0;
        };
        let Some(configured) = read(configured, configured_length) else {
            return 0;
        };
        let Some(bootstrap) = read(bootstrap, bootstrap_length) else {
            return 0;
        };
        i32::from(crate::provider::bootstrap_location(
            &executable,
            &configured,
            &bootstrap,
        ))
    }))
    .unwrap_or(0)
}
