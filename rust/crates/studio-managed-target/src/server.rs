use crate::{Context, canonical, engine::text, locked};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, VecDeque},
    io::Read,
    path::Path,
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};
use studio_runtime::{Broker, Result, RuntimeError};
use studio_target_common::{
    Cancellation, now_ticks,
    pipe::{self, ServerHandle, ServerOptions},
};
struct Work {
    wire: Value,
    cancellation: Arc<Cancellation>,
    reply: mpsc::SyncSender<Value>,
}
type CompletedRequests = (HashMap<String, (Vec<u8>, Value)>, VecDeque<String>);
pub struct Server {
    queue: Mutex<VecDeque<Work>>,
    abandoned: Mutex<Vec<String>>,
    deliveries: Mutex<Vec<(String, Arc<Cancellation>)>>,
    completed: Mutex<CompletedRequests>,
    handle: Mutex<Option<ServerHandle>>,
    stopped: AtomicBool,
    pid: u32,
    started: i64,
    name: String,
    cleanup: Mutex<Instant>,
}
impl Server {
    fn start(context: Weak<Context>) -> Result<Arc<Self>> {
        let pid = std::process::id();
        let started =
            studio_target_common::windows::process_ticks().map_err(RuntimeError::invalid)?;
        let name = format!("TrainerStudio.HelperRuntime.v1.{pid}.{started}");
        let server = Arc::new(Self {
            queue: Mutex::new(VecDeque::new()),
            abandoned: Mutex::new(Vec::new()),
            deliveries: Mutex::new(Vec::new()),
            completed: Mutex::new((HashMap::new(), VecDeque::new())),
            handle: Mutex::new(None),
            stopped: AtomicBool::new(false),
            pid,
            started,
            name,
            cleanup: Mutex::new(Instant::now()),
        });
        let weak = Arc::downgrade(&server);
        let handle = pipe::start_owned(ServerOptions {
            name: format!(r"\\.\pipe\{}", server.name),
            read_timeout: Duration::from_secs(18),
            maximum_response: 1024 * 1024,
            handler: Arc::new(move |line, cancellation| {
                let server = weak.upgrade().ok_or("Managed runtime closed")?;
                if context.upgrade().is_none() {
                    return Err("Managed runtime engine closed".into());
                }
                server.receive(line, cancellation).map_err(|e| e.message)
            }),
            log: Arc::new(|_| {}),
        })
        .map_err(RuntimeError::invalid)?;
        *locked(&server.handle)? = Some(handle);
        Ok(server)
    }
    fn reply(&self, wire: &Value, result: Value) -> Value {
        json!({"protocol":1,"requestId":wire["requestId"],"leaseId":wire["leaseId"],"processId":wire["processId"],"processStartTimeUtcTicks":wire["processStartTimeUtcTicks"],"result":result})
    }
    fn failure(message: &str) -> Value {
        json!({"success":false,"message":message.chars().take(16000).collect::<String>(),"value":null,"items":[],"total":0,"hasMore":false,"runtimeSession":""})
    }
    fn validate(&self, wire: &Value) -> Result<()> {
        let now = now_ticks();
        let deadline = wire["deadlineUtcTicks"].as_i64().unwrap_or(0);
        if wire["protocol"] != 1
            || !studio_target_common::valid_guid(text(wire, "requestId"))
            || !studio_target_common::valid_guid(text(wire, "leaseId"))
            || wire["processId"] != self.pid
            || wire["processStartTimeUtcTicks"] != self.started
            || deadline <= now
            || deadline - now > 150_000_000
        {
            return Err(RuntimeError::argument(
                "The runtime request version, process identity, lease, or deadline is invalid.",
            ));
        }
        studio_runtime::validate_runtime_request(&wire["request"])
    }
    fn receive(&self, line: &[u8], cancellation: Arc<Cancellation>) -> Result<Vec<u8>> {
        let wire = canonical(
            studio_target_common::json::parse(line, 65536).map_err(RuntimeError::argument)?,
        );
        if !wire.is_object() {
            return Err(RuntimeError::argument(
                "Empty or malformed runtime request.",
            ));
        }
        if let Err(error) = self.validate(&wire) {
            return Ok(
                serde_json::to_vec(&self.reply(&wire, Self::failure(&error.message))).unwrap(),
            );
        }
        cancellation.set_deadline(wire["deadlineUtcTicks"].as_i64().unwrap());
        let key = text(&wire, "requestId").to_owned();
        if let Some((original, response)) = locked(&self.completed)?.0.get(&key) {
            return Ok(serde_json::to_vec(&if original == line {
                response.clone()
            } else {
                self.reply(
                    &wire,
                    Self::failure("A runtime request identity was reused with different contents."),
                )
            })
            .unwrap());
        }
        let (tx, rx) = mpsc::sync_channel(1);
        {
            let mut queue = locked(&self.queue)?;
            if queue.len() >= 32 {
                return Ok(serde_json::to_vec(&self.reply(
                    &wire,
                    Self::failure("The game-thread runtime queue is full."),
                ))
                .unwrap());
            }
            queue.push_back(Work {
                wire: wire.clone(),
                cancellation: cancellation.clone(),
                reply: tx,
            });
        }
        let result = loop {
            match rx.recv_timeout(Duration::from_millis(5)) {
                Ok(result) => break result,
                Err(mpsc::RecvTimeoutError::Disconnected) => {
                    break Self::failure("The runtime dispatcher closed.");
                }
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    if self.stopped.load(Ordering::Acquire) || cancellation.check().is_err() {
                        cancellation.cancelled.store(true, Ordering::Release);
                        locked(&self.abandoned)?.push(text(&wire, "leaseId").to_owned());
                        break Self::failure(
                            "The runtime deadline elapsed or its client disconnected. An operation already started may have completed; do not retry automatically.",
                        );
                    }
                }
            }
        };
        locked(&self.deliveries)?.push((text(&wire, "leaseId").to_owned(), cancellation));
        let response = self.reply(&wire, result);
        {
            let mut cache = locked(&self.completed)?;
            cache
                .0
                .insert(key.clone(), (line.to_vec(), response.clone()));
            cache.1.push_back(key);
            while cache.1.len() > 256 {
                let key = cache.1.pop_front().unwrap();
                cache.0.remove(&key);
            }
        }
        Ok(serde_json::to_vec(&response).unwrap())
    }
    fn stop(&self) -> Result<()> {
        self.stopped.store(true, Ordering::Release);
        if let Some(handle) = locked(&self.handle)?.as_ref() {
            handle.stop();
        }
        for work in locked(&self.queue)?.drain(..) {
            work.cancellation.cancelled.store(true, Ordering::Release);
            let _ = work.reply.send(Self::failure("The runtime closed."));
        }
        Ok(())
    }
}
struct Checked<'a> {
    inner: &'a mut dyn Broker,
    cancellation: Option<Arc<Cancellation>>,
    stopped: &'a AtomicBool,
}
impl Broker for Checked<'_> {
    fn call(&mut self, request: Value) -> Result<Value> {
        if request["op"] == "check" {
            if self.stopped.load(Ordering::Acquire) {
                return Err(RuntimeError::new("cancelled", "The runtime closed."));
            }
            if let Some(cancellation) = &self.cancellation {
                cancellation
                    .check()
                    .map_err(|e| RuntimeError::new("cancelled", e))?;
            }
            return Ok(Value::Null);
        }
        self.inner.call(request)
    }
}
pub fn dispatch(context: &Arc<Context>, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    match text(request, "op") {
        "server.pumpBatch" => {
            let started = Instant::now();
            let mut single = request.clone();
            single["op"] = json!("server.pump");
            for _ in 0..32 {
                dispatch(context, &single, broker)?;
                let pending = locked(&context.server)?
                    .as_ref()
                    .is_some_and(|server| server.queue.lock().is_ok_and(|queue| !queue.is_empty()));
                if !pending || started.elapsed() >= Duration::from_millis(8) {
                    break;
                }
            }
            Ok(Value::Null)
        }
        "server.reload" => {
            let mut load = request.clone();
            load["op"] = json!("catalogs.load");
            let catalogs = catalogs(&load)?;
            locked(&context.engine)?.reload(catalogs.as_array().unwrap(), broker)?;
            Ok(Value::Null)
        }
        "server.start" => {
            let mut server = locked(&context.server)?;
            if server.is_some() {
                return Err(RuntimeError::invalid(
                    "The managed runtime transport is already running.",
                ));
            }
            let created = Server::start(Arc::downgrade(context))?;
            let result = json!({"pipeName":created.name});
            *server = Some(created);
            Ok(result)
        }
        "server.status" => {
            let server = locked(&context.server)?;
            let Some(server) = server.as_ref() else {
                return Ok(json!({"finished":true,"error":null,"pending":false}));
            };
            let handle = locked(&server.handle)?;
            Ok(
                json!({"finished":handle.as_ref().is_none_or(ServerHandle::is_finished),"error":handle.as_ref().and_then(ServerHandle::error),"pending":!locked(&server.queue)?.is_empty()}),
            )
        }
        "server.stop" => {
            if let Some(server) = locked(&context.server)?.as_ref() {
                server.stop()?
            }
            let mut engine = locked(&context.engine)?;
            engine.clear_hooks(broker)?;
            Ok(Value::Null)
        }
        "server.pump" => {
            let Some(server) = locked(&context.server)?.clone() else {
                return Ok(Value::Null);
            };
            if server.stopped.load(Ordering::Acquire) {
                return Ok(Value::Null);
            }
            let thread = request["threadId"].as_u64().unwrap_or(0);
            let mut engine = locked(&context.engine)?;
            engine.bind(thread)?;
            let mut roots = crate::DeferredBroker {
                context,
                inner: broker,
            };
            let mut checked = Checked {
                inner: &mut roots,
                cancellation: None,
                stopped: &server.stopped,
            };
            let failed_deliveries = {
                let mut deliveries = locked(&server.deliveries)?;
                let failed = deliveries
                    .iter()
                    .filter(|(_, token)| {
                        token.finished.load(Ordering::Acquire)
                            && token.cancelled.load(Ordering::Acquire)
                    })
                    .map(|(lease, _)| lease.clone())
                    .collect::<Vec<_>>();
                deliveries.retain(|(_, token)| !token.finished.load(Ordering::Acquire));
                failed
            };
            for lease in failed_deliveries {
                engine.operation(
                    &json!({"op":"abandon","threadId":thread,"lease":lease}),
                    &mut checked,
                )?;
            }
            for lease in std::mem::take(&mut *locked(&server.abandoned)?) {
                engine.operation(
                    &json!({"op":"abandon","threadId":thread,"lease":lease}),
                    &mut checked,
                )?;
            }
            {
                let mut cleanup = locked(&server.cleanup)?;
                if cleanup.elapsed() >= Duration::from_secs(10) {
                    engine.operation(&json!({"op":"cleanup","threadId":thread}), &mut checked)?;
                    *cleanup = Instant::now();
                }
            }
            let Some(work) = locked(&server.queue)?.pop_front() else {
                return Ok(Value::Null);
            };
            checked.cancellation = Some(work.cancellation.clone());
            let invocation = json!({"op":"execute","threadId":thread,"lease":work.wire["leaseId"],"request":work.wire["request"]});
            let result = engine
                .operation(&invocation, &mut checked)
                .unwrap_or_else(|e| Server::failure(&e.message));
            loop {
                let invocation = {
                    let mut pending = locked(&context.deferred)?;
                    if pending.is_empty() {
                        None
                    } else {
                        Some(pending.remove(0))
                    }
                };
                let Some(invocation) = invocation else { break };
                let _ = engine.operation(&invocation, &mut checked);
            }
            if work.cancellation.check().is_err() {
                checked.cancellation = None;
                engine.operation(
                    &json!({"op":"abandon","threadId":thread,"lease":work.wire["leaseId"]}),
                    &mut checked,
                )?;
            }
            let _ = work.reply.send(result);
            Ok(Value::Null)
        }
        _ => Err(RuntimeError::argument(
            "Unknown managed transport operation.",
        )),
    }
}
pub fn catalogs(request: &Value) -> Result<Value> {
    if request["op"] == "catalogs.verify" {
        studio_runtime::runtime_catalog::verify_target(
            &request["catalog"],
            &Path::new(text(request, "gameDirectory")).join(".runtime-location"),
        )?;
        return Ok(Value::Null);
    }
    let directory = Path::new(text(request, "bindingDirectory"));
    let mut files = std::fs::read_dir(directory)
        .map_err(|e| {
            RuntimeError::invalid(format!("No helper runtime bindings are installed: {e}"))
        })?
        .filter_map(|entry| entry.ok())
        .map(|entry| entry.path())
        .filter(|p| {
            p.file_name()
                .is_some_and(|name| name.to_string_lossy().ends_with(".runtime.json"))
        })
        .collect::<Vec<_>>();
    files.sort();
    if files.is_empty() || files.len() > 32 {
        return Err(RuntimeError::argument(
            "Install between one and 32 helper runtime bindings.",
        ));
    }
    let mut result = Vec::new();
    for path in files {
        let file = std::fs::File::open(path).map_err(|e| RuntimeError::invalid(e.to_string()))?;
        if file
            .metadata()
            .map_err(|e| RuntimeError::invalid(e.to_string()))?
            .len()
            > 128 * 1024 * 1024
        {
            return Err(RuntimeError::argument(
                "A helper binding exceeds its size limit.",
            ));
        }
        let mut bytes = Vec::new();
        file.take(128 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|e| RuntimeError::invalid(e.to_string()))?;
        let catalog = canonical(
            serde_json::from_slice(&bytes).map_err(|e| RuntimeError::argument(e.to_string()))?,
        );
        if catalog["runtime"] != request["runtime"] {
            return Err(RuntimeError::argument(
                "The installed binding targets a different runtime.",
            ));
        }
        studio_runtime::runtime_catalog::verify_target(
            &catalog,
            &Path::new(text(request, "gameDirectory")).join(".runtime-location"),
        )?;
        result.push(catalog);
    }
    Ok(json!(result))
}
