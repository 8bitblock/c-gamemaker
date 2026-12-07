use crate::{Result, array, io, string, validation};
use serde_json::{Value, json};
use std::{collections::HashSet, fs, path::Path};
fn normalize(path: &str) -> Result<Option<String>> {
    if path.trim().is_empty() {
        return Ok(None);
    }
    if !Path::new(path).is_absolute()
        || !Path::new(path)
            .extension()
            .is_some_and(|x| x.eq_ignore_ascii_case("exe"))
    {
        return Err("Choose an absolute portable output path ending in .exe.".into());
    }
    Ok(Some(
        io::absolute(Path::new(path))?
            .to_string_lossy()
            .into_owned(),
    ))
}
fn validate(request: &Value) -> Result<()> {
    validation::identity(request, "bundleId")?;
    let ids = array(request, "projectIds")?;
    let mut seen = HashSet::new();
    if ids.len() > 1024 || string(request, "outputPath")?.len() > 32768 {
        return Err("Invalid portable build selection.".into());
    }
    for id in ids {
        let id = uuid::Uuid::parse_str(id.as_str().ok_or("Invalid selected project")?)
            .map_err(|e| e.to_string())?;
        if id.is_nil() || !seen.insert(id) {
            return Err("Invalid or duplicate portable project identity.".into());
        }
    }
    if !request["selectedFileIds"].is_null() {
        let selections = request["selectedFileIds"]
            .as_object()
            .ok_or("Invalid file selection")?;
        if selections.len() != ids.len() {
            return Err("File selections must cover all selected projects.".into());
        }
        for (project, files) in selections {
            if !ids.contains(&json!(project)) {
                return Err("Unexpected selected project.".into());
            }
            let mut seen = HashSet::new();
            let files = files.as_array().ok_or("Invalid selected file list")?;
            if files.len() > 512 {
                return Err("Too many selected files.".into());
            }
            for id in files {
                let id = uuid::Uuid::parse_str(id.as_str().ok_or("Invalid file identity")?)
                    .map_err(|e| e.to_string())?;
                if id.is_nil() || !seen.insert(id) {
                    return Err("Invalid or duplicate selected file identity.".into());
                }
            }
        }
    }
    normalize(string(request, "outputPath")?)?;
    Ok(())
}
fn read(path: &Path) -> Result<Option<Value>> {
    if !path.exists() {
        return Ok(None);
    }
    let value: Value =
        serde_json::from_slice(&io::read_bounded(path, 256 * 1024)?).map_err(|e| e.to_string())?;
    if value["schemaVersion"] != 1 {
        return Err(
            "Portable settings use an unsupported schema; the original was preserved.".into(),
        );
    }
    validate(&value["settings"])?;
    if let Some(ids) = value["outputBundleIds"].as_object() {
        let mut seen = HashSet::new();
        if ids.len() > 256 {
            return Err("Too many remembered portable output identities.".into());
        }
        for (path, id) in ids {
            if normalize(path)?.as_deref() != Some(path.as_str())
                || !seen.insert(path.to_lowercase())
                || uuid::Uuid::parse_str(id.as_str().ok_or("Invalid output identity")?)
                    .map_err(|e| e.to_string())?
                    .is_nil()
            {
                return Err("Invalid remembered portable output identity.".into());
            }
        }
        if let Some(output) = normalize(string(&value["settings"], "outputPath")?)?
            && let Some(id) = ids
                .iter()
                .find(|(key, _)| key.eq_ignore_ascii_case(&output))
                .map(|(_, v)| v)
            && id != &value["settings"]["bundleId"]
        {
            return Err("Portable output identity does not match its settings.".into());
        }
    }
    Ok(Some(value))
}
pub fn dispatch(operation: &str, args: &Value) -> Result<Value> {
    let root = io::absolute(Path::new(string(args, "root")?))?;
    io::no_links(&root)?;
    let path = root.join("portable-build.json");
    if operation == "portable.settings.load" {
        return Ok(read(&path)?.map(|v|v["settings"].clone()).unwrap_or_else(||json!({"bundleId":uuid::Uuid::new_v4().to_string(),"projectIds":[],"outputPath":"","selectedFileIds":null})));
    }
    if operation != "portable.settings.save" {
        return Err("Unknown settings operation.".into());
    }
    let mut settings = args["settings"].clone();
    validate(&settings)?;
    fs::create_dir_all(&root).map_err(|e| e.to_string())?;
    let _lock = io::lock(&root.join("portable-build.json.lock"))?;
    let previous = read(&path)?;
    let mut identities = previous
        .as_ref()
        .and_then(|v| v["outputBundleIds"].as_object())
        .cloned()
        .unwrap_or_default();
    if let Some(previous) = previous
        && let Some(output) = normalize(string(&previous["settings"], "outputPath")?)?
        && !identities.keys().any(|k| k.eq_ignore_ascii_case(&output))
    {
        identities.insert(output, previous["settings"]["bundleId"].clone());
    }
    if let Some(output) = normalize(string(&settings, "outputPath")?)? {
        let id = match identities
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(&output))
        {
            Some((_, id)) => id.clone(),
            None => {
                if identities.len() >= 256 {
                    return Err(
                        "The builder remembers 256 output identities; choose an existing output."
                            .into(),
                    );
                }
                let id = if identities.is_empty() {
                    settings["bundleId"].clone()
                } else {
                    json!(uuid::Uuid::new_v4().to_string())
                };
                identities.insert(output.clone(), id.clone());
                id
            }
        };
        settings["bundleId"] = id;
        settings["outputPath"] = json!(output);
    }
    let bytes = serde_json::to_vec(
        &json!({"schemaVersion":1,"settings":settings,"outputBundleIds":identities}),
    )
    .map_err(|e| e.to_string())?;
    if bytes.len() > 256 * 1024 {
        return Err("Portable settings exceed 256 KB.".into());
    }
    let backup = root.join("portable-build.json.bak");
    io::atomic_write(&path, &bytes, path.exists().then_some(backup.as_path()))?;
    Ok(settings)
}
