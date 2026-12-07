//! Rust-owned in-process managed helper runtime. CLR calls are supplied through
//! a synchronous primitive callback; game-thread work and all policy stay here.
mod engine;
mod ffi;
#[cfg(windows)]
mod provider;
#[cfg(windows)]
mod server;
use engine::{Engine, text};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicU64, Ordering},
    },
};
use studio_runtime::{Broker, Result, RuntimeError};

pub(crate) struct Context {
    engine: Mutex<Engine>,
    deferred: Mutex<Vec<Value>>,
    #[cfg(windows)]
    server: Mutex<Option<Arc<server::Server>>>,
}
#[derive(Default)]
pub struct ManagedTarget {
    next: AtomicU64,
    contexts: Mutex<HashMap<u64, Arc<Context>>>,
}
fn locked<T>(mutex: &Mutex<T>) -> Result<std::sync::MutexGuard<'_, T>> {
    mutex
        .lock()
        .map_err(|_| RuntimeError::invalid("The managed target state was interrupted."))
}
pub(crate) struct DeferredBroker<'a> {
    context: &'a Context,
    inner: &'a mut dyn Broker,
}
impl Broker for DeferredBroker<'_> {
    fn call(&mut self, mut request: Value) -> Result<Value> {
        if request["op"] == "scope.end" {
            let queued = locked(&self.context.deferred)?;
            let keep = request["keep"]
                .as_array_mut()
                .ok_or_else(|| RuntimeError::invalid("Invalid CLR root retention set."))?;
            keep.extend(
                queued
                    .iter()
                    .filter_map(|call| call["instance"]["id"].as_u64())
                    .map(|id| json!(id)),
            );
        }
        self.inner.call(request)
    }
}
impl ManagedTarget {
    pub fn dispatch(&self, request: Value, broker: &mut dyn Broker) -> Result<Value> {
        let operation = text(&request, "op");
        #[cfg(windows)]
        if matches!(operation, "catalogs.load" | "catalogs.verify") {
            return server::catalogs(&request);
        }
        #[cfg(windows)]
        if operation.starts_with("provider.") {
            return provider::dispatch(&request, broker);
        }
        if operation.starts_with("contract.") {
            return contracts(&request);
        }
        if operation == "create" {
            let catalogs = request["catalogs"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("Runtime catalogs are required."))?;
            let context = Arc::new(Context {
                engine: Mutex::new(Engine::new(catalogs, request["hooks"] == true)?),
                deferred: Mutex::new(Vec::new()),
                #[cfg(windows)]
                server: Mutex::new(None),
            });
            let id = self.next.fetch_add(1, Ordering::Relaxed) + 1;
            locked(&self.contexts)?.insert(id, context);
            return Ok(json!({"context":id}));
        }
        let context_id = request["context"]
            .as_u64()
            .ok_or_else(|| RuntimeError::argument("The managed runtime context is missing."))?;
        let context = locked(&self.contexts)?
            .get(&context_id)
            .cloned()
            .ok_or_else(|| RuntimeError::invalid("The managed runtime context has closed."))?;
        #[cfg(windows)]
        if operation.starts_with("server.") {
            return server::dispatch(&context, &request, broker);
        }
        // Harmony may call back synchronously from MethodInfo.Invoke. Queue that
        // exact invocation until the current native operation releases its borrow.
        // Never run it on a different thread or replay the original game method.
        let mut engine = match context.engine.try_lock() {
            Ok(engine) => engine,
            Err(std::sync::TryLockError::WouldBlock) if operation == "hook" => {
                locked(&context.deferred)?.push(request);
                return Ok(Value::Null);
            }
            Err(_) => {
                return Err(RuntimeError::invalid(
                    "Concurrent managed operations are not permitted on the game dispatcher.",
                ));
            }
        };
        let mut broker = DeferredBroker {
            context: &context,
            inner: broker,
        };
        if operation == "addCatalogs" {
            engine.add_catalogs(
                request["catalogs"]
                    .as_array()
                    .ok_or_else(|| RuntimeError::argument("Runtime catalogs are required."))?,
            )?;
            return Ok(Value::Null);
        }
        if operation == "reload" {
            engine.reload(
                request["catalogs"]
                    .as_array()
                    .ok_or_else(|| RuntimeError::argument("Runtime catalogs are required."))?,
                &mut broker,
            )?;
            return Ok(Value::Null);
        }
        let result = engine.operation(&request, &mut broker);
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
            let _ = engine.operation(&invocation, &mut broker);
        }
        drop(engine);
        if operation == "dispose" {
            locked(&self.contexts)?.remove(&context_id);
        }
        result
    }
}
fn contracts(request: &Value) -> Result<Value> {
    let value = &request["value"];
    Ok(match text(request, "op") {
        "contract.memberId" => json!(studio_runtime::runtime_catalog::member_id(value)?),
        "contract.bindingId" => json!(studio_runtime::runtime_catalog::binding_id(value)?),
        "contract.catalog" => {
            studio_runtime::runtime_catalog::validate(value)?;
            Value::Null
        }
        "contract.request" => {
            studio_runtime::validate_runtime_request(value)
                .map_err(|e| RuntimeError::argument(e.message))?;
            Value::Null
        }
        "contract.value" => {
            studio_runtime::validate_runtime_value(value)?;
            Value::Null
        }
        "contract.hash" => json!(value.as_str().is_some_and(studio_target_common::valid_hash)),
        "contract.barotrauma" => json!(value.as_str().is_some_and(|value| {
            studio_runtime::runtime_catalog::BAROTRAUMA
                .iter()
                .any(|h| h.eq_ignore_ascii_case(value))
        })),
        "contract.relative" => json!(value.as_str().is_some_and(|path| {
            !path.trim().is_empty()
                && path.encode_utf16().count() <= 240
                && !path
                    .chars()
                    .any(|c| c.is_control() || matches!(c, ':' | '\\'))
                && path.split('/').all(|part| {
                    !part.is_empty()
                        && part != "."
                        && part != ".."
                        && !part
                            .chars()
                            .any(|c| matches!(c, '*' | '?' | '"' | '<' | '>' | '|'))
                })
        })),
        "contract.signature" => {
            let bounded = |v: &Value, max| {
                v.as_str().is_some_and(|s| {
                    !s.trim().is_empty()
                        && s.encode_utf16().count() <= max
                        && !s.chars().any(char::is_control)
                })
            };
            json!(
                bounded(&value["module"], 256)
                    && !text(value, "module").contains(['/', '\\', ':'])
                    && bounded(&value["declaringType"], 2048)
                    && bounded(&value["name"], 512)
                    && bounded(&value["valueType"], 4096)
                    && matches!(text(value, "kind"), "Field" | "Method")
                    && value["parameterTypes"]
                        .as_array()
                        .is_some_and(|args| args.len() <= 16
                            && args.iter().all(|v| bounded(v, 4096))
                            && (value["kind"] != "Field" || args.is_empty()))
            )
        }
        _ => {
            return Err(RuntimeError::argument(
                "Unknown native runtime contract operation.",
            ));
        }
    })
}
pub(crate) fn global() -> &'static ManagedTarget {
    static TARGET: OnceLock<ManagedTarget> = OnceLock::new();
    TARGET.get_or_init(ManagedTarget::default)
}

/// Normalize DTO property casing for the original Newtonsoft wire contract.
/// Dictionary/component keys remain case-sensitive and are never transformed.
pub(crate) fn canonical(value: Value) -> Value {
    match value {
        Value::Array(items) => Value::Array(items.into_iter().map(canonical).collect()),
        Value::Object(object) => {
            let mut result = serde_json::Map::new();
            for (key, value) in object {
                let normalized = key
                    .chars()
                    .next()
                    .map(|c| c.to_ascii_lowercase().to_string() + &key[c.len_utf8()..])
                    .unwrap_or(key);
                let value = if normalized == "components" {
                    value
                } else {
                    canonical(value)
                };
                result.insert(normalized, value);
            }
            Value::Object(result)
        }
        other => other,
    }
}
