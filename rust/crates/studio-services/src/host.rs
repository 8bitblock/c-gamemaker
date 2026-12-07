//! Native Maker and Trainer application state. Services never delegate to a legacy host.
use crate::{
    Result, array, assets, drafts, files, history::History, io, package, portable, publication,
    settings, storage, string,
};
use serde_json::{Value, json};
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
};

pub trait Platform: Send + Sync {
    fn invoke(&self, method: &str, parameters: Value) -> Result<Value>;
    fn event(&self, name: &str, data: Value);
}
#[derive(Default)]
struct Library {
    document: Option<Value>,
    revision: Value,
    backup: Option<(String, Value)>,
}
#[derive(Default, Clone)]
struct Attachment {
    project: Option<String>,
    fingerprint: Option<String>,
    publication: Option<Value>,
}
pub struct Host {
    pub root: PathBuf,
    pub runtime: PathBuf,
    pub platform: Arc<dyn Platform>,
    library: Mutex<Library>,
    attachment: Mutex<Attachment>,
    history: Mutex<History>,
    helper_operations: crate::helpers::Operations,
    session_commands: Mutex<()>,
    portable: bool,
    build_cancel: Mutex<Option<Arc<std::sync::atomic::AtomicBool>>>,
}
impl Host {
    pub fn new(root: PathBuf, runtime: PathBuf, platform: Arc<dyn Platform>) -> Result<Self> {
        Ok(Self {
            root: io::absolute(&root)?,
            runtime: io::absolute(&runtime)?,
            platform,
            library: Mutex::new(Library::default()),
            attachment: Mutex::new(Attachment::default()),
            history: Mutex::new(History::default()),
            helper_operations: Default::default(),
            session_commands: Mutex::new(()),
            portable: std::env::var("TRAINER_STUDIO_PORTABLE").is_ok_and(|v| v == "1"),
            build_cancel: Default::default(),
        })
    }
    pub fn library(&self, reload: bool) -> Result<Value> {
        let mut state = self
            .library
            .lock()
            .map_err(|_| "Library state lock failed")?;
        if reload || state.document.is_none() {
            let loaded = storage::load(&json!({"root":self.root}))?;
            state.document = Some(loaded["document"].clone());
            state.revision = loaded["revision"].clone();
        }
        Ok(state.document.as_ref().unwrap().clone())
    }
    pub fn project(&self, id: &str) -> Result<Value> {
        array(&self.library(false)?, "profiles")?
            .iter()
            .find(|p| p["id"].as_str() == Some(id) && p["archived"].as_bool() != Some(true))
            .cloned()
            .ok_or("That project is not in the library. Reload the library.".into())
    }
    pub fn edit(&self, id: &str, edit: impl FnOnce(&mut Value) -> Result<()>) -> Result<Value> {
        self.library(false)?;
        let mut state = self
            .library
            .lock()
            .map_err(|_| "Library state lock failed")?;
        let mut document = state.document.clone().unwrap();
        let profile = document["profiles"]
            .as_array_mut()
            .unwrap()
            .iter_mut()
            .find(|p| p["id"].as_str() == Some(id))
            .ok_or("That project is not in the library. Reload the library.")?;
        edit(profile)?;
        let changed = profile.clone();
        let saved = storage::save(
            &json!({"root":self.root,"document":document,"revision":state.revision}),
        )?;
        state.document = Some(saved["document"].clone());
        state.revision = saved["revision"].clone();
        Ok(changed)
    }
    fn add(&self, profile: Value) -> Result<Value> {
        self.library(false)?;
        let mut state = self
            .library
            .lock()
            .map_err(|_| "Library state lock failed")?;
        let mut document = state.document.clone().unwrap();
        document["profiles"]
            .as_array_mut()
            .unwrap()
            .push(profile.clone());
        let saved = storage::save(
            &json!({"root":self.root,"document":document,"revision":state.revision}),
        )?;
        state.document = Some(saved["document"].clone());
        state.revision = saved["revision"].clone();
        Ok(profile)
    }
    pub fn dispatch(&self, method: &str, p: &Value) -> Result<Value> {
        if self.portable && !method.starts_with("launcher.") && method != "backend.info" {
            return Err("This portable build contains the published trainer.".into());
        }
        let gated = matches!(
            method,
            "maker.attach"
                | "maker.detach"
                | "maker.run"
                | "maker.saveControl"
                | "maker.deleteControl"
                | "maker.project.save"
                | "maker.project.archive"
                | "maker.project.restoreBackup"
                | "maker.adapter.inspect"
        ) || method.starts_with("maker.control.") && !method.contains("draft")
            || method.starts_with("launcher.")
                && !matches!(method, "launcher.gameWindow" | "launcher.stopScript");
        let _session_command = if gated {
            Some(
                self.session_commands
                    .lock()
                    .map_err(|_| "Session command lock failed")?,
            )
        } else {
            None
        };
        match method {
            "backend.info" => Ok(
                json!({"backend":"rust-native","schemaVersion":1,"service":"trainer-studio-service"}),
            ),
            "maker.library" => self.library(false),
            "maker.reload" => self.library(true),
            "maker.helper" | "maker.helper.rust" => self.prepare_helper(p),
            "maker.helper.cancel" => self.helper_operations.cancel(p),
            "maker.helper.current" => {
                let id = string(p, "projectId")?;
                self.project(id)?;
                crate::helpers::current(&self.root, id)
            }
            "maker.helper.members" => {
                let id = string(p, "projectId")?;
                let profile = self.project(id)?;
                let manifest = if p["artifactId"].as_str().is_some_and(|v| !v.is_empty()) {
                    json!({"projectId":id,"artifactId":p["artifactId"]})
                } else {
                    crate::helpers::current(&self.root, id)?
                };
                crate::helpers::members(&profile, &manifest, p)
            }
            "maker.helper.runtime.inspect"
            | "maker.helper.runtime.install"
            | "maker.helper.runtime.remove" => {
                let id = string(p, "projectId")?;
                let profile = self.project(id)?;
                let helper = crate::helpers::current(&self.root, id)?;
                if !method.ends_with("remove")
                    && helper["bindingId"].as_str().is_none_or(|s| s.is_empty())
                {
                    return Err(helper["accessInstructions"].as_str().filter(|s|!s.is_empty()).unwrap_or("This helper uses direct managed field access and does not need a game component.").into());
                }
                self.platform.invoke(
                    method.trim_start_matches("maker."),
                    json!({"profile":profile,"bindingId":helper["bindingId"]}),
                )
            }
            "maker.createProject" => {
                let name = string(p, "displayName")?.trim();
                if name.is_empty() || name.chars().count() > 128 {
                    return Err("Enter a project name of up to 128 characters.".into());
                }
                let path = io::absolute(Path::new(string(p, "executablePath")?))?;
                if !path.is_file() {
                    return Err("Choose an existing game executable.".into());
                }
                self.add(json!({"archived":false,"id":uuid::Uuid::new_v4().to_string(),"displayName":name,"executablePath":path,"launchExecutablePath":path,"launchArguments":"","workingDirectory":path.parent(),"iconPath":"","expectedSha256":io::file_hash(&path,u64::MAX)?,"sourceRoot":"","backend":"Auto","monoEndpoint":"127.0.0.1:10000","controls":[],"helpers":[],"adapters":[],"files":[],"automaticHelperId":null,"pointerCandidates":[]}))
            }
            "maker.project.save" => {
                let id = string(p, "projectId")?;
                let old = self.project(id)?;
                let executable = io::absolute(Path::new(string(p, "executablePath")?))?;
                if !executable.is_file() {
                    return Err("Choose an existing target executable.".into());
                }
                let changed = !same_path(
                    string(&old, "executablePath")?,
                    &executable.to_string_lossy(),
                );
                if changed {
                    self.detach_if(id)?;
                }
                let backend = string(p, "backend")?;
                if !["Auto", "Clr", "Mono"].contains(&backend) {
                    return Err("Choose a supported debugger backend.".into());
                }
                let endpoint = normalize_endpoint(string(p, "monoEndpoint")?)?;
                self.edit(id, |profile| {
                    for key in [
                        "displayName",
                        "launchExecutablePath",
                        "launchArguments",
                        "workingDirectory",
                        "sourceRoot",
                        "backend",
                    ] {
                        profile[key] = p[key].clone();
                    }
                    profile["displayName"] = json!(string(p, "displayName")?.trim());
                    profile["executablePath"] = json!(executable);
                    profile["monoEndpoint"] = json!(endpoint);
                    if changed {
                        profile["expectedSha256"] = Value::Null;
                    }
                    if profile["iconPath"] != p["iconPath"] {
                        profile["iconPath"] =
                            if p["iconPath"].as_str().is_none_or(|v| v.trim().is_empty()) {
                                json!("")
                            } else {
                                let (ext, bytes) = assets::icon(Path::new(string(p, "iconPath")?))?;
                                let destination = self.root.join("icons").join(format!(
                                    "{id}-{}.{}",
                                    uuid::Uuid::new_v4().simple(),
                                    ext
                                ));
                                io::atomic_write(&destination, &bytes, None)?;
                                json!(destination)
                            };
                    }
                    Ok(())
                })
            }
            "maker.project.archive" | "maker.project.restore" => {
                let id = string(p, "projectId")?;
                let archived = method.ends_with("archive");
                if archived {
                    self.detach_if(id)?;
                }
                self.edit(id, |profile| {
                    profile["archived"] = json!(archived);
                    Ok(())
                })
            }
            "maker.project.duplicate" => self.add(package::duplicate(
                &json!({"root":self.root,"profile":self.project(string(p,"projectId")?)?}),
            )?),
            "maker.project.export" => package::export(
                &json!({"profile":self.project(string(p,"projectId")?)?,"path":p["path"]}),
            ),
            "maker.project.import" => self.add(package::import(
                &json!({"root":self.root,"path":p["path"],"executablePath":p["executablePath"]}),
            )?),
            "maker.acceptBuild" => {
                let id = string(p, "projectId")?;
                let profile = self.project(id)?;
                let fingerprint =
                    io::file_hash(Path::new(string(&profile, "executablePath")?), u64::MAX)?;
                self.edit(id, |profile| {
                    profile["expectedSha256"] = json!(fingerprint);
                    Ok(())
                })
            }
            "maker.saveControl" => {
                let id = string(p, "projectId")?;
                let control = self.platform.invoke(
                    "authoring.normalizeControl",
                    json!({"control":p["control"]}),
                )?;
                let cid = string(&control, "id")?.to_owned();
                self.stop_control(id, &cid)?;
                self.edit(id, |profile| {
                    let controls = profile["controls"]
                        .as_array_mut()
                        .ok_or("Project controls are missing")?;
                    if let Some(old) = controls.iter_mut().find(|c| c["id"].as_str() == Some(&cid))
                    {
                        *old = control;
                    } else {
                        controls.push(control);
                    }
                    Ok(())
                })
            }
            "maker.deleteControl" => {
                let id = string(p, "projectId")?;
                let cid = string(p, "controlId")?;
                self.stop_control(id, cid)?;
                self.edit(id, |profile| {
                    profile["controls"]
                        .as_array_mut()
                        .ok_or("Project controls are missing")?
                        .retain(|c| c["id"].as_str() != Some(cid));
                    Ok(())
                })
            }
            "maker.control.move" => self.edit(string(p, "projectId")?, |profile| {
                let controls = profile["controls"]
                    .as_array_mut()
                    .ok_or("Missing controls")?;
                let index = controls
                    .iter()
                    .position(|c| c["id"] == p["controlId"])
                    .ok_or("The control no longer exists")?;
                let direction = p["direction"]
                    .as_i64()
                    .ok_or("Missing move direction")?
                    .signum();
                let destination =
                    (index as i64 + direction).clamp(0, controls.len() as i64 - 1) as usize;
                let control = controls.remove(index);
                controls.insert(destination, control);
                Ok(())
            }),
            "maker.files.list" => Ok(self.project(string(p, "projectId")?)?["files"].clone()),
            "maker.files.import" => {
                let id = string(p, "projectId")?;
                self.project(id)?;
                let imported = files::import(
                    &json!({"source":p["path"],"root":self.root,"profileId":id,"relativePath":p["relativePath"],"builderOnly":p["builderOnly"]}),
                )?;
                self.edit(id, |profile| {
                    merge_files(profile, &[imported])?;
                    Ok(())
                })
            }
            "maker.files.include" => self.edit(string(p, "projectId")?, |profile| {
                let file = profile["files"]
                    .as_array_mut()
                    .ok_or("Project files missing")?
                    .iter_mut()
                    .find(|f| f["id"] == p["fileId"])
                    .ok_or("This file is no longer in the project")?;
                if file["builderOnly"] == true && p["included"] == true {
                    return Err("Builder-only files cannot be included in the executable.".into());
                }
                file["includeInNextBuild"] = p["included"].clone();
                Ok(())
            }),
            "maker.project.captureBackup" => {
                let snapshot = storage::backup(&json!({"root":self.root}))?;
                let id = uuid::Uuid::new_v4().to_string();
                self.library
                    .lock()
                    .map_err(|_| "Library state lock failed")?
                    .backup = Some((id.clone(), snapshot));
                Ok(json!({"snapshotId":id}))
            }
            "maker.project.restoreBackup" => {
                self.detach()?;
                let mut state = self
                    .library
                    .lock()
                    .map_err(|_| "Library state lock failed")?;
                let snapshot = if let Some(id) = p["snapshotId"].as_str() {
                    let (captured, snapshot) =
                        state.backup.as_ref().ok_or("The backup snapshot expired")?;
                    if captured != id {
                        return Err("The backup snapshot expired.".into());
                    }
                    snapshot.clone()
                } else {
                    Value::Null
                };
                let restored = storage::restore(&json!({"root":self.root,"snapshot":snapshot}))?;
                state.document = Some(restored["document"].clone());
                state.revision = restored["revision"].clone();
                state.backup = None;
                Ok(restored["document"].clone())
            }
            "maker.project.unpublish" => {
                publication::unpublish(&json!({"root":self.root,"id":p["projectId"]}))
            }
            "maker.control.draftSave" | "maker.draft.snapshot" => {
                self.project(string(p, "profileId")?)?;
                let operation = if method.ends_with("snapshot") {
                    "drafts.snapshot"
                } else {
                    "drafts.save"
                };
                let result = drafts::dispatch(operation, &json!({"root":self.root,"draft":p}))?;
                if method.ends_with("snapshot") {
                    Ok(json!({"snapshotId":result}))
                } else {
                    Ok(json!({"success":true,"message":""}))
                }
            }
            "maker.control.draftLoad"
            | "maker.control.draftDelete"
            | "maker.draft.list"
            | "maker.draft.load" => {
                let id = string(p, "projectId")?;
                self.project(id)?;
                drafts::dispatch(
                    match method {
                        "maker.control.draftLoad" => "drafts.load",
                        "maker.control.draftDelete" => "drafts.delete",
                        "maker.draft.list" => "drafts.list",
                        _ => "drafts.loadSnapshot",
                    },
                    &json!({"root":self.root,"profileId":id,"snapshotId":p["snapshotId"]}),
                )
            }
            "maker.build.settings" => {
                settings::dispatch("portable.settings.load", &json!({"root":self.root}))
            }
            "maker.build.saveSettings" => settings::dispatch(
                "portable.settings.save",
                &json!({"root":self.root,"settings":p}),
            ),
            "maker.build.cancel" => {
                let flag = self
                    .build_cancel
                    .lock()
                    .map_err(|_| "Build cancellation lock failed")?;
                if let Some(flag) = flag.as_ref() {
                    flag.store(true, std::sync::atomic::Ordering::Release);
                    Ok(json!({"success":true,"message":"Build cancellation requested."}))
                } else {
                    Ok(json!({"success":false,"message":"No portable build is running."}))
                }
            }
            "maker.build.validate" | "maker.build.create" => {
                let cancellation = Arc::new(std::sync::atomic::AtomicBool::new(false));
                {
                    let mut running = self
                        .build_cancel
                        .lock()
                        .map_err(|_| "Build cancellation lock failed")?;
                    if running.is_some() {
                        return Err("A portable build is already running.".into());
                    }
                    *running = Some(cancellation.clone());
                }
                struct Complete<'a>(&'a Mutex<Option<Arc<std::sync::atomic::AtomicBool>>>);
                impl Drop for Complete<'_> {
                    fn drop(&mut self) {
                        if let Ok(mut state) = self.0.lock() {
                            *state = None;
                        }
                    }
                }
                let _complete = Complete(&self.build_cancel);
                let settings = settings::dispatch(
                    "portable.settings.save",
                    &json!({"root":self.root,"settings":p}),
                )?;
                let args = json!({"root":self.root,"resources":self.runtime.join("builder-resources/portable"),"request":settings,"profiles":self.library(false)?["profiles"]});
                let mut compiler = CancelCompiler {
                    compiler: Compiler(self.platform.as_ref()),
                    cancellation,
                };
                if method.ends_with("validate") {
                    portable::validate(&args, &mut compiler)
                } else {
                    portable::build(&args, &mut compiler)
                }
            }
            "maker.publish" => self.publish(string(p, "projectId")?),
            "maker.project.readiness" => self.readiness(string(p, "projectId")?),
            "maker.authoring.helper.build" => self.build_recipe_helper(p),
            "maker.adapter.inspect" if p["sample"] != true => self.inspect_adapter(p),
            "maker.processes" => self.platform.invoke("process.list", json!({})),
            "maker.launch" => self.platform.invoke(
                "process.launch",
                json!({"profile":self.project(string(p,"projectId")?)?}),
            ),
            "maker.attach" => self.attach(string(p, "projectId")?, p, None),
            "maker.detach" => {
                self.detach()?;
                self.status(false)
            }
            "maker.status" => self.status(false),
            "maker.compile" => {
                if let Err(message)=self.platform.invoke("maker.inputs.preview",json!({"parameters":{"code":p["code"],"parameters":[],"scriptDefinesInputs":false}})) {return Ok(json!({"success":false,"diagnostics":[{"severity":"Error","message":message,"line":1,"column":1}]}));}
                let assets = if let Some(id) = p["projectId"].as_str() {
                    json!({"files":self.project(id)?["files"],"strict":false})
                } else {
                    Value::Null
                };
                self.platform
                    .invoke("script.compile", json!({"code":p["code"],"assets":assets}))
            }
            "maker.run" => {
                let id = string(p, "projectId")?;
                self.require_attached(id)?;
                let profile = self.project(id)?;
                self.start_script(&profile,&json!({"id":uuid::Uuid::new_v4().to_string(),"name":"Maker script","script":p["code"],"parameters":p["parameters"],"timeoutSeconds":p["timeoutSeconds"].as_i64().unwrap_or(30).clamp(1,3600)}),p["inputs"].clone(),None,false)
            }
            "maker.stop" | "launcher.stopScript" => self.platform.invoke("script.stop", json!({})),
            "launcher.library" => self.launcher_library(),
            "launcher.open" => self.open(string(p, "id")?),
            "launcher.attach" => {
                let id = string(p, "id")?;
                let snapshot = publication::load(&json!({"root":self.root,"id":id}))?;
                self.attach(id, p, Some(snapshot))
            }
            "launcher.launch" => {
                let snapshot = publication::load(&json!({"root":self.root,"id":p["id"]}))?;
                self.platform
                    .invoke("process.launch", json!({"profile":snapshot["profile"]}))
            }
            "launcher.detach" => {
                self.detach()?;
                Ok(
                    json!({"success":true,"message":"Detached. Running scripts and repeating controls stopped."}),
                )
            }
            "launcher.status" => {
                self.validate_publication()?;
                self.status(true)
            }
            "launcher.activate"
            | "launcher.disable"
            | "maker.control.activate"
            | "maker.control.hotkey"
            | "maker.control.disable" => self.activate(method, p),
            "maker.control.validate" => self.validate_controls(string(p, "projectId")?),
            "maker.complete" | "maker.complete.description" | "maker.inputs.preview" => {
                let profile = p["projectId"]
                    .as_str()
                    .map(|id| self.project(id))
                    .transpose()?;
                self.platform
                    .invoke(method, json!({"parameters":p,"profile":profile}))
            }
            method
                if method.starts_with("maker.discovery.")
                    || method.starts_with("maker.recovery.")
                    || method.starts_with("maker.authoring.")
                    || method.starts_with("maker.adapter.")
                    || method.starts_with("maker.debug.") =>
            {
                let profile = p["projectId"]
                    .as_str()
                    .map(|id| self.project(id))
                    .transpose()?;
                let mut result=self.platform.invoke(method,json!({"parameters":p,"profile":profile,"root":self.root,"runtime":self.runtime}))?;
                if let Some(updated) = result
                    .as_object_mut()
                    .and_then(|o| o.remove("_updatedProfile"))
                {
                    let baseline = profile
                        .as_ref()
                        .ok_or("Missing profile for authoring transaction")?;
                    self.replace_profile(baseline, updated)?;
                }
                Ok(result)
            }
            method if method.starts_with("maker.memory.") => {
                self.require_attached(string(p, "projectId")?)?;
                let profile = self.project(string(p, "projectId")?)?;
                let mut result = self
                    .platform
                    .invoke(method, json!({"parameters":p,"profile":profile}))?;
                if let Some(updated) = result
                    .as_object_mut()
                    .and_then(|o| o.remove("_updatedProfile"))
                {
                    self.replace_profile(&profile, updated)?;
                }
                Ok(result)
            }
            "maker.gameWindow" | "launcher.gameWindow" => {
                let attachment = self
                    .attachment
                    .lock()
                    .map_err(|_| "Attachment lock failed")?
                    .clone();
                self.platform.invoke(
                    "session.gameWindow",
                    json!({"trainerId":attachment.project}),
                )
            }
            method => Err(format!("Unknown native application method: {method}")),
        }
    }
    pub fn on_event(&self, name: &str, data: Value) {
        if matches!(name, "session.exited" | "worker.disconnected") {
            let previous = self.attachment.lock().ok().and_then(|mut active| {
                let id = active.project.take();
                *active = Attachment::default();
                id
            });
            if let Ok(mut history) = self.history.lock() {
                history.reset(None);
                let snapshot = history.snapshot();
                self.platform.event("launcher.detached",json!({"trainerId":previous,"scriptRevision":snapshot["revision"],"scriptGeneration":snapshot["generation"]}));
            }
        }
        if matches!(name, "script.state" | "script.log" | "script.observation") {
            let mut accepted = false;
            if let Ok(mut history) = self.history.lock()
                && let Some((event, value)) = history.event(name, &data)
            {
                accepted = true;
                self.platform.event(&event, value);
                for state in history.states() {
                    self.platform.event("control.state", state);
                }
            }
            if !accepted {
                return;
            }
        }
        self.platform.event(name, data);
    }
    fn prepare_helper(&self, p: &Value) -> Result<Value> {
        let operation = self.helper_operations.begin(p)?;
        let result = (|| {
            let profile = self.project(&operation.project)?;
            let mut prepared = crate::helpers::prepare(
                &profile,
                &self.root,
                &self.runtime,
                self.platform.as_ref(),
                &operation,
                &p["protectedControlId"],
            )?;
            let mut state = self
                .library
                .lock()
                .map_err(|_| "Library state lock failed")?;
            let mut document = state.document.clone().ok_or("Library was unloaded")?;
            let current = document["profiles"]
                .as_array_mut()
                .ok_or("Missing profiles")?
                .iter_mut()
                .find(|v| v["id"] == operation.project)
                .ok_or("The project was removed during generation")?;
            if *current != profile {
                return Err(storage::CONFLICT.into());
            }
            self.helper_operations.commit(&operation)?;
            self.platform.event("maker.helper.progress",json!({"projectId":operation.project,"operationId":operation.id,"stage":"saving","message":"Saving the helper and starter…"}));
            *current = prepared["profile"].clone();
            let saved = storage::save(
                &json!({"root":self.root,"document":document,"revision":state.revision,"finalization":{"relativePath":format!("helpers/{}/current.json",operation.project),"manifest":prepared["helper"]}}),
            )?;
            state.document = Some(saved["document"].clone());
            state.revision = saved["revision"].clone();
            prepared["projectId"] = json!(operation.project);
            prepared["operationId"] = json!(operation.id);
            prepared["cancelled"] = json!(false);
            Ok(prepared)
        })();
        self.helper_operations.finish(&operation);
        if operation
            .cancelled
            .load(std::sync::atomic::Ordering::Acquire)
            && !operation
                .committing
                .load(std::sync::atomic::Ordering::Acquire)
        {
            Ok(json!({"projectId":operation.project,"operationId":operation.id,"cancelled":true}))
        } else {
            result
        }
    }
    pub fn shutdown(&self) {
        self.helper_operations.cancel_all();
        if let Ok(build) = self.build_cancel.lock()
            && let Some(flag) = build.as_ref()
        {
            flag.store(true, std::sync::atomic::Ordering::Release);
        }
        let _ = self.detach();
    }
    pub fn replace_profile(&self, baseline: &Value, updated: Value) -> Result<Value> {
        let id = string(baseline, "id")?;
        if updated["id"] != id {
            return Err("A service changed the project identity.".into());
        }
        self.edit(id, |current| {
            if current != baseline {
                return Err(storage::CONFLICT.into());
            }
            *current = updated;
            Ok(())
        })
    }
    pub fn inspection_helper(&self, method: &str, p: &Value) -> Result<Value> {
        let id = string(p, "projectId")?;
        let profile = self.project(id)?;
        let library = method.ends_with("library");
        let definition = if library {
            Value::Null
        } else if !p["definition"].is_null() {
            p["definition"].clone()
        } else {
            studio_planner::plan(&json!({"schemaVersion":1,"operation":"managedDefinition","candidates":p["candidates"],"className":p["className"]}))?["definition"].clone()
        };
        let mut response = studio_planner::plan(&if library {
            json!({"schemaVersion":1,"operation":"managedLibrary","catalog":p["catalog"],"gameName":profile["displayName"]})
        } else {
            json!({"schemaVersion":1,"operation":"recipe","definition":definition})
        })?;
        if !library {
            if array(&definition, "fields")?.is_empty() {
                return Err("Add at least one helper value.".into());
            }
            response["example"] = json!(format!(
                "Cancellation.ThrowIfCancellationRequested();\nvar trainer = new {}(Api);\ntrainer.InspectAll();\n",
                string(&definition, "className")?
            ));
            response["readme"] = json!(
                "Typed memory recipes. Each call resolves its recipe against the current attachment and validates writes."
            );
        }
        let build = crate::helpers::emit(
            &response,
            &self.root.join("helpers").join(id).join("selected"),
            self.platform.as_ref(),
        )?;
        let registered = crate::helper_assets::register(
            &json!({"root":self.root,"profile":profile,"directory":build["directory"],"dllPath":build["dllPath"]}),
        )?;
        let mut updated = registered["profile"].clone();
        if !library {
            let helpers = updated["helpers"]
                .as_array_mut()
                .ok_or("Missing helper list")?;
            if let Some(old) = helpers.iter_mut().find(|h| h["id"] == definition["id"]) {
                *old = definition.clone();
            } else {
                helpers.push(definition.clone());
            }
        }
        self.replace_profile(&profile, updated)?;
        if library {
            Ok(
                json!({"directory":build["directory"],"dllPath":registered["dllPath"],"pdbPath":build["pdbPath"],"sourcePath":build["sourcePath"],"examplePath":Path::new(string(&build,"directory")?).join("Example.csx"),"values":response["values"],"classes":response["classes"],"definitions":response["definitions"]}),
            )
        } else {
            let control = self
                .platform
                .invoke("authoring.recipeControl", json!({"definition":definition}))?;
            Ok(
                json!({"directory":build["directory"],"dllPath":registered["dllPath"],"pdbPath":build["pdbPath"],"definition":definition,"control":control,"example":build["example"]}),
            )
        }
    }
    pub fn inspection_attachment(&self, id: &str) -> Result<Value> {
        self.require_attached(id)?;
        self.platform.invoke("session.status", json!({}))
    }
    pub fn inspection_prepare_debug(&self, id: &str) -> Result<Value> {
        self.project(id)?;
        self.detach()?;
        Ok(json!({"success":true}))
    }
    fn build_recipe_helper(&self, p: &Value) -> Result<Value> {
        let id = string(p, "projectId")?;
        let profile = self.project(id)?;
        let definition = &p["helper"];
        let mut response = studio_planner::plan(
            &json!({"schemaVersion":1,"operation":"recipe","definition":definition}),
        )?;
        response["example"] = self
            .platform
            .invoke("authoring.recipeExample", json!({"definition":definition}))?;
        response["readme"] =
            json!("Typed recipes resolve and validate their current targets on every operation.");
        let build = crate::helpers::emit(
            &response,
            &self
                .root
                .join("helpers")
                .join(id)
                .join(string(definition, "id")?),
            self.platform.as_ref(),
        )?;
        let registered = crate::helper_assets::register(
            &json!({"root":self.root,"profile":profile,"directory":build["directory"],"dllPath":build["dllPath"]}),
        )?;
        let mut updated = registered["profile"].clone();
        let helpers = updated["helpers"].as_array_mut().ok_or("Missing helpers")?;
        if let Some(old) = helpers.iter_mut().find(|h| h["id"] == definition["id"]) {
            *old = definition.clone();
        } else {
            helpers.push(definition.clone());
        }
        let mut starter = self
            .platform
            .invoke("authoring.recipeControl", json!({"definition":definition}))?;
        starter["script"] = build["example"].clone();
        starter = self.platform.invoke(
            "authoring.refreshCompatibility",
            json!({"control":starter,"fields":definition["fields"]}),
        )?;
        let saved = self.replace_profile(&profile, updated)?;
        Ok(
            json!({"profile":saved,"build":build,"reference":registered["reference"],"starter":starter}),
        )
    }
    fn readiness(&self, id: &str) -> Result<Value> {
        let profile = self.project(id)?;
        let published = publication::load(&json!({"root":self.root,"id":id})).ok();
        let fingerprint =
            io::file_hash(Path::new(string(&profile, "executablePath")?), u64::MAX).ok();
        let matching = fingerprint
            .as_deref()
            .zip(profile["expectedSha256"].as_str())
            .is_some_and(|(a, b)| a.eq_ignore_ascii_case(b));
        let build = if fingerprint.is_none() {
            "Target executable unavailable"
        } else if matching {
            "Accepted build matches the current executable"
        } else {
            "Current build is not accepted. Validate recipes, then accept this build."
        };
        let old = published
            .as_ref()
            .and_then(|p| p["profile"]["controls"].as_array())
            .cloned()
            .unwrap_or_default();
        let signature = |control: &Value| {
            let mut c = control.clone();
            c["recipe"]["sessionId"] = Value::Null;
            c
        };
        let mut rows = Vec::new();
        for control in array(&profile, "controls")? {
            let previous = old.iter().find(|c| c["id"] == control["id"]);
            let change = if previous.is_none() {
                "Added"
            } else if previous.is_some_and(|v| signature(v) == signature(control)) {
                "Unchanged"
            } else {
                "Changed"
            };
            let mut alone = profile.clone();
            alone["controls"] = json!([control]);
            alone["expectedSha256"] = json!("0".repeat(64));
            let ready = crate::validation::profile(&alone, true)
                .err()
                .unwrap_or_else(|| {
                    if self
                        .platform
                        .invoke("authoring.canRevalidate", json!({"control":control}))
                        .ok()
                        == Some(json!(true))
                    {
                        "Publishable · field checks after updates".into()
                    } else {
                        "Publishable · accepted build required".into()
                    }
                });
            rows.push(json!({"controlId":control["id"],"name":control["name"],"change":change,"readiness":ready,"validation":"Not checked against a process"}));
        }
        for control in old.iter().filter(|c| {
            !profile["controls"]
                .as_array()
                .unwrap()
                .iter()
                .any(|v| v["id"] == c["id"])
        }) {
            rows.push(json!({"controlId":control["id"],"name":control["name"],"change":"Removed","readiness":"Will be removed on publication","validation":"Not applicable"}));
        }
        let mut blocker = if matching {
            crate::validation::profile(&profile, true).err()
        } else {
            Some(build.to_string())
        };
        if blocker.is_none() {
            let checked = (|| {
                if let Some(icon) = profile["iconPath"].as_str().filter(|s| !s.is_empty()) {
                    assets::icon(Path::new(icon))?;
                }
                for adapter in array(&profile, "adapters")? {
                    assets::verify_adapter(adapter)?;
                }
                let dependencies = self
                    .platform
                    .invoke("script.dependencies", json!({"profile":profile}))?;
                if let Some(error) = dependencies
                    .as_array()
                    .and_then(|v| v.first())
                    .and_then(Value::as_str)
                {
                    return Err(error.to_string());
                }
                Ok(())
            })();
            blocker = checked.err();
        }
        let settings = if let Some(published) = &published {
            if profile_signature(&profile)? == profile_signature(&published["profile"])? {
                "Project settings unchanged"
            } else {
                "Project settings or icon changed"
            }
        } else {
            "No published snapshot yet"
        };
        Ok(
            json!({"buildStatus":build,"changes":format!("{settings} · {} control change(s)",rows.iter().filter(|r|r["change"]!="Unchanged").count()),"canPublish":blocker.is_none(),"controls":rows,"blocker":blocker}),
        )
    }
    fn validate_controls(&self, id: &str) -> Result<Value> {
        self.require_attached(id)?;
        let profile = self.project(id)?;
        let mut reports = Vec::new();
        for control in array(&profile, "controls")? {
            let result = (|| -> Result<()> {
                if self
                    .platform
                    .invoke("authoring.canRevalidate", json!({"control":control}))?
                    == true
                {
                    self.platform
                        .invoke("control.revalidate", json!({"control":control}))?;
                } else if matches!(control["kind"].as_str(), Some("Script" | "ScriptToggle")) {
                    for field in if control["kind"] == "ScriptToggle" {
                        &["script", "disableScript"][..]
                    } else {
                        &["script"][..]
                    } {
                        let compiled=self.platform.invoke("script.compile",json!({"code":control[field],"assets":{"files":profile["files"],"strict":false}}))?;
                        if compiled["success"] != true {
                            return Err(if *field == "disableScript" {
                                "Off script does not compile."
                            } else {
                                "Action script does not compile."
                            }
                            .into());
                        }
                    }
                } else {
                    self.platform
                        .invoke("memory.resolve", json!({"recipe":control["recipe"]}))?;
                }
                Ok(())
            })();
            reports.push(json!({"id":control["id"],"name":control["name"],"success":result.is_ok(),"message":result.err().unwrap_or_else(||"Validated without executing the control.".into())}));
        }
        Ok(json!(reports))
    }
    fn validate_publication(&self) -> Result<()> {
        let active = self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .clone();
        if let Some(snapshot) = active.publication {
            let id = active.project.ok_or("Missing trainer attachment")?;
            let current = publication::load(&json!({"root":self.root,"id":id}));
            if !current
                .as_ref()
                .is_ok_and(|v| v["publishedAt"] == snapshot["publishedAt"])
            {
                self.detach()?;
                self.platform.event("launcher.notice",json!({"message":"The active publication changed or became unavailable. Attach again to use its current controls."}));
            }
        }
        Ok(())
    }
    fn attached_profile(&self, id: &str, launcher: bool) -> Result<Value> {
        self.require_attached(id)?;
        if !launcher {
            return self.project(id);
        }
        let active = self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .clone();
        let snapshot = active
            .publication
            .as_ref()
            .ok_or("Attach a published trainer first")?;
        let current = publication::load(&json!({"root":self.root,"id":id}));
        let checked = (|| {
            let current = current?;
            if current["publishedAt"] != snapshot["publishedAt"] {
                return Err("The trainer was republished. Attach again.".into());
            }
            let hash = io::file_hash(
                Path::new(string(&current["profile"], "executablePath")?),
                u64::MAX,
            )?;
            if active
                .fingerprint
                .as_deref()
                .is_none_or(|h| !h.eq_ignore_ascii_case(&hash))
            {
                return Err("The game files changed during attachment. Attach again.".into());
            }
            let target = self.platform.invoke("session.target", json!({}))?;
            if !same_path(
                string(&target, "executablePath")?,
                string(&current["profile"], "executablePath")?,
            ) {
                return Err("The attached process no longer matches this trainer.".into());
            }
            Ok(current["profile"].clone())
        })();
        if checked.is_err() {
            self.detach()?;
        }
        checked
    }
    fn activate(&self, method: &str, p: &Value) -> Result<Value> {
        let launcher = method.starts_with("launcher.");
        let id = string(p, if launcher { "id" } else { "projectId" })?;
        let cid = string(p, "controlId")?;
        self.require_attached(id)?;
        let saved = if launcher {
            self.attachment
                .lock()
                .map_err(|_| "Attachment lock failed")?
                .publication
                .as_ref()
                .ok_or("Attach a published trainer first")?["profile"]
                .clone()
        } else {
            self.project(id)?
        };
        let original = array(&saved, "controls")?
            .iter()
            .find(|c| c["id"].as_str() == Some(cid))
            .cloned()
            .ok_or("That control is not in this trainer")?;
        let kind = string(&original, "kind")?;
        let disabling = method.ends_with("disable");
        let hotkey = method.ends_with("hotkey") || launcher;
        let current = self.platform.invoke("control.states", json!({}))?;
        let enabled = current.as_array().is_some_and(|states| {
            states
                .iter()
                .any(|s| s["controlId"] == cid && s["enabled"] == true)
        });
        if disabling && kind == "Script" {
            return self.platform.invoke("script.stop", json!({}));
        }
        if (disabling && kind != "ScriptToggle")
            || (hotkey && matches!(kind, "Toggle" | "Watch") && enabled)
        {
            return self
                .platform
                .invoke("control.disable", json!({"controlId":cid}));
        }
        let profile = self.attached_profile(id, launcher)?;
        let mut control = array(&profile, "controls")?
            .iter()
            .find(|c| c["id"].as_str() == Some(cid))
            .cloned()
            .ok_or("Control no longer exists")?;
        if launcher && !p["enabled"].is_null() && kind != "ScriptToggle" {
            return Err("Only script toggles accept an explicit on/off state.".into());
        }
        if launcher && !p["value"].is_null() && kind != "Slider" {
            return Err("Only slider controls accept a value override.".into());
        }
        if !p["value"].is_null() {
            control["value"] = p["value"].clone();
        }
        self.platform.invoke(
            "authoring.validateControl",
            json!({"control":control,"published":launcher}),
        )?;
        if self.accepted_hash(&profile)?.is_null() {
            let eligible = self
                .platform
                .invoke("authoring.canRevalidate", json!({"control":control}))?;
            if eligible != true {
                return Err(
                    "Review and accept this game's current build before using this control.".into(),
                );
            }
            self.platform
                .invoke("control.revalidate", json!({"control":control}))?;
            self.attached_profile(id, launcher)?;
        }
        if matches!(kind, "Script" | "ScriptToggle") {
            let inputs = self.platform.invoke(
                "authoring.resolveInputs",
                json!({"parameters":control["parameters"],"inputs":p["inputs"]}),
            )?;
            let desired = if kind == "ScriptToggle" {
                let requested = if disabling {
                    Some(false)
                } else if launcher {
                    p["enabled"].as_bool()
                } else if hotkey {
                    None
                } else {
                    Some(p["off"].as_bool() != Some(true))
                };
                Some(
                    self.history
                        .lock()
                        .map_err(|_| "Script history lock failed")?
                        .desired(cid, requested),
                )
            } else {
                None
            };
            return self.start_script(&profile, &control, inputs, desired, launcher);
        }
        if !p["inputs"].is_null() {
            return Err("Only script actions accept inputs.".into());
        }
        self.platform
            .invoke("control.enable", json!({"control":control}))
    }
    fn start_script(
        &self,
        profile: &Value,
        control: &Value,
        inputs: Value,
        toggle: Option<bool>,
        strict: bool,
    ) -> Result<Value> {
        let id = string(profile, "id")?;
        let run = self
            .history
            .lock()
            .map_err(|_| "Script history lock failed")?
            .begin(id, string(control, "id")?, string(control, "name")?, toggle)?;
        self.platform.event("launcher.scriptRun", run.clone());
        for state in self
            .history
            .lock()
            .map_err(|_| "Script history lock failed")?
            .states()
        {
            self.platform.event("control.state", state);
        }
        let files = array(profile, "files")?
            .iter()
            .filter(|f| !strict || (f["includeInNextBuild"] == true && f["builderOnly"] != true))
            .cloned()
            .collect::<Vec<_>>();
        let result=self.platform.invoke("script.run",json!({"code":if toggle==Some(false){&control["disableScript"]}else{&control["script"]},"timeoutSeconds":control["timeoutSeconds"].as_i64().unwrap_or(30),"runId":run["runId"],"inputs":inputs,"parameters":control["parameters"],"adapters":profile["adapters"],"expectedTargetSha256":self.accepted_hash(profile)?,"assets":{"files":files,"strict":strict},"drawingSupported":false}));
        if !result.as_ref().is_ok_and(|v| v["success"] == true) {
            let message = result
                .as_ref()
                .err()
                .cloned()
                .or_else(|| {
                    result
                        .as_ref()
                        .ok()
                        .and_then(|v| v["message"].as_str())
                        .map(str::to_owned)
                })
                .unwrap_or("Script failed".into());
            self.on_event(
                "script.state",
                json!({"runId":run["runId"],"running":false,"state":"failed","error":message}),
            );
        }
        result
    }
    fn stop_control(&self, id: &str, control: &str) -> Result<()> {
        if self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .project
            .as_deref()
            == Some(id)
        {
            self.platform
                .invoke("control.disable", json!({"controlId":control}))?;
            let running = self
                .history
                .lock()
                .map_err(|_| "Script history lock failed")?
                .snapshot();
            if running["run"]["controlId"] == control && running["run"]["status"]["running"] == true
            {
                self.platform.invoke("script.stop", json!({}))?;
            }
            self.history
                .lock()
                .map_err(|_| "Script history lock failed")?
                .forget(control);
        }
        Ok(())
    }
    fn detach_if(&self, id: &str) -> Result<()> {
        if self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .project
            .as_deref()
            == Some(id)
        {
            self.detach()?;
        }
        Ok(())
    }
    fn detach(&self) -> Result<()> {
        *self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")? = Attachment::default();
        self.platform.invoke("session.detach", json!({}))?;
        self.history
            .lock()
            .map_err(|_| "Script history lock failed")?
            .reset(None);
        Ok(())
    }
    fn require_attached(&self, id: &str) -> Result<()> {
        if self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .project
            .as_deref()
            != Some(id)
            || self.platform.invoke("session.status", json!({}))?["attached"] != true
        {
            return Err("Attach this project's target first.".into());
        }
        Ok(())
    }
    fn inspect_adapter(&self, p: &Value) -> Result<Value> {
        let id = string(p, "projectId")?;
        let profile = self.project(id)?;
        let command = p["commandId"].as_str().unwrap_or("$describe");
        if !matches!(command, "$describe" | "$browse") {
            return Err("The live inspector only accepts catalog and entity reads. Use a trainer action for commands.".into());
        }
        let adapter = array(&profile, "adapters")?
            .iter()
            .find(|adapter| adapter["id"] == p["adapterId"])
            .ok_or("Save this adapter first.")?;
        assets::verify_adapter(adapter)?;
        self.require_attached(id)?;
        if self.accepted_hash(&profile)?.is_null() {
            return Err(
                "Attach this project's accepted game build before inspecting its adapter.".into(),
            );
        }
        let status = self.platform.invoke("session.status", json!({}))?;
        self.platform.invoke("adapter.inspect", json!({
            "adapter":adapter,
            "expectedTargetSha256":profile["expectedSha256"],
            "targetSha256":profile["expectedSha256"],
            "request":{"adapterId":adapter["id"],"commandId":command,"arguments":p["arguments"],"sessionId":status["sessionId"]}
        }))
    }
    fn accepted_hash(&self, profile: &Value) -> Result<Value> {
        let active = self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?;
        Ok(
            if active
                .fingerprint
                .as_deref()
                .zip(profile["expectedSha256"].as_str())
                .is_some_and(|(a, b)| a.eq_ignore_ascii_case(b))
            {
                profile["expectedSha256"].clone()
            } else {
                Value::Null
            },
        )
    }
    fn attach(&self, id: &str, request: &Value, snapshot: Option<Value>) -> Result<Value> {
        let launcher = snapshot.is_some();
        let profile = match &snapshot {
            Some(v) => v["profile"].clone(),
            None => self.project(id)?,
        };
        let processes = self.platform.invoke("process.list", json!({}))?;
        let choices = processes
            .as_array()
            .ok_or("Invalid native process catalog")?
            .iter()
            .filter(|process| {
                process["executablePath"].as_str().is_some_and(|p| {
                    same_path(p, profile["executablePath"].as_str().unwrap_or_default())
                }) && (request["processId"].is_null()
                    || process["processId"] == request["processId"])
            })
            .collect::<Vec<_>>();
        if choices.len() != 1 {
            return Err("Choose one running instance of this game's executable.".into());
        }
        let target = choices[0];
        if !request["startTimeUtcTicks"].is_null()
            && process_start(&request["startTimeUtcTicks"])?
                != process_start(&target["startTimeUtcTicks"])?
        {
            return Err("The selected process restarted. Refresh the process list.".into());
        }
        let hash = io::file_hash(Path::new(string(target, "executablePath")?), u64::MAX)?;
        if snapshot.is_some() {
            if !request["processId"].is_null() && request["startTimeUtcTicks"].is_null() {
                return Err(
                    "Refresh the process list and choose its exact running instance.".into(),
                );
            }
            if profile["expectedSha256"]
                .as_str()
                .is_none_or(|h| !h.eq_ignore_ascii_case(&hash))
                && self
                    .platform
                    .invoke("authoring.compatibleControls", json!({"profile":profile}))?
                    .as_array()
                    .is_none_or(|v| v.is_empty())
            {
                return Err("This game build does not match the trainer, and no controls can revalidate it.".into());
            }
        }
        self.platform.invoke("session.attach",json!({"processId":target["processId"],"startTimeUtcTicks":target["startTimeUtcTicks"],"profile":profile}))?;
        *self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")? = Attachment {
            project: Some(id.into()),
            fingerprint: Some(hash),
            publication: snapshot,
        };
        self.history
            .lock()
            .map_err(|_| "Script history lock failed")?
            .reset(Some(id.into()));
        self.status(launcher)
    }
    fn status(&self, launcher: bool) -> Result<Value> {
        let active = self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .clone();
        let memory = self.platform.invoke("session.status", json!({}))?;
        let mut controls = self
            .platform
            .invoke("control.states", json!({}))?
            .as_array()
            .cloned()
            .unwrap_or_default();
        controls.extend(
            self.history
                .lock()
                .map_err(|_| "Script history lock failed")?
                .states(),
        );
        if launcher {
            let history = self
                .history
                .lock()
                .map_err(|_| "Script history lock failed")?
                .snapshot();
            Ok(
                json!({"trainerId":active.project,"memory":memory,"controls":controls,"script":self.platform.invoke("script.status",json!({}))?,"scriptRun":history["run"],"scriptLogs":history["logs"],"scriptObservations":history["observations"],"scriptRevision":history["revision"],"scriptGeneration":history["generation"]}),
            )
        } else {
            let accepted = active
                .project
                .as_ref()
                .map(|id| self.project(id))
                .transpose()?
                .map(|p| self.accepted_hash(&p))
                .transpose()?
                .is_some_and(|v| !v.is_null());
            Ok(
                json!({"projectId":active.project,"target":self.platform.invoke("session.target",json!({}))?,"memory":memory,"buildAccepted":accepted,"controls":controls}),
            )
        }
    }
    fn publish(&self, id: &str) -> Result<Value> {
        let profile = self.project(id)?;
        if !io::file_hash(Path::new(string(&profile, "executablePath")?), u64::MAX)?
            .eq_ignore_ascii_case(string(&profile, "expectedSha256")?)
        {
            return Err("The game build changed. Test controls and accept its current build before publishing.".into());
        }
        let errors = Compiler(self.platform.as_ref()).validate(&profile)?;
        if !errors.is_empty() {
            return Err(errors.join("\n"));
        }
        publication::publish(&json!({"root":self.root,"profile":profile}))?;
        Ok(
            json!({"success":true,"message":format!("Published {} to Trainer.",string(&profile,"displayName")?)}),
        )
    }
    fn launcher_library(&self) -> Result<Value> {
        self.validate_publication()?;
        let mut warnings = Vec::new();
        let published = match publication::list(&json!({"root":self.root})) {
            Ok(v) => {
                warnings.extend(v["warnings"].as_array().cloned().unwrap_or_default());
                v["snapshots"].as_array().cloned().unwrap_or_default()
            }
            Err(e) => {
                warnings.push(json!(e));
                Vec::new()
            }
        };
        let drafts = if self.portable {
            Vec::new()
        } else {
            match self.library(true) {
                Ok(v) => array(&v, "profiles")?.clone(),
                Err(e) => {
                    warnings.push(json!(e));
                    Vec::new()
                }
            }
        };
        let processes = self.platform.invoke("process.list", json!({}))?;
        let mut tiles = Vec::new();
        let mut ids = std::collections::HashSet::new();
        for snapshot in &published {
            let profile = &snapshot["profile"];
            ids.insert(string(profile, "id")?.to_owned());
            tiles.push(tile(profile, Some(&snapshot["publishedAt"]), &processes)?);
        }
        for profile in drafts.iter().filter(|p| {
            p["archived"] != true && !ids.contains(p["id"].as_str().unwrap_or_default())
        }) {
            tiles.push(tile(profile, None, &processes)?);
        }
        tiles.sort_by_key(|p| p["name"].as_str().unwrap_or_default().to_lowercase());
        Ok(json!({"trainers":tiles,"warnings":warnings}))
    }
    fn open(&self, id: &str) -> Result<Value> {
        self.validate_publication()?;
        let published = publication::load(&json!({"root":self.root,"id":id}));
        let (profile, is_published) = match published {
            Ok(v) => (v["profile"].clone(), true),
            Err(error) => {
                if self
                    .root
                    .join("published")
                    .join(id)
                    .join("trainer.json")
                    .exists()
                {
                    return Err(error);
                }
                (self.project(id)?, false)
            }
        };
        let processes = self.platform.invoke("process.list", json!({}))?;
        let matches = processes
            .as_array()
            .ok_or("Invalid process catalog")?
            .iter()
            .filter(|p| {
                same_path(
                    p["executablePath"].as_str().unwrap_or_default(),
                    profile["executablePath"].as_str().unwrap_or_default(),
                )
            })
            .cloned()
            .collect::<Vec<_>>();
        let attached = self
            .attachment
            .lock()
            .map_err(|_| "Attachment lock failed")?
            .project
            .as_deref()
            == Some(id);
        let hash = io::file_hash(Path::new(string(&profile, "executablePath")?), u64::MAX).ok();
        let matching = hash
            .as_deref()
            .zip(profile["expectedSha256"].as_str())
            .is_some_and(|(a, b)| a.eq_ignore_ascii_case(b));
        let compatible = self
            .platform
            .invoke("authoring.compatibleControls", json!({"profile":profile}))?;
        Ok(
            json!({"id":id,"name":profile["displayName"],"executablePath":profile["executablePath"],"controls":if is_published{profile["controls"].clone()}else{json!([])},"matches":matches,"attached":attached,"buildMatches":matching,"published":is_published,"canAttachAfterUpdate":compatible.as_array().is_some_and(|v|!v.is_empty()),"compatibleControlIds":compatible}),
        )
    }
}
fn tile(profile: &Value, published: Option<&Value>, processes: &Value) -> Result<Value> {
    let running = processes
        .as_array()
        .ok_or("Invalid native process catalog")?
        .iter()
        .filter(|p| {
            same_path(
                p["executablePath"].as_str().unwrap_or_default(),
                profile["executablePath"].as_str().unwrap_or_default(),
            )
        })
        .cloned()
        .collect::<Vec<_>>();
    Ok(
        json!({"id":profile["id"],"name":profile["displayName"],"iconPath":profile["iconPath"],"controlCount":if published.is_some(){array(profile,"controls")?.len()}else{0},"publishedAt":published,"executablePath":profile["executablePath"],"running":running,"published":published.is_some()}),
    )
}
fn profile_signature(profile: &Value) -> Result<Value> {
    let mut result = profile.clone();
    let order = array(profile, "controls")?
        .iter()
        .map(|c| c["id"].clone())
        .collect::<Vec<_>>();
    result["controls"] = json!([]);
    result["archived"] = json!(false);
    result["iconPath"] = json!(
        profile["iconPath"]
            .as_str()
            .filter(|s| !s.is_empty())
            .map(|s| io::file_hash(Path::new(s), files::MAX_FILE)
                .unwrap_or_else(|_| format!("missing:{s}")))
            .unwrap_or_default()
    );
    for adapter in result["adapters"]
        .as_array_mut()
        .ok_or("Missing adapters")?
    {
        adapter["assetRoot"] = json!("");
    }
    result["files"] = json!(
        array(profile, "files")?
            .iter()
            .filter(|f| f["includeInNextBuild"] == true && f["builderOnly"] != true)
            .map(|f| {
                let mut copy = f.clone();
                copy["storedPath"] = json!("");
                copy["referenceAliases"] = json!([]);
                copy
            })
            .collect::<Vec<_>>()
    );
    Ok(json!({"profile":result,"order":order}))
}
fn normalize_endpoint(value: &str) -> Result<String> {
    let value = value.trim();
    if value.len() > 256 {
        return Err("Mono endpoint is too long.".into());
    }
    let (host, port) = value
        .rsplit_once(':')
        .ok_or("Mono endpoint needs host:port")?;
    let host = if host.eq_ignore_ascii_case("localhost") {
        "127.0.0.1"
    } else {
        host
    };
    let address: std::net::SocketAddrV4 = format!("{host}:{port}")
        .parse()
        .map_err(|_| "Choose a loopback Mono endpoint and a valid port.")?;
    if !address.ip().is_loopback() || address.port() == 0 {
        return Err("Choose a loopback Mono endpoint and a valid port.".into());
    }
    Ok(address.to_string())
}
pub fn same_path(a: &str, b: &str) -> bool {
    a.replace('\\', "/")
        .trim_start_matches("//?/")
        .eq_ignore_ascii_case(b.replace('\\', "/").trim_start_matches("//?/"))
}
fn process_start(value: &Value) -> Result<i64> {
    value
        .as_i64()
        .or_else(|| {
            value
                .as_str()
                .filter(|text| !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit()))
                .and_then(|text| text.parse().ok())
        })
        .filter(|ticks| *ticks > 0)
        .ok_or_else(|| {
            "The selected process start time is invalid. Refresh the process list.".into()
        })
}
pub fn merge_files(profile: &mut Value, additions: &[Value]) -> Result<()> {
    let files = profile["files"]
        .as_array_mut()
        .ok_or("Missing project files")?;
    for file in additions {
        let relative = string(file, "relativePath")?;
        if let Some(index) = files.iter().position(|old| {
            old["relativePath"]
                .as_str()
                .is_some_and(|name| name.eq_ignore_ascii_case(relative))
        }) {
            files[index] = file.clone();
        } else {
            files.push(file.clone());
        }
    }
    crate::files::validate(files)
}
struct Compiler<'a>(&'a dyn Platform);
impl Compiler<'_> {
    fn validate(&mut self, profile: &Value) -> Result<Vec<String>> {
        let mut errors = Vec::new();
        let dependencies = self
            .0
            .invoke("script.dependencies", json!({"profile":profile}))?;
        errors.extend(
            dependencies
                .as_array()
                .ok_or("Invalid dependency report")?
                .iter()
                .filter_map(Value::as_str)
                .map(str::to_owned),
        );
        if !errors.is_empty() {
            return Ok(errors);
        }
        let files = array(profile, "files")?
            .iter()
            .filter(|f| f["includeInNextBuild"] == true && f["builderOnly"] != true)
            .cloned()
            .collect::<Vec<_>>();
        for control in array(profile, "controls")?
            .iter()
            .filter(|c| matches!(c["kind"].as_str(), Some("Script" | "ScriptToggle")))
        {
            for code in if control["kind"] == "ScriptToggle" {
                vec![&control["script"], &control["disableScript"]]
            } else {
                vec![&control["script"]]
            } {
                let result = self.0.invoke(
                    "script.compile",
                    json!({"code":code,"assets":{"files":files,"strict":true}}),
                )?;
                if result["success"] != true {
                    errors.extend(
                        array(&result, "diagnostics")?
                            .iter()
                            .filter(|d| d["severity"] == "Error")
                            .map(|d| {
                                format!(
                                    "{}: {}",
                                    control["name"].as_str().unwrap_or("Script"),
                                    d["message"].as_str().unwrap_or("Compilation failed")
                                )
                            }),
                    );
                }
            }
        }
        Ok(errors)
    }
}
impl portable::Compiler for Compiler<'_> {
    fn validate_scripts(&mut self, profile: &Value) -> Result<Vec<String>> {
        self.validate(profile)
    }
}
struct CancelCompiler<'a> {
    compiler: Compiler<'a>,
    cancellation: Arc<std::sync::atomic::AtomicBool>,
}
impl portable::Compiler for CancelCompiler<'_> {
    fn validate_scripts(&mut self, profile: &Value) -> Result<Vec<String>> {
        self.check()?;
        let result = self.compiler.validate(profile)?;
        self.check()?;
        Ok(result)
    }
    fn check(&self) -> Result<()> {
        if self.cancellation.load(std::sync::atomic::Ordering::Acquire) {
            Err("Portable build cancelled.".into())
        } else {
            Ok(())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Events(Mutex<Vec<(String, Value)>>);
    impl Platform for Events {
        fn invoke(&self, method: &str, _: Value) -> Result<Value> {
            Err(format!("Unexpected platform call: {method}"))
        }
        fn event(&self, name: &str, data: Value) {
            self.0.lock().unwrap().push((name.into(), data));
        }
    }

    struct AttachProbe(Mutex<Vec<String>>);
    impl Platform for AttachProbe {
        fn invoke(&self, method: &str, _: Value) -> Result<Value> {
            self.0.lock().unwrap().push(method.into());
            match method {
                "process.list" => Ok(
                    json!([{"processId":901,"startTimeUtcTicks":638_000_000_000_000_001i64,"executablePath":"C:\\owned-fixture.exe"}]),
                ),
                "script.stop" => Ok(json!({"success":true})),
                _ => Err(format!("Unexpected platform call: {method}")),
            }
        }
        fn event(&self, _: &str, _: Value) {}
    }

    #[test]
    fn attachment_rejects_recycled_numeric_and_string_process_generations() {
        let platform = Arc::new(AttachProbe(Mutex::new(Vec::new())));
        let root =
            std::env::temp_dir().join(format!("rust-attach-generation-{}", uuid::Uuid::new_v4()));
        let host = Host::new(root.clone(), root, platform.clone()).unwrap();
        host.library.lock().unwrap().document =
            Some(json!({"profiles":[{"id":"fixture","executablePath":"C:\\owned-fixture.exe"}]}));
        for ticks in [
            json!(638_000_000_000_000_000i64),
            json!("638000000000000000"),
            json!(false),
            json!(-1),
            json!("invalid"),
        ] {
            assert!(
                host.attach(
                    "fixture",
                    &json!({"processId":901,"startTimeUtcTicks":ticks}),
                    None
                )
                .unwrap_err()
                .contains("Refresh the process list")
            );
        }
        assert!(
            platform
                .0
                .lock()
                .unwrap()
                .iter()
                .all(|method| method == "process.list")
        );
        assert_eq!(
            process_start(&json!(638_000_000_000_000_001i64)).unwrap(),
            process_start(&json!("638000000000000001")).unwrap()
        );
    }

    #[test]
    fn trainer_stop_bypasses_an_in_progress_activation() {
        let root = std::env::temp_dir().join(format!("rust-stop-gate-{}", uuid::Uuid::new_v4()));
        let host = Arc::new(
            Host::new(
                root.clone(),
                root,
                Arc::new(AttachProbe(Mutex::new(Vec::new()))),
            )
            .unwrap(),
        );
        let gate = host.session_commands.lock().unwrap();
        let worker = host.clone();
        let (tx, rx) = std::sync::mpsc::channel();
        let thread = std::thread::spawn(move || {
            tx.send(worker.dispatch("launcher.stopScript", &json!({})))
                .unwrap();
        });
        let stopped = rx.recv_timeout(std::time::Duration::from_secs(1));
        drop(gate);
        thread.join().unwrap();
        assert_eq!(stopped.unwrap().unwrap()["success"], true);
    }

    #[test]
    fn stale_script_events_cannot_reach_either_ui_protocol() {
        let events = Arc::new(Events::default());
        let root = std::env::temp_dir().join(format!("rust-host-events-{}", uuid::Uuid::new_v4()));
        let host = Host::new(root.clone(), root, events.clone()).unwrap();
        let first = {
            let mut history = host.history.lock().unwrap();
            history.reset(Some("first".into()));
            history.begin("first", "control", "Old run", None).unwrap()
        };
        {
            let mut history = host.history.lock().unwrap();
            history.reset(Some("second".into()));
            history
                .begin("second", "control", "Current run", None)
                .unwrap();
        }
        for name in ["script.state", "script.log", "script.observation"] {
            host.on_event(name, json!({"runId":first["runId"],"running":false,"state":"failed","message":"stale","key":"value","value":"stale"}));
        }
        assert!(events.0.lock().unwrap().is_empty());
        let run_id = host.history.lock().unwrap().snapshot()["run"]["runId"].clone();
        assert!(!run_id.is_null());
        host.on_event("script.log", json!({"runId":run_id,"message":"current"}));
        let names = events
            .0
            .lock()
            .unwrap()
            .iter()
            .map(|(name, _)| name.clone())
            .collect::<Vec<_>>();
        assert!(names.iter().any(|name| name == "launcher.scriptLog"));
        assert!(names.iter().any(|name| name == "script.log"));
    }
}
