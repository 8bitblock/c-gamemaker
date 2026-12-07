use crate::{Result, array, assets, files, io, string, validation};
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
};
const MAXIMUM: u64 = 8 * 1024 * 1024;
fn directory(args: &Value) -> Result<PathBuf> {
    let root = io::absolute(Path::new(string(args, "root")?))?;
    let directory = root
        .join("published")
        .join(validation::identity(args, "id")?.to_string());
    io::no_links(&directory)?;
    Ok(directory)
}
pub fn publish(args: &Value) -> Result<Value> {
    let mut profile = args["profile"].clone();
    validation::profile(&profile, true)?;
    let id = validation::identity(&profile, "id")?;
    let directory = directory(&json!({"root":args["root"],"id":id.to_string()}))?;
    fs::create_dir_all(&directory).map_err(|e| e.to_string())?;
    let _lock = io::lock(&directory.join("publication.lock"))?;
    let path = directory.join("trainer.json");
    if path.exists() {
        load_path(&directory, id)?;
    }
    let selected = array(&profile, "files")?
        .iter()
        .filter(|f| {
            f["includeInNextBuild"].as_bool() == Some(true)
                && f["builderOnly"].as_bool() != Some(true)
        })
        .cloned()
        .collect::<Vec<_>>();
    profile["files"] = files::copy(
        &selected,
        &directory
            .join("files")
            .join(uuid::Uuid::new_v4().simple().to_string()),
    )?;
    let mut adapters = Vec::new();
    for adapter in array(&profile, "adapters")? {
        adapters.push(assets::copy_adapter(
            adapter,
            &directory
                .join("adapters")
                .join(uuid::Uuid::new_v4().simple().to_string()),
        )?);
    }
    profile["adapters"] = json!(adapters);
    if let Some(icon) = profile["iconPath"].as_str().filter(|p| !p.is_empty()) {
        let (extension, bytes) = assets::icon(Path::new(icon))?;
        let icon = directory.join(format!(
            "icon-{}.{}",
            uuid::Uuid::new_v4().simple(),
            extension
        ));
        io::atomic_write(&icon, &bytes, None)?;
        profile["iconPath"] = json!(icon);
    }
    for control in profile["controls"].as_array_mut().unwrap() {
        control["recipe"]["sessionId"] = Value::Null;
    }
    let snapshot = json!({"schemaVersion":validation::required_schema(&profile),"profile":profile,"publishedAt":assets::now()});
    let bytes = serde_json::to_vec_pretty(&snapshot).map_err(|e| e.to_string())?;
    if bytes.len() as u64 > MAXIMUM {
        return Err("Published trainer exceeds 8 MB.".into());
    }
    let backup = directory.join("trainer.json.bak");
    io::atomic_write(&path, &bytes, path.exists().then_some(backup.as_path()))?;
    Ok(snapshot)
}
pub fn load(args: &Value) -> Result<Value> {
    let directory = directory(args)?;
    load_path(&directory, validation::identity(args, "id")?)
}
fn load_path(directory: &Path, id: uuid::Uuid) -> Result<Value> {
    let bytes = io::read_bounded(&directory.join("trainer.json"), MAXIMUM)?;
    let mut value: Value = serde_json::from_slice(&bytes).map_err(|e| e.to_string())?;
    validation::normalize_profile(&mut value["profile"]);
    if !matches!(value["schemaVersion"].as_u64(), Some(1..=3))
        || validation::identity(&value["profile"], "id")? != id
        || !value["publishedAt"].is_string()
    {
        return Err("Published trainer schema or identity is invalid.".into());
    }
    let profile = &value["profile"];
    validation::published_snapshot(profile)?;
    if let Some(icon) = profile["iconPath"].as_str().filter(|p| !p.is_empty()) {
        let icon = io::absolute(Path::new(icon))?;
        if icon.parent() != Some(directory) {
            return Err("Published icon points outside its trainer folder.".into());
        }
        io::no_links(&icon)?;
    }
    for file in array(profile, "files")? {
        let path = io::absolute(Path::new(string(file, "storedPath")?))?;
        if !path.starts_with(directory)
            || file["includeInNextBuild"].as_bool() != Some(true)
            || file["builderOnly"].as_bool() == Some(true)
        {
            return Err(
                "Published files must be selected runtime assets inside their trainer folder."
                    .into(),
            );
        }
        files::verify(file)?;
    }
    for adapter in array(profile, "adapters")? {
        let path = io::absolute(Path::new(string(adapter, "assetRoot")?))?;
        if !path.starts_with(directory) {
            return Err("Published adapter assets point outside their trainer folder.".into());
        }
        assets::verify_adapter(adapter)?;
    }
    Ok(value)
}
pub fn list(args: &Value) -> Result<Value> {
    let root = io::absolute(Path::new(string(args, "root")?))?.join("published");
    io::no_links(&root)?;
    let mut snapshots = Vec::new();
    let mut warnings = Vec::new();
    if root.exists() {
        for item in fs::read_dir(&root).map_err(|e| e.to_string())? {
            let item = item.map_err(|e| e.to_string())?;
            if !item.file_type().map_err(|e| e.to_string())?.is_dir() {
                continue;
            }
            let name = item.file_name().to_string_lossy().into_owned();
            let Ok(id) = uuid::Uuid::parse_str(&name) else {
                warnings.push(format!(
                    "Ignored an unrecognized publication folder: {name}. Its files were preserved."
                ));
                continue;
            };
            if !item.path().join("trainer.json").exists() {
                continue;
            }
            match load_path(&item.path(), id) {
                Ok(v) => snapshots.push(v),
                Err(e) => warnings.push(format!("Trainer {name}: {e}")),
            }
        }
    }
    snapshots.sort_by_key(|s| {
        s["profile"]["displayName"]
            .as_str()
            .unwrap_or_default()
            .to_lowercase()
    });
    Ok(json!({"snapshots":snapshots,"warnings":warnings}))
}
pub fn unpublish(args: &Value) -> Result<Value> {
    let directory = directory(args)?;
    let path = directory.join("trainer.json");
    if !path.exists() {
        return Ok(json!({"success":true,"message":"Trainer is already unpublished."}));
    }
    let _lock = io::lock(&directory.join("publication.lock"))?;
    load_path(&directory, validation::identity(args, "id")?)?;
    fs::rename(
        path,
        directory.join(format!(
            "trainer.unpublished.{}.json",
            uuid::Uuid::new_v4().simple()
        )),
    )
    .map_err(|e| e.to_string())?;
    Ok(
        json!({"success":true,"message":"Trainer unpublished. Its saved snapshot and icons were preserved."}),
    )
}
