#![cfg(windows)]
use crate::{Result, RuntimeError, memory::Memory, windows::ProcessMemory};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    fs::OpenOptions,
    io::{Read, Seek, SeekFrom},
    os::windows::fs::OpenOptionsExt,
    path::Path,
    sync::atomic::AtomicBool,
};
pub fn verify(memory: &ProcessMemory, request: &Value, cancel: &AtomicBool) -> Result<Value> {
    let module = request["expectedModule"].as_str().unwrap_or("");
    let expected = request["expectedSha256"].as_str().unwrap_or("");
    let pointer = request["expectedPointerSize"].as_u64().unwrap_or(8) as usize;
    if module.trim().is_empty()
        || module.encode_utf16().count() > 255
        || module.contains(['/', '\\', ':'])
        || module.chars().any(char::is_control)
        || !module.to_lowercase().ends_with(".exe")
        || expected.len() != 64
        || !expected.bytes().all(|byte| byte.is_ascii_hexdigit())
        || !matches!(pointer, 4 | 8)
    {
        return Err(RuntimeError::argument(
            "A native target needs an exact executable basename, SHA-256 and x86/x64 pointer size.",
        ));
    }
    memory.check(None)?;
    crate::memory::check_cancel(cancel)?;
    if memory.pointer_size() != pointer {
        return Err(RuntimeError::new(
            "unsupported",
            "The generated native helper requires a different target architecture.",
        ));
    }
    if !Path::new(&memory.path)
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .eq_ignore_ascii_case(module)
    {
        return Err(RuntimeError::invalid(
            "This helper was generated for a different executable. Attach its game before running it.",
        ));
    }
    let mut file = OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(&memory.path)
        .map_err(|error| RuntimeError::new("io", error.to_string()))?;
    let mut hash = Sha256::new();
    let mut block = [0u8; 65536];
    loop {
        crate::memory::check_cancel(cancel)?;
        let count = file.read(&mut block).map_err(io)?;
        if count == 0 {
            break;
        }
        hash.update(&block[..count]);
    }
    if !format!("{:x}", hash.finalize()).eq_ignore_ascii_case(expected) {
        return Err(RuntimeError::invalid(
            "The native game build changed. Create its helper DLL again before running this control.",
        ));
    }
    file.seek(SeekFrom::Start(0)).map_err(io)?;
    let mut dos = [0u8; 64];
    file.read_exact(&mut dos).map_err(io)?;
    let pe = u32::from_le_bytes(dos[60..64].try_into().unwrap());
    if &dos[..2] != b"MZ" || !(64..=1024 * 1024).contains(&pe) {
        return Err(RuntimeError::invalid(
            "The native executable has an invalid PE header.",
        ));
    }
    file.seek(SeekFrom::Start(u64::from(pe))).map_err(io)?;
    let mut header = [0u8; 264];
    file.read_exact(&mut header).map_err(io)?;
    let machine = if pointer == 4 { 0x14c } else { 0x8664 };
    let magic = if pointer == 4 { 0x10b } else { 0x20b };
    let directories = if pointer == 4 { 96 } else { 112 };
    if u32::from_le_bytes(header[..4].try_into().unwrap()) != 0x4550
        || u16::from_le_bytes(header[4..6].try_into().unwrap()) != machine
        || u16::from_le_bytes(header[24..26].try_into().unwrap()) != magic
        || u32::from_le_bytes(
            header[24 + directories + 14 * 8..28 + directories + 14 * 8]
                .try_into()
                .unwrap(),
        ) != 0
    {
        return Err(RuntimeError::invalid(
            "The generated native helper requires a native Windows executable of its exact architecture.",
        ));
    }
    let image_size = u32::from_le_bytes(header[80..84].try_into().unwrap());
    let modules = memory.modules()?;
    let matches: Vec<_> = modules
        .iter()
        .filter(|module| module.path.eq_ignore_ascii_case(&memory.path))
        .collect();
    if matches.len() != 1 {
        return Err(RuntimeError::invalid(
            "The attached executable module is no longer available.",
        ));
    }
    let module = matches[0];
    if module.size != image_size {
        return Err(RuntimeError::invalid(
            "The running game does not match the generated executable image. Restart the game after updating it.",
        ));
    }
    let loaded_dos = memory.read(module.address, 64)?;
    let loaded_pe = u32::from_le_bytes(loaded_dos[60..64].try_into().unwrap());
    if &loaded_dos[..2] != b"MZ"
        || !(64..=1024 * 1024).contains(&loaded_pe)
        || loaded_pe as u64 + 88 > u64::from(module.size)
    {
        return Err(RuntimeError::invalid(
            "The running native executable has an invalid PE header.",
        ));
    }
    let loaded = memory.read(module.address + u64::from(loaded_pe), 88)?;
    for (start, count) in [(0, 6), (8, 4), (24, 2), (80, 4)] {
        if loaded[start..start + count] != header[start..start + count] {
            return Err(RuntimeError::invalid(
                "The running native executable differs from this helper's build. Restart the game and regenerate its helper.",
            ));
        }
    }
    crate::memory::check_cancel(cancel)?;
    memory.check(None)?;
    Ok(
        json!({"baseAddress":module.address,"imageSize":module.size,"sessionId":memory.id(),"processId":memory.process_id,"pointerSize":memory.pointer_size()}),
    )
}
fn io(error: std::io::Error) -> RuntimeError {
    RuntimeError::new("io", error.to_string())
}
