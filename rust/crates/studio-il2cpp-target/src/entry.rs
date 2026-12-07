use crate::{api::Api, primitive::Primitive};
use serde_json::{Value, json};
use std::{
    cell::Cell,
    collections::HashMap,
    ffi::c_void,
    fs::OpenOptions,
    io::{Read, Write},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, AtomicUsize, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};
use studio_managed_target::ManagedTarget;
use studio_runtime::{Result, RuntimeError};
use studio_target_common::windows::{self as os, Handle};
use windows_sys::Win32::{Foundation::*, System::Threading::*, UI::WindowsAndMessaging::*};
fn error(message: impl Into<String>) -> RuntimeError {
    RuntimeError::invalid(message)
}
#[derive(Clone)]
struct Config {
    pipe: String,
    pid: u32,
    started: i64,
    catalog: String,
    log: String,
    binding: String,
}
impl Config {
    fn load(pointer: *mut c_void) -> Result<Self> {
        let path = os::argument_path(pointer).map_err(error)?;
        let file = std::fs::File::open(path).map_err(|e| error(e.to_string()))?;
        let mut data = Vec::new();
        file.take(16385)
            .read_to_end(&mut data)
            .map_err(|e| error(e.to_string()))?;
        if data.len() > 16384 {
            return Err(error("IL2CPP configuration exceeds 16 KiB."));
        }
        let data =
            String::from_utf8(data).map_err(|_| error("IL2CPP configuration must be UTF8."))?;
        let mut fields = HashMap::new();
        for line in data.lines() {
            if line.is_empty() {
                continue;
            }
            let (key, value) = line
                .split_once('=')
                .ok_or_else(|| error("Invalid IL2CPP configuration line"))?;
            if !["pipe", "pid", "started", "catalog", "log", "binding"].contains(&key)
                || fields.insert(key, value).is_some()
                || value.contains('\0')
            {
                return Err(error("Invalid or duplicate IL2CPP configuration field."));
            }
        }
        let get = |name: &str| {
            fields
                .get(name)
                .copied()
                .filter(|s| !s.is_empty())
                .ok_or_else(|| error(format!("Missing IL2CPP configuration {name}")))
        };
        let config = Self {
            pipe: get("pipe")?.into(),
            pid: get("pid")?
                .parse()
                .map_err(|_| error("Invalid configured process"))?,
            started: get("started")?
                .parse()
                .map_err(|_| error("Invalid configured process start"))?,
            catalog: get("catalog")?.into(),
            log: get("log")?.into(),
            binding: get("binding")?.into(),
        };
        if config.pid != std::process::id()
            || config.started != os::process_ticks().map_err(error)?
            || !studio_target_common::valid_hash(&config.binding)
        {
            return Err(error(
                "IL2CPP configuration belongs to a different process session or binding.",
            ));
        }
        let expected = format!(
            "TrainerStudio.HelperRuntime.v1.{}.{}",
            config.pid, config.started
        );
        if config.pipe != expected && config.pipe != format!(r"\\.\pipe\{expected}") {
            return Err(error(
                "The configured IL2CPP pipe does not match this process session.",
            ));
        }
        os::full_path(&config.catalog).map_err(error)?;
        os::full_path(&config.log).map_err(error)?;
        Ok(config)
    }
    fn catalog(&self) -> Result<Value> {
        let file = std::fs::File::open(&self.catalog).map_err(|e| error(e.to_string()))?;
        let mut bytes = Vec::new();
        file.take(128 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|e| error(e.to_string()))?;
        if bytes.len() > 128 * 1024 * 1024 {
            return Err(error("The IL2CPP catalog exceeds its size limit."));
        }
        let catalog: Value = serde_json::from_slice(&bytes).map_err(|e| error(e.to_string()))?;
        if catalog["runtime"] != "UnityIl2Cpp"
            || !catalog["bindingId"]
                .as_str()
                .is_some_and(|binding| binding.eq_ignore_ascii_case(&self.binding))
        {
            return Err(error(
                "The configured IL2CPP binding identity differs from its catalog.",
            ));
        }
        studio_runtime::runtime_catalog::verify_target(
            &catalog,
            &os::executable().map_err(error)?,
        )?;
        Ok(catalog)
    }
}
struct Addition {
    catalog: Value,
    reply: mpsc::SyncSender<Result<()>>,
}
struct Runtime {
    config: Config,
    target: ManagedTarget,
    context: u64,
    broker: Mutex<Primitive>,
    catalogs: Mutex<Vec<Value>>,
    additions: Mutex<Vec<Addition>>,
    thread: u32,
    window: AtomicUsize,
    previous: AtomicUsize,
    subclassed: AtomicUsize,
    hook: AtomicUsize,
    wake: u32,
    ready: Handle,
    verified: AtomicBool,
    running: AtomicBool,
    verification: Mutex<Option<String>>,
}
static RUNTIME: OnceLock<Arc<Runtime>> = OnceLock::new();
static START: Mutex<bool> = Mutex::new(false);
thread_local! {static PUMPING:Cell<bool>=const{Cell::new(false)};}
struct PumpScope;
impl Drop for PumpScope {
    fn drop(&mut self) {
        PUMPING.set(false);
    }
}
impl Runtime {
    fn log(&self, message: &str) {
        if let Ok(mut file) = OpenOptions::new()
            .create(true)
            .append(true)
            .open(&self.config.log)
        {
            let _ = writeln!(file, "{} {message}", studio_target_common::now_ticks());
        }
    }
    fn dispatch(&self, op: &str, broker: &mut Primitive) -> Result<Value> {
        self.target.dispatch(
            json!({"op":op,"context":self.context,"threadId":self.thread}),
            broker,
        )
    }
    fn pump(&self) {
        if unsafe { GetCurrentThreadId() } != self.thread || PUMPING.replace(true) {
            return;
        }
        let _scope = PumpScope;
        let Ok(mut broker) = self.broker.try_lock() else {
            return;
        };
        if !self.verified.load(Ordering::Acquire) {
            let result = (|| {
                if unsafe { (broker.api.thread_current)() } == 0
                    || unsafe { (broker.api.domain_get)() } == 0
                {
                    return Err(error(
                        "The Unity window thread is not attached to the IL2CPP domain.",
                    ));
                }
                self.dispatch("bind", &mut broker)?;
                self.subclass(self.window.load(Ordering::Acquire));
                Ok(())
            })();
            if let Err(error) = result
                && let Ok(mut slot) = self.verification.lock()
            {
                *slot = Some(error.message);
            }
            self.verified.store(true, Ordering::Release);
            unsafe {
                SetEvent(self.ready.0);
            }
        }
        if !self.running.load(Ordering::Acquire) {
            return;
        }
        if let Ok(mut additions) = self.additions.try_lock() {
            for addition in additions.drain(..) {
                let result = (|| {
                    let mut catalogs = self
                        .catalogs
                        .lock()
                        .map_err(|_| error("IL2CPP catalog state is unavailable"))?;
                    if catalogs
                        .iter()
                        .any(|old| old["bindingId"] == addition.catalog["bindingId"])
                    {
                        return Ok(());
                    }
                    if catalogs.len() >= 32 {
                        return Err(error(
                            "The target has reached its 32-binding catalog limit.",
                        ));
                    }
                    let mut updated = catalogs.clone();
                    updated.push(addition.catalog);
                    self.target.dispatch(json!({"op":"addCatalogs","context":self.context,"threadId":self.thread,"catalogs":updated}),&mut *broker)?;
                    *catalogs = updated;
                    Ok(())
                })();
                let _ = addition.reply.send(result);
            }
        }
        for _ in 0..32 {
            let result = self.dispatch("server.pump", &mut broker);
            if let Err(error) = result {
                self.log(&error.message);
                break;
            }
            if self
                .dispatch("server.status", &mut broker)
                .is_ok_and(|status| status["pending"] != true)
            {
                break;
            }
        }
    }
    fn subclass(&self, window: usize) {
        if window == 0 || self.subclassed.load(Ordering::Acquire) == window {
            return;
        }
        let expected = unsafe { GetWindowLongPtrW(window as HWND, GWLP_WNDPROC) };
        if expected == wake_procedure as *const () as isize {
            return;
        }
        self.previous.store(expected as usize, Ordering::Release);
        unsafe {
            SetLastError(0);
        }
        let previous = unsafe {
            SetWindowLongPtrW(
                window as HWND,
                GWLP_WNDPROC,
                wake_procedure as *const () as isize,
            )
        };
        if previous == 0 && unsafe { GetLastError() } != 0 {
            self.log("Unity window subclassing failed; message hook remains active.");
            return;
        }
        self.previous.store(previous as usize, Ordering::Release);
        self.subclassed.store(window, Ordering::Release);
    }
    fn wake(&self) {
        let window = self.window.load(Ordering::Acquire);
        if window != 0 && unsafe { PostMessageW(window as HWND, self.wake, 0, 0) } != 0 {
            return;
        }
        if let Some((window, thread)) = find_window()
            && thread == self.thread
        {
            self.window.store(window, Ordering::Release);
            if unsafe { PostMessageW(window as HWND, self.wake, 0, 0) } != 0 {
                return;
            }
        }
        unsafe {
            PostThreadMessageW(self.thread, self.wake, 0, 0);
        }
    }
    fn fail(&self) {
        self.running.store(false, Ordering::Release);
        let hook = self.hook.swap(0, Ordering::AcqRel);
        if hook != 0 {
            unsafe {
                UnhookWindowsHookEx(hook as HHOOK);
            }
        } // A successfully installed procedure remains safe because this DLL is pinned.
    }
}
unsafe extern "system" fn message_hook(code: i32, removal: WPARAM, parameter: LPARAM) -> LRESULT {
    let _ = std::panic::catch_unwind(|| {
        if code == HC_ACTION as i32
            && removal & (PM_REMOVE as usize) != 0
            && let Some(runtime) = RUNTIME.get()
        {
            let message = parameter as *mut MSG;
            if !message.is_null() {
                let message = unsafe { &mut *message };
                if message.message == runtime.wake {
                    message.message = WM_NULL;
                }
                if message.hwnd as usize == runtime.window.load(Ordering::Acquire) {
                    runtime.subclass(message.hwnd as usize);
                }
                runtime.pump();
            }
        }
    });
    unsafe { CallNextHookEx(std::ptr::null_mut(), code, removal, parameter) }
}
unsafe extern "system" fn wake_procedure(
    window: HWND,
    message: u32,
    first: WPARAM,
    second: LPARAM,
) -> LRESULT {
    if let Some(runtime) = RUNTIME.get() {
        if message == runtime.wake {
            let _ = std::panic::catch_unwind(|| runtime.pump());
            return 0;
        }
        let original = runtime.previous.load(Ordering::Acquire);
        if original != 0 {
            let callback = unsafe { std::mem::transmute::<usize, WNDPROC>(original) };
            return unsafe { CallWindowProcW(callback, window, message, first, second) };
        }
    }
    unsafe { DefWindowProcW(window, message, first, second) }
}
struct Search {
    window: usize,
    thread: u32,
    visible: bool,
}
unsafe extern "system" fn visit(window: HWND, parameter: LPARAM) -> i32 {
    let search = unsafe { &mut *(parameter as *mut Search) };
    let mut process = 0;
    let thread = unsafe { GetWindowThreadProcessId(window, &mut process) };
    if process != std::process::id() {
        return 1;
    }
    let mut name = [0u16; 64];
    let length = unsafe { GetClassNameW(window, name.as_mut_ptr(), 64) };
    if length <= 0 || String::from_utf16_lossy(&name[..length as usize]) != "UnityWndClass" {
        return 1;
    }
    let visible = unsafe { IsWindowVisible(window) } != 0;
    if search.thread == 0 || visible && !search.visible {
        search.window = window as usize;
        search.thread = thread;
        search.visible = visible;
    }
    1
}
fn find_window() -> Option<(usize, u32)> {
    let mut search = Search {
        window: 0,
        thread: 0,
        visible: false,
    };
    unsafe {
        EnumWindows(Some(visit), (&mut search as *mut Search) as LPARAM);
    }
    if search.window != 0 {
        Some((search.window, search.thread))
    } else {
        None
    }
}
fn start(pointer: *mut c_void) -> Result<()> {
    let config = Config::load(pointer)?;
    let catalog = config.catalog()?;
    let mut attempted = START
        .lock()
        .map_err(|_| error("IL2CPP initialization state unavailable"))?;
    if let Some(runtime) = RUNTIME.get() {
        if !runtime.running.load(Ordering::Acquire)
            || runtime.config.pid != config.pid
            || runtime.config.started != config.started
        {
            return Err(error(
                "The prior IL2CPP initialization failed; restart the target.",
            ));
        }
        let (tx, rx) = mpsc::sync_channel(1);
        runtime
            .additions
            .lock()
            .map_err(|_| error("IL2CPP catalog queue unavailable"))?
            .push(Addition { catalog, reply: tx });
        runtime.wake();
        return rx
            .recv_timeout(Duration::from_secs(10))
            .map_err(|_| error("The Unity main thread did not accept the additional binding."))?;
    }
    if *attempted {
        return Err(error(
            "IL2CPP initialization was already attempted; restart the target.",
        ));
    }
    let api = Api::load()?;
    let (window, thread) =
        find_window().ok_or_else(|| error("No Unity main window is available yet."))?;
    let module = os::pin(Start as *const () as usize).map_err(error)?;
    let wake =
        unsafe { RegisterWindowMessageW(os::wide("TrainerStudio.Il2CppRuntime.Wake.v1").as_ptr()) };
    if wake == 0 {
        return Err(error(
            "The Unity dispatcher wake message could not be registered.",
        ));
    }
    let target = ManagedTarget::default();
    let mut broker = Primitive::new(api);
    let context = target.dispatch(
        json!({"op":"create","catalogs":[catalog.clone()],"hooks":false}),
        &mut broker,
    )?["context"]
        .as_u64()
        .ok_or_else(|| error("Missing IL2CPP runtime context"))?;
    let runtime = Arc::new(Runtime {
        config,
        target,
        context,
        broker: Mutex::new(broker),
        catalogs: Mutex::new(vec![catalog]),
        additions: Mutex::new(Vec::new()),
        thread,
        window: AtomicUsize::new(window),
        previous: AtomicUsize::new(0),
        subclassed: AtomicUsize::new(0),
        hook: AtomicUsize::new(0),
        wake,
        ready: Handle::event().map_err(error)?,
        verified: AtomicBool::new(false),
        running: AtomicBool::new(false),
        verification: Mutex::new(None),
    });
    *attempted = true;
    RUNTIME
        .set(runtime.clone())
        .map_err(|_| error("IL2CPP initialization raced"))?;
    let hook = unsafe {
        SetWindowsHookExW(
            WH_GETMESSAGE,
            Some(message_hook),
            module as HINSTANCE,
            thread,
        )
    };
    if hook.is_null() {
        return Err(error(
            "The Unity main-thread message hook could not be installed.",
        ));
    }
    runtime.hook.store(hook as usize, Ordering::Release);
    let started = Instant::now();
    while started.elapsed() < Duration::from_secs(10) {
        runtime.wake();
        if unsafe { WaitForSingleObject(runtime.ready.0, 250) } == WAIT_OBJECT_0 {
            break;
        }
    }
    if !runtime.verified.load(Ordering::Acquire) {
        runtime.fail();
        return Err(error(
            "Unity's main thread did not dispatch the verification request.",
        ));
    }
    if let Some(error) = runtime
        .verification
        .lock()
        .map_err(|_| error("IL2CPP verification state unavailable"))?
        .clone()
    {
        runtime.fail();
        return Err(RuntimeError::invalid(error));
    }
    let result = {
        let mut broker = runtime
            .broker
            .lock()
            .map_err(|_| error("IL2CPP primitive state unavailable"))?;
        runtime.dispatch("server.start", &mut broker)
    };
    if let Err(error) = result {
        runtime.fail();
        return Err(error);
    }
    runtime.running.store(true, Ordering::Release);
    let worker = runtime.clone();
    std::thread::Builder::new()
        .name("trainer-il2cpp-wake".into())
        .spawn(move || {
            while worker.running.load(Ordering::Acquire) {
                worker.wake();
                std::thread::sleep(Duration::from_millis(50));
            }
        })
        .map_err(|e| {
            runtime.fail();
            error(e.to_string())
        })?;
    runtime.log("Rust IL2CPP runtime ready; verified Unity game-thread dispatcher and exact catalog are active.");
    Ok(())
}
/// Called by the injector on a dedicated thread after LoadLibraryW.
#[unsafe(no_mangle)]
pub extern "system" fn Start(configuration: *mut c_void) -> u32 {
    match std::panic::catch_unwind(|| start(configuration)) {
        Ok(Ok(())) => 0,
        Ok(Err(error)) => {
            if let Some(runtime) = RUNTIME.get() {
                runtime.log(&error.message);
            }
            1114
        }
        Err(_) => 1114,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader};
    unsafe extern "system" fn fixture_proc(
        window: HWND,
        message: u32,
        w: WPARAM,
        l: LPARAM,
    ) -> LRESULT {
        unsafe { DefWindowProcW(window, message, w, l) }
    }
    #[test]
    fn hidden_unity_window_dispatches_authenticated_pipe_once_on_game_thread() {
        let name = os::wide("UnityWndClass");
        let class = WNDCLASSW {
            lpfnWndProc: Some(fixture_proc),
            lpszClassName: name.as_ptr(),
            ..Default::default()
        };
        assert_ne!(unsafe { RegisterClassW(&class) }, 0);
        let window = unsafe {
            CreateWindowExW(
                0,
                name.as_ptr(),
                name.as_ptr(),
                WS_OVERLAPPED,
                0,
                0,
                32,
                32,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null(),
            )
        };
        assert!(!window.is_null());
        let thread = unsafe { GetCurrentThreadId() };
        assert_eq!(find_window(), Some((window as usize, thread)));
        let money = crate::fixture::member("Money", "Field", "System.Int32", json!([]));
        let add = crate::fixture::member("Add", "Method", "System.Int32", json!(["System.Int32"]));
        let mut catalog = json!({"protocol":1,"runtime":"UnityIl2Cpp","modules":[{"relativePath":"GameAssembly.dll","sha256":"A".repeat(64)}],"members":[money.clone(),add.clone()]});
        catalog["bindingId"] =
            json!(studio_runtime::runtime_catalog::binding_id(&catalog).unwrap());
        let target = ManagedTarget::default();
        let mut broker = Primitive::new(crate::fixture::api());
        let context = target
            .dispatch(
                json!({"op":"create","catalogs":[catalog.clone()],"hooks":false}),
                &mut broker,
            )
            .unwrap()["context"]
            .as_u64()
            .unwrap();
        let started = os::process_ticks().unwrap();
        let pipe = format!(
            "TrainerStudio.HelperRuntime.v1.{}.{}",
            std::process::id(),
            started
        );
        let runtime = Arc::new(Runtime {
            config: Config {
                pipe: pipe.clone(),
                pid: std::process::id(),
                started,
                catalog: String::new(),
                log: String::new(),
                binding: catalog["bindingId"].as_str().unwrap().into(),
            },
            target,
            context,
            broker: Mutex::new(broker),
            catalogs: Mutex::new(vec![catalog.clone()]),
            additions: Mutex::new(Vec::new()),
            thread,
            window: AtomicUsize::new(window as usize),
            previous: AtomicUsize::new(0),
            subclassed: AtomicUsize::new(0),
            hook: AtomicUsize::new(0),
            wake: unsafe {
                RegisterWindowMessageW(os::wide("TrainerStudio.RustIl2CppFixture.Wake").as_ptr())
            },
            ready: Handle::event().unwrap(),
            verified: AtomicBool::new(false),
            running: AtomicBool::new(false),
            verification: Mutex::new(None),
        });
        assert!(RUNTIME.set(runtime.clone()).is_ok());
        let hook = unsafe {
            SetWindowsHookExW(
                WH_GETMESSAGE,
                Some(message_hook),
                std::ptr::null_mut(),
                thread,
            )
        };
        assert!(!hook.is_null());
        runtime.hook.store(hook as usize, Ordering::Release);
        runtime.wake();
        let pump = || {
            let mut message = MSG::default();
            while unsafe { PeekMessageW(&mut message, std::ptr::null_mut(), 0, 0, PM_REMOVE) } != 0
            {
                unsafe {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
            }
        };
        pump();
        assert!(runtime.verified.load(Ordering::Acquire));
        assert_eq!(*runtime.verification.lock().unwrap(), None);
        runtime
            .dispatch("server.start", &mut runtime.broker.lock().unwrap())
            .unwrap();
        runtime.running.store(true, Ordering::Release);
        let (writes, receiver) = mpsc::sync_channel(1);
        let client = std::thread::spawn(move || {
            let invoke = |wire: &Value| -> Value {
                let path = format!(r"\\.\pipe\{pipe}");
                let mut file = loop {
                    match std::fs::OpenOptions::new()
                        .read(true)
                        .write(true)
                        .open(&path)
                    {
                        Ok(file) => break file,
                        Err(error) if error.raw_os_error() == Some(231) => {
                            std::thread::sleep(Duration::from_millis(1))
                        }
                        Err(error) => panic!("{error}"),
                    }
                };
                let mut line = serde_json::to_vec(wire).unwrap();
                line.push(b'\n');
                file.write_all(&line).unwrap();
                let mut response = String::new();
                BufReader::new(file).read_line(&mut response).unwrap();
                serde_json::from_str(&response).unwrap()
            };
            let lease = uuid::Uuid::new_v4().to_string();
            let wire = |operation: &str, member: &Value, text: &str| json!({"protocol":1,"requestId":uuid::Uuid::new_v4().to_string(),"leaseId":lease,"processId":std::process::id(),"processStartTimeUtcTicks":started,"deadlineUtcTicks":studio_target_common::now_ticks()+100_000_000,"request":{"operation":operation,"bindingId":catalog["bindingId"],"memberId":member["id"],"hookMemberId":"","target":null,"arguments":[{"typeName":"System.Int32","text":text,"handle":"","isNull":false,"components":{}}],"offset":0,"count":64}});
            let first = invoke(&wire("WriteField", &money, "731"));
            assert_eq!(first["result"]["value"]["text"], "731");
            let call = wire("InvokeMethod", &add, "9");
            let called = invoke(&call);
            assert_eq!(called["result"]["value"]["text"], "740");
            let replay = invoke(&call);
            assert_eq!(replay, called);
            let mut changed = call;
            changed["request"]["arguments"][0]["text"] = json!("1");
            assert_eq!(invoke(&changed)["result"]["success"], false);
            writes.send(()).unwrap();
        });
        let limit = Instant::now();
        let mut done = false;
        while limit.elapsed() < Duration::from_secs(8) {
            runtime.wake();
            pump();
            match receiver.try_recv() {
                Ok(()) => {
                    done = true;
                    break;
                }
                Err(mpsc::TryRecvError::Disconnected) => break,
                Err(_) => {}
            }
            std::thread::sleep(Duration::from_millis(1));
        }
        runtime
            .dispatch("server.stop", &mut runtime.broker.lock().unwrap())
            .unwrap();
        runtime.fail();
        unsafe {
            SetWindowLongPtrW(
                window,
                GWLP_WNDPROC,
                runtime.previous.load(Ordering::Acquire) as isize,
            );
            DestroyWindow(window);
            UnregisterClassW(name.as_ptr(), std::ptr::null_mut());
        }
        client.join().unwrap();
        assert!(
            done,
            "Unity pipe dispatch did not complete within its bound"
        );
    }
}
