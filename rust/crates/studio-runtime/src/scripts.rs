#![cfg(windows)]
use crate::{
    Result, RuntimeError,
    memory::Memory,
    scanner::EventSink,
    windows::{self, Handle, ProcessMemory},
};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    io::{BufRead, BufReader, Read, Write},
    os::windows::{io::AsRawHandle, process::CommandExt},
    path::{Path, PathBuf},
    process::{Child, ChildStdin, Command, Stdio},
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::System::JobObjects::*;

pub type ScriptPreparer = Arc<dyn Fn(&Value) -> Result<Value> + Send + Sync>;
pub struct Scripts {
    inner: Arc<Inner>,
}
struct Inner {
    root: PathBuf,
    active: Mutex<Option<Arc<Run>>>,
    status: Mutex<Value>,
    preparer: Mutex<Option<ScriptPreparer>>,
    starting: Mutex<()>,
    generation: AtomicU64,
    events: EventSink,
}
struct Output {
    lines: usize,
    bytes: usize,
    observations: usize,
    stdout: String,
    stderr: String,
    drawing_sequence: u64,
    drawing_visible: bool,
    last_drawing: Option<Instant>,
}
struct Run {
    id: String,
    runtime: crate::helper_client::RuntimeRun,
    request: Value,
    memory: Arc<ProcessMemory>,
    authorized: AtomicBool,
    cancel: AtomicBool,
    child: Mutex<Child>,
    stdin: Mutex<ChildStdin>,
    job: Mutex<Option<Handle>>,
    deadline: Mutex<Instant>,
    callbacks: AtomicUsize,
    output: Mutex<Output>,
    owner: Weak<Inner>,
}
impl Scripts {
    pub fn new(events: EventSink, root: PathBuf) -> Self {
        Self {
            inner: Arc::new(Inner {
                root,
                active: Mutex::new(None),
                status: Mutex::new(
                    json!({"running":false,"state":"idle","error":null,"runId":null}),
                ),
                preparer: Mutex::new(None),
                starting: Mutex::new(()),
                generation: AtomicU64::new(0),
                events,
            }),
        }
    }
    pub fn set_preparer(&self, preparer: ScriptPreparer) {
        if let Ok(mut current) = self.inner.preparer.lock() {
            *current = Some(preparer);
        }
    }
    pub fn status(&self) -> Value {
        self.inner.status.lock().map(|status|status.clone()).unwrap_or_else(|_|json!({"running":false,"state":"failed","error":"The script state was interrupted."}))
    }
    pub fn run(&self, memory: Arc<ProcessMemory>, request: &Value) -> Result<Value> {
        let _starting = self
            .inner
            .starting
            .lock()
            .map_err(|_| RuntimeError::invalid("The script runtime was interrupted."))?;
        if self
            .inner
            .active
            .lock()
            .map_err(|_| RuntimeError::invalid("The script runtime was interrupted."))?
            .is_some()
        {
            return Err(RuntimeError::invalid(
                "A script is already running. Stop it before starting another.",
            ));
        }
        let generation = self.inner.generation.load(Ordering::Acquire);
        let seconds = request["timeoutSeconds"].as_u64().unwrap_or(30);
        if !(1..=3600).contains(&seconds) {
            return Err(RuntimeError::argument(
                "Script timeout must be between 1 and 3600 seconds.",
            ));
        }
        memory.check(None)?;
        let prepare = self
            .inner
            .preparer
            .lock()
            .map_err(|_| {
                RuntimeError::invalid("The compiler preparation service was interrupted.")
            })?
            .clone()
            .ok_or_else(|| {
                RuntimeError::invalid("The native script preparation service is not configured.")
            })?;
        let mut prepared = prepare(request)?;
        if !prepared.is_object() {
            return Err(RuntimeError::invalid(
                "The native script preparation service returned an invalid request.",
            ));
        }
        memory.check(None)?;
        if generation != self.inner.generation.load(Ordering::Acquire) {
            return Err(RuntimeError::new(
                "cancelled",
                "Script start was cancelled during preparation.",
            ));
        }
        let id = request["runId"]
            .as_str()
            .map(str::to_owned)
            .unwrap_or_else(|| uuid::Uuid::new_v4().to_string());
        if uuid::Uuid::parse_str(&id).is_err() {
            return Err(RuntimeError::argument(
                "A script run identity must be a GUID.",
            ));
        }
        prepared["runId"] = json!(id);
        prepared["timeoutSeconds"] = json!(seconds);
        prepared["_runtimeDataRoot"] = json!(self.inner.root);
        let executable = compiler_path()?;
        let mut command = Command::new(&executable);
        if executable
            .extension()
            .is_some_and(|extension| extension.eq_ignore_ascii_case("dll"))
        {
            command = Command::new("dotnet");
            command.arg(&executable);
        }
        command
            .arg("--stdio")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .creation_flags(0x08000000);
        let mut child = command.spawn().map_err(|error| {
            RuntimeError::new(
                "io",
                format!("Could not start the CLR compiler primitive: {error}"),
            )
        })?;
        let job = match process_job(&child) {
            Ok(job) => job,
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(error);
            }
        };
        let stdin = child
            .stdin
            .take()
            .ok_or_else(|| RuntimeError::invalid("The CLR primitive input pipe is unavailable."))?;
        let stdout = child.stdout.take().unwrap();
        let stderr = child.stderr.take().unwrap();
        let run = Arc::new(Run {
            id: id.clone(),
            runtime: crate::helper_client::RuntimeRun::new(
                memory.clone(),
                id.clone(),
                prepared["assets"].clone(),
                self.inner.root.clone(),
                crate::asset_io::text(&prepared, "expectedTargetSha256").into(),
            ),
            request: prepared,
            memory,
            authorized: AtomicBool::new(true),
            cancel: AtomicBool::new(false),
            child: Mutex::new(child),
            stdin: Mutex::new(stdin),
            job: Mutex::new(Some(job)),
            deadline: Mutex::new(Instant::now() + Duration::from_secs(30)),
            callbacks: AtomicUsize::new(0),
            output: Mutex::new(Output {
                lines: 0,
                bytes: 0,
                observations: 0,
                stdout: String::new(),
                stderr: String::new(),
                drawing_sequence: 0,
                drawing_visible: false,
                last_drawing: None,
            }),
            owner: Arc::downgrade(&self.inner),
        });
        {
            let mut active = self
                .inner
                .active
                .lock()
                .map_err(|_| RuntimeError::invalid("The script runtime was interrupted."))?;
            if generation != self.inner.generation.load(Ordering::Acquire) {
                run.kill();
                return Err(RuntimeError::new(
                    "cancelled",
                    "Script start was cancelled.",
                ));
            }
            *active = Some(run.clone());
        }
        set_status(&self.inner, &run, "starting", None);
        let reader_run = run.clone();
        std::thread::spawn(move || {
            let mut reader = BufReader::new(stdout);
            loop {
                let mut line = Vec::new();
                match reader
                    .by_ref()
                    .take(32 * 1024 * 1024 + 1)
                    .read_until(b'\n', &mut line)
                {
                    Ok(0) => break,
                    Ok(_) if line.len() <= 32 * 1024 * 1024 => {}
                    Ok(_) => {
                        finish(
                            &reader_run,
                            "failed",
                            Some("The CLR primitive exceeded its output message limit.".into()),
                        );
                        return;
                    }
                    Err(error) => {
                        finish(
                            &reader_run,
                            "failed",
                            Some(format!("The CLR primitive output disconnected: {error}")),
                        );
                        return;
                    }
                }
                match serde_json::from_slice::<Value>(&line) {
                    Ok(message) => handle_message(&reader_run, message),
                    Err(error) => {
                        finish(
                            &reader_run,
                            "failed",
                            Some(format!(
                                "The CLR primitive returned invalid protocol JSON: {error}"
                            )),
                        );
                        return;
                    }
                }
            }
            if reader_run.authorized.load(Ordering::Acquire) {
                finish(
                    &reader_run,
                    "failed",
                    Some("The CLR execution primitive disconnected.".into()),
                );
            }
        });
        let error_run = run.clone();
        std::thread::spawn(move || {
            for line in BufReader::new(stderr).lines().take(1000) {
                let Ok(line) = line else {
                    break;
                };
                if error_run.authorized.load(Ordering::Acquire) {
                    let _ = log(&error_run, &line);
                }
            }
        });
        let watchdog = run.clone();
        std::thread::spawn(move || {
            while watchdog.authorized.load(Ordering::Acquire) {
                std::thread::sleep(Duration::from_millis(20));
                if !watchdog.memory.alive() {
                    finish(
                        &watchdog,
                        "failed",
                        Some("The target process exited or detached.".into()),
                    );
                    break;
                }
                let deadline = watchdog
                    .deadline
                    .lock()
                    .map(|deadline| *deadline)
                    .unwrap_or_else(|_| Instant::now());
                if Instant::now() >= deadline {
                    finish(
                        &watchdog,
                        "timedOut",
                        Some(format!(
                            "Script exceeded its {}-second time limit.",
                            watchdog.request["timeoutSeconds"]
                        )),
                    );
                    break;
                }
            }
        });
        if let Err(error) =
            run.send(json!({"id":1,"method":"script.execute","parameters":run.request}))
        {
            finish(&run, "failed", Some(error.message.clone()));
            return Err(error);
        }
        Ok(json!({"success":true,"message":"Script started.","runId":id}))
    }
    pub fn stop(&self) -> Value {
        self.inner.generation.fetch_add(1, Ordering::AcqRel);
        let active = self
            .inner
            .active
            .lock()
            .ok()
            .and_then(|active| active.clone());
        if let Some(run) = active {
            finish(&run, "stopped", None);
        } else {
            let mut state = self.status();
            state["running"] = json!(false);
            state["state"] = json!("stopped");
            state["error"] = Value::Null;
            if let Ok(mut status) = self.inner.status.lock() {
                *status = state.clone();
            }
            (self.inner.events)("script.state", state);
        }
        self.status()
    }
}
impl Drop for Scripts {
    fn drop(&mut self) {
        self.stop();
    }
}
impl Run {
    fn send(&self, message: Value) -> Result<()> {
        let mut stdin = self
            .stdin
            .lock()
            .map_err(|_| RuntimeError::invalid("The CLR primitive input was interrupted."))?;
        serde_json::to_writer(&mut *stdin, &message)
            .map_err(|error| RuntimeError::new("io", error.to_string()))?;
        stdin
            .write_all(b"\n")
            .and_then(|()| stdin.flush())
            .map_err(|error| RuntimeError::new("io", error.to_string()))
    }
    fn check(&self) -> Result<()> {
        if !self.authorized.load(Ordering::Acquire) || self.cancel.load(Ordering::Acquire) {
            return Err(RuntimeError::new(
                "cancelled",
                "This script run no longer owns the target attachment.",
            ));
        }
        self.memory.check(None)
    }
    fn kill(&self) {
        self.cancel.store(true, Ordering::Release);
        self.authorized.store(false, Ordering::Release);
        if let Ok(mut job) = self.job.lock() {
            job.take();
        }
        if let Ok(mut child) = self.child.lock() {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
}
fn compiler_path() -> Result<PathBuf> {
    let explicit = std::env::var_os("TRAINER_STUDIO_RUST_COMPILER")
        .or_else(|| std::env::var_os("TRAINER_STUDIO_COMPILER_BRIDGE"))
        .map(PathBuf::from);
    let path = explicit.unwrap_or_else(|| {
        std::env::current_exe()
            .unwrap_or_default()
            .parent()
            .unwrap_or(Path::new("."))
            .join("compat/compiler/TrainerStudio.CompilerBridge.exe")
    });
    if !path.is_file() {
        return Err(RuntimeError::invalid(format!(
            "The CLR compiler primitive is missing at '{}'. Rebuild the Rust runtime package.",
            path.display()
        )));
    }
    Ok(path)
}
pub(crate) fn process_job(child: &Child) -> Result<Handle> {
    let job = Handle(unsafe { CreateJobObjectW(std::ptr::null(), std::ptr::null()) });
    if job.0.is_null() {
        return Err(windows::error("Cannot own the disposable CLR primitive"));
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
        || unsafe { AssignProcessToJobObject(job.0, child.as_raw_handle()) } == 0
    {
        return Err(windows::error(
            "Cannot configure CLR primitive process-tree cleanup",
        ));
    }
    Ok(job)
}
fn set_status(owner: &Inner, run: &Run, state: &str, error: Option<String>) {
    let value = json!({"running":matches!(state,"starting"|"running"),"state":state,"error":error,"runId":run.id});
    if let Ok(mut status) = owner.status.lock() {
        *status = value.clone();
    }
    (owner.events)("script.state", value);
}
fn finish(run: &Arc<Run>, state: &str, error: Option<String>) {
    if run.authorized.swap(false, Ordering::AcqRel) {
        run.cancel.store(true, Ordering::Release);
        run.runtime
            .complete(state == "completed" && error.is_none());
        run.kill();
        if let Some(owner) = run.owner.upgrade() {
            if let Ok(mut output) = run.output.lock() {
                for text in [
                    std::mem::take(&mut output.stdout),
                    std::mem::take(&mut output.stderr),
                ] {
                    if !text.is_empty() {
                        emit_log(&owner, run, &mut output, text.trim_end_matches('\r'));
                    }
                }
                if output.drawing_visible {
                    output.drawing_sequence += 1;
                    (owner.events)(
                        "script.drawing",
                        json!({"runId":run.id,"sessionId":run.memory.id(),"processId":run.memory.process_id,"sequence":output.drawing_sequence,"frame":null}),
                    );
                    output.drawing_visible = false;
                }
            }
            let completed = if let Ok(mut active) = owner.active.lock()
                && active
                    .as_ref()
                    .is_some_and(|current| Arc::ptr_eq(current, run))
            {
                *active = None;
                true
            } else {
                false
            };
            if completed {
                set_status(&owner, run, state, error);
            }
        }
        // Each run owns a disposable CLR process; cleanup cannot block Stop behind
        // non-cooperative user code or let that code act on a later attachment.
        run.kill();
    }
}
fn handle_message(run: &Arc<Run>, message: Value) {
    if message["event"] == "runtime.callback" {
        let data = message["data"].clone();
        let id = data["callId"].clone();
        if data["runId"] != run.id {
            return;
        }
        if run.callbacks.fetch_add(1, Ordering::AcqRel) >= 256 {
            run.callbacks.fetch_sub(1, Ordering::AcqRel);
            let _=run.send(json!({"id":format!("callback-{id}"),"method":"script.callback","parameters":{"callId":id,"error":{"kind":"invalid","message":"Too many concurrent script operations."}}}));
            return;
        }
        let run = run.clone();
        std::thread::spawn(move || {
            let result = callback(
                &run,
                data["method"].as_str().unwrap_or(""),
                &data["parameters"],
            );
            let parameters = match result {
                Ok(value) => json!({"callId":id,"result":value}),
                Err(error) => json!({"callId":id,"error":error}),
            };
            let _=run.send(json!({"id":format!("callback-{id}"),"method":"script.callback","parameters":parameters}));
            run.callbacks.fetch_sub(1, Ordering::AcqRel);
        });
    } else if message["event"] == "clr.started"
        && message["data"]["runId"] == run.id
        && run.authorized.load(Ordering::Acquire)
    {
        if let Ok(mut deadline) = run.deadline.lock() {
            *deadline = Instant::now()
                + Duration::from_secs(run.request["timeoutSeconds"].as_u64().unwrap_or(30));
        }
        if let Some(owner) = run.owner.upgrade() {
            set_status(&owner, run, "running", None);
        }
    } else if message["event"] == "clr.terminal" && message["data"]["runId"] == run.id {
        let data = &message["data"];
        let error = data["error"].as_str().map(str::to_owned);
        finish(
            run,
            if error.is_some() {
                "failed"
            } else if data["cancelled"] == true {
                "stopped"
            } else {
                "completed"
            },
            error,
        );
    } else if message["id"] == 1 && !message["error"].is_null() {
        finish(
            run,
            "failed",
            Some(
                message["error"]
                    .as_str()
                    .unwrap_or("CLR execution failed.")
                    .into(),
            ),
        );
    }
}
fn callback(run: &Arc<Run>, method: &str, parameters: &Value) -> Result<Value> {
    run.check()?;
    match method {
        "delay" => {
            let milliseconds = parameters["milliseconds"]
                .as_i64()
                .filter(|value| *value >= 0 && *value <= 3_600_000)
                .ok_or_else(|| {
                    RuntimeError::argument("Delay must be between 0 and 3600000 milliseconds.")
                })? as u64;
            let deadline = Instant::now() + Duration::from_millis(milliseconds);
            while Instant::now() < deadline {
                run.check()?;
                std::thread::sleep(
                    deadline
                        .saturating_duration_since(Instant::now())
                        .min(Duration::from_millis(20)),
                );
            }
            run.check()?;
            Ok(Value::Null)
        }
        "log" => {
            log(run, parameters["value"].as_str().unwrap_or(""))?;
            Ok(Value::Null)
        }
        "console" => {
            let text = parameters["text"].as_str().unwrap_or("");
            let mut output = run
                .output
                .lock()
                .map_err(|_| RuntimeError::invalid("The script output was interrupted."))?;
            let owner = run
                .owner
                .upgrade()
                .ok_or_else(|| RuntimeError::invalid("The script host closed."))?;
            for character in text.chars() {
                let buffer = if parameters["error"] == true {
                    &mut output.stderr
                } else {
                    &mut output.stdout
                };
                if character == '\n' || buffer.encode_utf16().count() >= 4096 {
                    let line = std::mem::take(buffer);
                    emit_log(&owner, run, &mut output, line.trim_end_matches('\r'));
                    if character != '\n' {
                        if parameters["error"] == true {
                            output.stderr.push(character);
                        } else {
                            output.stdout.push(character);
                        }
                    }
                } else {
                    buffer.push(character);
                }
            }
            Ok(Value::Null)
        }
        "report" => {
            for (key, max) in [("key", 64), ("label", 128), ("value", 256)] {
                if parameters[key]
                    .as_str()
                    .is_none_or(|text| text.trim().is_empty() || text.encode_utf16().count() > max)
                {
                    return Err(RuntimeError::argument(format!(
                        "State {key} must contain 1 to {max} characters."
                    )));
                }
            }
            if parameters["subject"]
                .as_str()
                .is_some_and(|text| text.encode_utf16().count() > 256)
            {
                return Err(RuntimeError::argument(
                    "State subject exceeds 256 characters.",
                ));
            }
            let mut output = run
                .output
                .lock()
                .map_err(|_| RuntimeError::invalid("The script output was interrupted."))?;
            let owner = run
                .owner
                .upgrade()
                .ok_or_else(|| RuntimeError::invalid("The script host closed."))?;
            output.observations += 1;
            if output.observations > 128 {
                if output.observations == 129 {
                    emit_log(
                        &owner,
                        run,
                        &mut output,
                        "State reporting limit reached: further observations from this script are suppressed.",
                    );
                }
                return Ok(Value::Null);
            }
            let mut result = parameters.clone();
            result["timestamp"] = json!(windows::utc_now());
            result["runId"] = json!(run.id);
            (owner.events)("script.observation", result);
            Ok(Value::Null)
        }
        "drawing.present" => {
            if run.request["drawingSupported"] != true {
                return Err(RuntimeError::new(
                    "unsupported",
                    "This run has no drawing-capable overlay.",
                ));
            }
            let frame = &parameters["frame"];
            if !frame.is_null() {
                crate::validate_drawing_frame(frame)?;
            }
            let mut output = run
                .output
                .lock()
                .map_err(|_| RuntimeError::invalid("The script drawing was interrupted."))?;
            if !frame.is_null()
                && output
                    .last_drawing
                    .is_some_and(|time| time.elapsed() < Duration::from_millis(10))
            {
                return Ok(Value::Null);
            }
            output.last_drawing = Some(Instant::now());
            output.drawing_sequence += 1;
            output.drawing_visible = !frame.is_null();
            if let Some(owner) = run.owner.upgrade() {
                (owner.events)(
                    "script.drawing",
                    json!({"runId":run.id,"sessionId":run.memory.id(),"processId":run.memory.process_id,"sequence":output.drawing_sequence,"frame":frame}),
                );
            }
            Ok(Value::Null)
        }
        "assets.path" => asset_path(&run.request, parameters["path"].as_str().unwrap_or("")),
        "runtime.member" => {
            run.check()?;
            run.runtime.execute(parameters, &run.cancel)
        }
        "memory.read"
        | "memory.write"
        | "memory.readBytes"
        | "memory.resolve"
        | "memory.compareWrite"
        | "managed.field"
        | "managed.collection"
        | "native.target"
        | "native.glacier"
        | "native.apex"
        | "native.enfusion"
        | "adapter.call" => {
            let mut parameters = parameters.clone();
            if parameters["sessionId"]
                .as_str()
                .is_some_and(|id| id != run.memory.id())
            {
                return Err(RuntimeError::invalid(
                    "This script request belongs to an earlier attachment.",
                ));
            }
            parameters["sessionId"] = json!(run.memory.id());
            run.check()?;
            crate::session::invoke_target(
                &run.memory,
                method,
                &parameters,
                &run.cancel,
                &run.request,
            )
        }
        _ => Err(RuntimeError::argument(
            "The script requested an unknown native runtime operation.",
        )),
    }
}
fn log(run: &Run, text: &str) -> Result<()> {
    run.check()?;
    let mut output = run
        .output
        .lock()
        .map_err(|_| RuntimeError::invalid("The script output was interrupted."))?;
    if let Some(owner) = run.owner.upgrade() {
        emit_log(&owner, run, &mut output, text);
    }
    Ok(())
}
fn emit_log(owner: &Inner, run: &Run, output: &mut Output, text: &str) {
    if output.lines >= 1000 || output.bytes >= 1024 * 1024 {
        return;
    }
    let text: String = text.chars().take(4096).collect();
    output.lines += 1;
    output.bytes += text.len();
    (owner.events)(
        "script.log",
        json!({"message":text,"timestamp":windows::utc_now(),"runId":run.id}),
    );
}
fn asset_path(request: &Value, path: &str) -> Result<Value> {
    let normalized = path.replace('\\', "/").to_lowercase();
    let files = request["assets"]["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("This run has no registered project assets."))?;
    let matches: Vec<_> = files
        .iter()
        .filter(|file| {
            file["relativePath"]
                .as_str()
                .is_some_and(|name| name.replace('\\', "/").to_lowercase() == normalized)
        })
        .collect();
    if matches.len() != 1 {
        return Err(RuntimeError::argument(
            "Choose an exact registered project asset path.",
        ));
    }
    let file = matches[0];
    let path = file["storedPath"]
        .as_str()
        .ok_or_else(|| RuntimeError::invalid("The project asset has no stored path."))?;
    let mut input =
        std::fs::File::open(path).map_err(|error| RuntimeError::new("io", error.to_string()))?;
    if input
        .metadata()
        .map_err(|error| RuntimeError::new("io", error.to_string()))?
        .len()
        != file["size"].as_u64().unwrap_or(u64::MAX)
    {
        return Err(RuntimeError::invalid(
            "The project asset changed. Import its updated file before running.",
        ));
    }
    let mut hash = Sha256::new();
    let mut buffer = [0u8; 65536];
    loop {
        let count = input
            .read(&mut buffer)
            .map_err(|error| RuntimeError::new("io", error.to_string()))?;
        if count == 0 {
            break;
        }
        hash.update(&buffer[..count]);
    }
    let actual = format!("{:x}", hash.finalize());
    if !actual.eq_ignore_ascii_case(file["sha256"].as_str().unwrap_or("")) {
        return Err(RuntimeError::invalid(
            "The project asset changed. Import its updated file before running.",
        ));
    }
    Ok(json!(path))
}
