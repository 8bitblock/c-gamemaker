#![cfg(windows)]
use crate::{
    Result, RuntimeError,
    memory::{Memory, Module, Region},
};
use serde_json::{Value, json};
use std::{
    fs::{File, OpenOptions},
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Path, PathBuf},
    ptr,
    sync::{
        Mutex,
        atomic::{AtomicBool, Ordering},
    },
};
use windows_sys::Win32::{
    Foundation::*,
    System::{
        Diagnostics::{
            Debug::{ReadProcessMemory, WriteProcessMemory},
            ToolHelp::*,
        },
        Memory::*,
        Threading::*,
    },
};

pub(crate) fn error(message: &str) -> RuntimeError {
    RuntimeError::new(
        "io",
        format!("{message}: {}", std::io::Error::last_os_error()),
    )
}
pub(crate) struct Handle(pub HANDLE);
unsafe impl Send for Handle {}
unsafe impl Sync for Handle {}
impl Drop for Handle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}
fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(Some(0)).collect()
}
fn string(buffer: &[u16]) -> String {
    String::from_utf16_lossy(
        &buffer[..buffer
            .iter()
            .position(|item| *item == 0)
            .unwrap_or(buffer.len())],
    )
}
fn open(pid: u32, access: u32) -> Result<Handle> {
    let handle = unsafe { OpenProcess(access, 0, pid) };
    if handle.is_null() {
        Err(error("Unable to open this process; check its permissions"))
    } else {
        Ok(Handle(handle))
    }
}
pub(crate) fn identity(handle: HANDLE) -> Result<(String, i64, usize)> {
    let mut path = vec![0u16; 32_768];
    let mut length = path.len() as u32;
    if unsafe { QueryFullProcessImageNameW(handle, 0, path.as_mut_ptr(), &mut length) } == 0 {
        return Err(error("Unable to read the process image path"));
    }
    path.truncate(length as usize);
    let mut created = FILETIME::default();
    let mut exited = FILETIME::default();
    let mut kernel = FILETIME::default();
    let mut user = FILETIME::default();
    if unsafe { GetProcessTimes(handle, &mut created, &mut exited, &mut kernel, &mut user) } == 0 {
        return Err(error("Unable to read the process start identity"));
    }
    let ticks = ((u64::from(created.dwHighDateTime) << 32) | u64::from(created.dwLowDateTime))
        .checked_add(504_911_232_000_000_000)
        .ok_or_else(|| RuntimeError::invalid("Invalid process creation time."))?;
    let mut process_machine = 0;
    let mut native_machine = 0;
    if unsafe { IsWow64Process2(handle, &mut process_machine, &mut native_machine) } == 0 {
        return Err(error("Unable to read target architecture"));
    }
    let pointer_size = match (process_machine, native_machine) {
        (0x014c, _) => 4,
        (0, 0x8664) => 8,
        _ => {
            return Err(RuntimeError::new(
                "unsupported",
                "Only x86 and x64 target processes are supported.",
            ));
        }
    };
    Ok((String::from_utf16_lossy(&path), ticks as i64, pointer_size))
}
pub fn process_identity(pid: u32) -> Result<Value> {
    let handle = open(pid, PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE)?;
    if unsafe { WaitForSingleObject(handle.0, 0) } != WAIT_TIMEOUT {
        return Err(RuntimeError::invalid("The process has exited."));
    }
    let (path, ticks, size) = identity(handle.0)?;
    let name = Path::new(&path)
        .file_stem()
        .unwrap_or_default()
        .to_string_lossy();
    Ok(
        json!({"processId":pid,"name":name,"executablePath":path,"startTimeUtcTicks":ticks,"architecture":if size==4{"x86"}else{"x64"}}),
    )
}
pub fn process_list() -> Result<Value> {
    let snapshot = Handle(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) });
    if snapshot.0 == INVALID_HANDLE_VALUE {
        return Err(error("Unable to enumerate processes"));
    }
    let mut entry = PROCESSENTRY32W {
        dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
        ..Default::default()
    };
    let mut items = Vec::new();
    let mut more = unsafe { Process32FirstW(snapshot.0, &mut entry) };
    while more != 0 {
        if let Ok(value) = process_identity(entry.th32ProcessID) {
            items.push(value);
        }
        more = unsafe { Process32NextW(snapshot.0, &mut entry) };
    }
    items.sort_by(|left, right| {
        left["name"]
            .as_str()
            .unwrap_or("")
            .to_lowercase()
            .cmp(&right["name"].as_str().unwrap_or("").to_lowercase())
            .then_with(|| left["processId"].as_u64().cmp(&right["processId"].as_u64()))
    });
    Ok(json!(items))
}
pub fn process_modules(pid: u32) -> Result<Value> {
    let handle = open(
        pid,
        PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_SYNCHRONIZE,
    )?;
    let (path, started, pointer_size) = identity(handle.0)?;
    let memory = ProcessMemory {
        handle,
        process_id: pid,
        path,
        started,
        can_write: false,
        id: uuid::Uuid::new_v4().to_string(),
        pointer_size,
        pause: AtomicBool::new(true),
        closed: AtomicBool::new(false),
        gate: Mutex::new(()),
        lease: Mutex::new(None),
    };
    Ok(json!(memory.modules()?))
}
pub fn utc_now() -> String {
    let mut time = SYSTEMTIME::default();
    unsafe {
        windows_sys::Win32::System::SystemInformation::GetSystemTime(&mut time);
    }
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",
        time.wYear,
        time.wMonth,
        time.wDay,
        time.wHour,
        time.wMinute,
        time.wSecond,
        time.wMilliseconds
    )
}
pub fn utc_ticks() -> i64 {
    let mut time = FILETIME::default();
    unsafe {
        windows_sys::Win32::System::SystemInformation::GetSystemTimeAsFileTime(&mut time);
    }
    (((u64::from(time.dwHighDateTime) << 32) | u64::from(time.dwLowDateTime))
        + 504_911_232_000_000_000) as i64
}
pub fn process_launch(request: &Value) -> Result<Value> {
    launch_core(request, false).map(|(identity, _, _)| identity)
}
fn launch_core(request: &Value, suspended: bool) -> Result<(Value, Handle, Handle)> {
    let path = request["executablePath"]
        .as_str()
        .ok_or_else(|| RuntimeError::argument("Choose an executable to launch."))?;
    if path.contains('\0') || path.contains('"') || !Path::new(path).is_file() {
        return Err(RuntimeError::argument(
            "The launch executable is missing or invalid.",
        ));
    }
    let arguments = request["arguments"].as_str().unwrap_or("");
    if arguments.contains('\0') {
        return Err(RuntimeError::argument(
            "Launch arguments contain a null character.",
        ));
    }
    let mut command = wide(&format!("\"{path}\" {arguments}"));
    if command.len() > 32_767 {
        return Err(RuntimeError::argument(
            "The launch command exceeds the Windows command line limit.",
        ));
    }
    let working = request["workingDirectory"]
        .as_str()
        .filter(|text| !text.is_empty())
        .map(str::to_owned)
        .unwrap_or_else(|| {
            Path::new(path)
                .parent()
                .unwrap_or(Path::new("."))
                .to_string_lossy()
                .into_owned()
        });
    let application = wide(path);
    let directory = wide(&working);
    let mut environment = Vec::<u16>::new();
    if let Some(overrides) = request["environment"].as_object() {
        let mut inherited = std::env::vars()
            .map(|(name, value)| (name.to_lowercase(), (name, value)))
            .collect::<std::collections::BTreeMap<_, _>>();
        for (name, value) in overrides {
            let value = value.as_str().ok_or_else(|| {
                RuntimeError::argument("A launch environment value must be text.")
            })?;
            if name.is_empty() || name.contains(['=', '\0']) || value.contains('\0') {
                return Err(RuntimeError::argument(
                    "A launch environment entry is invalid.",
                ));
            }
            inherited.insert(name.to_lowercase(), (name.clone(), value.to_owned()));
        }
        for (_, (name, value)) in inherited {
            environment.extend(wide(&format!("{name}={value}")));
        }
        environment.push(0);
        if environment.len() > 32_767 {
            return Err(RuntimeError::argument(
                "The launch environment exceeds the Windows limit.",
            ));
        }
    }
    let startup = STARTUPINFOW {
        cb: std::mem::size_of::<STARTUPINFOW>() as u32,
        ..Default::default()
    };
    let mut created = PROCESS_INFORMATION::default();
    let flags = if environment.is_empty() {
        0
    } else {
        CREATE_UNICODE_ENVIRONMENT
    } | if suspended {
        CREATE_SUSPENDED | CREATE_NO_WINDOW
    } else {
        0
    };
    if unsafe {
        CreateProcessW(
            application.as_ptr(),
            command.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            0,
            flags,
            if environment.is_empty() {
                ptr::null()
            } else {
                environment.as_ptr().cast()
            },
            directory.as_ptr(),
            &startup,
            &mut created,
        )
    } == 0
    {
        return Err(error("Unable to launch the selected executable"));
    }
    let process = Handle(created.hProcess);
    let thread = Handle(created.hThread);
    let (path, ticks, size) = match identity(process.0) {
        Ok(value) => value,
        Err(error) => {
            if suspended {
                unsafe {
                    TerminateProcess(process.0, 1);
                }
            }
            return Err(error);
        }
    };
    Ok((
        json!({"processId":created.dwProcessId,"name":Path::new(&path).file_stem().unwrap_or_default().to_string_lossy(),"executablePath":path,"startTimeUtcTicks":ticks,"architecture":if size==4{"x86"}else{"x64"}}),
        process,
        thread,
    ))
}
pub(crate) struct OwnedProcess {
    process: Handle,
    job: Handle,
}
impl OwnedProcess {
    pub fn alive(&self) -> bool {
        (unsafe { WaitForSingleObject(self.process.0, 0) }) == WAIT_TIMEOUT
    }
    pub fn stop(&self) {
        unsafe {
            windows_sys::Win32::System::JobObjects::TerminateJobObject(self.job.0, 0);
            WaitForSingleObject(self.process.0, 5000);
        }
    }
}
impl Drop for OwnedProcess {
    fn drop(&mut self) {
        self.stop();
    }
}
pub(crate) fn launch_owned(request: &Value) -> Result<(Value, OwnedProcess)> {
    use windows_sys::Win32::System::JobObjects::*;
    let job = Handle(unsafe { CreateJobObjectW(ptr::null(), ptr::null()) });
    if job.0.is_null() {
        return Err(error("Cannot create owned sample process job"));
    }
    let mut info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if unsafe {
        SetInformationJobObject(
            job.0,
            JobObjectExtendedLimitInformation,
            (&info as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            std::mem::size_of_val(&info) as u32,
        )
    } == 0
    {
        return Err(error("Cannot configure owned sample cleanup"));
    }
    let (identity, process, thread) = launch_core(request, true)?;
    if unsafe { AssignProcessToJobObject(job.0, process.0) } == 0 {
        unsafe {
            TerminateProcess(process.0, 1);
        }
        return Err(error("Cannot own the sample process tree"));
    }
    if unsafe { ResumeThread(thread.0) } == u32::MAX {
        unsafe {
            TerminateJobObject(job.0, 1);
        }
        return Err(error("Cannot start the owned sample"));
    }
    Ok((identity, OwnedProcess { process, job }))
}

pub struct ProcessMemory {
    pub process_id: u32,
    pub path: String,
    pub started: i64,
    pub can_write: bool,
    pub(crate) handle: Handle,
    id: String,
    pointer_size: usize,
    pause: AtomicBool,
    closed: AtomicBool,
    gate: Mutex<()>,
    lease: Mutex<Option<File>>,
}
impl ProcessMemory {
    pub(crate) fn transaction_target(
        target: &Value,
        session: &str,
        writable: bool,
    ) -> Result<Self> {
        if uuid::Uuid::parse_str(session).is_err() {
            return Err(RuntimeError::argument(
                "A native transaction requires the original session identity.",
            ));
        }
        let pid = target["processId"]
            .as_u64()
            .filter(|pid| *pid > 0 && *pid <= u32::MAX as u64)
            .ok_or_else(|| {
                RuntimeError::argument("A native transaction requires a process identity.")
            })? as u32;
        let handle = open(
            pid,
            PROCESS_QUERY_INFORMATION
                | PROCESS_VM_READ
                | PROCESS_SYNCHRONIZE
                | if writable {
                    PROCESS_VM_WRITE | PROCESS_VM_OPERATION
                } else {
                    0
                },
        )?;
        let (path, started, pointer_size) = identity(handle.0)?;
        if target["startTimeUtcTicks"] != started
            || !crate::asset_io::same_path(
                Path::new(&path),
                Path::new(crate::asset_io::text(target, "executablePath")),
            )
        {
            return Err(RuntimeError::invalid(
                "The attached process identity changed before its native transaction.",
            ));
        }
        Ok(Self {
            handle,
            process_id: pid,
            path,
            started,
            pointer_size,
            can_write: writable,
            id: session.into(),
            pause: AtomicBool::new(false),
            closed: AtomicBool::new(false),
            gate: Mutex::new(()),
            lease: Mutex::new(None),
        })
    }
    pub(crate) fn with_transaction<T>(
        &self,
        writable: bool,
        action: impl FnOnce() -> Result<T>,
    ) -> Result<T> {
        let _guard = self
            .gate
            .lock()
            .map_err(|_| RuntimeError::invalid("The target memory transaction was interrupted."))?;
        self.check(None)?;
        if writable && (!self.can_write || self.paused()) {
            return Err(RuntimeError::invalid(
                "Managed writes are paused or the process is read-only.",
            ));
        }
        action()
    }
    pub fn attach(request: &Value, data_root: &Path) -> Result<Self> {
        let pid = request["processId"]
            .as_u64()
            .filter(|pid| *pid > 0 && *pid <= u32::MAX as u64)
            .ok_or_else(|| RuntimeError::argument("Choose a running process."))?
            as u32;
        let full = PROCESS_QUERY_INFORMATION
            | PROCESS_VM_READ
            | PROCESS_VM_WRITE
            | PROCESS_VM_OPERATION
            | PROCESS_SYNCHRONIZE;
        let (handle, can_write) = match open(pid, full) {
            Ok(handle) => (handle, true),
            Err(_) => (
                open(
                    pid,
                    PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_SYNCHRONIZE,
                )?,
                false,
            ),
        };
        let (path, started, pointer_size) = identity(handle.0)?;
        if request["startTimeUtcTicks"]
            .as_i64()
            .or_else(|| {
                request["startTimeUtcTicks"]
                    .as_str()
                    .and_then(|text| text.parse().ok())
            })
            .is_some_and(|expected| expected != started)
        {
            return Err(RuntimeError::invalid(
                "That process has exited; select its new instance.",
            ));
        }
        let lease = lease(data_root, pid, started)?;
        let memory = Self {
            handle,
            process_id: pid,
            path,
            started,
            can_write,
            id: uuid::Uuid::new_v4().to_string(),
            pointer_size,
            pause: AtomicBool::new(false),
            closed: AtomicBool::new(false),
            gate: Mutex::new(()),
            lease: Mutex::new(Some(lease)),
        };
        memory.check(None)?;
        Ok(memory)
    }
    pub fn status(&self) -> Value {
        json!({"sessionId":self.id,"processId":self.process_id,"architecture":if self.pointer_size==4{"x86"}else{"x64"},"attached":self.alive(),"canWrite":self.can_write,"writesPaused":self.pause.load(Ordering::Acquire),"executablePath":self.path})
    }
    pub fn target(&self) -> Value {
        json!({"processId":self.process_id,"name":Path::new(&self.path).file_stem().unwrap_or_default().to_string_lossy(),"executablePath":self.path,"startTimeUtcTicks":self.started,"architecture":if self.pointer_size==4{"x86"}else{"x64"}})
    }
    pub fn alive(&self) -> bool {
        !self.closed.load(Ordering::Acquire)
            && unsafe { WaitForSingleObject(self.handle.0, 0) } == WAIT_TIMEOUT
    }
    pub fn paused(&self) -> bool {
        self.pause.load(Ordering::Acquire)
    }
    pub fn pause(&self, paused: bool) -> Result<()> {
        let _guard = self
            .gate
            .lock()
            .map_err(|_| RuntimeError::invalid("The memory session was interrupted."))?;
        self.check(None)?;
        self.pause.store(paused, Ordering::Release);
        Ok(())
    }
    pub fn close(&self) {
        self.pause.store(true, Ordering::Release);
        if let Ok(_guard) = self.gate.lock() {
            self.closed.store(true, Ordering::Release);
            if let Ok(mut lease) = self.lease.lock() {
                lease.take();
            }
        }
    }
    pub fn check(&self, expected: Option<&str>) -> Result<()> {
        if expected.is_some_and(|id| id != self.id) {
            return Err(RuntimeError::invalid(
                "This address belongs to an earlier process session. Resolve it again.",
            ));
        }
        if !self.alive() {
            return Err(RuntimeError::invalid(
                "The target process has exited or detached.",
            ));
        }
        Ok(())
    }
    fn range(&self, address: u64, count: usize) -> Result<()> {
        let maximum = if self.pointer_size == 4 {
            0x1_0000_0000
        } else {
            0x0000_8000_0000_0000
        };
        if count == 0 || count > 1_048_576 || address >= maximum || count as u64 > maximum - address
        {
            return Err(RuntimeError::new(
                "range",
                "The requested memory span is outside the target address space or exceeds 1 MiB.",
            ));
        }
        Ok(())
    }
    pub fn require_data(&self, address: u64, count: usize) -> Result<()> {
        self.range(address, count)?;
        let end = address + count as u64;
        let mut cursor = address;
        while cursor < end {
            let info = self.query(cursor)?;
            if info.State != MEM_COMMIT || !writable(info.Protect) || info.Protect & 0xf0 != 0 {
                return Err(RuntimeError::invalid(format!(
                    "Address 0x{cursor:X} is not committed writable non-executable data."
                )));
            }
            cursor = (info.BaseAddress as u64)
                .checked_add(info.RegionSize as u64)
                .filter(|next| *next > cursor)
                .ok_or_else(|| RuntimeError::invalid("Invalid memory region."))?;
        }
        Ok(())
    }
    fn query(&self, address: u64) -> Result<MEMORY_BASIC_INFORMATION> {
        self.check(None)?;
        let mut info = MEMORY_BASIC_INFORMATION::default();
        if unsafe {
            VirtualQueryEx(
                self.handle.0,
                address as *const _,
                &mut info,
                std::mem::size_of::<MEMORY_BASIC_INFORMATION>(),
            )
        } == 0
        {
            return Err(error("Unable to query process memory"));
        }
        Ok(info)
    }
}
impl Memory for ProcessMemory {
    fn id(&self) -> &str {
        &self.id
    }
    fn pointer_size(&self) -> usize {
        self.pointer_size
    }
    fn read(&self, address: u64, count: usize) -> Result<Vec<u8>> {
        let _guard = self
            .gate
            .lock()
            .map_err(|_| RuntimeError::invalid("The memory session was interrupted."))?;
        self.check(None)?;
        self.range(address, count)?;
        let mut bytes = vec![0u8; count];
        let mut read = 0;
        if unsafe {
            ReadProcessMemory(
                self.handle.0,
                address as *const _,
                bytes.as_mut_ptr().cast(),
                count,
                &mut read,
            )
        } == 0
            || read != count
        {
            return Err(error(&format!(
                "Could not read {count} bytes at 0x{address:X}"
            )));
        }
        Ok(bytes)
    }
    fn write(&self, address: u64, bytes: &[u8]) -> Result<()> {
        let _guard = self
            .gate
            .lock()
            .map_err(|_| RuntimeError::invalid("The memory session was interrupted."))?;
        self.check(None)?;
        self.range(address, bytes.len())?;
        if !self.can_write {
            return Err(RuntimeError::invalid("The target was opened read-only."));
        }
        if self.paused() {
            return Err(RuntimeError::invalid(
                "Trainer writes are paused while the debugger is stopped.",
            ));
        }
        let mut cursor = address;
        let end = address + bytes.len() as u64;
        while cursor < end {
            let info = self.query(cursor)?;
            if info.State != MEM_COMMIT || !writable(info.Protect) {
                return Err(RuntimeError::invalid(format!(
                    "Address 0x{cursor:X} is not writable data memory."
                )));
            }
            cursor = (info.BaseAddress as u64)
                .checked_add(info.RegionSize as u64)
                .filter(|next| *next > cursor)
                .ok_or_else(|| RuntimeError::invalid("Invalid memory region."))?;
        }
        let mut written = 0;
        if unsafe {
            WriteProcessMemory(
                self.handle.0,
                address as *const _,
                bytes.as_ptr().cast(),
                bytes.len(),
                &mut written,
            )
        } == 0
            || written != bytes.len()
        {
            return Err(error(&format!(
                "Could not write {} bytes at 0x{address:X}",
                bytes.len()
            )));
        }
        Ok(())
    }
    fn modules(&self) -> Result<Vec<Module>> {
        self.check(None)?;
        for _ in 0..5 {
            let snapshot = Handle(unsafe {
                CreateToolhelp32Snapshot(
                    if self.pointer_size == 4 {
                        TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32
                    } else {
                        TH32CS_SNAPMODULE
                    },
                    self.process_id,
                )
            });
            if snapshot.0 == INVALID_HANDLE_VALUE {
                if unsafe { GetLastError() } == ERROR_BAD_LENGTH {
                    continue;
                }
                return Err(error("Unable to enumerate target modules"));
            }
            let mut entry = MODULEENTRY32W {
                dwSize: std::mem::size_of::<MODULEENTRY32W>() as u32,
                ..Default::default()
            };
            let mut more = unsafe { Module32FirstW(snapshot.0, &mut entry) };
            if more == 0 {
                return Err(error("Unable to read target modules"));
            }
            let mut modules = Vec::new();
            while more != 0 {
                let address = entry.modBaseAddr as u64;
                if (self.pointer_size != 4 || address <= u32::MAX as u64)
                    && !modules
                        .iter()
                        .any(|module: &Module| module.address == address)
                {
                    modules.push(Module {
                        name: string(&entry.szModule),
                        path: string(&entry.szExePath),
                        address,
                        size: entry.modBaseSize,
                    });
                }
                more = unsafe { Module32NextW(snapshot.0, &mut entry) };
            }
            return Ok(modules);
        }
        Err(RuntimeError::invalid(
            "The target's module list is changing. Try again.",
        ))
    }
    fn regions(
        &self,
        start: u64,
        end: u64,
        writable_only: bool,
        complete: bool,
    ) -> Result<Vec<Region>> {
        let maximum = if self.pointer_size == 4 {
            0x1_0000_0000
        } else {
            0x0000_8000_0000_0000
        };
        if complete && (start >= maximum || end > maximum || end != 0 && end < start) {
            return Err(RuntimeError::argument(
                "The complete module must fit within the target address space.",
            ));
        }
        let end = if end == 0 { maximum } else { end.min(maximum) };
        let mut cursor = start;
        let mut regions = Vec::new();
        while cursor < end {
            let info = match self.query(cursor) {
                Ok(info) => info,
                Err(error) if complete => return Err(error),
                Err(_) => break,
            };
            let next = (info.BaseAddress as u64)
                .checked_add(info.RegionSize as u64)
                .filter(|next| *next > cursor)
                .ok_or_else(|| RuntimeError::invalid("Invalid memory region."))?;
            if info.State == MEM_COMMIT
                && readable(info.Protect)
                && (!writable_only || writable(info.Protect))
            {
                regions.push(Region {
                    address: cursor,
                    size: next.min(end) - cursor,
                    writable: writable(info.Protect),
                });
            }
            cursor = next;
        }
        Ok(regions)
    }
}
fn readable(protection: u32) -> bool {
    protection & 0x101 == 0 && protection & 0xee != 0
}
fn writable(protection: u32) -> bool {
    protection & 0x101 == 0 && protection & 0xcc != 0
}
fn lease(root: &Path, pid: u32, started: i64) -> Result<File> {
    let directory = root.join("leases");
    std::fs::create_dir_all(&directory)
        .map_err(|error| RuntimeError::new("io", error.to_string()))?;
    let path = directory.join(format!("{pid}-{started}.worker.lock"));
    for item in [&directory, &path] {
        if let Ok(metadata) = std::fs::symlink_metadata(item)
            && metadata.file_attributes() & 0x400 != 0
        {
            return Err(RuntimeError::invalid(
                "The target lease path is a filesystem link.",
            ));
        }
    }
    OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0).open(path).map_err(|error|RuntimeError::invalid(format!("This process is already attached in another Trainer session, or its lease could not be acquired: {error}")))
}
pub fn default_data_root() -> PathBuf {
    std::env::var_os("TRAINER_STUDIO_DATA_ROOT")
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap_or_default())
                .join("TrainerStudio")
        })
}
