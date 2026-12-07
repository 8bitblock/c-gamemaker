//! Load only the hash-verified, privately staged runtime component. Cancellation
//! never terminates a target thread or releases an argument it could still read.
use crate::{
    Result, RuntimeError, asset_io as io,
    memory::Memory,
    windows::{self, Handle, ProcessMemory},
};
use std::{
    path::Path,
    ptr,
    sync::atomic::AtomicBool,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{
        Diagnostics::Debug::{ReadProcessMemory, WriteProcessMemory},
        Memory::*,
        Threading::*,
    },
};
fn check(memory: &ProcessMemory, cancel: &AtomicBool) -> Result<()> {
    crate::memory::check_cancel(cancel)?;
    memory.check(None)?;
    if !memory.can_write || memory.paused() {
        return Err(RuntimeError::invalid(
            "Runtime initialization stopped because writes are paused or the process is read-only. An earlier loading step may already have completed.",
        ));
    }
    Ok(())
}
pub fn inject(
    memory: &ProcessMemory,
    runtime: &Path,
    config: &Path,
    timeout: Duration,
    cancel: &AtomicBool,
) -> Result<()> {
    io::refuse_links(config)?;
    let config = io::absolute(config)?;
    inject_core(
        memory,
        runtime,
        &path_bytes(&config)?,
        false,
        timeout,
        cancel,
    )
    .map(|_| ())
}
pub fn inject_clr(
    memory: &ProcessMemory,
    runtime: &Path,
    bootstrap: &Path,
    root: &Path,
    cancel: &AtomicBool,
) -> Result<()> {
    if memory.pointer_size() != 4 {
        return Err(RuntimeError::invalid(
            "The CLR bootstrap requires an x86 process.",
        ));
    }
    let expected = std::env::var_os("SystemRoot")
        .map(std::path::PathBuf::from)
        .ok_or_else(|| RuntimeError::invalid("The Windows directory is unavailable."))?
        .join("Microsoft.NET/Framework/v4.0.30319/clr.dll");
    if !memory
        .modules()?
        .iter()
        .any(|module| io::same_path(Path::new(&module.path), &expected))
    {
        return Err(RuntimeError::invalid(
            "The target must already have the installed x86 CLR v4 runtime loaded.",
        ));
    }
    io::refuse_links(bootstrap)?;
    let mut bytes = vec![0u8; 20 + 32768 * 4];
    bytes[..4].copy_from_slice(&0x5443_4131u32.to_le_bytes());
    let size = bytes.len() as u32;
    bytes[4..8].copy_from_slice(&size.to_le_bytes());
    bytes[12..16].copy_from_slice(&0x8000_000Au32.to_le_bytes());
    bytes[16..20].copy_from_slice(&u32::MAX.to_le_bytes());
    for (offset, path) in [(20, bootstrap), (20 + 32768 * 2, root)] {
        let encoded = path_bytes(path)?;
        bytes[offset..offset + encoded.len()].copy_from_slice(&encoded);
    }
    let returned = inject_core(
        memory,
        runtime,
        &bytes,
        true,
        Duration::from_secs(20),
        cancel,
    )?;
    if returned.len() != bytes.len()
        || u32::from_le_bytes(returned[8..12].try_into().unwrap()) != 3
        || i32::from_le_bytes(returned[12..16].try_into().unwrap()) < 0
        || u32::from_le_bytes(returned[16..20].try_into().unwrap()) != 0
    {
        return Err(RuntimeError::invalid(
            "The CLR bootstrap did not confirm successful initialization. No second loader was started.",
        ));
    }
    Ok(())
}
fn inject_core(
    memory: &ProcessMemory,
    runtime: &Path,
    argument: &[u8],
    read_back: bool,
    timeout: Duration,
    cancel: &AtomicBool,
) -> Result<Vec<u8>> {
    check(memory, cancel)?;
    io::refuse_links(runtime)?;
    let runtime = io::absolute(runtime)?;
    let process = Handle(unsafe {
        OpenProcess(
            PROCESS_CREATE_THREAD
                | PROCESS_VM_OPERATION
                | PROCESS_VM_READ
                | PROCESS_VM_WRITE
                | PROCESS_QUERY_INFORMATION
                | PROCESS_SYNCHRONIZE,
            0,
            memory.process_id,
        )
    });
    if process.0.is_null() {
        return Err(windows::error(
            "Could not open the game for runtime initialization",
        ));
    }
    let (path, started, size) = windows::identity(process.0)?;
    if started != memory.started || !io::same_path(Path::new(&path), Path::new(&memory.path)) {
        return Err(RuntimeError::invalid(
            "The process changed before runtime initialization.",
        ));
    }
    let bytes = io::read(&runtime, 128 * 1024 * 1024)?;
    let start = studio_discovery::exports::export_rva_bytes(&runtime, bytes, size == 8, "Start")
        .map_err(RuntimeError::invalid)?;
    let basename = runtime.file_name().unwrap_or_default().to_string_lossy();
    let modules = memory.modules()?;
    let loaded = modules
        .iter()
        .filter(|module| module.name.eq_ignore_ascii_case(&basename))
        .collect::<Vec<_>>();
    if loaded.len() > 1
        || loaded
            .first()
            .is_some_and(|module| !io::same_path(Path::new(&module.path), &runtime))
    {
        return Err(RuntimeError::invalid(
            "This game has a different build of the runtime component loaded. Restart the game to use the updated build.",
        ));
    }
    let base = if let Some(module) = loaded.first() {
        module.address
    } else {
        let system = std::env::var_os("SystemRoot")
            .map(std::path::PathBuf::from)
            .ok_or_else(|| RuntimeError::invalid("The Windows system directory is unavailable."))?
            .join(if size == 4 { "SysWOW64" } else { "System32" });
        let kernel = system.join("KernelBase.dll");
        let kernel_modules = modules
            .iter()
            .filter(|module| module.name.eq_ignore_ascii_case("KernelBase.dll"))
            .collect::<Vec<_>>();
        if kernel_modules.len() != 1 {
            return Err(RuntimeError::invalid(
                "The target's KernelBase.dll is absent or ambiguous.",
            ));
        }
        let expected_logical = std::env::var_os("SystemRoot")
            .map(std::path::PathBuf::from)
            .unwrap()
            .join("System32/KernelBase.dll");
        if !io::same_path(Path::new(&kernel_modules[0].path), &kernel)
            && !(size == 4 && io::same_path(Path::new(&kernel_modules[0].path), &expected_logical))
        {
            return Err(RuntimeError::invalid(
                "The target's system loader path is not the Windows system image.",
            ));
        }
        let rva = studio_discovery::exports::export_rva(&kernel, size == 8, "LoadLibraryW")
            .map_err(RuntimeError::invalid)?;
        let exit = remote(
            memory,
            &process,
            kernel_modules[0].address + u64::from(rva),
            &path_bytes(&runtime)?,
            false,
            Duration::from_secs(15),
            cancel,
        )?
        .0;
        if exit == 0 {
            return Err(RuntimeError::invalid(
                "The game could not load its verified runtime component.",
            ));
        }
        let matches = memory
            .modules()?
            .into_iter()
            .filter(|module| io::same_path(Path::new(&module.path), &runtime))
            .collect::<Vec<_>>();
        if matches.len() != 1 {
            return Err(RuntimeError::invalid(
                "The runtime loaded but its exact module could not be located. No retry was made.",
            ));
        }
        matches[0].address
    };
    let (exit, returned) = remote(
        memory,
        &process,
        base + u64::from(start),
        argument,
        read_back,
        timeout,
        cancel,
    )?;
    if exit != 0 {
        return Err(RuntimeError::invalid(format!(
            "The runtime Start entry point returned {exit}. Inspect its runtime log before repeating the operation."
        )));
    }
    Ok(returned)
}
fn path_bytes(argument: &Path) -> Result<Vec<u8>> {
    let text = argument
        .to_str()
        .filter(|path| !path.contains('\0') && path.encode_utf16().count() < 32768)
        .ok_or_else(|| {
            RuntimeError::argument(
                "The runtime argument path is not valid UTF-16 or exceeds its limit.",
            )
        })?;
    Ok(text
        .encode_utf16()
        .chain(Some(0))
        .flat_map(u16::to_le_bytes)
        .collect())
}
fn remote(
    memory: &ProcessMemory,
    process: &Handle,
    entry: u64,
    bytes: &[u8],
    read_back: bool,
    timeout: Duration,
    cancel: &AtomicBool,
) -> Result<(u32, Vec<u8>)> {
    check(memory, cancel)?;
    let address = unsafe {
        VirtualAllocEx(
            process.0,
            ptr::null(),
            bytes.len(),
            MEM_COMMIT | MEM_RESERVE,
            PAGE_READWRITE,
        )
    };
    if address.is_null() {
        return Err(windows::error("Could not allocate the runtime argument"));
    }
    let mut release = true;
    let result = (|| {
        check(memory, cancel)?;
        let mut written = 0;
        if unsafe {
            WriteProcessMemory(
                process.0,
                address,
                bytes.as_ptr().cast(),
                bytes.len(),
                &mut written,
            )
        } == 0
            || written != bytes.len()
        {
            return Err(windows::error(
                "Could not write the complete runtime argument",
            ));
        }
        check(memory, cancel)?;
        let start = Some(unsafe {
            std::mem::transmute::<usize, unsafe extern "system" fn(*mut std::ffi::c_void) -> u32>(
                entry as usize,
            )
        });
        let thread = Handle(unsafe {
            CreateRemoteThread(
                process.0,
                ptr::null(),
                0,
                start,
                address,
                0,
                ptr::null_mut(),
            )
        });
        if thread.0.is_null() {
            return Err(windows::error(
                "Could not start the verified runtime entry point",
            ));
        }
        release = false;
        let deadline = Instant::now() + timeout;
        loop {
            match unsafe { WaitForSingleObject(thread.0, 20) } {
                WAIT_OBJECT_0 => {
                    release = true;
                    let mut exit = 0;
                    if unsafe { GetExitCodeThread(thread.0, &mut exit) } == 0 {
                        return Err(windows::error(
                            "Could not read the runtime initialization result",
                        ));
                    }
                    let mut returned = if read_back {
                        vec![0u8; bytes.len()]
                    } else {
                        Vec::new()
                    };
                    if read_back {
                        let mut read = 0;
                        if unsafe {
                            ReadProcessMemory(
                                process.0,
                                address,
                                returned.as_mut_ptr().cast(),
                                returned.len(),
                                &mut read,
                            )
                        } == 0
                            || read != returned.len()
                        {
                            return Err(windows::error(
                                "Could not read the complete runtime bootstrap result",
                            ));
                        }
                    }
                    return Ok((exit, returned));
                }
                WAIT_TIMEOUT => {
                    if let Err(mut error) = check(memory, cancel) {
                        error.message.push_str(" The game initialization may still complete. Its thread and in-use memory were left intact; no retry was made.");
                        return Err(error);
                    }
                    if Instant::now() >= deadline {
                        return Err(RuntimeError::new(
                            "timeout",
                            "The runtime initialization did not finish in time. Its game thread may still complete; inspect its log before retrying. In-use memory was left intact.",
                        ));
                    }
                }
                _ => {
                    return Err(windows::error(
                        "Could not wait for the runtime initialization",
                    ));
                }
            }
        }
    })();
    if release {
        unsafe {
            VirtualFreeEx(process.0, address, 0, MEM_RELEASE);
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    #[ignore = "Build the x64 and x86 attachment fixture examples first; see test-native-attachment.ps1."]
    fn owned_x64_and_x86_attachments_use_real_remote_abi_and_preserve_timed_out_arguments() {
        let workspace = Path::new(env!("CARGO_MANIFEST_DIR"))
            .parent()
            .unwrap()
            .parent()
            .unwrap();
        let root = std::env::temp_dir().join(format!("studio-attach-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&root).unwrap();
        for (architecture, folder, size) in [
            ("x64", workspace.join("target/debug/examples"), 8),
            (
                "x86",
                workspace.join("target/i686-pc-windows-msvc/debug/examples"),
                4,
            ),
        ] {
            let target = folder.join("attachment-target.exe");
            let source = folder.join("attachment_fixture.dll");
            assert!(
                target.is_file() && source.is_file(),
                "Build both fixture examples before running this ignored integration test."
            );
            let directory = root.join(architecture);
            std::fs::create_dir_all(&directory).unwrap();
            let runtime = directory.join("attachment_fixture.dll");
            std::fs::copy(source, &runtime).unwrap();
            let (identity, owned) =
                windows::launch_owned(&json!({"executablePath":target})).unwrap();
            let memory = ProcessMemory::attach(&identity, &directory).unwrap();
            assert_eq!(memory.pointer_size(), size);
            for (name, timeout, expected) in [
                ("completed", Duration::from_secs(3), true),
                ("timed-out", Duration::from_millis(25), false),
            ] {
                let output = directory.join(format!("{name}.json"));
                let config = directory.join(format!("{name}.config"));
                let nonce = uuid::Uuid::new_v4().to_string();
                io::immutable(
                    &config,
                    &serde_json::to_vec(&json!({"output":output,"nonce":nonce})).unwrap(),
                )
                .unwrap();
                let result = inject(&memory, &runtime, &config, timeout, &AtomicBool::new(false));
                assert_eq!(result.is_ok(), expected, "{architecture}: {result:?}");
                if !expected {
                    assert_eq!(result.unwrap_err().kind, "timeout");
                }
                let until = Instant::now() + Duration::from_secs(3);
                while !output.is_file() && Instant::now() < until {
                    std::thread::sleep(Duration::from_millis(10));
                }
                let proof = io::json(&output, 4096).unwrap();
                assert_eq!(proof["processId"], identity["processId"]);
                assert_eq!(proof["pointerSize"], size);
                assert_eq!(proof["nonce"], nonce);
                assert!(owned.alive());
            }
            memory.close();
            owned.stop();
            assert!(!owned.alive());
        }
        std::fs::remove_dir_all(root).unwrap();
    }
}
