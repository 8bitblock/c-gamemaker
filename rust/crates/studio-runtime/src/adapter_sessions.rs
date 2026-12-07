use crate::{
    Result, RuntimeError, adapters, asset_io as io,
    windows::{self, OwnedProcess},
};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
pub struct AdapterSessions {
    root: PathBuf,
    owned: Mutex<HashMap<String, Arc<Owned>>>,
}
struct Owned {
    process: OwnedProcess,
    identity: Value,
    adapter: Value,
    cancel: AtomicBool,
}
impl AdapterSessions {
    pub fn new(root: PathBuf) -> Self {
        Self {
            root,
            owned: Mutex::new(HashMap::new()),
        }
    }
    pub fn dispatch(&self, method: &str, parameters: &Value) -> Result<Value> {
        match method {
            "adapter.launch" => self.launch(
                &parameters["profile"],
                parameters["owned"].as_bool().unwrap_or(false),
            ),
            "adapter.status" => {
                let id = io::text(parameters, "ownedSessionId");
                let owned = self.owned.lock().map_err(|_| {
                    RuntimeError::invalid("Owned adapter sessions were interrupted.")
                })?;
                Ok(owned.get(id).map(|owned|json!({"ownedSessionId":id,"alive":owned.process.alive()&&!owned.cancel.load(Ordering::Acquire),"process":owned.identity,"adapterId":owned.adapter["id"]})).unwrap_or_else(||json!({"ownedSessionId":id,"alive":false})))
            }
            "adapter.stop" => {
                let owned = self
                    .owned
                    .lock()
                    .map_err(|_| RuntimeError::invalid("Owned adapter sessions were interrupted."))?
                    .remove(io::text(parameters, "ownedSessionId"));
                if let Some(owned) = owned {
                    owned.cancel.store(true, Ordering::Release);
                    owned.process.stop();
                }
                Ok(json!({"success":true,"message":"Owned adapter sample stopped."}))
            }
            "adapter.call" => {
                let owned = self
                    .owned
                    .lock()
                    .map_err(|_| RuntimeError::invalid("Owned adapter sessions were interrupted."))?
                    .get(io::text(parameters, "ownedSessionId"))
                    .cloned()
                    .ok_or_else(|| {
                        RuntimeError::invalid(
                            "Launch the owned sample before running an adapter request.",
                        )
                    })?;
                if !owned.process.alive() {
                    return Err(RuntimeError::invalid("The owned sample has exited."));
                }
                if !parameters["adapter"].is_null() && parameters["adapter"] != owned.adapter {
                    return Err(RuntimeError::invalid(
                        "The sample adapter changed; launch a new owned sample.",
                    ));
                }
                call(
                    &owned.adapter,
                    &owned.identity,
                    &parameters["request"],
                    &owned.cancel,
                )
            }
            _ => Err(RuntimeError::argument("Unknown owned adapter operation.")),
        }
    }
    fn launch(&self, profile: &Value, owned: bool) -> Result<Value> {
        if !owned {
            return windows::process_launch(&launch_request(profile, &self.root)?);
        }
        let adapter = profile["adapters"]
            .as_array()
            .into_iter()
            .flatten()
            .find(|adapter| adapter["launchEnabled"] == true)
            .cloned()
            .ok_or_else(|| {
                RuntimeError::argument("Choose one built adapter for the owned sample.")
            })?;
        let request = launch_request(profile, &self.root)?;
        let mut sessions = self
            .owned
            .lock()
            .map_err(|_| RuntimeError::invalid("Owned adapter sessions were interrupted."))?;
        sessions.retain(|_, owned| owned.process.alive());
        if sessions.len() >= 16 {
            return Err(RuntimeError::invalid(
                "Stop an owned adapter sample before launching another.",
            ));
        }
        let id = uuid::Uuid::new_v4().to_string();
        let (identity, process) = windows::launch_owned(&request)?;
        let owned = Arc::new(Owned {
            process,
            identity: identity.clone(),
            adapter: adapter.clone(),
            cancel: AtomicBool::new(false),
        });
        sessions.insert(id.clone(), owned.clone());
        drop(sessions);
        let deadline = Instant::now() + Duration::from_secs(15);
        let ready = (|| {
            loop {
                if !owned.process.alive() {
                    return Err(RuntimeError::invalid(
                        "The example game exited before its adapter became ready.",
                    ));
                }
                match call(
                    &adapter,
                    &identity,
                    &json!({"adapterId":adapter["id"],"commandId":"$describe","arguments":{}}),
                    &owned.cancel,
                ) {
                    Ok(result) if result["success"] == true => return Ok(()),
                    Ok(result) => return Err(RuntimeError::invalid(io::text(&result, "message"))),
                    Err(error) if error.kind == "not_connected" && Instant::now() < deadline => {
                        std::thread::sleep(Duration::from_millis(100))
                    }
                    Err(error) => return Err(error),
                }
            }
        })();
        if let Err(error) = ready {
            owned.cancel.store(true, Ordering::Release);
            owned.process.stop();
            self.owned.lock().ok().map(|mut owned| owned.remove(&id));
            return Err(error);
        }
        let mut result = identity;
        result["ownedSessionId"] = json!(id);
        result["adapter"] = adapter;
        Ok(result)
    }
    pub fn stop_all(&self) {
        if let Ok(mut owned) = self.owned.lock() {
            for (_, session) in owned.drain() {
                session.cancel.store(true, Ordering::Release);
                session.process.stop();
            }
        }
    }
}
impl Drop for AdapterSessions {
    fn drop(&mut self) {
        self.stop_all();
    }
}
pub fn verify(adapter: &Value) -> Result<PathBuf> {
    adapters::validate(adapter)?;
    let assets = adapter["assets"].as_array().unwrap();
    let root = Path::new(io::text(adapter, "assetRoot"));
    if assets.is_empty() || !root.is_absolute() || io::text(adapter, "entryPoint").is_empty() {
        return Err(RuntimeError::invalid(
            "Build this adapter before launching or publishing it.",
        ));
    }
    let source = json!({"id":adapter["id"],"runtime":adapter["runtime"],"sources":adapter["sources"],"commands":adapter["commands"],"requiredModules":adapter["requiredModules"]});
    if !io::hash(studio_discovery::dotnet_json(&source).as_bytes())
        .eq_ignore_ascii_case(io::text(adapter, "builtSourceSha256"))
    {
        return Err(RuntimeError::invalid(
            "Adapter source or commands changed. Build it again before use.",
        ));
    }
    let mut total = 0;
    for asset in assets {
        let path = io::asset(root, io::text(asset, "relativePath"))?;
        let bytes = io::read(&path, 32 * 1024 * 1024)?;
        total += bytes.len();
        if total > 128 * 1024 * 1024 {
            return Err(RuntimeError::invalid(
                "Adapter assets exceed their total size limit.",
            ));
        }
        if !io::hash(&bytes).eq_ignore_ascii_case(io::text(asset, "sha256")) {
            return Err(RuntimeError::invalid(format!(
                "An adapter asset changed after building: {}",
                io::text(asset, "relativePath")
            )));
        }
    }
    io::asset(root, io::text(adapter, "entryPoint"))
}
pub fn launch_request(profile: &Value, data_root: &Path) -> Result<Value> {
    let target = io::absolute(Path::new(io::text(profile, "executablePath")))?;
    let launch = io::text(profile, "launchExecutablePath");
    let launch = if launch.trim().is_empty() {
        target.clone()
    } else {
        io::absolute(Path::new(launch))?
    };
    if !launch.is_file() {
        return Err(RuntimeError::invalid(
            "The saved launch executable no longer exists.",
        ));
    }
    let mut environment = crate::runtime_setup::launch_environment(data_root, &target, &launch)?;
    let enabled = profile["adapters"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|adapter| adapter["launchEnabled"] == true)
        .collect::<Vec<_>>();
    if enabled.len() > 1 {
        return Err(RuntimeError::invalid(
            "Choose one adapter for this project's launch.",
        ));
    }
    if let Some(adapter) = enabled.first() {
        let entry = verify(adapter)?;
        if !io::same_path(&target, &launch) {
            return Err(RuntimeError::invalid(
                "Launch with adapter needs the actual game executable. External launchers need their own adapter integration.",
            ));
        }
        let expected = io::text(profile, "expectedSha256");
        if !io::valid_hash(expected)
            || !expected.eq_ignore_ascii_case(io::text(adapter, "expectedTargetSha256"))
            || !io::fingerprint(&target)?.eq_ignore_ascii_case(expected)
        {
            return Err(RuntimeError::invalid(
                "The game build changed. Review and rebuild its adapter before launching.",
            ));
        }
        verify_modules(adapter, &target)?;
        if adapter["runtime"] == "CoreClr" {
            if entry.to_string_lossy().contains(';') {
                return Err(RuntimeError::invalid(
                    "The adapter path contains a startup-hook separator.",
                ));
            }
            let inherited = environment
                .get("DOTNET_STARTUP_HOOKS")
                .cloned()
                .unwrap_or_else(|| std::env::var("DOTNET_STARTUP_HOOKS").unwrap_or_default());
            environment.insert(
                "DOTNET_STARTUP_HOOKS".into(),
                if inherited.is_empty() {
                    entry.to_string_lossy().into_owned()
                } else {
                    format!("{inherited};{}", entry.display())
                },
            );
        } else {
            environment.insert(
                "TRAINERSTUDIO_ADAPTER_PATH".into(),
                entry.to_string_lossy().into_owned(),
            );
        }
        environment.insert(
            "TRAINERSTUDIO_ADAPTER_ID".into(),
            io::text(adapter, "id").into(),
        );
        environment.insert("TRAINERSTUDIO_ADAPTER_FINGERPRINT".into(), expected.into());
    }
    Ok(
        json!({"executablePath":launch,"targetExecutablePath":target,"arguments":profile["launchArguments"].as_str().unwrap_or(""),"workingDirectory":profile["workingDirectory"].as_str().unwrap_or(""),"environment":environment}),
    )
}
pub fn verify_modules(adapter: &Value, target: &Path) -> Result<()> {
    let target = io::absolute(target)?;
    for module in adapter["requiredModules"].as_array().into_iter().flatten() {
        let path = io::asset(target.parent().unwrap(), io::text(module, "relativePath"))?;
        if !io::file_hash(&path, u64::MAX)?.eq_ignore_ascii_case(io::text(module, "sha256")) {
            return Err(RuntimeError::invalid(format!(
                "A game module changed. Review and rebuild this adapter: {}",
                io::text(module, "relativePath")
            )));
        }
    }
    Ok(())
}
pub fn call(
    adapter: &Value,
    target: &Value,
    request: &Value,
    cancel: &AtomicBool,
) -> Result<Value> {
    let arguments = adapters::arguments(adapter, request)?;
    let id = uuid::Uuid::parse_str(io::text(adapter, "id")).map_err(io::error)?;
    let pid = target["processId"]
        .as_u64()
        .filter(|pid| *pid > 0 && *pid <= u32::MAX as u64)
        .ok_or_else(|| RuntimeError::argument("An adapter needs a current target process."))?
        as u32;
    let started = target["startTimeUtcTicks"]
        .as_i64()
        .ok_or_else(|| RuntimeError::argument("The adapter needs a process start identity."))?;
    let request_id = uuid::Uuid::new_v4().to_string();
    let wire = json!({"protocol":1,"requestId":request_id,"adapterId":id.to_string(),"processId":pid,"processStartTimeUtcTicks":started.to_string(),"deadlineUtcTicks":(windows::utc_ticks()+80_000_000).to_string(),"commandId":request["commandId"],"arguments":arguments});
    let response = crate::pipe::exchange(
        &format!("TrainerStudio.Adapter.{}.{pid}.{started}", id.simple()),
        pid,
        started,
        &wire,
        1024 * 1024,
        cancel,
    )?;
    let response_started = response["processStartTimeUtcTicks"].as_i64().or_else(|| {
        response["processStartTimeUtcTicks"]
            .as_str()
            .and_then(|text| text.parse().ok())
    });
    if response["protocol"] != 1
        || response["requestId"] != request_id
        || response["adapterId"] != id.to_string()
        || response["processId"] != pid
        || response_started != Some(started)
        || response["commandId"] != request["commandId"]
        || response["result"].is_null()
    {
        return Err(RuntimeError::invalid(
            "The adapter result does not match this request and process. The action may have started; no retry was made.",
        ));
    }
    adapters::result(adapter, io::text(request, "commandId"), &response["result"])?;
    Ok(response["result"].clone())
}
