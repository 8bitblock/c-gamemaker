use crate::{
    Result,
    host::{Host, Platform},
    string,
};
use serde_json::{Value, json};
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex, Weak},
};
use studio_discovery::{
    DebuggerSession, DiscoveryCancellation, DiscoverySession, semantic::SemanticProcess,
};
use studio_runtime::{DrawingGate, Session, WindowTracker};

pub type Output = Arc<dyn Fn(Value) + Send + Sync>;
pub struct NativePlatform {
    pub session: Session,
    root: PathBuf,
    runtime: PathBuf,
    host: Mutex<Weak<Host>>,
    discovery: Mutex<DiscoverySession>,
    discovery_cancel: DiscoveryCancellation,
    semantic: Mutex<Option<SemanticProcess>>,
    debugger: Mutex<DebuggerSession>,
    debug_process: Mutex<Option<SemanticProcess>>,
    debug_architecture: Mutex<String>,
    closing: std::sync::atomic::AtomicBool,
    windows: WindowTracker,
    drawing: DrawingGate,
    output: Output,
}
impl NativePlatform {
    pub fn new(root: PathBuf, runtime: PathBuf, output: Output) -> Arc<Self> {
        let discovery = DiscoverySession::default();
        let cancellation = discovery.cancellation_handle();
        Arc::new(Self {
            session: Session::new(&root),
            root,
            runtime,
            host: Mutex::new(Weak::new()),
            discovery: Mutex::new(discovery),
            discovery_cancel: cancellation,
            semantic: Mutex::new(None),
            debugger: Mutex::new(DebuggerSession::default()),
            debug_process: Mutex::new(None),
            debug_architecture: Mutex::new("x64".into()),
            closing: Default::default(),
            windows: Default::default(),
            drawing: Default::default(),
            output,
        })
    }
    pub fn connect(self: &Arc<Self>, host: &Arc<Host>) -> Result<()> {
        *self
            .host
            .lock()
            .map_err(|_| "Host connection lock failed")? = Arc::downgrade(host);
        self.session.set_script_preparer(Arc::new(|request| {
            studio_planner::services::prepare_run(request)
                .map_err(studio_runtime::RuntimeError::argument)
        }));
        let weak = Arc::downgrade(self);
        self.session
            .set_event_sink(Some(Arc::new(move |name, data| {
                if let Some(platform) = weak.upgrade() {
                    platform.runtime_event(name, data);
                }
            })));
        let weak = Arc::downgrade(self);
        std::thread::spawn(move || {
            loop {
                std::thread::sleep(std::time::Duration::from_millis(100));
                let Some(platform) = weak.upgrade() else {
                    break;
                };
                if platform.closing.load(std::sync::atomic::Ordering::Acquire) {
                    break;
                }
                if let Ok(mut debugger) = platform.debugger.try_lock() {
                    if let Ok(mut bridge) = platform.debug_process.try_lock()
                        && let Some(bridge) = bridge.as_mut()
                    {
                        debugger.accept_events(&bridge.take_events());
                    }
                    if let Err(error) =
                        debugger.maintain(&mut |method, args| platform.invoke(method, args))
                    {
                        platform.event("debug.error", json!({"message":error}));
                    }
                    for event in debugger.take_events() {
                        if let Some(name) = event["event"].as_str() {
                            platform.runtime_event(name, event["data"].clone());
                        }
                    }
                }
            }
        });
        Ok(())
    }
    fn host(&self) -> Result<Arc<Host>> {
        self.host
            .lock()
            .map_err(|_| "Host connection lock failed")?
            .upgrade()
            .ok_or("The native host is shutting down.".into())
    }
    fn runtime_event(&self, name: &str, data: Value) {
        if name == "script.drawing" {
            let status = self
                .session
                .dispatch("session.status", json!({}))
                .unwrap_or(Value::Null);
            if !self.drawing.accept(&data, &self.session.target(), &status) {
                return;
            }
        }
        if name == "script.state"
            && data["running"] != true
            && let Some(clear) = self.drawing.end(data["runId"].as_str())
        {
            self.event("script.drawing", clear);
        }
        if let Ok(host) = self.host() {
            host.on_event(name, data);
        } else {
            self.event(name, data);
        }
    }
    fn semantic(&self, method: &str, parameters: Value) -> Result<Value> {
        let mut process = self
            .semantic
            .lock()
            .map_err(|_| "Semantic bridge lock failed")?;
        if process.is_none() {
            let path = std::env::var_os("TRAINER_STUDIO_SEMANTIC_BRIDGE")
                .map(PathBuf::from)
                .unwrap_or_else(|| {
                    self.runtime
                        .join("semantic/TrainerStudio.SemanticBridge.exe")
                });
            *process = Some(SemanticProcess::start(&path)?);
        }
        process.as_mut().unwrap().invoke(method, parameters)
    }
    fn debug_raw(&self, method: &str, p: Value) -> Result<Value> {
        let mut process = self
            .debug_process
            .lock()
            .map_err(|_| "Debugger engine lock failed")?;
        if process.is_none() {
            let architecture = self
                .debug_architecture
                .lock()
                .map_err(|_| "Debugger architecture lock failed")?
                .clone();
            let configured = std::env::var_os(if architecture == "x86" {
                "TRAINER_STUDIO_SEMANTIC_BRIDGE_X86"
            } else {
                "TRAINER_STUDIO_SEMANTIC_BRIDGE"
            });
            let path = configured.map(PathBuf::from).unwrap_or_else(|| {
                self.runtime.join(if architecture == "x86" {
                    "semantic-x86/TrainerStudio.SemanticBridge.exe"
                } else {
                    "semantic/TrainerStudio.SemanticBridge.exe"
                })
            });
            *process = Some(SemanticProcess::start(&path)?);
        }
        process.as_mut().unwrap().invoke(method, p)
    }
    pub fn shutdown(&self) {
        self.closing
            .store(true, std::sync::atomic::Ordering::Release);
        self.discovery_cancel.cancel_all();
        if let Some(clear) = self.drawing.end(None) {
            self.event("script.drawing", clear);
        }
        self.session.set_event_sink(None);
        let _ = self.session.dispatch("session.detach", Value::Null);
        if let Ok(mut debug) = self.debugger.lock() {
            let _ = debug.shutdown(&mut |method, args| self.invoke(method, args));
        }
        if let Ok(mut process) = self.debug_process.lock() {
            process.take();
        }
        if let Ok(mut semantic) = self.semantic.lock() {
            semantic.take();
        }
    }
}
impl Platform for NativePlatform {
    fn event(&self, name: &str, data: Value) {
        (self.output)(json!({"event":name,"data":data}));
    }
    fn invoke(&self, method: &str, p: Value) -> Result<Value> {
        match method {
            "maker.discovery.cancel" | "maker.recovery.cancel" => {
                let parameters = if p["parameters"].is_null() {
                    &p
                } else {
                    &p["parameters"]
                };
                self.discovery_cancel
                    .cancel(string(parameters, "projectId")?);
                Ok(json!({"success":true,"message":"Inspection cancellation requested."}))
            }
            name if name.starts_with("maker.discovery.") || name.starts_with("maker.recovery.") => {
                let mut discovery = self
                    .discovery
                    .lock()
                    .map_err(|_| "Discovery workspace lock failed")?;
                discovery.dispatch(
                    name,
                    &p["parameters"],
                    &p["profile"],
                    &mut |method, args| self.invoke(method, args),
                )
            }
            "inspection.requireAttachment" => {
                self.host()?.inspection_attachment(string(&p, "projectId")?)
            }
            "inspection.prepareDebug" => self
                .host()?
                .inspection_prepare_debug(string(&p, "projectId")?),
            "inspection.helper.build" | "inspection.helper.library" => {
                self.host()?.inspection_helper(method, &p)
            }
            "semantic.debug.selectArchitecture" => {
                let architecture = string(&p, "architecture")?.to_lowercase();
                if !matches!(architecture.as_str(), "x86" | "x64") {
                    return Err("Unsupported debugger architecture".into());
                }
                let mut previous = self
                    .debug_architecture
                    .lock()
                    .map_err(|_| "Debugger architecture lock failed")?;
                if *previous != architecture {
                    self.debug_process
                        .lock()
                        .map_err(|_| "Debugger engine lock failed")?
                        .take();
                    *previous = architecture;
                }
                Ok(Value::Null)
            }
            "semantic.events" => Ok(json!(
                self.debug_process
                    .lock()
                    .map_err(|_| "Debugger engine lock failed")?
                    .as_mut()
                    .map(SemanticProcess::take_events)
                    .unwrap_or_default()
            )),
            name if name.starts_with("debug.raw.") => self.debug_raw(name, p),
            name if name.starts_with("semantic.") => self.semantic(name, p),
            "helper.supportIdentity" => {
                let path = self.runtime.join("compiler/TrainerStudio.Core.dll");
                Ok(
                    json!({"path":path,"sha256":crate::io::file_hash(&path,crate::files::MAX_FILE)?}),
                )
            }
            "helper.dependencies" => {
                let mut paths = vec![
                    self.runtime.join("compiler/TrainerStudio.Core.dll"),
                    self.runtime.join("studio_runtime.dll"),
                ];
                if matches!(
                    p["runtime"].as_str(),
                    Some("HitmanGlacier" | "TheHunterApex" | "ArmaReforgerEnfusion")
                ) {
                    let extra = self
                        .session
                        .dispatch("helper.dependencies", p)
                        .map_err(|e| e.message)?;
                    for path in extra
                        .as_array()
                        .ok_or("Invalid native provider dependencies")?
                    {
                        paths.push(PathBuf::from(
                            path.as_str().ok_or("Invalid native provider path")?,
                        ));
                    }
                }
                for path in &paths {
                    if !path.is_file() {
                        return Err(format!(
                            "A native helper dependency is missing: {}",
                            path.display()
                        ));
                    }
                }
                Ok(json!(paths))
            }
            "session.gameWindow" => Ok(self.windows.read(
                p["trainerId"].as_str(),
                &self.session.target(),
                &self
                    .session
                    .dispatch("session.status", json!({}))
                    .map_err(|e| e.message)?,
            )),
            "script.run" => {
                let run = string(&p, "runId")?;
                let status = self
                    .session
                    .dispatch("session.status", json!({}))
                    .map_err(|e| e.message)?;
                self.drawing
                    .begin(run, &self.session.target(), &status)
                    .map_err(|e| e.message)?;
                let result = self
                    .session
                    .dispatch(method, p.clone())
                    .map_err(|e| e.message);
                if !result.as_ref().is_ok_and(|r| r["success"] == true)
                    && let Some(clear) = self.drawing.end(Some(run))
                {
                    self.event("script.drawing", clear);
                }
                result
            }
            "session.detach" => {
                self.windows.reset();
                if let Some(clear) = self.drawing.end(None) {
                    self.event("script.drawing", clear);
                }
                self.session.dispatch(method, p).map_err(|e| e.message)
            }
            name if name.starts_with("authoring.")
                || name.starts_with("maker.authoring.")
                || name.starts_with("maker.adapter.")
                || matches!(
                    name,
                    "maker.complete"
                        | "maker.complete.description"
                        | "maker.inputs.preview"
                        | "script.compile"
                        | "script.dependencies"
                ) =>
            {
                studio_planner::services::invoke(name, &p)
            }
            name if name.starts_with("maker.debug.") => {
                let mut debugger = self
                    .debugger
                    .lock()
                    .map_err(|_| "Debugger workspace lock failed")?;
                let result = debugger.dispatch(
                    name,
                    &p["parameters"],
                    &p["profile"],
                    &self.root,
                    &mut |method, args| self.invoke(method, args),
                );
                for event in debugger.take_events() {
                    if let Some(name) = event["event"].as_str() {
                        self.runtime_event(name, event["data"].clone());
                    }
                }
                result
            }
            "helper.il2cpp.build" => studio_discovery::il2cpp_bindings::build(
                &p["profile"],
                Path::new(string(&p, "root")?),
                &self.runtime,
                &mut |method, args| self.invoke(method, args),
            ),
            name if name.starts_with("memory.")
                || name.starts_with("managed.")
                || name.starts_with("process.")
                || name.starts_with("session.")
                || name.starts_with("script.")
                || name.starts_with("control.")
                || name.starts_with("helper.")
                || name.starts_with("maker.memory.")
                || name.starts_with("adapter.")
                || name.starts_with("native.") =>
            {
                self.session.dispatch(name, p).map_err(|e| e.message)
            }
            name => Err(format!("Unknown native application service: {name}")),
        }
    }
}
