use crate::{Result, array, io, string, validation};
use serde_json::{Value, json};
use std::{fs, path::Path};

pub fn verify_adapter(adapter: &Value) -> Result<()> {
    validation::identity(adapter, "id")?;
    let assets = array(adapter, "assets")?;
    let root = Path::new(string(adapter, "assetRoot")?);
    if assets.is_empty() || !root.is_absolute() || string(adapter, "entryPoint")?.is_empty() {
        return Err("Build this adapter before launching or publishing it.".into());
    }
    if !validation::hash(string(adapter, "builtSourceSha256")?) {
        return Err("Invalid adapter build fingerprint.".into());
    }
    if !source_hash(adapter).eq_ignore_ascii_case(string(adapter, "builtSourceSha256")?) {
        return Err("Adapter source or commands changed. Build it again before use.".into());
    }
    let mut total = 0u64;
    let mut names = std::collections::HashSet::new();
    for asset in assets {
        let relative = string(asset, "relativePath")?;
        if !names.insert(relative.to_lowercase()) {
            return Err("Duplicate adapter asset.".into());
        }
        let path = io::asset_path(root, relative)?;
        let size = fs::metadata(&path).map_err(|e| e.to_string())?.len();
        total = total.checked_add(size).ok_or("Adapter size overflow")?;
        if size > 32 * 1024 * 1024
            || total > 128 * 1024 * 1024
            || !io::file_hash(&path, 32 * 1024 * 1024)?
                .eq_ignore_ascii_case(string(asset, "sha256")?)
        {
            return Err("An adapter asset changed or exceeds its size limit.".into());
        }
    }
    if !names.contains(&string(adapter, "entryPoint")?.to_lowercase()) {
        return Err("Adapter entry point is missing from its manifest.".into());
    }
    Ok(())
}
pub fn source_hash(adapter: &Value) -> String {
    let mut fields = serde_json::Map::new();
    for name in ["id", "runtime", "sources", "commands", "requiredModules"] {
        fields.insert(name.into(), adapter[name].clone());
    }
    io::hash(studio_planner::dotnet_json(&Value::Object(fields)).as_bytes())
}
pub fn copy_adapter(adapter: &Value, destination: &Path) -> Result<Value> {
    verify_adapter(adapter)?;
    let root = destination
        .join(validation::identity(adapter, "id")?.simple().to_string())
        .join(format!(
            "{}-{}",
            string(adapter, "builtSourceSha256")?.to_lowercase(),
            &uuid::Uuid::new_v4().simple().to_string()[..8]
        ));
    for asset in array(adapter, "assets")? {
        let source = io::asset_path(
            Path::new(string(adapter, "assetRoot")?),
            string(asset, "relativePath")?,
        )?;
        let target = io::asset_path(&root, string(asset, "relativePath")?)?;
        fs::create_dir_all(target.parent().unwrap()).map_err(|e| e.to_string())?;
        let mut input = fs::File::open(source).map_err(|e| e.to_string())?;
        let mut output = fs::OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(target)
            .map_err(|e| e.to_string())?;
        std::io::copy(&mut input, &mut output).map_err(|e| e.to_string())?;
    }
    let mut copied = adapter.clone();
    copied["assetRoot"] = json!(root);
    verify_adapter(&copied)?;
    Ok(copied)
}
pub fn icon(path: &Path) -> Result<(String, Vec<u8>)> {
    let extension = path
        .extension()
        .and_then(|v| v.to_str())
        .unwrap_or("")
        .to_lowercase();
    let bytes = io::read_bounded(path, 4 * 1024 * 1024)?;
    validate_icon(&extension, &bytes)?;
    Ok((extension, bytes))
}
pub fn validate_icon(extension: &str, bytes: &[u8]) -> Result<()> {
    let valid = match extension.trim_start_matches('.') {
        "png" => bytes.starts_with(&[137, 80, 78, 71, 13, 10, 26, 10]),
        "jpg" | "jpeg" => bytes.starts_with(&[255, 216, 255]),
        "ico" => bytes.starts_with(&[0, 0, 1, 0]),
        "bmp" => bytes.starts_with(b"BM"),
        "gif" => bytes.starts_with(b"GIF87a") || bytes.starts_with(b"GIF89a"),
        "webp" => bytes.starts_with(b"RIFF") && bytes.get(8..12) == Some(b"WEBP"),
        _ => false,
    };
    if !valid {
        return Err("The custom icon is not a supported image of its declared type.".into());
    }
    Ok(())
}
pub fn copy_tree(source: &Path, target: &Path) -> Result<()> {
    io::no_links(source)?;
    io::no_links(target)?;
    if !source.is_dir() {
        return Err(format!("Missing resource directory: {}", source.display()));
    }
    fs::create_dir_all(target).map_err(|e| e.to_string())?;
    for item in fs::read_dir(source).map_err(|e| e.to_string())? {
        let item = item.map_err(|e| e.to_string())?;
        io::no_links(&item.path())?;
        let next = target.join(item.file_name());
        if item.file_type().map_err(|e| e.to_string())?.is_dir() {
            copy_tree(&item.path(), &next)?;
        } else {
            fs::copy(item.path(), next).map_err(|e| e.to_string())?;
        }
    }
    Ok(())
}
pub fn now() -> String {
    let duration = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default();
    let seconds = duration.as_secs();
    let z = (seconds / 86400) as i64 + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = z - era * 146097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = mp + if mp < 10 { 3 } else { -9 };
    let year = y + i64::from(m <= 2);
    format!(
        "{year:04}-{m:02}-{d:02}T{:02}:{:02}:{:02}.{:03}Z",
        seconds / 3600 % 24,
        seconds / 60 % 60,
        seconds % 60,
        duration.subsec_millis()
    )
}
