//! Test-only ABI fixture, never included in runtime packaging. Start writes a
//! nonce and architecture proof to an exclusively created test-owned file.
use serde_json::{Value, json};
use std::io::Write;
/// # Safety
/// The production injector passes a live NUL-terminated UTF-16 configuration
/// path. Its memory must remain allocated until this exported function returns.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn Start(argument: *mut std::ffi::c_void) -> u32 {
    let outcome = std::panic::catch_unwind(|| -> Result<(), Box<dyn std::error::Error>> {
        if argument.is_null() {
            return Err("Missing fixture argument.".into());
        }
        // Force the timeout test to read the argument after its caller has already
        // returned, proving it was not freed while the target still used it.
        std::thread::sleep(std::time::Duration::from_millis(150));
        let pointer = argument.cast::<u16>();
        let mut units = Vec::new();
        for index in 0..32768 {
            let unit = unsafe { *pointer.add(index) };
            if unit == 0 {
                break;
            }
            units.push(unit);
        }
        if units.len() == 32768 {
            return Err("Unterminated fixture path.".into());
        }
        let path = String::from_utf16(&units)?;
        let request: Value = serde_json::from_slice(&std::fs::read(path)?)?;
        let result = json!({"processId":std::process::id(),"pointerSize":std::mem::size_of::<usize>(),"nonce":request["nonce"]});
        let mut output = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(
                request["output"]
                    .as_str()
                    .ok_or("Missing fixture output.")?,
            )?;
        output.write_all(&serde_json::to_vec(&result)?)?;
        output.sync_all()?;
        Ok(())
    });
    if matches!(outcome, Ok(Ok(()))) { 0 } else { 1 }
}
