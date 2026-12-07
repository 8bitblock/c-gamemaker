//! Rust debugger service: durable preferences, target identity, stop generations, symbol policy and field-only watches.
use crate::{
    Result, debug_source as source,
    il2cpp_bindings::{hash, read_bounded},
    pe::absolute,
};
use base64::Engine;
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    path::Path,
    time::{Duration, Instant},
};
use uuid::Uuid;
pub type Invoke<'a> = dyn FnMut(&str, Value) -> Result<Value> + 'a;
#[derive(Default)]
pub struct DebuggerSession {
    project: Option<String>,
    process: Option<Value>,
    backend: String,
    source_root: String,
    status: String,
    reason: String,
    thread: Option<u64>,
    generation: u64,
    next: u64,
    frames: HashMap<u64, Value>,
    values: HashMap<u64, (u64, Value)>,
    modules: HashMap<String, Value>,
    breakpoints: HashMap<String, Value>,
    saved: Vec<Value>,
    events: Vec<Value>,
    references_dirty: bool,
    modules_dirty: bool,
    lease: Option<std::fs::File>,
}
impl DebuggerSession {
    pub fn state(&self) -> Value {
        json!({"status":if self.status.is_empty(){"Detached"}else{&self.status},"processId":self.process.as_ref().and_then(|p|p["processId"].as_u64()),"reason":self.reason,"threadId":self.thread,"backend":self.backend,"generation":self.generation})
    }
    pub fn take_events(&mut self) -> Vec<Value> {
        std::mem::take(&mut self.events)
    }
    pub fn maintain(&mut self, invoke: &mut Invoke<'_>) -> Result<()> {
        self.poll(invoke)?;
        self.refresh_bindings(invoke)
    }
    pub fn accept_events(&mut self, events: &[Value]) {
        for event in events {
            if event["event"] != "debug.raw" {
                continue;
            }
            let data = &event["data"];
            match s(data, "kind") {
                "stopped" => {
                    self.set_state("Stopped", s(data, "reason"), data["threadId"].as_u64())
                }
                "exited" => {
                    self.set_state("Exited", "Process exited", None);
                    self.process = None;
                    self.lease = None;
                    self.modules.clear();
                    self.breakpoints.clear();
                }
                "error" => {
                    self.set_state("Error", s(data, "message"), None);
                }
                "moduleLoaded" | "modulesChanged" => self.modules_dirty = true,
                "moduleUnloaded" => {
                    self.modules.remove(&s(data, "path").to_lowercase());
                    self.modules_dirty = true;
                }
                _ => {}
            }
        }
    }
    fn set_state(&mut self, status: &str, reason: &str, thread: Option<u64>) {
        self.status = status.into();
        self.reason = reason.into();
        self.thread = thread;
        self.generation = self.generation.saturating_add(1);
        self.frames.clear();
        self.values.clear();
        self.references_dirty = true;
        self.events
            .push(json!({"event":"debug.state","data":self.state()}));
    }
    fn poll(&mut self, invoke: &mut Invoke<'_>) -> Result<()> {
        let events = invoke("semantic.events", json!({}))?;
        if let Some(events) = events.as_array() {
            self.accept_events(events);
        }
        if self.references_dirty && self.process.is_some() {
            invoke("debug.raw.handles.clear", json!({}))?;
            self.references_dirty = false;
        }
        Ok(())
    }
    pub fn shutdown(&mut self, invoke: &mut Invoke<'_>) -> Result<()> {
        if self.process.is_some() {
            invoke("debug.raw.detach", json!({}))?;
        }
        self.project = None;
        self.process = None;
        self.lease = None;
        self.modules.clear();
        self.breakpoints.clear();
        self.saved.clear();
        self.set_state("Detached", "Detached; target continues running", None);
        Ok(())
    }
    pub fn dispatch(
        &mut self,
        method: &str,
        p: &Value,
        profile: &Value,
        root: &Path,
        invoke: &mut Invoke<'_>,
    ) -> Result<Value> {
        let project = s(p, "projectId");
        if project != s(profile, "id") {
            return Err("The debugger project no longer matches the selected profile.".into());
        }
        source::preference_path(root, project)?;
        if method == "maker.debug.preferences" {
            return source::load_preferences(root, project);
        }
        if method == "maker.debug.source" {
            let path = absolute(Path::new(s(p, "path")))?;
            if !["cs", "vb", "fs", "txt", "cpp", "h", "il"]
                .iter()
                .any(|ext| {
                    path.extension()
                        .is_some_and(|e| e.eq_ignore_ascii_case(ext))
                })
            {
                return Err("Choose an original source file.".into());
            }
            return source::read_source(&path, p["sourceChecksum"].as_str());
        }
        self.poll(invoke)?;
        if method == "maker.debug.savePreferences" {
            let mut saved = source::load_preferences(root, project)?;
            let incoming = &p["preferences"];
            if !incoming.is_object() {
                return Err("Debugger preferences are required.".into());
            }
            saved["breakOnThrown"] = json!(incoming["breakOnThrown"].as_bool().unwrap_or(false));
            let mut seen = HashSet::new();
            saved["watches"] = json!(
                arr(incoming, "watches")
                    .iter()
                    .filter_map(Value::as_str)
                    .map(str::trim)
                    .filter(|s| !s.is_empty() && seen.insert((*s).to_string()))
                    .take(100)
                    .collect::<Vec<_>>()
            );
            source::save_preferences(root, project, &saved)?;
            if self.project.as_deref() == Some(project) && self.process.is_some() {
                invoke(
                    "debug.raw.exceptions",
                    json!({"breakOnThrown":saved["breakOnThrown"],"breakOnUnhandled":true}),
                )?;
            }
            return Ok(saved);
        }
        if method == "maker.debug.status" {
            self.refresh_bindings(invoke)?;
            return Ok(self.status_result(project));
        }
        if matches!(method, "maker.debug.attach" | "maker.debug.launch") {
            return self.attach(method, p, profile, root, invoke);
        }
        if method == "maker.debug.breakpoints" {
            let saved = source::load_preferences(root, project)?;
            if self.project.as_deref() == Some(project) {
                self.refresh_bindings(invoke)?;
            }
            return Ok(json!(
                arr(&saved, "breakpoints")
                    .iter()
                    .map(|bp| {
                        let mut bp = bp.clone();
                        let binding = self.breakpoints.get(s(&bp, "id"));
                        bp["bound"] = json!(binding.is_some_and(|b| b["bound"] == true));
                        bp["message"] = binding
                            .map(|b| b["message"].clone())
                            .unwrap_or(json!("Saved; attach to bind"));
                        bp
                    })
                    .collect::<Vec<_>>()
            ));
        }
        if matches!(
            method,
            "maker.debug.setBreakpoint"
                | "maker.debug.methodBreakpoint"
                | "maker.debug.removeBreakpoint"
        ) {
            return self.save_breakpoint(method, p, project, root, invoke);
        }
        if self.project.as_deref() != Some(project) || self.process.is_none() {
            return Err("Attach or launch this project in the debugger first.".into());
        }
        let inspected = matches!(
            method,
            "maker.debug.stack"
                | "maker.debug.locals"
                | "maker.debug.evaluate"
                | "maker.debug.children"
        );
        if inspected || matches!(method, "maker.debug.continue" | "maker.debug.step") {
            self.require_generation(p)?;
        }
        let generation = self.generation;
        let result = match method {
            "maker.debug.detach" => {
                self.shutdown(invoke)?;
                Ok(ok("Debugger detached; target left running."))
            }
            "maker.debug.pause" => {
                if self.status != "Stopped" {
                    invoke("debug.raw.pause", json!({}))?;
                    self.set_state("Stopped", "Paused", None);
                }
                Ok(ok(""))
            }
            "maker.debug.continue" => {
                invoke("debug.raw.handles.clear", json!({}))?;
                invoke("debug.raw.continue", json!({}))?;
                self.set_state("Running", "Continued", None);
                Ok(ok(""))
            }
            "maker.debug.step" => self.step(p, invoke),
            "maker.debug.threads" => invoke("debug.raw.threads", json!({})),
            "maker.debug.stack" => self.stack(p, invoke),
            "maker.debug.locals" => self.locals(number(p, "frameId", 0), invoke),
            "maker.debug.evaluate" => {
                self.evaluate(number(p, "frameId", 0), s(p, "expression"), invoke)
            }
            "maker.debug.children" => {
                self.children(number(p, "reference", 0), number(p, "start", 0), invoke)
            }
            "maker.debug.modules" => self.module_list(invoke),
            "maker.debug.methods" => {
                let path = s(p, "path");
                self.require_loaded(path, invoke)?;
                let metadata = self.metadata(path, invoke)?;
                let filter = s(p, "filter").to_lowercase();
                Ok(json!(arr(&metadata,"methods").iter().filter(|m|s(m,"name").to_lowercase().contains(&filter)).skip(number(p,"start",0) as usize).take(200).map(|m|json!({"modulePath":path,"token":m["token"],"name":m["name"],"hasBody":m["hasBody"]})).collect::<Vec<_>>()))
            }
            _ => Err(format!("Unknown Maker debugger action: {method}")),
        };
        self.poll(invoke)?;
        if inspected && (self.status != "Stopped" || self.generation != generation) {
            return Err(
                "The debugger resumed before inspection completed. Select a current paused frame."
                    .into(),
            );
        }
        result
    }
    fn require_generation(&self, p: &Value) -> Result<()> {
        if self.status != "Stopped" || p["generation"].as_u64() != Some(self.generation) {
            Err("The paused frame expired. Pause again and select a current frame.".into())
        } else {
            Ok(())
        }
    }
    fn status_result(&self, project: &str) -> Value {
        json!({"projectId":self.project,"state":self.state(),"capabilities":if self.project.as_deref()==Some(project)&&self.process.is_some(){json!({"sourceBreakpoints":true,"stepping":true,"locals":true,"memberWatches":true,"functionEvaluation":false,"editAndContinue":false})}else{Value::Null}})
    }
    fn attach(
        &mut self,
        method: &str,
        p: &Value,
        profile: &Value,
        root: &Path,
        invoke: &mut Invoke<'_>,
    ) -> Result<Value> {
        self.shutdown(invoke)?;
        let project = s(profile, "id");
        let saved = source::load_preferences(root, project)?;
        let executable = absolute(Path::new(s(profile, "executablePath")))?;
        if method == "maker.debug.launch"
            && !s(profile, "launchExecutablePath").trim().is_empty()
            && !absolute(Path::new(s(profile, "launchExecutablePath")))?
                .to_string_lossy()
                .eq_ignore_ascii_case(&executable.to_string_lossy())
        {
            return Err("This profile uses an external launcher. Launch the game normally, then attach the debugger to its process.".into());
        }
        let settings = profile;
        self.source_root = s(settings, "sourceRoot").into();
        let requested = s(settings, "backend");
        let mut selected = if method == "maker.debug.attach" {
            let all = invoke("process.list", json!({}))?;
            let matching = all
                .as_array()
                .ok_or("Invalid process inventory")?
                .iter()
                .filter(|entry| {
                    s(entry, "executablePath").eq_ignore_ascii_case(&executable.to_string_lossy())
                })
                .collect::<Vec<_>>();
            let selected = if let Some(pid) = p["processId"].as_u64() {
                matching
                    .iter()
                    .copied()
                    .find(|entry| entry["processId"].as_u64() == Some(pid))
            } else if matching.len() == 1 {
                Some(matching[0])
            } else {
                None
            };
            selected.cloned().ok_or(if matching.len() > 1 {
                "Select one of this game's running processes."
            } else {
                "Start this project's executable before attaching the debugger."
            })?
        } else {
            Value::Null
        };
        let mut modules = if !selected.is_null() {
            invoke(
                "process.modules",
                json!({"processId":selected["processId"]}),
            )?
        } else {
            json!([])
        };
        let backend = if requested == "Mono" {
            "Mono"
        } else if requested == "Clr" {
            "Clr"
        } else if !selected.is_null() {
            backend_for_modules(&modules)?
        } else {
            backend_for_launch(&executable)?
        };
        invoke("inspection.prepareDebug", json!({"projectId":project}))?;
        let architecture = if selected.is_null() {
            architecture_for_executable(&executable)?
        } else {
            s(&selected, "architecture")
        };
        if !["x86", "x64"].contains(&architecture) {
            return Err("The debugger requires an x86 or x64 Windows target.".into());
        }
        invoke(
            "semantic.debug.selectArchitecture",
            json!({"architecture":architecture}),
        )?;
        let result = (|| -> Result<()> {
            if backend == "Mono" {
                let endpoint = parse_endpoint(
                    settings["monoEndpoint"]
                        .as_str()
                        .unwrap_or("127.0.0.1:10000"),
                )?;
                if selected.is_null() {
                    selected = invoke(
                        "process.launch",
                        json!({"executablePath":executable,"arguments":profile["launchArguments"].as_str().unwrap_or(""),"workingDirectory":working_directory(profile,&executable)}),
                    )?;
                    let start = Instant::now();
                    loop {
                        if listener_belongs_to(&endpoint, number(&selected, "processId", 0) as u32)?
                        {
                            break;
                        }
                        if start.elapsed() > Duration::from_secs(15) {
                            return Err("The target launched, but its Mono debugger agent did not become available. The process remains running.".into());
                        }
                        let identity = invoke(
                            "process.identity",
                            json!({"processId":selected["processId"]}),
                        )?;
                        if identity["startTimeUtcTicks"] != selected["startTimeUtcTicks"] {
                            return Err("The launched process exited or restarted.".into());
                        }
                        std::thread::sleep(Duration::from_millis(150));
                    }
                }
                if !listener_belongs_to(&endpoint, number(&selected, "processId", 0) as u32)? {
                    return Err("The selected process is not listening at that Mono endpoint. Enable its Mono debug agent before attaching.".into());
                }
                verify_process(&selected, invoke)?;
                self.lease = Some(acquire_lease(root, &selected)?);
                invoke(
                    "debug.raw.attach",
                    json!({"backend":"Mono","processId":selected["processId"],"endpoint":endpoint}),
                )?;
                self.backend = "Mono".into();
                self.process = Some(selected.clone());
                self.set_state("Stopped", "Attached to Mono debugger agent", None);
            } else {
                if selected.is_null() {
                    let modern = executable.with_extension("runtimeconfig.json").is_file()
                        || executable
                            .file_name()
                            .is_some_and(|p| p.eq_ignore_ascii_case("dotnet.exe"));
                    let command = format!(
                        "\"{}\" {}",
                        executable.to_string_lossy(),
                        profile["launchArguments"].as_str().unwrap_or("")
                    );
                    let launched = invoke(
                        "debug.raw.launch",
                        json!({"backend":"Clr","commandLine":command,"workingDirectory":working_directory(profile,&executable),"modern":modern}),
                    )?;
                    selected = invoke(
                        "process.identity",
                        json!({"processId":launched["processId"]}),
                    )?;
                    self.lease = Some(acquire_lease(root, &selected)?);
                    modules = invoke(
                        "process.modules",
                        json!({"processId":selected["processId"]}),
                    )?;
                } else {
                    verify_process(&selected, invoke)?;
                    self.lease = Some(acquire_lease(root, &selected)?);
                    let core = module_path(&modules, "coreclr.dll");
                    if core.is_empty() && module_path(&modules, "clr.dll").is_empty() {
                        return Err("No CoreCLR or .NET Framework 4 runtime is loaded. For Unity Mono, select the Mono backend and enable its debugger agent.".into());
                    }
                    invoke(
                        "debug.raw.attach",
                        json!({"backend":"Clr","processId":selected["processId"],"runtimeModule":core}),
                    )?;
                }
                self.backend = if module_path(&modules, "coreclr.dll").is_empty() {
                    ".NET Framework"
                } else {
                    "CoreCLR"
                }
                .into();
                self.process = Some(selected.clone());
                self.set_state(
                    "Running",
                    if method.ends_with("launch") {
                        "Launched"
                    } else {
                        "Attached"
                    },
                    None,
                );
            }
            invoke(
                "debug.raw.exceptions",
                json!({"breakOnThrown":saved["breakOnThrown"],"breakOnUnhandled":true}),
            )?;
            self.project = Some(project.into());
            self.saved = arr(&saved, "breakpoints").to_vec();
            self.modules_dirty = true;
            self.poll(invoke)?;
            self.refresh_bindings(invoke)?;
            Ok(())
        })();
        if let Err(error) = result {
            let _ = invoke("debug.raw.detach", json!({}));
            self.process = None;
            self.lease = None;
            self.project = None;
            self.set_state("Detached", "Debugger attach failed", None);
            return Err(error);
        }
        Ok(self.status_result(project))
    }
    fn metadata(&mut self, path: &str, invoke: &mut Invoke<'_>) -> Result<Value> {
        let key = path.to_lowercase();
        if let Some(value) = self.modules.get(&key) {
            return Ok(value.clone());
        }
        let image = read_bounded(Path::new(path), 256 * 1024 * 1024)?;
        let pdb_path = Path::new(path).with_extension("pdb");
        let pdb = if pdb_path.is_file() {
            Some(
                base64::engine::general_purpose::STANDARD
                    .encode(read_bounded(&pdb_path, 256 * 1024 * 1024)?),
            )
        } else {
            None
        };
        let value = invoke(
            "semantic.debug.metadata",
            json!({"path":path,"imageBase64":base64::engine::general_purpose::STANDARD.encode(image),"pdbBase64":pdb}),
        )?;
        if arr(&value, "methods").len() > 200000 || arr(&value, "types").len() > 200000 {
            return Err("Debugger metadata exceeds its bounded inventory.".into());
        }
        self.modules.insert(key, value.clone());
        Ok(value)
    }
    fn require_loaded(&mut self, path: &str, invoke: &mut Invoke<'_>) -> Result<()> {
        let modules = invoke("debug.raw.modules", json!({}))?;
        if modules
            .as_array()
            .is_none_or(|list| !list.iter().any(|m| s(m, "path").eq_ignore_ascii_case(path)))
        {
            return Err("Choose a loaded module.".into());
        }
        Ok(())
    }
    fn module_list(&mut self, invoke: &mut Invoke<'_>) -> Result<Value> {
        let modules = invoke("debug.raw.modules", json!({}))?;
        let mut result = Vec::new();
        for module in modules
            .as_array()
            .ok_or("Invalid debugger module inventory")?
            .iter()
            .take(1024)
        {
            let path = s(module, "path");
            let metadata = self.metadata(path, invoke).ok();
            result.push(json!({"path":path,"name":Path::new(path).file_name().unwrap_or_default().to_string_lossy(),"symbolStatus":metadata.as_ref().map(|m|m["status"].clone()).unwrap_or(json!("No metadata")),"methodCount":metadata.as_ref().map(|m|arr(m,"methods").len()).unwrap_or(0),"runtime":self.backend}));
        }
        Ok(json!(result))
    }
    fn stack(&mut self, p: &Value, invoke: &mut Invoke<'_>) -> Result<Value> {
        let thread = number(p, "threadId", 0);
        let frames = invoke(
            "debug.raw.stack",
            json!({"threadId":thread,"start":number(p,"start",0),"count":100}),
        )?;
        let mut result = Vec::new();
        for raw in frames.as_array().ok_or("Invalid debugger frames")? {
            let mut info = raw.clone();
            let path = s(raw, "module");
            let token = number(raw, "methodToken", 0);
            let offset = number(raw, "ilOffset", 0);
            let metadata = self.metadata(path, invoke).ok();
            let method = metadata.as_ref().and_then(|m| {
                arr(m, "methods")
                    .iter()
                    .find(|m| number(m, "token", 0) == token)
            });
            let point = method.and_then(|m| point_at(m, offset));
            let document = raw["sourcePath"]
                .as_str()
                .or_else(|| point.map(|p| s(p, "path")))
                .unwrap_or("");
            let expected = raw["sourceChecksum"]
                .as_str()
                .or_else(|| point.map(|p| s(p, "checksum")))
                .unwrap_or("");
            let (source, checksum) = if self.backend == "Mono" {
                source::resolve_mono_source(document, &self.source_root, expected)
            } else {
                source::resolve_source(document, &self.source_root, expected)
            };
            self.next += 1;
            let id = self.next;
            info["methodInfo"] = method.cloned().unwrap_or(Value::Null);
            self.frames.insert(id, info);
            result.push(json!({"id":id,"threadId":thread,"method":raw["method"].as_str().or_else(||method.map(|m|s(m,"name"))).map(str::to_string).unwrap_or_else(||format!("method 0x{token:08X}")),"module":path,"methodToken":token,"ilOffset":offset,"sourcePath":if source.is_empty(){Value::Null}else{json!(source)},"line":raw["line"].as_i64().filter(|line|*line>0).or_else(||point.and_then(|p|p["line"].as_i64())),"sourceVerified":checksum.is_some(),"sourceChecksum":checksum}));
        }
        Ok(json!(result))
    }
    fn frame_values(&mut self, id: u64, invoke: &mut Invoke<'_>) -> Result<Vec<Value>> {
        let frame = self
            .frames
            .get(&id)
            .cloned()
            .ok_or("Frame reference expired; request the stack again.")?;
        let values = invoke("debug.raw.frame.values", json!({"handle":frame["handle"]}))?;
        if let Some(named) = values["named"].as_array() {
            return Ok(named.clone());
        }
        let method = &frame["methodInfo"];
        let mut result = Vec::new();
        for (index, handle) in arr(&values, "arguments").iter().enumerate() {
            let name = arr(method, "parameters")
                .get(index)
                .and_then(Value::as_str)
                .filter(|n| !n.is_empty())
                .map(str::to_string)
                .unwrap_or(format!("arg{index}"));
            result.push(json!({"name":name,"handle":handle}));
        }
        let offset = number(&frame, "ilOffset", 0);
        let mut names = HashMap::new();
        for local in arr(method, "locals") {
            if number(local, "start", 0) <= offset && offset < number(local, "end", u64::MAX) {
                names.insert(number(local, "index", 0), s(local, "name").to_string());
            }
        }
        for (index, handle) in arr(&values, "locals").iter().enumerate() {
            let name = names
                .remove(&(index as u64))
                .unwrap_or(format!("local{index}"));
            result.push(json!({"name":name,"handle":handle}));
        }
        for name in names.into_values() {
            result
                .push(json!({"name":name,"error":"Unavailable (optimized away or outside scope)"}));
        }
        Ok(result)
    }
    fn locals(&mut self, id: u64, invoke: &mut Invoke<'_>) -> Result<Value> {
        let values = self.frame_values(id, invoke)?;
        Ok(json!(
            values
                .iter()
                .map(|v| self.render_entry(v, invoke))
                .collect::<Vec<_>>()
        ))
    }
    fn render_entry(&mut self, entry: &Value, invoke: &mut Invoke<'_>) -> Value {
        let name = s(entry, "name");
        if let Some(error) = entry["error"].as_str() {
            return unavailable(name, error);
        }
        match self.render(name, number(entry, "handle", 0), invoke) {
            Ok(v) => v,
            Err(error) => unavailable(name, &error),
        }
    }
    fn describe(&mut self, mut handle: u64, invoke: &mut Invoke<'_>) -> Result<(u64, Value)> {
        for _ in 0..8 {
            let data = invoke("debug.raw.value.describe", json!({"handle":handle}))?;
            match s(&data, "kind") {
                "reference" | "box" if data["isNull"] != true => {
                    handle = invoke("debug.raw.value.dereference", json!({"handle":handle}))?
                        .as_u64()
                        .ok_or("Invalid debugger value handle")?;
                }
                _ => return Ok((handle, data)),
            }
        }
        Err("The debugger reference chain exceeded its limit.".into())
    }
    fn fields(&mut self, data: &Value, invoke: &mut Invoke<'_>) -> Result<Vec<Value>> {
        if let Some(fields) = data["fields"].as_array() {
            return Ok(fields
                .iter()
                .filter(|f| f["isStatic"] != true)
                .cloned()
                .collect());
        }
        let mut result = Vec::new();
        for class in arr(data, "classes").iter().take(20) {
            let metadata = self.metadata(s(class, "module"), invoke)?;
            if let Some(ty) = arr(&metadata, "types")
                .iter()
                .find(|t| t["token"] == class["token"])
            {
                for field in arr(ty, "fields").iter().filter(|f| f["isStatic"] != true) {
                    let mut field = field.clone();
                    field["classHandle"] = class["handle"].clone();
                    result.push(field);
                }
            }
        }
        Ok(result)
    }
    fn render(&mut self, name: &str, handle: u64, invoke: &mut Invoke<'_>) -> Result<Value> {
        let (handle, mut data) = self.describe(handle, invoke)?;
        let kind = s(&data, "kind").to_string();
        let mut type_name = s(&data, "type").to_string();
        let mut children = 0u64;
        let value = match kind.as_str() {
            "null" | "reference" => "null".into(),
            "string" => {
                type_name = "string".into();
                serde_json::to_string(&data["value"]).map_err(|e| e.to_string())?
            }
            "scalar" => {
                type_name = s(&data, "elementType").into();
                scalar(&data)?
            }
            "primitive" => {
                if let Some(s) = data["value"].as_str() {
                    s.into()
                } else {
                    data["value"].to_string()
                }
            }
            "array" => {
                children = number(&data, "count", 0);
                if type_name.is_empty() {
                    type_name = s(&data, "elementType").into();
                }
                format!("{type_name}[{children}]")
            }
            "object" => {
                let fields = self.fields(&data, invoke)?;
                children = fields.len() as u64;
                data["resolvedFields"] = json!(fields);
                if type_name.is_empty()
                    && let Some(class) = arr(&data, "classes").first()
                {
                    let metadata = self.metadata(s(class, "module"), invoke)?;
                    type_name = arr(&metadata, "types")
                        .iter()
                        .find(|t| t["token"] == class["token"])
                        .map(|t| s(t, "name").to_string())
                        .unwrap_or("object".into());
                }
                format!("{{{type_name}}}")
            }
            _ => {
                return Ok(unavailable(
                    name,
                    "Value is unavailable in this stopped frame.",
                ));
            }
        };
        let reference = if children > 0 {
            self.next += 1;
            self.values.insert(self.next, (handle, data));
            self.next
        } else {
            0
        };
        Ok(
            json!({"name":name,"type":type_name,"value":value,"reference":reference,"childCount":children,"available":true}),
        )
    }
    fn child_handle(&mut self, handle: u64, field: &Value, invoke: &mut Invoke<'_>) -> Result<u64> {
        invoke("debug.raw.value.field",json!({"handle":handle,"classHandle":field["classHandle"],"token":field["token"],"fieldHandle":field["handle"]}))?.as_u64().ok_or("Invalid debugger child handle".into())
    }
    fn children(&mut self, id: u64, start: u64, invoke: &mut Invoke<'_>) -> Result<Value> {
        let (handle, data) = self
            .values
            .get(&id)
            .cloned()
            .ok_or("Value expired; inspect it again after stopping.")?;
        let mut values = Vec::new();
        if data["kind"] == "array" {
            for index in start..number(&data, "count", 0).min(start.saturating_add(100)) {
                let name = format!("[{index}]");
                let result = invoke(
                    "debug.raw.value.element",
                    json!({"handle":handle,"index":index}),
                )
                .and_then(|v| v.as_u64().ok_or("Invalid array handle".into()))
                .and_then(|h| self.render(&name, h, invoke));
                values.push(result.unwrap_or_else(|e| unavailable(&name, &e)));
            }
        } else {
            for field in arr(&data, "resolvedFields")
                .iter()
                .skip(start as usize)
                .take(100)
            {
                let name = s(field, "name");
                let result = self
                    .child_handle(handle, field, invoke)
                    .and_then(|h| self.render(name, h, invoke));
                values.push(result.unwrap_or_else(|e| unavailable(name, &e)));
            }
        }
        Ok(json!(values))
    }
    fn evaluate(&mut self, frame: u64, expression: &str, invoke: &mut Invoke<'_>) -> Result<Value> {
        let expression = expression.trim();
        let parts = parse_expression(expression)?;
        let values = self.frame_values(frame, invoke)?;
        let mut handle = values
            .iter()
            .find(|v| s(v, "name") == parts[0])
            .and_then(|v| v["handle"].as_u64());
        if handle.is_none() && self.backend == "Mono" {
            if let Some(this) = values
                .iter()
                .find(|v| v["name"] == "this")
                .and_then(|v| v["handle"].as_u64())
            {
                let (h, data) = self.describe(this, invoke)?;
                if let Some(field) = self
                    .fields(&data, invoke)?
                    .iter()
                    .find(|f| s(f, "name") == parts[0])
                {
                    handle = Some(self.child_handle(h, field, invoke)?);
                }
            } else {
                let raw = self.frames.get(&frame).ok_or("Frame expired")?["handle"].clone();
                let fields = invoke("debug.raw.frame.staticFields", json!({"handle":raw}))?;
                if let Some(field) = fields.as_array().and_then(|list| {
                    list.iter()
                        .find(|f| f["isStatic"] == true && s(f, "name") == parts[0])
                }) {
                    handle = invoke(
                        "debug.raw.value.staticField",
                        json!({"frameHandle":raw,"fieldHandle":field["handle"]}),
                    )?
                    .as_u64();
                }
            }
        }
        let Some(mut handle) = handle else {
            return Ok(unavailable(
                expression,
                "Name is not available in this frame",
            ));
        };
        for part in parts.iter().skip(1) {
            let (current, data) = self.describe(handle, invoke)?;
            if part.starts_with('[') {
                let index = part[1..part.len() - 1]
                    .parse::<u64>()
                    .map_err(|_| "Array index exceeds its bound")?;
                if data["kind"] != "array" || index >= number(&data, "count", 0) {
                    return Err("Array index is outside this value.".into());
                }
                handle = invoke(
                    "debug.raw.value.element",
                    json!({"handle":current,"index":index}),
                )?
                .as_u64()
                .ok_or("Invalid element handle")?;
            } else {
                let fields = self.fields(&data, invoke)?;
                let field = fields
                    .iter()
                    .find(|f| s(f, "name") == part)
                    .ok_or_else(|| {
                        format!("Field '{part}' was not found. Properties are not invoked.")
                    })?;
                handle = self.child_handle(current, field, invoke)?;
            }
        }
        self.render(expression, handle, invoke)
    }
    fn step(&mut self, p: &Value, invoke: &mut Invoke<'_>) -> Result<Value> {
        let kind = s(p, "kind");
        if !["into", "over", "out"].contains(&kind) {
            return Err("Choose step into, over, or out.".into());
        }
        let threads = invoke("debug.raw.threads", json!({}))?;
        let selected = p["threadId"].as_u64().filter(|n| *n != 0).or(self.thread);
        let thread = if let Some(id) = selected {
            threads
                .as_array()
                .and_then(|v| v.iter().find(|t| t["id"].as_u64() == Some(id)))
                .ok_or("The selected thread has exited. Refresh the thread list.")?["id"]
                .clone()
        } else {
            threads
                .as_array()
                .and_then(|v| v.first())
                .ok_or("No managed thread is available")?["id"]
                .clone()
        };
        let mut request = json!({"threadId":thread,"kind":kind});
        if self.backend != "Mono" && kind != "out" {
            let frames = invoke(
                "debug.raw.stack",
                json!({"threadId":thread,"start":0,"count":1}),
            )?;
            if let Some(frame) = frames.as_array().and_then(|a| a.first())
                && let Ok(metadata) = self.metadata(s(frame, "module"), invoke)
                && let Some(method) = arr(&metadata, "methods")
                    .iter()
                    .find(|m| m["token"] == frame["methodToken"])
                && let Some(point) = point_at(method, number(frame, "ilOffset", 0))
            {
                let start = number(point, "offset", 0);
                let end = arr(method, "points")
                    .iter()
                    .filter(|p| p["hidden"] != true)
                    .map(|p| number(p, "offset", 0))
                    .filter(|offset| *offset > start)
                    .min()
                    .unwrap_or(number(method, "endOffset", start + 1));
                request["start"] = json!(start);
                request["end"] = json!(end);
            }
        }
        invoke("debug.raw.handles.clear", json!({}))?;
        invoke("debug.raw.step", request)?;
        self.set_state("Running", "Stepping", None);
        Ok(ok(""))
    }
    fn save_breakpoint(
        &mut self,
        method: &str,
        p: &Value,
        project: &str,
        root: &Path,
        invoke: &mut Invoke<'_>,
    ) -> Result<Value> {
        let mut saved = source::load_preferences(root, project)?;
        if method == "maker.debug.removeBreakpoint" {
            let id = s(p, "breakpointId");
            Uuid::parse_str(id).map_err(|_| "Select a saved breakpoint.")?;
            if self.project.as_deref() == Some(project) {
                self.remove_binding(id, invoke)?;
            }
            saved["breakpoints"]
                .as_array_mut()
                .ok_or("Invalid preference breakpoints")?
                .retain(|bp| bp["id"] != id);
            source::save_preferences(root, project, &saved)?;
            self.saved = arr(&saved, "breakpoints").to_vec();
            return Ok(ok("Breakpoint removed."));
        }
        let path = absolute(Path::new(s(p, "path")))?;
        let is_method = method == "maker.debug.methodBreakpoint";
        let token = if is_method {
            number(p, "methodToken", 0)
        } else {
            0
        };
        let offset = number(p, "ilOffset", 0);
        let line = number(p, "line", 1);
        let mut definition = json!({"id":Uuid::new_v4().to_string(),"path":path,"line":line,"methodToken":token,"ilOffset":offset,"moduleSha256":"","isMethod":is_method});
        if is_method {
            if self.project.as_deref() != Some(project) || self.process.is_none() {
                return Err("Attach or launch this project in the debugger first.".into());
            }
            self.require_loaded(&path.to_string_lossy(), invoke)?;
            if token & 0xff000000 != 0x06000000 {
                return Err("Specify a MethodDef token and a nonnegative IL offset.".into());
            }
            definition["moduleSha256"] = json!(hash(&path)?);
        } else {
            let text = source::read_source(&path, None)?;
            if line == 0 || line > s(&text, "text").lines().count() as u64 {
                return Err("Choose a source file and an existing line.".into());
            }
        }
        if arr(&saved, "breakpoints").iter().any(|bp| {
            s(bp, "path").eq_ignore_ascii_case(s(&definition, "path"))
                && bp["line"] == definition["line"]
                && bp["methodToken"] == definition["methodToken"]
                && bp["ilOffset"] == definition["ilOffset"]
        }) {
            return Ok(ok("That breakpoint is already saved."));
        }
        saved["breakpoints"]
            .as_array_mut()
            .ok_or("Invalid preference breakpoints")?
            .push(definition);
        source::save_preferences(root, project, &saved)?;
        if self.project.as_deref() == Some(project) {
            self.saved = arr(&saved, "breakpoints").to_vec();
            self.modules_dirty = true;
            self.refresh_bindings(invoke)?;
        }
        Ok(ok(
            "Breakpoint saved. Source breakpoints bind only when symbols match.",
        ))
    }
    fn remove_binding(&mut self, id: &str, invoke: &mut Invoke<'_>) -> Result<()> {
        if let Some(binding) = self.breakpoints.remove(id) {
            let running = self.status == "Running";
            if running {
                invoke("debug.raw.pause", json!({}))?;
            }
            for handle in arr(&binding, "handles") {
                invoke("debug.raw.breakpoint.remove", json!({"id":handle}))?;
            }
            if running {
                invoke("debug.raw.continue", json!({}))?;
            }
        }
        Ok(())
    }
    fn refresh_bindings(&mut self, invoke: &mut Invoke<'_>) -> Result<()> {
        if self.process.is_none() || !self.modules_dirty {
            return Ok(());
        }
        self.modules_dirty = false;
        let running = self.status == "Running";
        if running {
            invoke("debug.raw.pause", json!({}))?;
        }
        let result = (|| -> Result<()> {
            let modules = invoke("debug.raw.modules", json!({}))?;
            let modules = modules.as_array().ok_or("Invalid debugger module list")?;
            for saved in self.saved.clone() {
                let id = s(&saved, "id");
                if self.breakpoints.get(id).is_some_and(|b| b["bound"] == true) {
                    continue;
                }
                let mut locations = Vec::new();
                let attempt = (|| -> Result<()> {
                    let token = number(&saved, "methodToken", 0);
                    if token != 0 {
                        let path = s(&saved, "path");
                        if !modules
                            .iter()
                            .any(|m| s(m, "path").eq_ignore_ascii_case(path))
                        {
                            return Err("Pending method module".into());
                        }
                        if hash(Path::new(path))? != s(&saved, "moduleSha256") {
                            return Err(
                                "The module changed. Select the method again before binding."
                                    .into(),
                            );
                        }
                        let metadata = self.metadata(path, invoke)?;
                        let method = arr(&metadata, "methods")
                            .iter()
                            .find(|m| number(m, "token", 0) == token)
                            .ok_or("The selected module contains no method with that token.")?;
                        let mut offset = number(&saved, "ilOffset", 0);
                        if method["hasBody"] != true {
                            return Err(
                                "This method has no managed body to place a breakpoint in.".into(),
                            );
                        }
                        if self.backend == "Mono" {
                            let points = invoke(
                                "debug.raw.method.locations",
                                json!({"module":path,"methodToken":token,"declaringType":method["declaringType"]}),
                            )?;
                            if offset == 0
                                && let Some(min) = points.as_array().and_then(|a| {
                                    a.iter().filter_map(|p| p["offset"].as_u64()).min()
                                })
                            {
                                offset = min;
                            }
                        }
                        if !arr(method, "instructions")
                            .iter()
                            .any(|v| v.as_u64() == Some(offset))
                        {
                            return Err(
                                "IL offset is not an instruction boundary in this method.".into()
                            );
                        }
                        locations.push(json!({"module":path,"methodToken":token,"ilOffset":offset,"declaringType":method["declaringType"]}));
                    } else {
                        let requested = s(&saved, "path");
                        let line = number(&saved, "line", 0);
                        if self.backend == "Mono" {
                            let methods = invoke(
                                "debug.raw.source.methods",
                                json!({"fileName":Path::new(requested).file_name().unwrap_or_default().to_string_lossy()}),
                            )?;
                            for method in methods
                                .as_array()
                                .ok_or("Invalid Mono source method inventory")?
                                .iter()
                                .take(200000)
                            {
                                for point in arr(method, "locations")
                                    .iter()
                                    .filter(|p| number(p, "line", 0) == line)
                                {
                                    let expected = s(point, "checksum");
                                    let raw = s(point, "sourcePath");
                                    if !Path::new(raw).file_name().is_some_and(|name| {
                                        Path::new(requested)
                                            .file_name()
                                            .is_some_and(|other| name.eq_ignore_ascii_case(other))
                                    }) {
                                        continue;
                                    }
                                    let (resolved, _) = source::resolve_mono_source(
                                        raw,
                                        &self.source_root,
                                        expected,
                                    );
                                    let bytes =
                                        read_bounded(Path::new(requested), 4 * 1024 * 1024)?;
                                    let matches = source::checksum(&bytes, expected).is_some()
                                        || ((expected.is_empty()
                                            || expected.bytes().all(|b| b == b'0'))
                                            && resolved.eq_ignore_ascii_case(requested));
                                    if matches {
                                        locations.push(json!({"module":method["module"],"methodToken":method["methodToken"],"ilOffset":point["offset"],"declaringType":method["declaringType"]}));
                                    }
                                }
                            }
                        } else {
                            for module in modules.iter().take(512) {
                                let path = s(module, "path");
                                let Ok(metadata) = self.metadata(path, invoke) else {
                                    continue;
                                };
                                for method in arr(&metadata, "methods") {
                                    for point in arr(method, "points").iter().filter(|p| {
                                        p["hidden"] != true
                                            && number(p, "line", 0) <= line
                                            && line <= number(p, "endLine", 0)
                                    }) {
                                        if source::matches_document(
                                            requested,
                                            s(point, "path"),
                                            &self.source_root,
                                            s(point, "checksum"),
                                        ) {
                                            locations.push(json!({"module":path,"methodToken":method["token"],"ilOffset":point["offset"],"declaringType":method["declaringType"]}));
                                        }
                                    }
                                }
                            }
                        }
                    }
                    Ok(())
                })();
                let mut handles = Vec::new();
                let mut message = attempt.err().unwrap_or_else(|| {
                    "Pending matching module and checksum-verified source".into()
                });
                for location in locations {
                    match invoke("debug.raw.breakpoint.add", location) {
                        Ok(handle) => handles.push(handle),
                        Err(error) => message = error,
                    }
                }
                if !handles.is_empty() {
                    message = format!("Bound at {} IL location(s)", handles.len());
                }
                self.breakpoints.insert(
                    id.into(),
                    json!({"bound":!handles.is_empty(),"message":message,"handles":handles}),
                );
            }
            Ok(())
        })();
        if running {
            let resume = invoke("debug.raw.continue", json!({}));
            if result.is_ok() {
                resume?;
            }
        }
        result
    }
}
fn verify_process(expected: &Value, invoke: &mut Invoke<'_>) -> Result<()> {
    let current = invoke(
        "process.identity",
        json!({"processId":expected["processId"]}),
    )?;
    if current["startTimeUtcTicks"] != expected["startTimeUtcTicks"]
        || !s(&current, "executablePath").eq_ignore_ascii_case(s(expected, "executablePath"))
    {
        return Err("The process has restarted. Select its current process entry.".into());
    }
    Ok(())
}
fn acquire_lease(root: &Path, identity: &Value) -> Result<std::fs::File> {
    let pid = identity["processId"]
        .as_u64()
        .filter(|n| *n > 0)
        .ok_or("Invalid debugger process identity")?;
    let ticks = identity["startTimeUtcTicks"]
        .as_i64()
        .filter(|n| *n > 0)
        .ok_or("Invalid debugger process start identity")?;
    let folder = root.join("leases");
    crate::il2cpp_bindings::ensure_directory(&folder)?;
    let path = folder.join(format!("{pid}-{ticks}.worker.lock"));
    crate::il2cpp_bindings::reject_link(&path)?;
    let mut options = std::fs::OpenOptions::new();
    options.read(true).write(true).create(true).truncate(false);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(0);
    }
    options
        .open(path)
        .map_err(|_| "This process is already owned by another Trainer Studio session.".into())
}
pub fn architecture_for_executable(path: &Path) -> Result<&'static str> {
    let image = crate::pe::Image::read(path, 256 * 1024 * 1024)?;
    if image.x64 {
        return Ok("x64");
    }
    if image.directory(14).1 >= 20 {
        let at = image.map(image.directory(14).0, 20)?;
        let flags = crate::pe::read32(&image.bytes, at + 16)?;
        if flags & 1 != 0 && flags & 0x20002 == 0 {
            return Ok(if cfg!(target_pointer_width = "64") {
                "x64"
            } else {
                "x86"
            });
        }
    }
    Ok("x86")
}
fn module_path(modules: &Value, name: &str) -> String {
    modules
        .as_array()
        .and_then(|a| {
            a.iter().find(|m| {
                s(m, "name").eq_ignore_ascii_case(name)
                    || Path::new(s(m, "path"))
                        .file_name()
                        .is_some_and(|p| p.eq_ignore_ascii_case(name))
            })
        })
        .map(|m| s(m, "path").to_string())
        .unwrap_or_default()
}
pub fn backend_for_modules(modules: &Value) -> Result<&'static str> {
    if !module_path(modules, "coreclr.dll").is_empty()
        || !module_path(modules, "clr.dll").is_empty()
    {
        return Ok("Clr");
    }
    if modules.as_array().is_some_and(|a| {
        a.iter().any(|m| {
            let name = s(m, "name").to_lowercase();
            name == "mono.dll" || name.starts_with("mono-")
        })
    }) {
        return Ok("Mono");
    }
    if !module_path(modules, "UnityPlayer.dll").is_empty()
        && !module_path(modules, "GameAssembly.dll").is_empty()
    {
        return Err("This Unity player uses IL2CPP. Use native or IL2CPP recovery to inspect its compiled game code.".into());
    }
    Ok("Clr")
}
pub fn backend_for_launch(path: &Path) -> Result<&'static str> {
    let directory = path.parent().ok_or("The executable has no directory")?;
    let data = directory.join(format!(
        "{}_Data",
        path.file_stem().unwrap_or_default().to_string_lossy()
    ));
    if directory.join("GameAssembly.dll").is_file() {
        if data.is_dir()
            && (directory.join("UnityPlayer.dll").is_file() || data.join("il2cpp_data").is_dir())
        {
            return Err("This Unity player uses IL2CPP. Use native or IL2CPP recovery to inspect its compiled game code.".into());
        }
        return Ok("Clr");
    }
    if !data.is_dir() {
        return Ok("Clr");
    }
    let player = crate::pe::Image::read(path, 256 * 1024 * 1024)?;
    for candidate in [
        directory.join("MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"),
        data.join("MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"),
        data.join("Mono/EmbedRuntime/mono.dll"),
        data.join("Mono/mono.dll"),
        directory.join("Mono/EmbedRuntime/mono.dll"),
    ] {
        if let Ok(image) = crate::pe::Image::read(&candidate, 256 * 1024 * 1024)
            && image.x64 == player.x64
            && image.directory(14).1 == 0
        {
            return Ok("Mono");
        }
    }
    Ok("Clr")
}
fn working_directory(profile: &Value, executable: &Path) -> String {
    profile["workingDirectory"]
        .as_str()
        .filter(|p| !p.trim().is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| {
            executable
                .parent()
                .unwrap_or(Path::new("."))
                .to_string_lossy()
                .into_owned()
        })
}
fn point_at(method: &Value, offset: u64) -> Option<&Value> {
    arr(method, "points")
        .iter()
        .filter(|p| p["hidden"] != true && number(p, "offset", 0) <= offset)
        .max_by_key(|p| number(p, "offset", 0))
}
pub fn parse_expression(expression: &str) -> Result<Vec<String>> {
    if expression.len() > 4096 {
        return Err("The watch expression exceeds its limit.".into());
    }
    let regex = regex::Regex::new(r"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*|\[\d+\])*$")
        .map_err(|e| e.to_string())?;
    if !regex.is_match(expression) {
        return Err("Watches support local/argument names, instance fields, and numeric array indices. Method calls and arbitrary expressions are not executed.".into());
    }
    Ok(regex::Regex::new(r"[A-Za-z_]\w*|\[\d+\]")
        .map_err(|e| e.to_string())?
        .find_iter(expression)
        .map(|m| m.as_str().to_string())
        .collect())
}
fn scalar(data: &Value) -> Result<String> {
    let bytes = base64::engine::general_purpose::STANDARD
        .decode(s(data, "bytesBase64"))
        .map_err(|e| e.to_string())?;
    let read = |size: usize| {
        bytes
            .get(..size)
            .ok_or("The CLR primitive payload is truncated.")
    };
    Ok(
        match s(data, "elementType").trim_start_matches("ELEMENT_TYPE_") {
            "Boolean" => if read(1)?[0] == 0 { "False" } else { "True" }.into(),
            "Char" => char::from_u32(u16::from_le_bytes(read(2)?.try_into().unwrap()) as u32)
                .unwrap_or(char::REPLACEMENT_CHARACTER)
                .to_string(),
            "I1" => (read(1)?[0] as i8).to_string(),
            "U1" => read(1)?[0].to_string(),
            "I2" => i16::from_le_bytes(read(2)?.try_into().unwrap()).to_string(),
            "U2" => u16::from_le_bytes(read(2)?.try_into().unwrap()).to_string(),
            "I4" => i32::from_le_bytes(read(4)?.try_into().unwrap()).to_string(),
            "U4" => u32::from_le_bytes(read(4)?.try_into().unwrap()).to_string(),
            "I8" => i64::from_le_bytes(read(8)?.try_into().unwrap()).to_string(),
            "U8" => u64::from_le_bytes(read(8)?.try_into().unwrap()).to_string(),
            "R4" => f32::from_le_bytes(read(4)?.try_into().unwrap()).to_string(),
            "R8" => f64::from_le_bytes(read(8)?.try_into().unwrap()).to_string(),
            _ => format!(
                "0x{}",
                bytes
                    .iter()
                    .rev()
                    .map(|b| format!("{b:02X}"))
                    .collect::<String>()
            ),
        },
    )
}
pub fn parse_endpoint(text: &str) -> Result<String> {
    let text = text.trim();
    let text = if text.to_ascii_lowercase().starts_with("localhost:") {
        format!("127.0.0.1{}", &text[9..])
    } else {
        text.into()
    };
    let endpoint = text
        .parse::<std::net::SocketAddrV4>()
        .map_err(|_| "Enter a local IPv4 Mono endpoint and port, such as 127.0.0.1:10000.")?;
    if text.len() > 256 || !endpoint.ip().is_loopback() || endpoint.port() == 0 {
        return Err("Enter a local IPv4 Mono endpoint and port, such as 127.0.0.1:10000.".into());
    }
    Ok(endpoint.to_string())
}
#[cfg(windows)]
pub fn listener_belongs_to(endpoint: &str, pid: u32) -> Result<bool> {
    use windows_sys::Win32::NetworkManagement::IpHelper::{
        GetExtendedTcpTable, TCP_TABLE_OWNER_PID_LISTENER,
    };
    let endpoint = endpoint
        .parse::<std::net::SocketAddrV4>()
        .map_err(|e| e.to_string())?;
    let mut size = 0;
    let mut buffer = Vec::<u8>::new();
    loop {
        let result = unsafe {
            GetExtendedTcpTable(
                if buffer.is_empty() {
                    std::ptr::null_mut()
                } else {
                    buffer.as_mut_ptr().cast()
                },
                &mut size,
                0,
                2,
                TCP_TABLE_OWNER_PID_LISTENER,
                0,
            )
        };
        if result == 122 {
            if size > 16 * 1024 * 1024 {
                return Err("The TCP listener inventory exceeded its bound.".into());
            }
            buffer.resize(size as usize, 0);
            continue;
        }
        if result != 0 {
            return Err(format!(
                "Could not inspect the Mono listener: Windows error {result}"
            ));
        }
        break;
    }
    if buffer.len() < 4 {
        return Ok(false);
    }
    let count = u32::from_le_bytes(buffer[..4].try_into().unwrap()) as usize;
    if count > (buffer.len() - 4) / 24 {
        return Err("The TCP listener inventory is truncated.".into());
    }
    for row in buffer[4..].chunks_exact(24).take(count) {
        let local = &row[4..8];
        let port = u16::from_be_bytes([row[8], row[9]]);
        let owner = u32::from_le_bytes(row[20..24].try_into().unwrap());
        if owner == pid
            && port == endpoint.port()
            && (local == endpoint.ip().octets() || local == [0, 0, 0, 0])
        {
            return Ok(true);
        }
    }
    Ok(false)
}
#[cfg(not(windows))]
pub fn listener_belongs_to(_: &str, _: u32) -> Result<bool> {
    Err("Mono listener ownership is available in the Windows desktop build.".into())
}
fn unavailable(name: &str, error: &str) -> Value {
    json!({"name":name,"type":"","value":error,"reference":0,"childCount":0,"available":false})
}
fn ok(message: &str) -> Value {
    json!({"success":true,"message":message})
}
fn s<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or("")
}
fn arr<'a>(value: &'a Value, key: &str) -> &'a [Value] {
    value[key].as_array().map(Vec::as_slice).unwrap_or_default()
}
fn number(value: &Value, key: &str, default: u64) -> u64 {
    value[key].as_u64().unwrap_or(default)
}
