use crate::{Result, array, io, string, validation};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    fs,
    path::Path,
};
pub const MAX_FILE: u64 = 128 * 1024 * 1024;
pub const MAX_TOTAL: u64 = 512 * 1024 * 1024;

pub fn validate(files: &[Value]) -> Result<()> {
    if files.len() > 512 {
        return Err("Use at most 512 project files.".into());
    }
    let mut ids = HashSet::new();
    let mut names = HashSet::new();
    let mut aliases = HashMap::new();
    let mut total = 0;
    for file in files {
        let id = validation::identity(file, "id")?;
        let relative = string(file, "relativePath")?;
        let path = string(file, "storedPath")?;
        let size = file["size"].as_u64().ok_or("Invalid project file size")?;
        if !ids.insert(id)
            || !io::safe_relative(relative)
            || !names.insert(relative.replace('\\', "/").to_lowercase())
            || path.trim().is_empty()
            || path.len() > 4096
            || path.chars().any(char::is_control)
            || (!Path::new(path).is_absolute() && !io::safe_relative(path))
            || !validation::hash(string(file, "sha256")?)
            || size > MAX_FILE
        {
            return Err("Project files need distinct identities, safe names, bounded sizes, and SHA-256 hashes.".into());
        }
        total += size;
        if total > MAX_TOTAL {
            return Err("Project files exceed 512 MB in total.".into());
        }
        let references = array(file, "referenceAliases")?;
        if references.len() > 32 {
            return Err("Too many project file reference aliases.".into());
        }
        for alias in references
            .iter()
            .map(|v| v.as_str().ok_or("Invalid project reference".to_string()))
            .chain([Ok(relative), Ok(path)])
        {
            let alias = alias?;
            if alias.trim().is_empty() || alias.len() > 4096 || alias.chars().any(char::is_control)
            {
                return Err("Invalid project file reference.".into());
            }
            let key = alias.replace('\\', "/").to_lowercase();
            if let Some(previous) = aliases.insert(key, id)
                && previous != id
            {
                return Err(format!("Project file reference '{alias}' is ambiguous."));
            }
        }
    }
    Ok(())
}
pub fn verify(file: &Value) -> Result<()> {
    validate(std::slice::from_ref(file))?;
    let path = Path::new(string(file, "storedPath")?);
    if !path.is_absolute() {
        return Err("A project file must have an owned local path.".into());
    }
    io::no_links(path)?;
    let size = fs::metadata(path).map_err(|e| e.to_string())?.len();
    if Some(size) != file["size"].as_u64()
        || !io::file_hash(path, MAX_FILE)?.eq_ignore_ascii_case(string(file, "sha256")?)
    {
        return Err(format!(
            "Project file '{}' changed. Import it again before building.",
            string(file, "relativePath")?
        ));
    }
    Ok(())
}
pub fn import(args: &Value) -> Result<Value> {
    let original = io::absolute(Path::new(string(args, "source")?))?;
    let name = args["relativePath"]
        .as_str()
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .unwrap_or_else(|| {
            original
                .file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .into_owned()
        })
        .replace('\\', "/");
    let root = io::absolute(Path::new(string(args, "root")?))?;
    let profile = validation::identity(args, "profileId")?;
    let id = uuid::Uuid::new_v4();
    let destination = io::asset_path(
        &root
            .join("project-files")
            .join(profile.simple().to_string())
            .join(id.simple().to_string()),
        &name,
    )?;
    let bytes = io::read_bounded(&original, MAX_FILE)?;
    fs::create_dir_all(destination.parent().unwrap()).map_err(|e| e.to_string())?;
    let mut output = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&destination)
        .map_err(|e| e.to_string())?;
    use std::io::Write;
    output
        .write_all(&bytes)
        .and_then(|_| output.sync_all())
        .map_err(|e| e.to_string())?;
    let builder = args["builderOnly"].as_bool().unwrap_or(false);
    Ok(
        json!({"id":id.to_string(),"relativePath":name,"storedPath":destination,"sha256":io::hash(&bytes),"size":bytes.len(),"builderOnly":builder,"includeInNextBuild":!builder,"referenceAliases":[original]}),
    )
}
pub fn copy(files: &[Value], destination: &Path) -> Result<Value> {
    validate(files)?;
    let mut copied = Vec::new();
    for file in files {
        verify(file)?;
        let mut item = file.clone();
        let target = io::asset_path(destination, string(file, "relativePath")?)?;
        fs::create_dir_all(target.parent().unwrap()).map_err(|e| e.to_string())?;
        let mut input = fs::File::open(string(file, "storedPath")?).map_err(|e| e.to_string())?;
        let mut output = fs::OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&target)
            .map_err(|e| e.to_string())?;
        std::io::copy(&mut input, &mut output).map_err(|e| e.to_string())?;
        output.sync_all().map_err(|e| e.to_string())?;
        drop(output);
        let mut aliases = array(file, "referenceAliases")?.clone();
        aliases.push(file["storedPath"].clone());
        let mut seen = HashSet::new();
        aliases.retain(|v| {
            seen.insert(
                v.as_str()
                    .unwrap_or_default()
                    .replace('\\', "/")
                    .to_lowercase(),
            )
        });
        if aliases.len() > 32 {
            aliases.drain(..aliases.len() - 32);
        }
        item["storedPath"] = json!(target);
        item["referenceAliases"] = json!(aliases);
        verify(&item)?;
        copied.push(item);
    }
    Ok(Value::Array(copied))
}
pub fn find(args: &Value) -> Result<Value> {
    let files = array(args, "files")?;
    validate(files)?;
    let reference = string(args, "reference")?;
    if reference.to_lowercase().starts_with("trainer-helper:") {
        let hash = &reference["trainer-helper:".len()..];
        if !validation::hash(hash) {
            return Ok(Value::Null);
        }
        let mut matches = files
            .iter()
            .filter(|f| {
                f["sha256"]
                    .as_str()
                    .is_some_and(|h| h.eq_ignore_ascii_case(hash))
                    && f["relativePath"]
                        .as_str()
                        .is_some_and(|p| p.to_lowercase().ends_with(".dll"))
            })
            .collect::<Vec<_>>();
        let prefix = format!("helpers/{}/", hash.to_lowercase());
        matches.sort_by_key(|f| {
            let path = f["relativePath"]
                .as_str()
                .unwrap_or_default()
                .replace('\\', "/")
                .to_lowercase();
            (!path.starts_with(&prefix), path)
        });
        return Ok(matches.first().copied().cloned().unwrap_or(Value::Null));
    }
    let key = reference.replace('\\', "/").to_lowercase();
    if !Path::new(reference).is_absolute()
        && let Some(base) = args["baseFilePath"].as_str()
        && let Some(parent) = files.iter().find(|f| {
            f["storedPath"]
                .as_str()
                .is_some_and(|p| p.eq_ignore_ascii_case(base))
        })
    {
        let normalized = string(parent, "relativePath")?.replace('\\', "/");
        let dir = normalized.rsplit_once('/').map(|(p, _)| p).unwrap_or("");
        let combined = format!("{dir}/{reference}").replace('\\', "/");
        let mut parts = Vec::new();
        for part in combined.split('/') {
            match part {
                "" | "." => {}
                ".." => {
                    if parts.pop().is_none() {
                        return Ok(Value::Null);
                    }
                }
                _ => parts.push(part),
            }
        }
        let path = parts.join("/");
        if let Some(file) = files.iter().find(|f| {
            string(f, "relativePath")
                .is_ok_and(|p| p.replace('\\', "/").eq_ignore_ascii_case(&path))
        }) {
            return Ok(file.clone());
        }
    }
    let matches = files
        .iter()
        .filter(|file| {
            std::iter::once(&file["relativePath"])
                .chain(std::iter::once(&file["storedPath"]))
                .chain(file["referenceAliases"].as_array().into_iter().flatten())
                .any(|p| {
                    p.as_str()
                        .is_some_and(|p| p.replace('\\', "/").to_lowercase() == key)
                })
        })
        .collect::<Vec<_>>();
    if matches.len() > 1 {
        return Err(format!(
            "Project file reference '{reference}' is ambiguous."
        ));
    }
    Ok(matches.first().copied().cloned().unwrap_or(Value::Null))
}
