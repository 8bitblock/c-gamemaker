//! A synchronous UTF-8 ABI. Ownership never crosses allocators; callback memory is
//! released by the managed allocator and result memory by `studio_runtime_free`.
use crate::{Broker, Engine, Result, RuntimeError};
use serde_json::{Value, json};
use std::{
    ffi::c_void,
    panic::{AssertUnwindSafe, catch_unwind},
    ptr,
    sync::OnceLock,
};

const MAX_MESSAGE: usize = 64 * 1024 * 1024;
type Callback =
    unsafe extern "C" fn(*mut c_void, *const u8, usize, *mut *mut u8, *mut usize) -> i32;
type Release = unsafe extern "C" fn(*mut c_void, *mut u8, usize);

struct CallbackBroker {
    call: Option<Callback>,
    release: Option<Release>,
    context: *mut c_void,
}
impl Broker for CallbackBroker {
    fn call(&mut self, request: Value) -> Result<Value> {
        let callback = self
            .call
            .ok_or_else(|| RuntimeError::invalid("This operation requires a runtime broker."))?;
        let release = self
            .release
            .ok_or_else(|| RuntimeError::invalid("The runtime broker allocator is unavailable."))?;
        let input = serde_json::to_vec(&request)
            .map_err(|error| RuntimeError::invalid(error.to_string()))?;
        let mut output = ptr::null_mut();
        let mut length = 0;
        // The callback is alive for the complete synchronous native call. Its
        // result is copied before returning it to its own allocator.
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
            return Err(RuntimeError::invalid(
                "The runtime broker returned no response.",
            ));
        }
        let response = if length > MAX_MESSAGE {
            Err(RuntimeError::invalid(
                "The runtime broker response exceeds its size limit.",
            ))
        } else {
            // SAFETY: callback contract promises this initialized allocation.
            serde_json::from_slice::<Value>(unsafe { std::slice::from_raw_parts(output, length) })
                .map_err(|error| {
                    RuntimeError::invalid(format!("Invalid runtime broker response: {error}"))
                })
        };
        unsafe { release(self.context, output, length) };
        let response = response?;
        if status != 0 || response["ok"] != true {
            return Err(
                serde_json::from_value(response["error"].clone()).unwrap_or_else(|_| {
                    RuntimeError::invalid("The runtime broker failed without an error description.")
                }),
            );
        }
        Ok(response["value"].clone())
    }
}

fn engine() -> &'static Engine {
    static ENGINE: OnceLock<Engine> = OnceLock::new();
    ENGINE.get_or_init(Engine::default)
}

/// Execute one operation, retaining native contexts across calls.
///
/// # Safety
/// Request must point to `length` initialized bytes; output pointers must be
/// writable. Callback functions and context must remain alive until return.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn studio_runtime_call(
    request: *const u8,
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
        if request.is_null() || length == 0 || length > MAX_MESSAGE {
            return Err(RuntimeError::argument("Invalid runtime request buffer."));
        }
        let request: Value =
            serde_json::from_slice(unsafe { std::slice::from_raw_parts(request, length) })
                .map_err(|error| {
                    RuntimeError::argument(format!("Invalid runtime request JSON: {error}"))
                })?;
        engine().dispatch(
            request,
            &mut CallbackBroker {
                call: callback,
                release,
                context,
            },
        )
    }))
    .unwrap_or_else(|_| {
        Err(RuntimeError::invalid(
            "The native runtime interrupted this operation.",
        ))
    });
    let status = i32::from(result.is_err());
    let envelope = match result {
        Ok(value) => json!({"ok":true,"value":value}),
        Err(error) => json!({"ok":false,"error":error}),
    };
    let mut bytes = serde_json::to_vec(&envelope)
        .expect("Runtime response contains only JSON values")
        .into_boxed_slice();
    unsafe {
        *output_length = bytes.len();
        *output = bytes.as_mut_ptr();
    }
    std::mem::forget(bytes);
    status
}

/// Release a buffer returned by `studio_runtime_call` exactly once.
///
/// # Safety
/// The pointer and length must be the unmodified pair from a previous call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn studio_runtime_free(pointer: *mut u8, length: usize) {
    if !pointer.is_null() {
        unsafe {
            drop(Box::from_raw(ptr::slice_from_raw_parts_mut(
                pointer, length,
            )));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn abi_errors_are_json_and_have_matching_ownership() {
        let input = br#"{"op":"missing"}"#;
        let mut output = ptr::null_mut();
        let mut length = 0;
        let status = unsafe {
            studio_runtime_call(
                input.as_ptr(),
                input.len(),
                None,
                None,
                ptr::null_mut(),
                &mut output,
                &mut length,
            )
        };
        assert_eq!(status, 1);
        let result: Value =
            serde_json::from_slice(unsafe { std::slice::from_raw_parts(output, length) }).unwrap();
        assert_eq!(result["error"]["kind"], "argument");
        unsafe {
            studio_runtime_free(output, length);
        }
    }
}
