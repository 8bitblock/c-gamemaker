//! Native helper execution engines shared by the C ABI and the Rust service host.
//! Managed callbacks expose transport/CLR primitives; they do not choose operations.

mod apex_facade;
mod engine_facades;
mod ffi;
mod numbers;
mod recipes;
mod runtime;
pub use runtime::{
    validate_request as validate_runtime_request, validate_value as validate_runtime_value,
};
pub mod adapters;
pub use adapters::{
    arguments as adapter_arguments, result as adapter_result, validate as adapter_validate,
};
#[cfg(windows)]
mod asset_io;
pub mod memory;
mod pointers;
mod scanner;
mod signature;
#[cfg(windows)]
pub use asset_io::fingerprint as build_fingerprint;
#[cfg(windows)]
mod adapter_sessions;
#[cfg(windows)]
mod attached_fields;
#[cfg(windows)]
mod compare_write;
#[cfg(windows)]
mod helper_client;
#[cfg(windows)]
mod injection;
#[cfg(windows)]
mod managed;
#[cfg(windows)]
mod native_clients;
mod native_contracts;
#[cfg(windows)]
mod pipe;
#[cfg(windows)]
pub mod providers;
#[cfg(windows)]
mod runtime_attach;
#[cfg(windows)]
pub mod runtime_catalog;
#[cfg(windows)]
mod runtime_setup;
#[cfg(windows)]
mod stopped;
#[cfg(windows)]
mod transactions;
#[cfg(windows)]
pub use transactions::main as transaction_worker_main;
#[cfg(windows)]
mod native_target;
#[cfg(windows)]
mod scripts;
#[cfg(windows)]
pub use scripts::ScriptPreparer;
pub mod overlay;
#[cfg(windows)]
pub use overlay::WindowTracker;
pub use overlay::{DrawingGate, validate_drawing_frame};
#[cfg(windows)]
mod maker_memory;
#[cfg(windows)]
mod session;
#[cfg(windows)]
pub use session::{RuntimeEvent, Session};
#[cfg(windows)]
pub mod windows;

pub use numbers::{Number, NumberKind, validate_recipe};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
};

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct RuntimeError {
    pub kind: String,
    pub message: String,
    #[serde(
        default,
        rename = "callbackId",
        skip_serializing_if = "Option::is_none"
    )]
    pub callback_id: Option<u64>,
}
impl RuntimeError {
    pub fn new(kind: &str, message: impl Into<String>) -> Self {
        Self {
            kind: kind.into(),
            message: message.into(),
            callback_id: None,
        }
    }
    pub fn argument(message: impl Into<String>) -> Self {
        Self::new("argument", message)
    }
    pub fn invalid(message: impl Into<String>) -> Self {
        Self::new("invalid", message)
    }
}
impl std::fmt::Display for RuntimeError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(&self.message)
    }
}
impl std::error::Error for RuntimeError {}
impl From<&str> for RuntimeError {
    fn from(message: &str) -> Self {
        Self::argument(message)
    }
}
impl From<String> for RuntimeError {
    fn from(message: String) -> Self {
        Self::argument(message)
    }
}
pub type Result<T> = std::result::Result<T, RuntimeError>;

pub trait Broker {
    /// Performs one requested primitive exactly once. Mutation callbacks must never retry.
    fn call(&mut self, request: Value) -> Result<Value>;
}

#[derive(Clone, Default)]
struct Context {
    config: Value,
    target: Option<Value>,
}
#[derive(Clone, Default)]
pub struct Engine {
    contexts: Arc<Mutex<HashMap<u64, Context>>>,
    sequence: Arc<AtomicU64>,
}
impl Engine {
    pub fn dispatch(&self, request: Value, broker: &mut dyn Broker) -> Result<Value> {
        match text(&request, "op")? {
            "context.create" => {
                let config = request.get("config").cloned().ok_or_else(|| {
                    RuntimeError::argument("A runtime context configuration is required.")
                })?;
                let mut contexts = self
                    .contexts
                    .lock()
                    .map_err(|_| RuntimeError::invalid("Runtime context state was interrupted."))?;
                if contexts.len() >= 65_536 {
                    return Err(RuntimeError::invalid("Too many live helper contexts."));
                }
                let id = self.sequence.fetch_add(1, Ordering::Relaxed) + 1;
                contexts.insert(
                    id,
                    Context {
                        config,
                        target: None,
                    },
                );
                Ok(json!(id))
            }
            "context.destroy" => {
                self.contexts
                    .lock()
                    .map_err(|_| RuntimeError::invalid("Runtime context state was interrupted."))?
                    .remove(&context_id(&request)?);
                Ok(Value::Null)
            }
            "number.check" => {
                let value = Number::parse(text(&request, "type")?, text(&request, "value")?)?;
                if value.kind() == NumberKind::Bool {
                    return Err(RuntimeError::new(
                        "unsupported",
                        "Helpers support integer and floating-point value types.",
                    ));
                }
                Ok(json!(value.text()))
            }
            "recipe.validate" => validate_recipe(&request["recipe"]),
            "native.verify" => self.verify_native(context_id(&request)?, broker),
            name if name.starts_with("native.facade.") || name.starts_with("native.validate.") => {
                engine_facades::execute(self, &request, broker)
            }
            name if name.starts_with("apex.") => apex_facade::execute(self, &request, broker),
            "direct.recipe" => {
                recipes::managed_recipe(&request["recipe"], request["slot"].as_i64().unwrap_or(-1))
            }
            "direct.read" | "direct.write" | "direct.collection" => {
                recipes::direct(&request, broker)
            }
            "recipe.read"
            | "recipe.set"
            | "recipe.add"
            | "recipe.toggle"
            | "recipe.freeze"
            | "recipe.inspect"
            | "recipe.generic.read"
            | "recipe.generic.set" => recipes::execute(self, &request, broker),
            name if name.starts_with("runtime.") || name.starts_with("value.") => {
                runtime::execute(self, &request, broker)
            }
            name => Err(RuntimeError::argument(format!(
                "Unknown native runtime operation: {name}"
            ))),
        }
    }

    fn config(&self, id: u64) -> Result<Value> {
        self.contexts
            .lock()
            .map_err(|_| RuntimeError::invalid("Runtime context state was interrupted."))?
            .get(&id)
            .map(|context| context.config.clone())
            .ok_or_else(|| RuntimeError::invalid("The helper context has expired."))
    }

    fn verify_native(&self, id: u64, broker: &mut dyn Broker) -> Result<Value> {
        let binding = self.config(id)?;
        cancel(broker)?;
        let current = broker.call(json!({"op":"native.target","request":{"expectedModule":binding["module"],"expectedSha256":binding["hash"],"expectedPointerSize":binding["pointerSize"]}}))?;
        cancel(broker)?;
        if current["pointerSize"] != binding["pointerSize"]
            || current["imageSize"] != binding["imageSize"]
            || unsigned(&current["baseAddress"])? == 0
            || current["sessionId"].as_str().is_none_or(empty_guid)
            || current["processId"].as_i64().unwrap_or(0) <= 0
        {
            return Err(RuntimeError::invalid(
                "The broker returned a different native target identity.",
            ));
        }
        let mut contexts = self
            .contexts
            .lock()
            .map_err(|_| RuntimeError::invalid("Runtime context state was interrupted."))?;
        let context = contexts
            .get_mut(&id)
            .ok_or_else(|| RuntimeError::invalid("The helper context has expired."))?;
        if context
            .target
            .as_ref()
            .is_some_and(|previous| previous != &current)
        {
            return Err(RuntimeError::invalid(
                "This helper belongs to an earlier game attachment. Start the script again.",
            ));
        }
        context.target = Some(current.clone());
        Ok(current)
    }
}
fn empty_guid(value: &str) -> bool {
    value.is_empty()
        || value
            .chars()
            .filter(|character| *character != '-')
            .all(|character| character == '0')
}
fn cancel(broker: &mut dyn Broker) -> Result<()> {
    broker.call(json!({"op":"cancel"})).map(|_| ())
}
fn text<'a>(value: &'a Value, name: &str) -> Result<&'a str> {
    value[name]
        .as_str()
        .ok_or_else(|| RuntimeError::argument(format!("Missing runtime {name}.")))
}
fn context_id(value: &Value) -> Result<u64> {
    unsigned(&value["context"])
}
fn unsigned(value: &Value) -> Result<u64> {
    value
        .as_u64()
        .or_else(|| value.as_str().and_then(|text| text.parse().ok()))
        .ok_or_else(|| RuntimeError::argument("An unsigned integer is required."))
}
