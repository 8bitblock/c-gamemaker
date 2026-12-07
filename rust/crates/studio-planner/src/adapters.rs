//! Shared native adapter contract validation lives with the execution engine.
use crate::util::Result;
use serde_json::Value;
pub use studio_runtime::adapters::safe_relative;
pub fn normalize(argument: &Value, value: &str) -> Result<String> {
    studio_runtime::adapters::normalize(argument, value).map_err(|e| e.to_string())
}
pub fn validate(adapter: &Value) -> Result<()> {
    studio_runtime::adapter_validate(adapter).map_err(|e| e.to_string())
}
pub fn arguments(adapter: &Value, request: &Value) -> Result<Value> {
    studio_runtime::adapter_arguments(adapter, request).map_err(|e| e.to_string())
}
pub fn result(adapter: &Value, command: &str, result: &Value) -> Result<()> {
    studio_runtime::adapter_result(adapter, command, result).map_err(|e| e.to_string())
}
