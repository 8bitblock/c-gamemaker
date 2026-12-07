use serde_json::Value;
use std::{
    fs,
    path::{Path, PathBuf},
};

#[derive(Clone, Debug)]
pub struct RuntimePaths {
    pub root: PathBuf,
    pub maker: PathBuf,
    pub launcher: PathBuf,
}

impl RuntimePaths {
    pub fn discover(explicit: Option<&Path>) -> Result<Self, String> {
        let mut candidates = Vec::new();
        if let Some(path) = explicit {
            candidates.push(path.to_path_buf());
        } else {
            if let Some(path) = std::env::var_os("TRAINER_STUDIO_RUNTIME") {
                candidates.push(path.into());
            }
            for start in [
                std::env::current_dir().ok(),
                std::env::current_exe()
                    .ok()
                    .and_then(|path| path.parent().map(Path::to_path_buf)),
                Some(PathBuf::from(env!("CARGO_MANIFEST_DIR"))),
            ]
            .into_iter()
            .flatten()
            {
                for ancestor in start.ancestors().take(6) {
                    candidates.push(ancestor.join("artifacts/rust-runtime-native"));
                    candidates.push(ancestor.join("artifacts/rust-runtime"));
                    candidates.push(ancestor.join("runtime"));
                    candidates.push(ancestor.to_path_buf());
                }
            }
        }
        for root in candidates {
            let root = if root.is_absolute() {
                root
            } else {
                std::env::current_dir()
                    .map_err(|e| e.to_string())?
                    .join(root)
            };
            for host in [
                root.join("launcher/resources/host"),
                root.join("resources/host"),
                root.clone(),
            ] {
                let maker = host.join("trainer-studio-service.exe");
                let launcher = maker.clone();
                if maker.is_file()
                    && host.join("studio_runtime.dll").is_file()
                    && host
                        .join("compiler/TrainerStudio.CompilerBridge.exe")
                        .is_file()
                {
                    return Ok(Self {
                        root: root.canonicalize().unwrap_or(root),
                        maker,
                        launcher,
                    });
                }
            }
        }
        Err("Native runtime not found. Choose the artifacts/rust-runtime-native folder, or start with --runtime PATH. Keep its Rust services and CLR integration files together.".into())
    }
}

pub fn default_data_root() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("TrainerStudioRust")
}

/// Copy an existing library without changing its source. Existing destination libraries are rejected.
pub fn import_library(source: &Path, destination: &Path) -> Result<usize, String> {
    let source = source
        .canonicalize()
        .map_err(|error| format!("Cannot open source library: {error}"))?;
    let source = PathBuf::from(source.to_string_lossy().trim_start_matches("\\\\?\\"));
    if !source.join("profiles.json").is_file() {
        return Err("Choose the TrainerStudio data folder containing profiles.json.".into());
    }
    let destination = if destination.is_absolute() {
        destination.to_path_buf()
    } else {
        std::env::current_dir()
            .map_err(|e| e.to_string())?
            .join(destination)
    };
    let destination = resolve_existing_ancestor(&absolute_lexical(&destination))?;
    let source_compare = source.to_string_lossy().to_lowercase();
    let destination_compare = destination.to_string_lossy().to_lowercase();
    if path_contains(&source_compare, &destination_compare)
        || path_contains(&destination_compare, &source_compare)
    {
        return Err(
            "Source and destination must be separate folders; neither may contain the other."
                .into(),
        );
    }
    if destination.exists() {
        for entry in fs::read_dir(&destination).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            let name = entry.file_name().to_string_lossy().into_owned();
            if name != "profiles.lock" && !name.starts_with("rust-") {
                return Err("The Rust library already contains data. Choose a new --data-root folder to import without overwriting it.".into());
            }
        }
    }
    let parent = destination
        .parent()
        .ok_or("The destination requires a parent folder")?;
    fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    let stage = parent.join(format!(".rust-import-{}", uuid::Uuid::new_v4()));
    fs::create_dir(&stage).map_err(|e| e.to_string())?;
    let mut files = 0;
    let excluded = ["builds", "backups", "portable", "leases"];
    for entry in fs::read_dir(&source).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        let name = entry.file_name().to_string_lossy().into_owned();
        if excluded
            .iter()
            .any(|excluded| name.eq_ignore_ascii_case(excluded))
            || name.ends_with(".lock")
            || name.ends_with(".tmp")
            || name.starts_with("portable-build")
        {
            continue;
        }
        files += copy_tree(
            &entry.path(),
            &stage.join(entry.file_name()),
            &source,
            &destination,
        )?;
    }
    if destination.exists() {
        for entry in fs::read_dir(&destination).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            if entry.file_name().to_string_lossy().starts_with("rust-") && entry.path().is_file() {
                fs::copy(entry.path(), stage.join(entry.file_name())).map_err(|e| e.to_string())?;
            }
        }
        let backup = parent.join(format!(".rust-before-import-{}", uuid::Uuid::new_v4()));
        fs::rename(&destination, &backup)
            .map_err(|e| format!("Close this library's running apps before importing: {e}"))?;
        if let Err(error) = fs::rename(&stage, &destination) {
            let _ = fs::rename(&backup, &destination);
            return Err(format!("Import was not committed: {error}"));
        }
    } else {
        fs::rename(&stage, &destination).map_err(|e| e.to_string())?;
    }
    Ok(files)
}

fn absolute_lexical(path: &Path) -> PathBuf {
    let mut result = PathBuf::new();
    for component in path.components() {
        if component == std::path::Component::ParentDir {
            result.pop();
        } else if component != std::path::Component::CurDir {
            result.push(component);
        }
    }
    result
}
fn resolve_existing_ancestor(path: &Path) -> Result<PathBuf, String> {
    let mut existing = path.to_path_buf();
    let mut missing = Vec::new();
    while !existing.exists() {
        missing.push(
            existing
                .file_name()
                .ok_or("Destination has no existing parent")?
                .to_os_string(),
        );
        existing = existing
            .parent()
            .ok_or("Destination has no existing parent")?
            .to_path_buf();
    }
    let resolved = existing.canonicalize().map_err(|e| e.to_string())?;
    let mut resolved = PathBuf::from(resolved.to_string_lossy().trim_start_matches("\\\\?\\"));
    for name in missing.into_iter().rev() {
        resolved.push(name);
    }
    Ok(resolved)
}
fn path_contains(parent: &str, child: &str) -> bool {
    parent == child
        || child
            .strip_prefix(parent)
            .is_some_and(|suffix| suffix.starts_with('\\') || suffix.starts_with('/'))
}
fn copy_tree(from: &Path, to: &Path, source: &Path, destination: &Path) -> Result<usize, String> {
    let metadata = fs::symlink_metadata(from).map_err(|e| e.to_string())?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if metadata.file_attributes() & 0x400 != 0 {
            return Err(format!(
                "Library import does not follow links or junctions: {}",
                from.display()
            ));
        }
    }
    if metadata.file_type().is_symlink() {
        return Err(format!(
            "Library import does not follow links: {}",
            from.display()
        ));
    }
    if metadata.is_dir() {
        fs::create_dir(to).map_err(|e| e.to_string())?;
        let mut count = 0;
        for entry in fs::read_dir(from).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            if !entry.file_name().to_string_lossy().ends_with(".lock") {
                count += copy_tree(
                    &entry.path(),
                    &to.join(entry.file_name()),
                    source,
                    destination,
                )?;
            }
        }
        return Ok(count);
    }
    let relative = from.strip_prefix(source).map_err(|e| e.to_string())?;
    let name = from
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or_default();
    let metadata_document = relative == Path::new("profiles.json")
        || relative == Path::new("profiles.json.bak")
        || relative.starts_with("published") && name == "trainer.json"
        || relative.starts_with("helpers") && name == "current.json";
    if metadata_document {
        let bytes = fs::read(from).map_err(|e| e.to_string())?;
        if let Ok(mut json) = serde_json::from_slice::<Value>(&bytes) {
            remap_json(&mut json, source, destination)?;
            fs::write(
                to,
                serde_json::to_vec_pretty(&json).map_err(|e| e.to_string())?,
            )
            .map_err(|e| e.to_string())?;
        } else {
            fs::write(to, bytes).map_err(|e| e.to_string())?;
        }
    } else {
        fs::copy(from, to).map_err(|e| format!("Cannot copy {}: {e}", from.display()))?;
    }
    Ok(1)
}
fn remap_json(value: &mut Value, source: &Path, destination: &Path) -> Result<(), String> {
    match value {
        Value::String(text) => *text = remap_text(text, source, destination),
        Value::Array(array) => {
            for value in array {
                remap_json(value, source, destination)?;
            }
        }
        Value::Object(object) => {
            if let Some(original) = object
                .get("storedPath")
                .and_then(Value::as_str)
                .map(str::to_owned)
                && remap_text(&original, source, destination) != original
                && let Some(aliases) = object
                    .get_mut("referenceAliases")
                    .and_then(Value::as_array_mut)
                && !aliases.iter().any(|alias| {
                    alias
                        .as_str()
                        .is_some_and(|alias| alias.eq_ignore_ascii_case(&original))
                })
            {
                if aliases.len() >= 32 {
                    return Err(format!(
                        "Cannot preserve the original reference for {original}: its 32 aliases are already used. Export/import this project through Maker instead."
                    ));
                }
                aliases.push(Value::String(original));
            }
            for (key, value) in object {
                if ![
                    "script",
                    "disableScript",
                    "code",
                    "sourceCode",
                    "referenceAliases",
                ]
                .contains(&key.as_str())
                {
                    remap_json(value, source, destination)?;
                }
            }
        }
        _ => {}
    }
    Ok(())
}
fn remap_text(text: &str, source: &Path, destination: &Path) -> String {
    // Windows canonical paths can carry the extended prefix, while saved paths do not.
    let from = source
        .to_string_lossy()
        .trim_start_matches("\\\\?\\")
        .to_owned();
    let to = destination
        .to_string_lossy()
        .trim_start_matches("\\\\?\\")
        .to_owned();
    let mut result = text.to_owned();
    for (a, b) in [
        (from.replace('\\', "\\\\"), to.replace('\\', "\\\\")),
        (from.replace('\\', "/"), to.replace('\\', "/")),
        (from.clone(), to.clone()),
    ] {
        for sep in ["\\\\", "\\", "/"] {
            result = result.replace(&(a.clone() + sep), &(b.clone() + sep));
        }
        if result == a {
            result = b;
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn import_isolated_and_refuses_overwrite() {
        let root = std::env::temp_dir().join(format!("rust-import-test-{}", uuid::Uuid::new_v4()));
        let source = root.join("original");
        let target = root.join("copied");
        fs::create_dir_all(source.join("icons")).unwrap();
        let path = source.join("icons/game.png");
        fs::write(&path, b"icon").unwrap();
        let original = serde_json::json!({"schemaVersion":1,"profiles":[{"iconPath":path.to_string_lossy(),"displayName":"🦀"}]}).to_string();
        fs::write(source.join("profiles.json"), &original).unwrap();
        assert_eq!(import_library(&source, &target).unwrap(), 2);
        assert_eq!(
            fs::read_to_string(source.join("profiles.json")).unwrap(),
            original
        );
        let copied: Value =
            serde_json::from_slice(&fs::read(target.join("profiles.json")).unwrap()).unwrap();
        assert_eq!(
            copied["profiles"][0]["iconPath"],
            target.join("icons/game.png").to_string_lossy().as_ref()
        );
        assert!(import_library(&source, &target).is_err());
        assert!(import_library(&source, &source.join("nested")).is_err());
        assert!(import_library(&source, &source).is_err());
        assert!(import_library(&source, &source.join("../original/nested")).is_err());
        #[cfg(windows)]
        assert!(
            import_library(
                &source,
                &PathBuf::from(source.to_string_lossy().to_uppercase()).join("nested")
            )
            .is_err()
        );
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn import_preserves_hashed_asset_bytes_and_original_reference_aliases() {
        let root =
            std::env::temp_dir().join(format!("rust-import-asset-test-{}", uuid::Uuid::new_v4()));
        let source = root.join("original");
        let target = root.join("copied");
        fs::create_dir_all(source.join("project-files/example")).unwrap();
        let asset = source.join("project-files/example/script.csx");
        let contents = format!(
            "#r @\"{}\"\nLog(\"source bytes stay identical\");",
            source.join("game.dll").display()
        );
        fs::write(&asset, &contents).unwrap();
        let data = source.join("project-files/example/data.json");
        let bytes = serde_json::json!({"path":source.join("game.dll")}).to_string();
        fs::write(&data, &bytes).unwrap();
        fs::write(source.join("profiles.json"),serde_json::json!({"profiles":[{"controls":[{"script":contents}],"files":[{"storedPath":asset,"referenceAliases":[asset]}]}]}).to_string()).unwrap();
        import_library(&source, &target).unwrap();
        assert_eq!(
            fs::read(target.join("project-files/example/script.csx")).unwrap(),
            contents.as_bytes()
        );
        assert_eq!(
            fs::read(target.join("project-files/example/data.json")).unwrap(),
            bytes.as_bytes()
        );
        let copied: Value =
            serde_json::from_slice(&fs::read(target.join("profiles.json")).unwrap()).unwrap();
        assert_eq!(copied["profiles"][0]["controls"][0]["script"], contents);
        assert_eq!(
            copied["profiles"][0]["files"][0]["referenceAliases"][0],
            asset.to_string_lossy().as_ref()
        );
        assert_eq!(
            copied["profiles"][0]["files"][0]["storedPath"],
            target
                .join("project-files/example/script.csx")
                .to_string_lossy()
                .as_ref()
        );
        fs::remove_dir_all(root).unwrap();
    }
}
