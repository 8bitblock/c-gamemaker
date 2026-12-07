use crate::{
    Cancellation, Result, now_ticks,
    windows::{Handle, wide},
};
use std::{
    ffi::c_void,
    ptr::null_mut,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
    System::{IO::*, Pipes::*, Threading::*},
};
type Handler = dyn Fn(&[u8], Arc<Cancellation>) -> Result<Vec<u8>> + Send + Sync + 'static;
pub struct ServerOptions {
    pub name: String,
    pub read_timeout: Duration,
    pub maximum_response: usize,
    pub handler: Arc<Handler>,
    pub log: Arc<dyn Fn(&str) + Send + Sync>,
}
/// Starts a current-user-only pipe and returns only after first-instance ownership succeeds.
pub fn start(options: ServerOptions) -> Result<()> {
    let handle = start_owned(options)?;
    std::mem::forget(handle);
    Ok(())
}
struct ServerState {
    stop: Handle,
    finished: AtomicBool,
    error: Mutex<Option<String>>,
}
pub struct ServerHandle {
    state: Arc<ServerState>,
}
impl ServerHandle {
    pub fn stop(&self) {
        unsafe {
            SetEvent(self.state.stop.0);
        }
    }
    pub fn is_finished(&self) -> bool {
        self.state.finished.load(Ordering::Acquire)
    }
    pub fn error(&self) -> Option<String> {
        self.state.error.lock().ok().and_then(|error| error.clone())
    }
}
impl Drop for ServerHandle {
    fn drop(&mut self) {
        self.stop();
    }
}
pub fn start_owned(options: ServerOptions) -> Result<ServerHandle> {
    let (tx, rx) = mpsc::sync_channel(1);
    let state = Arc::new(ServerState {
        stop: Handle::event()?,
        finished: AtomicBool::new(false),
        error: Mutex::new(None),
    });
    let worker = state.clone();
    std::thread::Builder::new()
        .name("trainer-target-pipe".into())
        .spawn(move || {
            if let Err(error) = run(options, &tx, &worker) {
                if let Ok(mut slot) = worker.error.lock() {
                    *slot = Some(error.clone());
                }
                let _ = tx.send(Err(error));
            }
            worker.finished.store(true, Ordering::Release);
        })
        .map_err(|e| e.to_string())?;
    match rx.recv_timeout(Duration::from_secs(5)) {
        Ok(Ok(())) => Ok(ServerHandle { state }),
        Ok(Err(error)) => Err(error),
        Err(_) => {
            unsafe {
                SetEvent(state.stop.0);
            }
            Err("Native runtime pipe did not become ready within five seconds.".into())
        }
    }
}
fn stopped(stop: HANDLE) -> bool {
    unsafe { WaitForSingleObject(stop, 0) == WAIT_OBJECT_0 }
}
fn run(
    options: ServerOptions,
    ready: &mpsc::SyncSender<Result<()>>,
    state: &ServerState,
) -> Result<()> {
    let security = Security::new()?;
    let attributes = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: security.0,
        bInheritHandle: 0,
    };
    let name = wide(&options.name);
    let active = Arc::new(AtomicUsize::new(0));
    let mut first = true;
    while !stopped(state.stop.0) {
        let raw = unsafe {
            CreateNamedPipeW(
                name.as_ptr(),
                PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_REJECT_REMOTE_CLIENTS,
                1,
                65536,
                65536,
                0,
                &attributes,
            )
        };
        if raw == INVALID_HANDLE_VALUE {
            return Err(format!(
                "Cannot create the owned runtime pipe: {}",
                std::io::Error::last_os_error()
            ));
        }
        let pipe = Handle(raw);
        if first {
            ready
                .send(Ok(()))
                .map_err(|_| "Pipe startup receiver disappeared")?;
            first = false;
        }
        let event = Handle::event()?;
        let mut overlap = OVERLAPPED {
            hEvent: event.0,
            ..Default::default()
        };
        let connected = unsafe { ConnectNamedPipe(pipe.0, &mut overlap) };
        let error = if connected != 0 {
            0
        } else {
            unsafe { GetLastError() }
        };
        let mut transferred = 0;
        let connected = connected != 0
            || error == ERROR_PIPE_CONNECTED
            || (error == ERROR_IO_PENDING
                && wait_io_stop(
                    pipe.0,
                    &mut overlap,
                    INFINITE,
                    &mut transferred,
                    state.stop.0,
                ));
        if connected
            && !stopped(state.stop.0)
            && let Err(error) = serve(pipe.0, &options, active.clone(), state.stop.0)
        {
            (options.log)(&error);
        }
    }
    Ok(())
}
fn serve(
    pipe: HANDLE,
    options: &ServerOptions,
    active: Arc<AtomicUsize>,
    stop: HANDLE,
) -> Result<()> {
    let line = read_line(pipe, options.read_timeout, stop)?;
    let disconnected = Arc::new(Handle::event()?);
    let mut cancellation = Cancellation::new(now_ticks() + 150_000_000);
    cancellation.disconnected = Some(disconnected.clone());
    let cancellation = Arc::new(cancellation);
    struct Delivery {
        cancellation: Arc<Cancellation>,
        sent: bool,
    }
    impl Drop for Delivery {
        fn drop(&mut self) {
            if !self.sent {
                self.cancellation.cancelled.store(true, Ordering::Release);
            }
            self.cancellation.finished.store(true, Ordering::Release);
        }
    }
    let mut delivery = Delivery {
        cancellation: cancellation.clone(),
        sent: false,
    };
    let done = Arc::new(Handle::event()?);
    if active
        .fetch_update(Ordering::AcqRel, Ordering::Acquire, |count| {
            (count < 16).then_some(count + 1)
        })
        .is_err()
    {
        return Err("Native runtime has too many unfinished requests.".into());
    }
    let mut probe = 0u8;
    let mut transferred = 0;
    let mut overlap = OVERLAPPED {
        hEvent: disconnected.0,
        ..Default::default()
    };
    let immediate = unsafe { ReadFile(pipe, &mut probe, 1, &mut transferred, &mut overlap) };
    if immediate != 0 || unsafe { GetLastError() } != ERROR_IO_PENDING {
        active.fetch_sub(1, Ordering::AcqRel);
        cancellation.cancelled.store(true, Ordering::Release);
        return Ok(());
    }
    let (tx, rx) = mpsc::sync_channel(1);
    let handler = options.handler.clone();
    let flag = cancellation.clone();
    let finished = done.clone();
    let active_worker = active.clone();
    let thread=std::thread::Builder::new().name("trainer-target-request".into()).spawn(move||{let result=std::panic::catch_unwind(std::panic::AssertUnwindSafe(||handler(&line,flag.clone()))).unwrap_or_else(|_|Err("Native backend failed. A started operation may have completed; no retry was made.".into()));let _=tx.send(result);active_worker.fetch_sub(1,Ordering::AcqRel);unsafe{SetEvent(finished.0);}});
    if let Err(error) = thread {
        active.fetch_sub(1, Ordering::AcqRel);
        cancellation.cancelled.store(true, Ordering::Release);
        drain_probe(pipe, &mut overlap, &mut transferred);
        return Err(error.to_string());
    }
    let events = [done.0, disconnected.0, stop];
    let outcome = unsafe { WaitForMultipleObjects(3, events.as_ptr(), 0, 15000) };
    let deliver = outcome == WAIT_OBJECT_0
        && !stopped(stop)
        && unsafe { WaitForSingleObject(disconnected.0, 0) } != WAIT_OBJECT_0;
    if !deliver {
        cancellation.cancelled.store(true, Ordering::Release);
    }
    drain_probe(pipe, &mut overlap, &mut transferred);
    if deliver {
        let mut response = rx
            .recv_timeout(Duration::from_secs(1))
            .map_err(|_| "Native work completed without a response")??;
        if response.len() > options.maximum_response {
            return Err("Native runtime response exceeds its bounds.".into());
        }
        response.push(b'\n');
        write_all(pipe, &response)?;
        delivery.sent = true;
    }
    Ok(())
}
fn drain_probe(pipe: HANDLE, overlap: &mut OVERLAPPED, transferred: &mut u32) {
    unsafe {
        CancelIoEx(pipe, overlap);
        GetOverlappedResult(pipe, overlap, transferred, 1);
    }
}
fn wait_io(pipe: HANDLE, overlap: &mut OVERLAPPED, timeout: u32, transferred: &mut u32) -> bool {
    if unsafe { WaitForSingleObject(overlap.hEvent, timeout) } != WAIT_OBJECT_0 {
        drain_probe(pipe, overlap, transferred);
        return false;
    }
    unsafe { GetOverlappedResult(pipe, overlap, transferred, 0) != 0 }
}
fn wait_io_stop(
    pipe: HANDLE,
    overlap: &mut OVERLAPPED,
    timeout: u32,
    transferred: &mut u32,
    stop: HANDLE,
) -> bool {
    let events = [overlap.hEvent, stop];
    if unsafe { WaitForMultipleObjects(2, events.as_ptr(), 0, timeout) } != WAIT_OBJECT_0 {
        drain_probe(pipe, overlap, transferred);
        return false;
    }
    unsafe { GetOverlappedResult(pipe, overlap, transferred, 0) != 0 }
}
fn read_line(pipe: HANDLE, timeout: Duration, stop: HANDLE) -> Result<Vec<u8>> {
    let started = Instant::now();
    let mut line = Vec::new();
    while started.elapsed() < timeout {
        let event = Handle::event()?;
        let mut overlap = OVERLAPPED {
            hEvent: event.0,
            ..Default::default()
        };
        let mut bytes = [0u8; 4096];
        let mut count = 0;
        let complete = unsafe {
            ReadFile(
                pipe,
                bytes.as_mut_ptr(),
                bytes.len() as u32,
                &mut count,
                &mut overlap,
            )
        };
        if complete == 0 && unsafe { GetLastError() } != ERROR_IO_PENDING {
            return Err("Native request pipe disconnected.".into());
        }
        let left = timeout
            .saturating_sub(started.elapsed())
            .as_millis()
            .min(u128::from(u32::MAX)) as u32;
        if !wait_io_stop(pipe, &mut overlap, left, &mut count, stop) || count == 0 {
            return Err("Native request exceeded its read deadline or disconnected.".into());
        }
        let bytes = &bytes[..count as usize];
        let newline = bytes.iter().position(|b| *b == b'\n');
        let end = newline.unwrap_or(bytes.len());
        if line.len() + end > 65536 {
            return Err("Native runtime request exceeds 64 KiB.".into());
        }
        line.extend_from_slice(&bytes[..end]);
        if let Some(newline) = newline {
            if newline + 1 != bytes.len() {
                return Err("Only one runtime request is allowed per connection.".into());
            }
            return Ok(line);
        }
    }
    Err("Native request exceeded its read deadline.".into())
}
fn write_all(pipe: HANDLE, bytes: &[u8]) -> Result<()> {
    let event = Handle::event()?;
    let mut overlap = OVERLAPPED {
        hEvent: event.0,
        ..Default::default()
    };
    let mut count = 0;
    let completed = unsafe {
        WriteFile(
            pipe,
            bytes.as_ptr(),
            bytes.len() as u32,
            &mut count,
            &mut overlap,
        )
    };
    if (completed == 0 && unsafe { GetLastError() } != ERROR_IO_PENDING)
        || !wait_io(pipe, &mut overlap, 2000, &mut count)
        || count as usize != bytes.len()
    {
        return Err("Native response could not be delivered; no operation was retried.".into());
    }
    Ok(())
}
struct Security(*mut c_void);
impl Drop for Security {
    fn drop(&mut self) {
        unsafe {
            LocalFree(self.0);
        }
    }
}
impl Security {
    fn new() -> Result<Self> {
        let mut token = null_mut();
        if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
            return Err("Cannot read current-user pipe security.".into());
        }
        let token = Handle(token);
        let mut length = 0;
        unsafe {
            GetTokenInformation(token.0, TokenUser, null_mut(), 0, &mut length);
        }
        if length == 0 || length > 65536 {
            return Err("Invalid current-user token information.".into());
        }
        let mut user = vec![0usize; (length as usize).div_ceil(std::mem::size_of::<usize>())];
        if unsafe {
            GetTokenInformation(
                token.0,
                TokenUser,
                user.as_mut_ptr().cast(),
                length,
                &mut length,
            )
        } == 0
        {
            return Err("Cannot read current-user SID.".into());
        }
        let info = unsafe { &*user.as_ptr().cast::<TOKEN_USER>() };
        let mut sid = null_mut();
        if unsafe { ConvertSidToStringSidW(info.User.Sid, &mut sid) } == 0 {
            return Err("Cannot format current-user SID.".into());
        }
        let text = unsafe {
            let mut len = 0;
            while *sid.add(len) != 0 {
                len += 1;
            }
            let text = String::from_utf16_lossy(std::slice::from_raw_parts(sid, len));
            LocalFree(sid.cast());
            text
        };
        let sddl = wide(&format!("D:P(A;;GA;;;{text})"));
        let mut descriptor = null_mut();
        if unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl.as_ptr(),
                1,
                &mut descriptor,
                null_mut(),
            )
        } == 0
        {
            return Err("Cannot create current-user pipe security.".into());
        }
        Ok(Self(descriptor))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Write};
    fn options(name: String, handler: Arc<Handler>) -> ServerOptions {
        ServerOptions {
            name,
            read_timeout: Duration::from_secs(2),
            maximum_response: 65536,
            handler,
            log: Arc::new(|_| {}),
        }
    }
    fn stopped_within(handle: &ServerHandle) {
        let started = Instant::now();
        while !handle.is_finished() && started.elapsed() < Duration::from_secs(2) {
            std::thread::sleep(Duration::from_millis(2));
        }
        assert!(handle.is_finished(), "owned pipe did not stop");
        assert_eq!(handle.error(), None);
    }
    #[test]
    fn owned_pipe_serves_then_releases_first_instance() {
        let name = format!(
            r"\\.\pipe\TrainerStudio.RustTarget.Test.{}",
            uuid::Uuid::new_v4()
        );
        let handler: Arc<Handler> = Arc::new(|line, _| Ok(line.to_vec()));
        let server = start_owned(options(name.clone(), handler.clone())).unwrap();
        assert!(start_owned(options(name.clone(), handler.clone())).is_err());
        let mut file = std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(&name)
            .unwrap();
        file.write_all("{\"text\":\"café\"}\n".as_bytes()).unwrap();
        let mut response = String::new();
        BufReader::new(&mut file).read_line(&mut response).unwrap();
        assert_eq!(response, "{\"text\":\"café\"}\n");
        drop(file);
        server.stop();
        stopped_within(&server);
        let replacement = start_owned(options(name, handler)).unwrap();
        replacement.stop();
        stopped_within(&replacement);
    }
    #[test]
    fn stopping_active_pipe_cancels_work_before_mutation() {
        let name = format!(
            r"\\.\pipe\TrainerStudio.RustTarget.Cancel.{}",
            uuid::Uuid::new_v4()
        );
        let entered = Arc::new(AtomicBool::new(false));
        let cancelled = Arc::new(AtomicBool::new(false));
        let e = entered.clone();
        let c = cancelled.clone();
        let server = start_owned(options(
            name.clone(),
            Arc::new(move |_, flag| {
                e.store(true, Ordering::Release);
                while flag.check().is_ok() {
                    std::thread::sleep(Duration::from_millis(1));
                }
                c.store(true, Ordering::Release);
                assert!(flag.before_mutation().is_err());
                Ok(b"{}".to_vec())
            }),
        ))
        .unwrap();
        let mut file = std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(name)
            .unwrap();
        file.write_all(b"{}\n").unwrap();
        let started = Instant::now();
        while !entered.load(Ordering::Acquire) && started.elapsed() < Duration::from_secs(2) {
            std::thread::sleep(Duration::from_millis(1));
        }
        assert!(entered.load(Ordering::Acquire));
        server.stop();
        stopped_within(&server);
        let started = Instant::now();
        while !cancelled.load(Ordering::Acquire) && started.elapsed() < Duration::from_secs(2) {
            std::thread::sleep(Duration::from_millis(1));
        }
        assert!(cancelled.load(Ordering::Acquire));
    }
}
