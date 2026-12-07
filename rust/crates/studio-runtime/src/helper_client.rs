//! Native authorization, catalog selection, wire validation and persistent-rule
//! lifetime. Managed callbacks only describe or operate CLR objects in the target.
use crate::{
    Result, RuntimeError, asset_io as io,
    memory::Memory,
    windows::{self, ProcessMemory},
};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex, OnceLock, Weak,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};
pub struct RuntimeRun {
    memory: Arc<ProcessMemory>,
    lease: String,
    assets: Value,
    root: PathBuf,
    accepted: String,
    used: Mutex<HashSet<String>>,
    catalogs: Mutex<HashMap<String, Arc<Value>>>,
    closed: AtomicBool,
}
impl RuntimeRun {
    pub fn new(
        memory: Arc<ProcessMemory>,
        lease: String,
        assets: Value,
        root: PathBuf,
        accepted: String,
    ) -> Self {
        Self {
            memory,
            lease,
            assets,
            root,
            accepted,
            used: Mutex::new(HashSet::new()),
            catalogs: Mutex::new(HashMap::new()),
            closed: AtomicBool::new(false),
        }
    }
    fn catalog(&self, binding: &str, cancel: &AtomicBool) -> Result<Arc<Value>> {
        let mut cached = self.catalogs.lock().map_err(|_| {
            RuntimeError::invalid("The helper binding authorization was interrupted.")
        })?;
        if let Some(catalog) = cached.get(binding) {
            return Ok(catalog.clone());
        }
        if cached.len() >= 32 {
            return Err(RuntimeError::argument(
                "A script may use at most 32 verified runtime catalogs.",
            ));
        }
        self.check(cancel)?;
        if !io::valid_hash(&self.accepted)
            || !io::fingerprint(Path::new(&self.memory.path))?.eq_ignore_ascii_case(&self.accepted)
        {
            return Err(RuntimeError::invalid(
                "The target build changed from this script's accepted fingerprint. Attach to the accepted build before using a runtime helper.",
            ));
        }
        let catalog = crate::runtime_catalog::load(&self.assets, binding)?;
        crate::runtime_catalog::verify_target(&catalog, Path::new(&self.memory.path))?;
        self.check(cancel)?;
        let catalog = Arc::new(catalog);
        cached.insert(binding.into(), catalog.clone());
        Ok(catalog)
    }
    fn check(&self, cancel: &AtomicBool) -> Result<()> {
        crate::memory::check_cancel(cancel)?;
        self.memory.check(None)?;
        if self.closed.load(Ordering::Acquire) {
            return Err(RuntimeError::new(
                "cancelled",
                "The helper runtime lease expired.",
            ));
        }
        Ok(())
    }
    pub fn execute(&self, request: &Value, cancel: &AtomicBool) -> Result<Value> {
        crate::runtime::validate_request(request)?;
        let operation = io::text(request, "operation");
        if matches!(operation, "RefreshAfterMethods" | "ClearAfterMethods") {
            return Err(RuntimeError::invalid(
                "Persistent-hook lifetime requests belong to the attached native worker, not script code.",
            ));
        }
        self.check(cancel)?;
        let catalog = self.catalog(io::text(request, "bindingId"), cancel)?;
        if let Some((mut action, kind)) = crate::attached_fields::translate(&catalog, request)? {
            action["sessionId"] = json!(self.memory.id());
            action["preconditions"] = json!(crate::attached_fields::preconditions(
                &catalog,
                request,
                Path::new(&self.memory.path)
            )?);
            let result =
                crate::transactions::execute(&self.memory, "managed.field", &action, cancel)?;
            return Ok(
                json!({"success":true,"message":"Field accessed through the attached process.","value":{"typeName":kind,"text":result["value"],"handle":"","isNull":false,"truncated":false,"components":{}},"items":[],"total":0,"runtimeSession":self.memory.id().replace('-',"")}),
            );
        }
        if self.memory.pointer_size() != 8
            && catalog["runtime"] != "ClrFramework"
            && catalog["runtime"] != "UnityMono"
        {
            return Err(RuntimeError::new(
                "unsupported",
                "This helper runtime provider requires an x64 game.",
            ));
        }
        let clears = operation == "ClearAfterMethod";
        if !clears
            && (self.memory.paused()
                || matches!(
                    operation,
                    "WriteField" | "InvokeMethod" | "WriteCollectionItem" | "SetAfterMethod"
                ) && !self.memory.can_write)
        {
            return Err(RuntimeError::invalid(
                "Helper runtime calls are unavailable while writes are paused or the target is read-only.",
            ));
        }
        if !clears {
            crate::runtime_attach::ensure(
                &self.memory,
                &catalog,
                &self.assets,
                &self.root,
                cancel,
            )?;
        }
        self.check(cancel)?;
        self.used
            .lock()
            .map_err(|_| RuntimeError::invalid("The helper handle lifetime was interrupted."))?
            .insert(io::text(request, "bindingId").into());
        if operation == "SetAfterMethod" {
            let entry = registration(&self.memory, &self.lease, io::text(request, "bindingId"))?;
            let mut state = entry
                .state
                .lock()
                .map_err(|_| RuntimeError::invalid("The persistent hook state was interrupted."))?;
            self.check(cancel)?;
            if !state.active {
                return Err(RuntimeError::new(
                    "cancelled",
                    "The original hook attachment ended.",
                ));
            }
            let activated = send(
                &self.memory,
                &self.lease,
                request,
                cancel,
                false,
                Duration::from_secs(10),
            );
            let result = match activated {
                Ok(result) if result["success"] == true => result,
                Ok(result) => {
                    state.active = false;
                    return Ok(result);
                }
                Err(error) => {
                    state.cleanup = true;
                    drop(state);
                    let _ = entry.refresh();
                    return Err(error);
                }
            };
            state.cleanup = false;
            if self.closed.load(Ordering::Acquire) || cancel.load(Ordering::Acquire) {
                state.cleanup = true;
                drop(state);
                let _ = entry.refresh();
                return Err(RuntimeError::new(
                    "cancelled",
                    "The script finished before its persistent rule was acknowledged.",
                ));
            }
            let refreshed = send(
                &self.memory,
                &self.lease,
                &lifetime_request(
                    &entry.binding,
                    "RefreshAfterMethods",
                    Some(!self.memory.paused()),
                ),
                cancel,
                true,
                Duration::from_secs(2),
            );
            if !refreshed.as_ref().is_ok_and(|result| {
                result["success"] == true && result["total"].as_i64().unwrap_or(0) > 0
            }) || self.closed.load(Ordering::Acquire)
            {
                state.cleanup = true;
                drop(state);
                let _ = entry.refresh();
                return Err(RuntimeError::invalid(
                    "The persistent field rule could not be kept active. Unrenewed rules expire within five seconds.",
                ));
            }
            Ok(result)
        } else {
            send(
                &self.memory,
                &self.lease,
                request,
                cancel,
                clears,
                Duration::from_secs(10),
            )
        }
    }
    pub fn complete(&self, success: bool) {
        if self.closed.swap(true, Ordering::AcqRel) {
            return;
        }
        let bindings = self
            .used
            .lock()
            .map(|used| used.iter().cloned().collect::<Vec<_>>())
            .unwrap_or_default();
        let memory = self.memory.clone();
        let lease = self.lease.clone();
        std::thread::spawn(move || {
            std::thread::scope(|scope| {
                for binding in bindings {
                    let memory = &memory;
                    let lease = &lease;
                    scope.spawn(move || {
                        let _ = send(
                            memory,
                            lease,
                            &lifetime_request(&binding, "ReleaseHandles", None),
                            &AtomicBool::new(false),
                            true,
                            Duration::from_secs(2),
                        );
                    });
                }
            });
        });
        if !success {
            let entries = entries_for(Some(self.memory.id()), Some(&self.lease));
            for entry in &entries {
                entry.cleanup.store(true, Ordering::Release);
            }
            std::thread::spawn(move || {
                let _ = refresh_many(entries);
            });
        }
    }
}
#[derive(Default)]
struct LeaseState {
    active: bool,
    cleanup: bool,
}
struct Lease {
    memory: Weak<ProcessMemory>,
    session: String,
    lease: String,
    binding: String,
    cleanup: AtomicBool,
    state: Mutex<LeaseState>,
}
impl Lease {
    fn refresh(&self) -> Result<()> {
        let mut state = self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The persistent hook state was interrupted."))?;
        let Some(memory) = self.memory.upgrade().filter(|memory| memory.alive()) else {
            state.active = false;
            return Ok(());
        };
        if !state.active {
            return Ok(());
        }
        let cleanup = state.cleanup || self.cleanup.load(Ordering::Acquire);
        let request = lifetime_request(
            &self.binding,
            if cleanup {
                "ClearAfterMethods"
            } else {
                "RefreshAfterMethods"
            },
            if cleanup {
                None
            } else {
                Some(!memory.paused())
            },
        );
        let result = send(
            &memory,
            &self.lease,
            &request,
            &AtomicBool::new(false),
            true,
            Duration::from_secs(2),
        )?;
        if result["success"] != true {
            return Err(RuntimeError::invalid(io::text(&result, "message")));
        }
        if cleanup || result["total"].as_i64().unwrap_or(0) == 0 {
            state.active = false;
        }
        Ok(())
    }
}
type Registry = Mutex<HashMap<(String, String, String), Arc<Lease>>>;
fn registry() -> &'static Registry {
    static REGISTRY: OnceLock<Registry> = OnceLock::new();
    static STARTED: OnceLock<()> = OnceLock::new();
    let value = REGISTRY.get_or_init(|| Mutex::new(HashMap::new()));
    STARTED.get_or_init(|| {
        std::thread::spawn(|| {
            loop {
                std::thread::sleep(Duration::from_secs(1));
                let _ = refresh_many(entries_for(None, None));
                if let Ok(mut registry) = registry().lock() {
                    registry.retain(|_, lease| {
                        lease.memory.upgrade().is_some_and(|memory| memory.alive())
                            && lease
                                .state
                                .try_lock()
                                .map(|state| state.active)
                                .unwrap_or(true)
                    });
                }
            }
        });
    });
    value
}
fn registration(memory: &Arc<ProcessMemory>, lease: &str, binding: &str) -> Result<Arc<Lease>> {
    let mut entries = registry()
        .lock()
        .map_err(|_| RuntimeError::invalid("The persistent hook registry was interrupted."))?;
    let key = (
        memory.id().into(),
        lease.into(),
        binding.to_ascii_uppercase(),
    );
    if let Some(entry) = entries.get(&key) {
        return Ok(entry.clone());
    }
    if entries.len() >= 64 {
        return Err(RuntimeError::invalid(
            "The attached trainer already owns 64 persistent runtime leases.",
        ));
    }
    let entry = Arc::new(Lease {
        memory: Arc::downgrade(memory),
        session: memory.id().into(),
        lease: lease.into(),
        binding: binding.into(),
        cleanup: AtomicBool::new(false),
        state: Mutex::new(LeaseState {
            active: true,
            cleanup: false,
        }),
    });
    entries.insert(key, entry.clone());
    Ok(entry)
}
fn entries_for(session: Option<&str>, lease: Option<&str>) -> Vec<Arc<Lease>> {
    registry()
        .lock()
        .map(|registry| {
            registry
                .values()
                .filter(|entry| {
                    session.is_none_or(|id| entry.session == id)
                        && lease.is_none_or(|id| entry.lease == id)
                })
                .cloned()
                .collect()
        })
        .unwrap_or_default()
}
fn refresh_many(entries: Vec<Arc<Lease>>) -> Result<()> {
    std::thread::scope(|scope| {
        let jobs = entries
            .into_iter()
            .map(|entry| scope.spawn(move || entry.refresh()))
            .collect::<Vec<_>>();
        let mut failure = None;
        for job in jobs {
            match job.join() {
                Ok(Ok(())) => {}
                Ok(Err(error)) => {
                    failure.get_or_insert(error);
                }
                Err(_) => {
                    failure.get_or_insert_with(|| {
                        RuntimeError::invalid("A persistent runtime lease task failed.")
                    });
                }
            }
        }
        failure.map_or(Ok(()), Err)
    })
}
pub fn pause(session: &str) -> Result<()> {
    refresh_many(entries_for(Some(session),None)).map_err(|error|RuntimeError::invalid(format!("The game's persistent-hook state could not be confirmed. Unrenewed rules expire within five seconds. {}",error.message)))
}
pub fn clear_session(session: &str) {
    let entries = entries_for(Some(session), None);
    for entry in &entries {
        entry.cleanup.store(true, Ordering::Release);
    }
    let _ = refresh_many(entries);
}
fn lifetime_request(binding: &str, operation: &str, enabled: Option<bool>) -> Value {
    json!({"bindingId":binding,"operation":operation,"memberId":"","hookMemberId":"","target":null,"arguments":enabled.map(|enabled|vec![json!({"typeName":"System.Boolean","text":if enabled{"true"}else{"false"},"isNull":false,"truncated":false,"handle":"","components":{}})]).unwrap_or_default(),"offset":0,"count":64})
}
fn send(
    memory: &ProcessMemory,
    lease: &str,
    request: &Value,
    cancel: &AtomicBool,
    allow_paused: bool,
    timeout: Duration,
) -> Result<Value> {
    crate::runtime::validate_request(request)?;
    if uuid::Uuid::parse_str(lease).is_err()
        || uuid::Uuid::parse_str(lease).is_ok_and(|id| id.is_nil())
    {
        return Err(RuntimeError::argument(
            "A helper runtime call needs an active script lease.",
        ));
    }
    memory.check(None)?;
    let id = uuid::Uuid::new_v4().to_string();
    let wire = json!({"protocol":1,"requestId":id,"leaseId":lease,"processId":memory.process_id,"processStartTimeUtcTicks":memory.started,"deadlineUtcTicks":windows::utc_ticks()+80_000_000,"request":request});
    let aborted = AtomicBool::new(false);
    let complete = AtomicBool::new(false);
    let reply = std::thread::scope(|scope| {
        scope.spawn(|| {
            while !complete.load(Ordering::Acquire) {
                if cancel.load(Ordering::Acquire)
                    || !memory.alive()
                    || !allow_paused && memory.paused()
                {
                    aborted.store(true, Ordering::Release);
                    return;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        });
        let result = crate::pipe::exchange_timeout(
            &crate::runtime_attach::helper_pipe(memory),
            memory.process_id,
            memory.started,
            &wire,
            1024 * 1024,
            &aborted,
            timeout,
        );
        complete.store(true, Ordering::Release);
        result
    })?;
    if reply["protocol"] != 1
        || reply["requestId"] != id
        || reply["leaseId"] != lease
        || reply["processId"] != memory.process_id
        || reply["processStartTimeUtcTicks"] != memory.started
    {
        return Err(RuntimeError::invalid(
            "The helper runtime response belongs to a different request or process. No retry was made.",
        ));
    }
    let result = &reply["result"];
    if result["success"].as_bool().is_none()
        || result["message"]
            .as_str()
            .is_none_or(|text| text.encode_utf16().count() > 16000)
        || result["items"]
            .as_array()
            .is_none_or(|items| items.len() > 64)
        || result["total"].as_i64().is_none_or(|count| count < 0)
        || result["runtimeSession"]
            .as_str()
            .is_none_or(|text| text.len() > 64)
    {
        return Err(RuntimeError::invalid(
            "The helper runtime returned an invalid result. No retry was made.",
        ));
    }
    if !result["value"].is_null() {
        crate::runtime::validate_value(&result["value"])?;
    }
    for item in result["items"].as_array().unwrap() {
        crate::runtime::validate_value(item)?;
    }
    memory.check(None)?;
    Ok(result.clone())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn internal_lifetime_messages_use_strict_runtime_contracts() {
        for request in [
            lifetime_request(&"A".repeat(64), "RefreshAfterMethods", Some(false)),
            lifetime_request(&"A".repeat(64), "ClearAfterMethods", None),
        ] {
            crate::runtime::validate_request(&request).unwrap();
        }
        let request = lifetime_request(&"A".repeat(64), "ClearAfterMethods", Some(true));
        assert!(crate::runtime::validate_request(&request).is_err());
    }
}
