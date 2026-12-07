//! One bounded native pipe exchange, bound to an exact OS process instance.
//! A write is never replayed, even if a timeout makes its outcome uncertain.
use crate::{
    Result, RuntimeError,
    windows::{self, Handle},
};
use serde_json::Value;
use std::{
    ptr,
    sync::atomic::AtomicBool,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::*,
    Storage::FileSystem::*,
    System::{IO::*, Pipes::*, Threading::*},
};
fn identity(pid: u32, started: i64) -> Result<()> {
    if windows::process_identity(pid)?["startTimeUtcTicks"] != started {
        return Err(RuntimeError::invalid(
            "The request's target process changed.",
        ));
    }
    Ok(())
}
fn check(cancel: &AtomicBool, until: Instant) -> Result<()> {
    crate::memory::check_cancel(cancel)?;
    if Instant::now() >= until {
        return Err(RuntimeError::new(
            "timeout",
            "The runtime request timed out.",
        ));
    }
    Ok(())
}
pub fn exchange(
    name: &str,
    pid: u32,
    started: i64,
    request: &Value,
    limit: usize,
    cancel: &AtomicBool,
) -> Result<Value> {
    exchange_timeout(
        name,
        pid,
        started,
        request,
        limit,
        cancel,
        Duration::from_secs(10),
    )
}
pub fn exchange_timeout(
    name: &str,
    pid: u32,
    started: i64,
    request: &Value,
    limit: usize,
    cancel: &AtomicBool,
    timeout: Duration,
) -> Result<Value> {
    let mut sent = false;
    let result = (|| {
        let until = Instant::now() + timeout;
        identity(pid, started)?;
        check(cancel, until)?;
        let mut payload = serde_json::to_vec(request).map_err(crate::asset_io::error)?;
        if payload.len() > 65_536 {
            return Err(RuntimeError::argument(
                "The runtime request exceeds 64 KiB.",
            ));
        }
        payload.push(b'\n');
        let pipe = connect(
            name,
            pid,
            started,
            cancel,
            until.min(Instant::now() + Duration::from_secs(2)),
        )?;
        identity(pid, started)?;
        check(cancel, until)?;
        sent = true;
        transfer(&pipe, &mut payload, true, cancel, until)?;
        let mut response = Vec::new();
        loop {
            let mut bytes = vec![0u8; 4096];
            let count = transfer(&pipe, &mut bytes, false, cancel, until)?;
            if count == 0 {
                return Err(RuntimeError::new(
                    "io",
                    "The runtime disconnected before replying.",
                ));
            }
            let end = bytes[..count].iter().position(|byte| *byte == b'\n');
            let count = end.unwrap_or(count);
            if response.len() + count > limit {
                return Err(RuntimeError::new(
                    "io",
                    "The runtime response exceeds its size limit.",
                ));
            }
            response.extend_from_slice(&bytes[..count]);
            if end.is_some() {
                break;
            }
        }
        identity(pid, started)?;
        serde_json::from_slice(&response).map_err(crate::asset_io::error)
    })();
    result.map_err(|mut error|{if sent{error.message.push_str(" The action may have started; inspect the target before repeating it. No retry was made.");}else{error.message.push_str(" The request was not sent.");}error})
}
pub fn available(
    name: &str,
    pid: u32,
    started: i64,
    cancel: &AtomicBool,
    timeout: Duration,
) -> Result<bool> {
    match connect(name, pid, started, cancel, Instant::now() + timeout) {
        Ok(_) => Ok(true),
        Err(error) if error.kind == "not_connected" => Ok(false),
        Err(error) => Err(error),
    }
}
fn connect(
    name: &str,
    pid: u32,
    started: i64,
    cancel: &AtomicBool,
    until: Instant,
) -> Result<Handle> {
    if name.is_empty() || name.contains(['\\', '/', '\0']) {
        return Err(RuntimeError::argument("Invalid local runtime pipe name."));
    }
    let path = format!("\\\\.\\pipe\\{name}")
        .encode_utf16()
        .chain(Some(0))
        .collect::<Vec<_>>();
    loop {
        crate::memory::check_cancel(cancel)?;
        identity(pid, started)?;
        let pipe = Handle(unsafe {
            CreateFileW(
                path.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                ptr::null(),
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                ptr::null_mut(),
            )
        });
        if pipe.0 != INVALID_HANDLE_VALUE {
            let mut server = 0;
            if unsafe { GetNamedPipeServerProcessId(pipe.0, &mut server) } == 0 || server != pid {
                return Err(RuntimeError::invalid(
                    "The runtime pipe does not belong to the attached process.",
                ));
            }
            identity(pid, started)?;
            same_user(pid)?;
            return Ok(pipe);
        }
        let code = unsafe { GetLastError() };
        if !matches!(code, ERROR_PIPE_BUSY | ERROR_FILE_NOT_FOUND) {
            return Err(windows::error("Cannot connect to the local runtime pipe"));
        }
        if Instant::now() >= until {
            return Err(RuntimeError::new(
                "not_connected",
                "The runtime did not accept a connection in time. Check that its matching component is loaded.",
            ));
        }
        std::thread::sleep(Duration::from_millis(10));
    }
}
fn same_user(pid: u32) -> Result<()> {
    fn token(process: HANDLE) -> Result<Vec<usize>> {
        let mut raw = ptr::null_mut();
        if unsafe { OpenProcessToken(process, TOKEN_QUERY, &mut raw) } == 0 {
            return Err(windows::error("Cannot verify runtime pipe owner"));
        }
        let token = Handle(raw);
        let mut needed = 0;
        unsafe {
            GetTokenInformation(token.0, TokenUser, ptr::null_mut(), 0, &mut needed);
        }
        if !(std::mem::size_of::<TOKEN_USER>() as u32..=65536).contains(&needed) {
            return Err(RuntimeError::invalid(
                "The runtime pipe owner identity is invalid.",
            ));
        }
        let mut bytes = vec![0usize; (needed as usize).div_ceil(std::mem::size_of::<usize>())];
        if unsafe {
            GetTokenInformation(
                token.0,
                TokenUser,
                bytes.as_mut_ptr().cast(),
                needed,
                &mut needed,
            )
        } == 0
        {
            return Err(windows::error("Cannot read runtime pipe owner"));
        }
        Ok(bytes)
    }
    let process = Handle(unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) });
    if process.0.is_null() {
        return Err(windows::error("Cannot verify runtime server account"));
    }
    let server = token(process.0)?;
    let current = token(unsafe { GetCurrentProcess() })?;
    let server = unsafe { &*server.as_ptr().cast::<TOKEN_USER>() };
    let current = unsafe { &*current.as_ptr().cast::<TOKEN_USER>() };
    if unsafe { EqualSid(server.User.Sid, current.User.Sid) } == 0 {
        return Err(RuntimeError::invalid(
            "The runtime pipe belongs to a different Windows account.",
        ));
    }
    Ok(())
}
fn transfer(
    pipe: &Handle,
    bytes: &mut [u8],
    write: bool,
    cancel: &AtomicBool,
    until: Instant,
) -> Result<usize> {
    check(cancel, until)?;
    let event = Handle(unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) });
    if event.0.is_null() {
        return Err(windows::error("Cannot create runtime I/O event"));
    }
    let mut overlapped = OVERLAPPED {
        hEvent: event.0,
        ..Default::default()
    };
    let mut transferred = 0;
    let started = unsafe {
        if write {
            WriteFile(
                pipe.0,
                bytes.as_ptr(),
                bytes.len() as u32,
                &mut transferred,
                &mut overlapped,
            )
        } else {
            ReadFile(
                pipe.0,
                bytes.as_mut_ptr(),
                bytes.len() as u32,
                &mut transferred,
                &mut overlapped,
            )
        }
    };
    if started == 0 {
        let error = unsafe { GetLastError() };
        if error != ERROR_IO_PENDING {
            return Err(windows::error("Runtime pipe I/O failed"));
        }
        loop {
            if let Err(error) = check(cancel, until) {
                unsafe {
                    CancelIoEx(pipe.0, &overlapped);
                    GetOverlappedResult(pipe.0, &overlapped, &mut transferred, 1);
                }
                return Err(error);
            }
            match unsafe { WaitForSingleObject(event.0, 20) } {
                WAIT_OBJECT_0 => break,
                WAIT_TIMEOUT => {}
                _ => {
                    unsafe {
                        CancelIoEx(pipe.0, &overlapped);
                        GetOverlappedResult(pipe.0, &overlapped, &mut transferred, 1);
                    }
                    return Err(windows::error("Runtime pipe I/O wait failed"));
                }
            }
        }
        if unsafe { GetOverlappedResult(pipe.0, &overlapped, &mut transferred, 0) } == 0 {
            return Err(windows::error("Runtime pipe I/O did not complete"));
        }
    }
    if write && transferred as usize != bytes.len() {
        return Err(RuntimeError::new(
            "io",
            "The runtime request was only partially sent.",
        ));
    }
    Ok(transferred as usize)
}
