use crate::{Result, array, io, string, validation};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
};
const MAX_LIBRARY: u64 = 256 * 1024 * 1024;
pub const CONFLICT: &str = "The project library changed in another window or process. Reload the project library before saving; your saved files and backup were preserved.";
fn root(args: &Value) -> Result<PathBuf> {
    let root = io::absolute(Path::new(string(args, "root")?))?;
    io::no_links(&root)?;
    fs::create_dir_all(&root).map_err(|e| e.to_string())?;
    Ok(root)
}
fn current(path: &Path) -> Result<Option<Vec<u8>>> {
    if path.exists() {
        Ok(Some(io::read_bounded(path, MAX_LIBRARY)?))
    } else {
        Ok(None)
    }
}
fn revision(bytes: &Option<Vec<u8>>) -> Value {
    bytes
        .as_ref()
        .map_or(Value::Null, |v| Value::String(io::hash(v)))
}
fn parse(bytes: &[u8]) -> Result<Value> {
    let mut value: Value = serde_json::from_slice(bytes)
        .map_err(|_| "Project library is damaged. The original file was preserved.".to_string())?;
    validation::normalize_document(&mut value);
    validation::document(&value)?;
    Ok(value)
}
pub fn load(args: &Value) -> Result<Value> {
    let root = root(args)?;
    let _lock = io::lock(&root.join("profiles.lock"))?;
    let bytes = current(&root.join("profiles.json"))?;
    let document = match &bytes {
        Some(v) => parse(v)?,
        None => json!({"schemaVersion":1,"profiles":[]}),
    };
    Ok(json!({"document":document,"revision":revision(&bytes)}))
}
pub fn save(args: &Value) -> Result<Value> {
    let mut document = args["document"].clone();
    validation::normalize_document(&mut document);
    validation::document(&document)?;
    let schema = array(&document, "profiles")?
        .iter()
        .map(validation::required_schema)
        .max()
        .unwrap_or(1)
        .max(document["schemaVersion"].as_u64().unwrap_or(1));
    document["schemaVersion"] = json!(schema);
    let root = root(args)?;
    let _lock = io::lock(&root.join("profiles.lock"))?;
    let path = root.join("profiles.json");
    let bytes = current(&path)?;
    if let Some(bytes) = &bytes {
        parse(bytes)?;
    }
    if revision(&bytes) != args["revision"] {
        return Err(CONFLICT.into());
    }
    let output = serde_json::to_vec_pretty(&document).map_err(|e| e.to_string())?;
    if output.len() as u64 > MAX_LIBRARY {
        return Err("Project library exceeds its size limit.".into());
    }
    // The helper's cache pointer is finalized under the same lock as the library.
    let finalization = args.get("finalization").filter(|v| !v.is_null());
    let backup = root.join("profiles.json.bak");
    let previous_backup = if finalization.is_some() {
        current(&backup)?
    } else {
        None
    };
    if bytes.as_deref() != Some(output.as_slice()) {
        io::atomic_write(&path, &output, bytes.as_ref().map(|_| backup.as_path()))?;
    }
    if let Some(finalize) = finalization {
        let result = (|| {
            let relative = string(finalize, "relativePath")?;
            if !relative.starts_with("helpers/") || !relative.ends_with("/current.json") {
                return Err("Invalid helper transaction pointer.".into());
            }
            let target = io::asset_path(&root, relative)?;
            let encoded = serde_json::to_vec(&finalize["manifest"]).map_err(|e| e.to_string())?;
            io::atomic_write(&target, &encoded, None)
        })();
        if let Err(error) = result {
            if current(&path)?.as_deref() != Some(output.as_slice()) {
                return Err(format!(
                    "{error}; rollback refused because the library changed."
                ));
            }
            if let Some(old) = bytes.as_ref() {
                io::atomic_write(&path, old, None)?;
            } else {
                fs::remove_file(&path).map_err(|e| e.to_string())?;
            }
            if let Some(old) = previous_backup {
                io::atomic_write(&backup, &old, None)?;
            } else if backup.exists() {
                fs::remove_file(&backup).map_err(|e| e.to_string())?;
            }
            return Err(error);
        }
    }
    Ok(json!({"document":document,"revision":io::hash(&output)}))
}
pub fn backup(args: &Value) -> Result<Value> {
    let root = root(args)?;
    let _lock = io::lock(&root.join("profiles.lock"))?;
    let path = root.join("profiles.json.bak");
    let bytes = io::read_bounded(&path, MAX_LIBRARY)?;
    parse(&bytes)?;
    Ok(json!({"sourcePath":path,"bytes":STANDARD.encode(bytes)}))
}
pub fn restore(args: &Value) -> Result<Value> {
    let root = root(args)?;
    let _lock = io::lock(&root.join("profiles.lock"))?;
    let backup = root.join("profiles.json.bak");
    let bytes = if args["snapshot"].is_null() {
        io::read_bounded(&backup, MAX_LIBRARY)?
    } else {
        if io::absolute(Path::new(string(&args["snapshot"], "sourcePath")?))? != backup {
            return Err("The backup belongs to a different library.".into());
        }
        let bytes = STANDARD
            .decode(string(&args["snapshot"], "bytes")?)
            .map_err(|e| e.to_string())?;
        if bytes.len() as u64 > MAX_LIBRARY {
            return Err("Backup exceeds its size limit.".into());
        }
        bytes
    };
    let document = parse(&bytes)?;
    let path = root.join("profiles.json");
    let preserved = root.join(format!(
        "profiles.before-restore.{}.json",
        uuid::Uuid::new_v4().simple()
    ));
    io::atomic_write(&path, &bytes, path.exists().then_some(preserved.as_path()))?;
    Ok(json!({"document":document,"revision":io::hash(&bytes)}))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn library() -> PathBuf {
        std::env::temp_dir().join(format!("studio-native-storage-{}", uuid::Uuid::new_v4()))
    }
    #[test]
    fn concurrent_revision_preserves_newer_library_and_backup() {
        let root = library();
        let first = load(&json!({"root":root})).unwrap();
        let saved =
            save(&json!({"root":root,"document":first["document"],"revision":null})).unwrap();
        let bytes = fs::read(root.join("profiles.json")).unwrap();
        assert_eq!(
            save(&json!({"root":root,"document":first["document"],"revision":null})).unwrap_err(),
            CONFLICT
        );
        assert_eq!(bytes, fs::read(root.join("profiles.json")).unwrap());
        assert!(saved["revision"].is_string());
    }
    #[test]
    fn failed_helper_finalization_rolls_back_both_documents() {
        let root = library();
        let original = json!({"schemaVersion":1,"profiles":[]});
        let saved = save(&json!({"root":root,"document":original,"revision":null})).unwrap();
        let before = fs::read(root.join("profiles.json")).unwrap();
        let changed = json!({"schemaVersion":2,"profiles":[]});
        assert!(save(&json!({"root":root,"document":changed,"revision":saved["revision"],"finalization":{"relativePath":"../escape","manifest":{}}})).is_err());
        assert_eq!(before, fs::read(root.join("profiles.json")).unwrap());
        assert!(!root.join("profiles.json.bak").exists());
    }
    #[test]
    fn corrupt_or_newer_schema_is_never_replaced() {
        let root = library();
        fs::create_dir_all(&root).unwrap();
        let bytes = b"{\"schemaVersion\":99,\"profiles\":[]}";
        fs::write(root.join("profiles.json"), bytes).unwrap();
        assert!(load(&json!({"root":root})).is_err());
        assert!(save(&json!({"root":root,"document":{"schemaVersion":1,"profiles":[]},"revision":io::hash(bytes)})).is_err());
        assert_eq!(
            bytes,
            fs::read(root.join("profiles.json")).unwrap().as_slice()
        );
    }
}
