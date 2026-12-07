//! Process/session ownership for the native application host. Long-running scans
//! and controls retain their original memory identity and are cancelled on detach.
#![cfg(windows)]
use crate::{
    NumberKind, Result, RuntimeError,
    memory::{self, Memory},
    pointers::PointerSearcher,
    scanner::{EventSink, Scanner},
    windows::{self, ProcessMemory},
};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde::Serialize;
use serde_json::{Value, json};
use std::{
    collections::{HashMap, VecDeque},
    path::PathBuf,
    sync::{
        Arc, Mutex, RwLock,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    thread::JoinHandle,
    time::Duration,
};

#[derive(Clone, Debug, Serialize)]
pub struct RuntimeEvent {
    pub name: String,
    pub data: Value,
}
#[derive(Clone, Default)]
struct Events {
    queue: Arc<Mutex<VecDeque<RuntimeEvent>>>,
    sink: Arc<Mutex<Option<EventSink>>>,
}
impl Events {
    fn emit(&self, name: &str, data: Value) {
        if let Ok(mut queue) = self.queue.lock() {
            if queue.len() >= 10_000 {
                queue.pop_front();
            }
            queue.push_back(RuntimeEvent {
                name: name.into(),
                data: data.clone(),
            });
        }
        let sink = self.sink.lock().ok().and_then(|sink| sink.clone());
        if let Some(sink) = sink {
            sink(name, data);
        }
    }
    fn sink(&self) -> EventSink {
        let events = self.clone();
        Arc::new(move |name, data| events.emit(name, data))
    }
}
struct Job {
    cancel: Arc<AtomicBool>,
    thread: JoinHandle<()>,
}
impl Job {
    fn stop(self) {
        self.cancel.store(true, Ordering::Release);
        self.thread.thread().unpark();
        let _ = self.thread.join();
    }
}
struct Inner {
    root: PathBuf,
    adapters: crate::adapter_sessions::AdapterSessions,
    active: RwLock<Option<Arc<ProcessMemory>>>,
    operations: Mutex<()>,
    events: Events,
    scanner: Scanner,
    pointers: PointerSearcher,
    scripts: crate::scripts::Scripts,
    controls: Mutex<HashMap<String, Job>>,
    revision: Arc<AtomicU64>,
    control_states: Arc<Mutex<HashMap<String, Value>>>,
}
#[derive(Clone)]
pub struct Session {
    inner: Arc<Inner>,
}
impl Default for Session {
    fn default() -> Self {
        Self::new(windows::default_data_root())
    }
}
impl Session {
    pub fn new(data_root: impl Into<PathBuf>) -> Self {
        let data_root = data_root.into();
        let events = Events::default();
        let scanner = Scanner::new(events.sink());
        let pointers = PointerSearcher::new(events.sink());
        let scripts = crate::scripts::Scripts::new(events.sink(), data_root.clone());
        let inner = Arc::new(Inner {
            adapters: crate::adapter_sessions::AdapterSessions::new(data_root.clone()),
            root: data_root,
            active: RwLock::new(None),
            operations: Mutex::new(()),
            events,
            scanner,
            pointers,
            scripts,
            controls: Mutex::new(HashMap::new()),
            revision: Arc::new(AtomicU64::new(0)),
            control_states: Arc::new(Mutex::new(HashMap::new())),
        });
        let weak = Arc::downgrade(&inner);
        std::thread::spawn(move || {
            loop {
                std::thread::sleep(Duration::from_millis(200));
                let Some(inner) = weak.upgrade() else {
                    break;
                };
                let ended = inner
                    .active
                    .read()
                    .ok()
                    .and_then(|active| active.clone())
                    .filter(|memory| !memory.alive());
                if let Some(memory) = ended {
                    let session = Session {
                        inner: inner.clone(),
                    };
                    if let Ok(_gate) = inner.operations.lock()
                        && inner
                            .active
                            .read()
                            .ok()
                            .and_then(|active| active.clone())
                            .is_some_and(|current| Arc::ptr_eq(&current, &memory))
                    {
                        session.detach_core();
                        inner.events.emit(
                            "session.exited",
                            json!({"sessionId":memory.id(),"processId":memory.process_id}),
                        );
                    }
                }
            }
        });
        Self { inner }
    }
    pub fn set_event_sink(&self, sink: Option<EventSink>) {
        if let Ok(mut current) = self.inner.events.sink.lock() {
            *current = sink;
        }
    }
    pub fn set_script_preparer(&self, prepare: crate::ScriptPreparer) {
        self.inner.scripts.set_preparer(prepare);
    }
    pub fn drain_events(&self) -> Vec<RuntimeEvent> {
        self.inner
            .events
            .queue
            .lock()
            .map(|mut queue| queue.drain(..).collect())
            .unwrap_or_default()
    }
    pub fn attached(&self) -> Result<Arc<ProcessMemory>> {
        let memory = self
            .inner
            .active
            .read()
            .map_err(|_| RuntimeError::invalid("The runtime session was interrupted."))?
            .clone()
            .ok_or_else(|| RuntimeError::invalid("Attach a running process first."))?;
        memory.check(None)?;
        Ok(memory)
    }
    pub fn target(&self) -> Value {
        self.attached()
            .map(|memory| memory.target())
            .unwrap_or(Value::Null)
    }
    /// The host validates the project attachment before this call and commits any
    /// returned `updatedProfile` using its normal optimistic project transaction.
    pub fn dispatch_maker_memory(
        &self,
        method: &str,
        parameters: &Value,
        profile: &Value,
    ) -> Result<Value> {
        let _gate = self
            .inner
            .operations
            .lock()
            .map_err(|_| RuntimeError::invalid("The runtime session was interrupted."))?;
        let memory = self.attached()?;
        crate::maker_memory::dispatch(self, memory.as_ref(), method, parameters, profile)
    }
    pub fn dispatch(&self, method: &str, parameters: Value) -> Result<Value> {
        if method.starts_with("maker.memory.") {
            return self.dispatch_maker_memory(
                method,
                &parameters["parameters"],
                &parameters["profile"],
            );
        }
        match method{
            "adapter.launch"|"adapter.stop"|"adapter.status"=>self.inner.adapters.dispatch(method,&parameters),
            "adapter.call" if parameters["ownedSessionId"].is_string()=>self.inner.adapters.dispatch(method,&parameters),
            "adapter.inspect"|"adapter.call"=>{let memory=self.checked(&parameters["request"])?;if method=="adapter.inspect"&&!matches!(parameters["request"]["commandId"].as_str(),Some("$describe"|"$browse")){return Err(RuntimeError::argument("The live inspector only accepts catalog and entity reads. Use a trainer action for commands."));}adapter_for_target(&memory,&parameters["adapter"],&parameters["request"],parameters["expectedTargetSha256"].as_str().or_else(||parameters["targetSha256"].as_str()).unwrap_or(""),&AtomicBool::new(false))},
            "memory.compareWrite"|"managed.field"|"managed.read"|"managed.collection"=>{let memory=self.checked(&parameters)?;let mut request=parameters;request["sessionId"]=json!(memory.id());if method=="managed.read"{request["operation"]=json!("Read");}crate::transactions::execute(&memory,method,&request,&AtomicBool::new(false))},
            "control.revalidate"=>self.revalidate(&parameters["control"]),
            "helper.provider.sourceFiles"=>Ok(json!(crate::providers::source_files(crate::asset_io::text(&parameters,"runtime"),&runtime_directory(&parameters)?)?)),
            "helper.provider.capture"=>crate::providers::capture(crate::asset_io::text(&parameters,"runtime"),&runtime_directory(&parameters)?),
            "helper.provider.stage"=>crate::providers::stage(std::path::Path::new(crate::asset_io::text(&parameters,"directory")),&parameters["catalog"],&parameters["snapshot"]),
            "helper.dependencies"=>Ok(json!(if matches!(parameters["runtime"].as_str(),Some("HitmanGlacier"|"TheHunterApex"|"ArmaReforgerEnfusion")){crate::providers::native_components(&runtime_directory(&parameters)?)?}else{Vec::new()})),
            "helper.runtime.inspect"|"helper.runtime.install"|"helper.runtime.remove"=>crate::runtime_setup::dispatch(method,&parameters,&self.inner.root),
            "process.list"=>windows::process_list(),"process.launch"=>{if parameters["profile"].is_object(){return windows::process_launch(&crate::adapter_sessions::launch_request(&parameters["profile"],&self.inner.root)?);}let mut launch=parameters.clone();let executable=std::path::Path::new(parameters["targetExecutablePath"].as_str().or_else(||parameters["executablePath"].as_str()).unwrap_or(""));let environment=crate::runtime_setup::launch_environment(&self.inner.root,executable,std::path::Path::new(parameters["executablePath"].as_str().unwrap_or("")))?;launch["environment"]=json!(environment);windows::process_launch(&launch)},
            "process.identity"=>windows::process_identity(parameters["processId"].as_u64().unwrap_or(0) as u32),
            "process.modules"=>windows::process_modules(parameters["processId"].as_u64().unwrap_or(0) as u32),
            "session.target"=>Ok(self.target()),
            "memory.attach"|"session.attach"=>{let _gate=self.inner.operations.lock().map_err(|_|RuntimeError::invalid("The runtime session was interrupted."))?;self.detach_core();let memory=Arc::new(ProcessMemory::attach(&parameters,&self.inner.root)?);let status=memory.status();*self.inner.active.write().map_err(|_|RuntimeError::invalid("The runtime session was interrupted."))?=Some(memory);Ok(status)},
            "memory.detach"|"session.detach"=>{let _gate=self.inner.operations.lock().map_err(|_|RuntimeError::invalid("The runtime session was interrupted."))?;self.detach_core();Ok(success("Detached."))},
            "memory.status"|"session.status"=>Ok(self.inner.active.read().map_err(|_|RuntimeError::invalid("The runtime session was interrupted."))?.as_ref().map(|memory|memory.status()).unwrap_or_else(||json!({"sessionId":null,"processId":null,"architecture":"","attached":false,"canWrite":false,"writesPaused":false,"executablePath":""}))),
            "session.pauseWrites"=>{let memory=self.attached()?;memory.pause(parameters["paused"].as_bool().unwrap_or(false))?;crate::helper_client::pause(memory.id())?;Ok(success(""))},
            "memory.modules"=>{let memory=self.attached()?;Ok(json!({"sessionId":memory.id(),"items":memory.modules()?}))},
            "memory.read"=>{let memory=self.checked(&parameters)?;let kind=kind(&parameters)?;let address=crate::unsigned(&parameters["address"])?;memory::memory_value(address,&memory.read(address,memory::size(kind))?,kind)},
            "memory.write"=>{let memory=self.checked(&parameters)?;let address=crate::unsigned(&parameters["address"])?;let bytes=memory::encode(parameters["value"].as_str().unwrap_or(""),kind(&parameters)?)?;memory.write(address,&bytes)?;Ok(success("Value written."))},
            "memory.readBytes"=>{let memory=self.checked(&parameters)?;let count=parameters["count"].as_u64().filter(|count|(1..=4096).contains(count)).ok_or_else(||RuntimeError::argument("Read between 1 and 4096 bytes."))? as usize;Ok(json!(STANDARD.encode(memory.read(crate::unsigned(&parameters["address"])?,count)?)))},
            "memory.resolve"=>{let memory=self.attached()?;let address=memory::resolve(memory.as_ref(),&parameters["recipe"],&AtomicBool::new(false))?;Ok(json!({"address":address,"sessionId":memory.id()}))},
            "memory.scan"=>self.inner.scanner.start(self.attached()?,parameters),"memory.refine"=>self.inner.scanner.refine(self.attached()?,parameters),
            "memory.results"=>self.inner.scanner.results(&parameters),"memory.cancel"=>{self.inner.scanner.cancel();Ok(success("Scan cancelled."))},
            "memory.pointerSearch"=>self.inner.pointers.start(self.attached()?,parameters,false),"memory.pointerRescan"=>self.inner.pointers.start(self.attached()?,parameters,true),
            "memory.pointerResults"|"memory.pointerStatus"=>self.inner.pointers.results(&parameters),"memory.pointerCancel"=>Ok(success(if self.inner.pointers.cancel(&parameters){"Pointer search cancelled."}else{"No matching active pointer search to cancel."})),
            "memory.createSignature"=>crate::signature::create(self.attached()?.as_ref(),&parameters,&AtomicBool::new(false)),
            "control.enable"=>self.enable_control(&parameters["control"]),"control.disable"=>self.disable_control(parameters["controlId"].as_str().unwrap_or("")),
            "control.states"=>Ok(json!(self.inner.control_states.lock().map_err(|_|RuntimeError::invalid("The control states were interrupted."))?.values().cloned().collect::<Vec<_>>())),
            "script.run"=>self.inner.scripts.run(self.attached()?,&parameters),"script.stop"=>Ok(self.inner.scripts.stop()),"script.status"=>Ok(self.inner.scripts.status()),
            "native.target"=>crate::native_target::verify(self.attached()?.as_ref(),&parameters,&AtomicBool::new(false)),
            _=>Err(RuntimeError::new("unsupported",format!("The native runtime does not recognize '{method}'."))),
        }
    }
    fn checked(&self, parameters: &Value) -> Result<Arc<ProcessMemory>> {
        let memory = self.attached()?;
        memory.check(parameters["sessionId"].as_str())?;
        Ok(memory)
    }
    fn detach_core(&self) {
        let memory = self
            .inner
            .active
            .read()
            .ok()
            .and_then(|active| active.clone());
        self.inner.scripts.stop();
        if let Some(memory) = &memory {
            let _ = memory.pause(true);
        }
        if let Ok(mut controls) = self.inner.controls.lock() {
            for (_, job) in controls.drain() {
                job.stop();
            }
        }
        self.inner.scanner.reset();
        self.inner.pointers.reset();
        if let Some(memory) = memory {
            crate::helper_client::clear_session(memory.id());
            memory.close();
        }
        if let Ok(mut active) = self.inner.active.write() {
            *active = None;
        }
        if let Ok(mut states) = self.inner.control_states.lock() {
            states.clear();
        }
    }
    fn enable_control(&self, control: &Value) -> Result<Value> {
        let _gate = self
            .inner
            .operations
            .lock()
            .map_err(|_| RuntimeError::invalid("The runtime session was interrupted."))?;
        let memory = self.attached()?;
        let id = control["id"]
            .as_str()
            .filter(|id| uuid::Uuid::parse_str(id).is_ok())
            .ok_or_else(|| RuntimeError::argument("A valid control identity is required."))?
            .to_owned();
        self.stop_control(&id);
        let control = control.clone();
        let control_kind = control["kind"].as_str().unwrap_or("Button");
        if !matches!(control_kind, "Button" | "Slider" | "Watch" | "Toggle") {
            return Err(RuntimeError::argument(
                "Execute script controls with script.run.",
            ));
        }
        let interval = control["intervalMs"].as_u64().unwrap_or(100);
        if !(30..=60_000).contains(&interval) {
            return Err(RuntimeError::argument(
                "Control intervals must be between 30 and 60000 milliseconds.",
            ));
        }
        let kind = kind(&control)?;
        let cancel = Arc::new(AtomicBool::new(false));
        let mut address = memory::resolve(memory.as_ref(), &control["recipe"], &cancel)?;
        let bytes = if control_kind == "Watch" {
            None
        } else {
            Some(memory::encode(
                control["value"].as_str().unwrap_or("100"),
                kind,
            )?)
        };
        if matches!(control_kind, "Button" | "Slider") {
            memory.write(address, bytes.as_ref().unwrap())?;
            return Ok(self.control_state(
                &id,
                false,
                Some(control["value"].as_str().unwrap_or("100")),
                None,
            ));
        }
        let initial = if control_kind == "Watch" {
            memory::decode(&memory.read(address, memory::size(kind))?, kind)?.text()
        } else {
            control["value"].as_str().unwrap_or("100").into()
        };
        let state = self.control_state(&id, true, Some(&initial), None);
        let event = self.inner.events.clone();
        let revision = self.inner.revision.clone();
        let worker_id = id.clone();
        let worker_cancel = cancel.clone();
        let states = self.inner.control_states.clone();
        let thread = std::thread::spawn(move || {
            let publish = |state: Value| {
                if let Ok(mut states) = states.lock() {
                    states.insert(worker_id.clone(), state.clone());
                }
                event.emit("control.state", state);
            };
            let mut previous = initial;
            let result = (|| -> Result<()> {
                loop {
                    memory::check_cancel(&worker_cancel)?;
                    if matches!(
                        control["recipe"]["kind"].as_str(),
                        Some("PointerChain" | "PatternPointerChain")
                    ) {
                        address =
                            memory::resolve(memory.as_ref(), &control["recipe"], &worker_cancel)?;
                    }
                    if control["kind"] == "Watch" {
                        let value =
                            memory::decode(&memory.read(address, memory::size(kind))?, kind)?
                                .text();
                        if value != previous {
                            previous = value;
                            publish(control_state(
                                &revision,
                                &worker_id,
                                true,
                                Some(&previous),
                                None,
                            ));
                        }
                    } else if !memory.paused() {
                        memory.write(address, bytes.as_ref().unwrap())?;
                    }
                    std::thread::park_timeout(Duration::from_millis(interval));
                }
            })();
            if let Err(error) = result
                && error.kind != "cancelled"
            {
                publish(control_state(
                    &revision,
                    &worker_id,
                    false,
                    None,
                    Some(&error.message),
                ));
            }
        });
        self.inner
            .controls
            .lock()
            .map_err(|_| RuntimeError::invalid("The control engine was interrupted."))?
            .insert(id, Job { cancel, thread });
        Ok(state)
    }
    fn stop_control(&self, id: &str) {
        if let Ok(mut controls) = self.inner.controls.lock()
            && let Some(job) = controls.remove(id)
        {
            job.stop();
        }
    }
    fn disable_control(&self, id: &str) -> Result<Value> {
        let _gate = self
            .inner
            .operations
            .lock()
            .map_err(|_| RuntimeError::invalid("The runtime session was interrupted."))?;
        self.attached()?;
        self.stop_control(id);
        Ok(self.control_state(id, false, None, None))
    }
    fn control_state(
        &self,
        id: &str,
        enabled: bool,
        value: Option<&str>,
        error: Option<&str>,
    ) -> Value {
        let state = control_state(&self.inner.revision, id, enabled, value, error);
        if let Ok(mut states) = self.inner.control_states.lock() {
            states.insert(id.into(), state.clone());
        }
        self.inner.events.emit("control.state", state.clone());
        state
    }
    fn revalidate(&self, control: &Value) -> Result<Value> {
        let _gate = self
            .inner
            .operations
            .lock()
            .map_err(|_| RuntimeError::invalid("The runtime session was interrupted."))?;
        let memory = self.attached()?;
        let fields=control["updateCompatibility"]["fields"].as_array().filter(|fields|(1..=32).contains(&fields.len())).ok_or_else(||RuntimeError::invalid("This control needs review in Maker for the changed game build. Its generated source or field recipe is unavailable or has changed."))?;
        // The host's authoring validator verifies the saved source/parameter/field
        // hashes before selecting this operation. This service checks live data.
        if matches!(
            control["kind"].as_str(),
            Some("Button" | "Toggle" | "Slider")
        ) {
            crate::Number::parse(
                crate::asset_io::text(control, "valueKind"),
                crate::asset_io::text(control, "value"),
            )?
            .validate_range(&fields[0])?;
        }
        for field in fields {
            memory.check(None)?;
            let result = (|| {
                let value = if !field["managed"].is_null() {
                    let request = json!({"recipe":field["managed"],"operation":"Read","minimum":field["minimum"].as_str().unwrap_or(""),"maximum":field["maximum"].as_str().unwrap_or(""),"sessionId":memory.id()});
                    let value = crate::transactions::execute(
                        &memory,
                        "managed.field",
                        &request,
                        &AtomicBool::new(false),
                    )?;
                    if value["sessionId"] != memory.id()
                        || value["valueKind"] != field["valueKind"]
                        || value["isBoolean"] != field["managed"]["isBoolean"]
                        || value["field"] != crate::managed::path_name(&field["managed"])
                    {
                        return Err(RuntimeError::invalid(
                            "The managed compatibility read returned a different session, field, or value type.",
                        ));
                    }
                    value["value"].clone()
                } else {
                    let address = memory::resolve(
                        memory.as_ref(),
                        &field["recipe"],
                        &AtomicBool::new(false),
                    )?;
                    let kind = NumberKind::parse(crate::asset_io::text(field, "valueKind"))?;
                    json!(memory::decode(&memory.read(address, memory::size(kind))?, kind)?.text())
                };
                let kind = if field["managed"]["isBoolean"] == true {
                    "Boolean"
                } else {
                    crate::asset_io::text(field, "valueKind")
                };
                crate::Number::parse(kind, value.as_str().unwrap_or(""))?.validate_range(field)?;
                Ok::<_, RuntimeError>(())
            })();
            if let Err(error) = result {
                return Err(RuntimeError::invalid(format!(
                    "{}: update compatibility could not be confirmed. No action was run. {}",
                    crate::asset_io::text(field, "name"),
                    error.message
                )));
            }
        }
        memory.check(None)?;
        Ok(success("Update compatibility checks passed."))
    }
}
pub(crate) fn invoke_target(
    memory: &ProcessMemory,
    method: &str,
    parameters: &Value,
    cancel: &AtomicBool,
    _run: &Value,
) -> Result<Value> {
    memory::check_cancel(cancel)?;
    memory.check(parameters["sessionId"].as_str())?;
    match method {
        "memory.compareWrite" | "managed.field" | "managed.collection" => {
            crate::transactions::execute(memory, method, parameters, cancel)
        }
        "adapter.call" => {
            let adapter = _run["adapters"]
                .as_array()
                .into_iter()
                .flatten()
                .find(|adapter| adapter["id"] == parameters["adapterId"])
                .ok_or_else(|| {
                    RuntimeError::argument("This script does not include the requested adapter.")
                })?;
            adapter_for_target(
                memory,
                adapter,
                parameters,
                _run["targetSha256"].as_str().unwrap_or(""),
                cancel,
            )
        }
        "memory.read" => {
            let kind = kind(parameters)?;
            let address = crate::unsigned(&parameters["address"])?;
            memory::memory_value(address, &memory.read(address, memory::size(kind))?, kind)
        }
        "memory.write" => {
            let bytes = memory::encode(
                parameters["value"].as_str().unwrap_or(""),
                kind(parameters)?,
            )?;
            memory.write(crate::unsigned(&parameters["address"])?, &bytes)?;
            Ok(success("Value written."))
        }
        "memory.readBytes" => {
            let count = parameters["count"]
                .as_u64()
                .filter(|count| (1..=4096).contains(count))
                .ok_or_else(|| RuntimeError::argument("Read between 1 and 4096 bytes."))?
                as usize;
            Ok(json!(STANDARD.encode(
                memory.read(crate::unsigned(&parameters["address"])?, count)?
            )))
        }
        "memory.resolve" => Ok(
            json!({"address":memory::resolve(memory,&parameters["recipe"],cancel)?,"sessionId":memory.id()}),
        ),
        "native.target" => crate::native_target::verify(memory, parameters, cancel),
        "native.glacier" | "native.apex" | "native.enfusion" => crate::native_clients::execute(
            memory,
            method.strip_prefix("native.").unwrap(),
            parameters,
            std::path::Path::new(_run["_runtimeDataRoot"].as_str().unwrap_or("")),
            cancel,
        ),
        _ => Err(RuntimeError::new(
            "unsupported",
            format!("The native target operation '{method}' is not available."),
        )),
    }
}
fn adapter_for_target(
    memory: &ProcessMemory,
    adapter: &Value,
    request: &Value,
    fingerprint: &str,
    cancel: &AtomicBool,
) -> Result<Value> {
    memory.check(request["sessionId"].as_str())?;
    if !crate::asset_io::valid_hash(fingerprint)
        || !fingerprint.eq_ignore_ascii_case(crate::asset_io::text(adapter, "expectedTargetSha256"))
        || !crate::asset_io::fingerprint(std::path::Path::new(&memory.path))?
            .eq_ignore_ascii_case(fingerprint)
    {
        return Err(RuntimeError::invalid(
            "Adapter calls require the project's accepted game build.",
        ));
    }
    crate::adapter_sessions::verify(adapter)?;
    crate::adapter_sessions::verify_modules(adapter, std::path::Path::new(&memory.path))?;
    memory::check_cancel(cancel)?;
    crate::adapter_sessions::call(adapter, &memory.target(), request, cancel)
}
fn kind(request: &Value) -> Result<NumberKind> {
    let kind = NumberKind::parse(request["valueKind"].as_str().unwrap_or("Int32"))?;
    if kind == NumberKind::Bool {
        return Err(RuntimeError::argument("Use UInt8 for raw Boolean storage."));
    }
    Ok(kind)
}
fn runtime_directory(request: &Value) -> Result<PathBuf> {
    let path = request["runtimeDirectory"]
        .as_str()
        .filter(|path| !path.trim().is_empty())
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("TRAINER_STUDIO_RUNTIME").map(PathBuf::from))
        .or_else(|| {
            std::env::current_exe()
                .ok()
                .and_then(|path| path.parent().map(std::path::Path::to_path_buf))
        })
        .ok_or_else(|| RuntimeError::invalid("The native runtime directory is unavailable."))?;
    crate::asset_io::absolute(&path)
}
fn success(message: &str) -> Value {
    json!({"success":true,"message":message})
}
fn control_state(
    revision: &AtomicU64,
    id: &str,
    enabled: bool,
    value: Option<&str>,
    error: Option<&str>,
) -> Value {
    json!({"controlId":id,"enabled":enabled,"value":value,"error":error,"stateKnown":true,"busy":false,"appliedAt":null,"revision":revision.fetch_add(1,Ordering::AcqRel)+1})
}
impl Drop for Inner {
    fn drop(&mut self) {
        if let Ok(active) = self.active.get_mut()
            && let Some(memory) = active
        {
            memory.close();
        }
        if let Ok(controls) = self.controls.get_mut() {
            for (_, job) in controls.drain() {
                job.stop();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn process_identity_leases_and_session_barriers_are_native() {
        let root =
            std::env::temp_dir().join(format!("studio-rust-session-{}", uuid::Uuid::new_v4()));
        let session = Session::new(&root);
        let identity = windows::process_identity(std::process::id()).unwrap();
        let status = session.dispatch("memory.attach", identity.clone()).unwrap();
        let second = Session::new(&root);
        assert!(second.dispatch("memory.attach", identity.clone()).is_err());
        let mut value = Box::new(100i32);
        let address = (&mut *value as *mut i32) as u64;
        let request =
            json!({"address":address,"sessionId":status["sessionId"],"valueKind":"Int32"});
        assert_eq!(
            session.dispatch("memory.read", request.clone()).unwrap()["value"],
            "100"
        );
        session
            .dispatch("session.pauseWrites", json!({"paused":true}))
            .unwrap();
        let mut write = request.clone();
        write["value"] = json!("731");
        assert!(session.dispatch("memory.write", write.clone()).is_err());
        assert_eq!(*value, 100);
        session
            .dispatch("session.pauseWrites", json!({"paused":false}))
            .unwrap();
        session.dispatch("memory.write", write.clone()).unwrap();
        assert_eq!(*value, 731);
        write["value"] = json!("100");
        session.dispatch("memory.write", write).unwrap();
        session.dispatch("memory.detach", Value::Null).unwrap();
        let next = second.dispatch("memory.attach", identity).unwrap();
        assert_ne!(status["sessionId"], next["sessionId"]);
        assert!(second.dispatch("memory.read", request).is_err());
        second.dispatch("memory.detach", Value::Null).unwrap();
        std::fs::remove_dir_all(root).unwrap();
    }
}
