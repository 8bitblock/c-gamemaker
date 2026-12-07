//! Windows debugger ownership supplies automatic resume if a disposable native
//! transaction worker crashes. A suspended child establishes kill-on-exit=false
//! before the real game is attached; the game is never our owned child process.
use crate::{
    Result, RuntimeError,
    windows::{self, Handle},
};
use std::{
    ptr,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{Diagnostics::Debug::*, JobObjects::*, Threading::*},
};
pub struct Stopped {
    pid: u32,
    attached: bool,
    event: Option<DEBUG_EVENT>,
    anchor: Option<PROCESS_INFORMATION>,
    job: Handle,
    finished: Arc<AtomicBool>,
}
impl Stopped {
    pub fn new(pid: u32) -> Result<Self> {
        let executable = std::env::current_exe().map_err(crate::asset_io::error)?;
        if pid == std::process::id()
            || !executable
                .file_stem()
                .is_some_and(|name| name.eq_ignore_ascii_case("trainer-studio-runtime-worker"))
        {
            return Err(RuntimeError::invalid(
                "Atomic managed operations must run in the disposable native runtime worker.",
            ));
        }
        let job = Handle(unsafe { CreateJobObjectW(ptr::null(), ptr::null()) });
        if job.0.is_null() {
            return Err(windows::error("Cannot own the safe debugger anchor"));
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
            return Err(windows::error("Cannot configure debugger anchor cleanup"));
        }
        let mut stopped = Self {
            pid,
            attached: false,
            event: None,
            anchor: None,
            job,
            finished: Arc::new(AtomicBool::new(false)),
        };
        let application = executable
            .to_string_lossy()
            .encode_utf16()
            .chain(Some(0))
            .collect::<Vec<_>>();
        let mut command = format!("\"{}\" --stop-anchor", executable.display())
            .encode_utf16()
            .chain(Some(0))
            .collect::<Vec<_>>();
        let startup = STARTUPINFOW {
            cb: std::mem::size_of::<STARTUPINFOW>() as u32,
            ..Default::default()
        };
        let mut anchor = PROCESS_INFORMATION::default();
        if unsafe {
            CreateProcessW(
                application.as_ptr(),
                command.as_mut_ptr(),
                ptr::null(),
                ptr::null(),
                0,
                DEBUG_ONLY_THIS_PROCESS | CREATE_SUSPENDED | CREATE_NO_WINDOW,
                ptr::null(),
                ptr::null(),
                &startup,
                &mut anchor,
            )
        } == 0
        {
            return Err(windows::error("Cannot establish the safe debugger owner"));
        }
        stopped.anchor = Some(anchor);
        if unsafe { AssignProcessToJobObject(stopped.job.0, anchor.hProcess) } == 0 {
            return Err(windows::error("Cannot contain the debugger anchor"));
        }
        if unsafe { DebugSetProcessKillOnExit(0) } == 0 {
            return Err(windows::error("Cannot configure automatic target resume"));
        }
        let finished = stopped.finished.clone();
        std::thread::spawn(move || {
            let deadline = Instant::now() + Duration::from_secs(12);
            while !finished.load(Ordering::Acquire) {
                if Instant::now() >= deadline {
                    unsafe {
                        TerminateProcess(GetCurrentProcess(), 0xBABA0001);
                    }
                    return;
                }
                std::thread::sleep(Duration::from_millis(20));
            }
        });
        if unsafe { DebugActiveProcess(pid) } == 0 {
            return Err(windows::error(
                "Could not briefly stop the target; detach any other debugger first",
            ));
        }
        stopped.attached = true;
        let deadline = Instant::now() + Duration::from_secs(5);
        loop {
            let mut event = DEBUG_EVENT::default();
            if unsafe { WaitForDebugEvent(&mut event, 100) } == 0 {
                if unsafe { GetLastError() } != ERROR_SEM_TIMEOUT {
                    return Err(windows::error("Cannot receive the target stop"));
                }
                if Instant::now() >= deadline {
                    return Err(RuntimeError::new(
                        "timeout",
                        "Timed out waiting for the target stop.",
                    ));
                }
                continue;
            }
            unsafe {
                let file = match event.dwDebugEventCode {
                    CREATE_PROCESS_DEBUG_EVENT => event.u.CreateProcessInfo.hFile,
                    LOAD_DLL_DEBUG_EVENT => event.u.LoadDll.hFile,
                    _ => ptr::null_mut(),
                };
                if !file.is_null() {
                    CloseHandle(file);
                }
            }
            if event.dwProcessId == pid
                && event.dwDebugEventCode == EXCEPTION_DEBUG_EVENT
                && unsafe { event.u.Exception.ExceptionRecord.ExceptionCode }
                    == EXCEPTION_BREAKPOINT
            {
                stopped.event = Some(event);
                return Ok(stopped);
            }
            let exited =
                event.dwProcessId == pid && event.dwDebugEventCode == EXIT_PROCESS_DEBUG_EVENT;
            let disposition = if event.dwDebugEventCode == EXCEPTION_DEBUG_EVENT {
                DBG_EXCEPTION_NOT_HANDLED
            } else {
                DBG_CONTINUE
            };
            if unsafe { ContinueDebugEvent(event.dwProcessId, event.dwThreadId, disposition) } == 0
            {
                return Err(windows::error("Cannot continue a debugger startup event"));
            }
            if exited {
                return Err(RuntimeError::invalid(
                    "The target exited before managed inspection.",
                ));
            }
        }
    }
}
impl Drop for Stopped {
    fn drop(&mut self) {
        unsafe {
            if let Some(event) = self.event.take() {
                ContinueDebugEvent(event.dwProcessId, event.dwThreadId, DBG_CONTINUE);
            }
            if self.attached {
                DebugActiveProcessStop(self.pid);
            }
            if let Some(anchor) = self.anchor.take() {
                TerminateProcess(anchor.hProcess, 0);
                DebugActiveProcessStop(anchor.dwProcessId);
                CloseHandle(anchor.hThread);
                CloseHandle(anchor.hProcess);
            }
        }
        self.finished.store(true, Ordering::Release);
    }
}
