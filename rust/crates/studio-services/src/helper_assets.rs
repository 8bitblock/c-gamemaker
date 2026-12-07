use crate::{Result, array, files, io, string, validation};
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
};
pub fn inventory(directory: &Path) -> Result<Vec<PathBuf>> {
    let mut pending = vec![io::absolute(directory)?];
    let mut paths = Vec::new();
    let mut total = 0u64;
    while let Some(path) = pending.pop() {
        io::no_links(&path)?;
        for entry in fs::read_dir(path).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            io::no_links(&entry.path())?;
            let meta = entry.metadata().map_err(|e| e.to_string())?;
            if meta.is_dir() {
                pending.push(entry.path());
                continue;
            }
            total = total
                .checked_add(meta.len())
                .ok_or("Generated file size overflow")?;
            if paths.len() >= 512 || meta.len() > files::MAX_FILE || total > files::MAX_TOTAL {
                return Err("Generated files exceed project file size or count limits.".into());
            }
            paths.push(entry.path());
        }
    }
    paths.sort_by_key(|p| p.to_string_lossy().to_lowercase());
    Ok(paths)
}
pub fn register(args: &Value) -> Result<Value> {
    let mut profile = args["profile"].clone();
    validation::identity(&profile, "id")?;
    let mut merged = array(&profile, "files")?.clone();
    files::validate(&merged)?;
    let directory = io::absolute(Path::new(string(args, "directory")?))?;
    let dll = io::absolute(Path::new(string(args, "dllPath")?))?;
    let relative = dll
        .strip_prefix(&directory)
        .map_err(|_| "The helper DLL must be inside its generated directory")?
        .to_string_lossy()
        .replace('\\', "/");
    if !io::safe_relative(&relative) || !relative.to_lowercase().ends_with(".dll") {
        return Err("Invalid helper DLL relative path.".into());
    }
    let artifact = io::file_hash(&dll, files::MAX_FILE)?.to_lowercase();
    let paths = inventory(&directory)?;
    let mut registered = Vec::new();
    let mut created = Vec::new();
    let result = (|| {
        for path in paths {
            let relative = format!(
                "helpers/{artifact}/{}",
                path.strip_prefix(&directory)
                    .map_err(|e| e.to_string())?
                    .to_string_lossy()
                    .replace('\\', "/")
            );
            let lower = path.to_string_lossy().to_lowercase();
            let builder = !(lower.ends_with(".dll")
                || lower.ends_with(".xml")
                || lower.ends_with(".runtime.json")
                || lower.ends_with(".runtime-provider.json"));
            let previous = merged.iter().position(|f| {
                f["relativePath"]
                    .as_str()
                    .is_some_and(|r| r.eq_ignore_ascii_case(&relative))
            });
            let hash = io::file_hash(&path, files::MAX_FILE)?;
            let matching = previous.and_then(|index| {
                merged[index]["sha256"]
                    .as_str()
                    .is_some_and(|h| h.eq_ignore_ascii_case(&hash))
                    .then_some(index)
            });
            let mut imported = if let Some(index) =
                matching.filter(|i| files::verify(&merged[*i]).is_ok())
            {
                let mut copy = merged[index].clone();
                copy["includeInNextBuild"] =
                    json!(copy["includeInNextBuild"].as_bool() == Some(true) && !builder);
                copy["builderOnly"] = json!(builder);
                copy
            } else {
                let mut imported = files::import(
                    &json!({"source":path,"root":args["root"],"profileId":profile["id"],"relativePath":relative,"builderOnly":builder}),
                )?;
                created.push(PathBuf::from(string(&imported, "storedPath")?));
                if imported["sha256"].as_str() != Some(&hash) {
                    return Err("Generated helper changed during import.".into());
                }
                imported["referenceAliases"] = json!([]);
                if let Some(index) = matching {
                    imported["id"] = merged[index]["id"].clone();
                    imported["includeInNextBuild"] = json!(
                        merged[index]["includeInNextBuild"].as_bool() == Some(true) && !builder
                    );
                    let mut aliases = array(&merged[index], "referenceAliases")?.clone();
                    if aliases.len() < 32 && !aliases.contains(&merged[index]["storedPath"]) {
                        aliases.push(merged[index]["storedPath"].clone());
                    }
                    imported["referenceAliases"] = json!(aliases);
                }
                imported
            };
            imported["builderOnly"] = json!(builder);
            if let Some(index) = previous {
                merged[index] = imported.clone();
            } else {
                merged.push(imported.clone());
            }
            registered.push(imported);
        }
        files::validate(&merged)?;
        let main = registered
            .iter()
            .find(|f| {
                f["relativePath"].as_str().is_some_and(|p| {
                    p.eq_ignore_ascii_case(&format!("helpers/{artifact}/{relative}"))
                })
            })
            .ok_or("Registered helper DLL is missing")?;
        if !string(main, "sha256")?.eq_ignore_ascii_case(&artifact) {
            return Err("Generated helper changed during registration.".into());
        }
        profile["files"] = json!(merged);
        Ok(
            json!({"profile":profile,"artifactId":artifact,"reference":format!("trainer-helper:{artifact}"),"dllPath":main["storedPath"],"files":registered}),
        )
    })();
    if result.is_err() {
        for path in created {
            let _ = fs::remove_file(path);
        }
    }
    result
}
