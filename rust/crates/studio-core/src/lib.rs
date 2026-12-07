mod bridge;
mod runtime;
pub mod shortcuts;
pub use bridge::{Bridge, RpcEvent, encode_request};
pub use runtime::{RuntimePaths, default_data_root, import_library};

pub fn label(value: &serde_json::Value, key: &str) -> String {
    value
        .get(key)
        .and_then(serde_json::Value::as_str)
        .unwrap_or_default()
        .to_owned()
}
