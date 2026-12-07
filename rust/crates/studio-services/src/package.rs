use crate::{Result, archive, array, assets, files, io, string, validation};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    fs,
    path::Path,
};
const MAXIMUM: u64 = 656 * 1024 * 1024;
fn validate(profile: &Value) -> Result<()> {
    validation::profile(profile, false)?;
    if array(profile, "controls")?.len() > 1000 {
        return Err("A trainer package may contain at most 1000 controls.".into());
    }
    Ok(())
}
fn clear_sessions(profile: &mut Value) {
    for control in profile["controls"].as_array_mut().unwrap() {
        control["recipe"]["sessionId"] = Value::Null;
    }
    for helper in profile["helpers"].as_array_mut().unwrap() {
        for field in helper["fields"].as_array_mut().unwrap() {
            field["recipe"]["sessionId"] = Value::Null;
        }
    }
    for recipe in profile["pointerCandidates"].as_array_mut().unwrap() {
        recipe["sessionId"] = Value::Null;
    }
}
fn reidentify(profile: &mut Value) {
    profile["id"] = json!(uuid::Uuid::new_v4().to_string());
    for control in profile["controls"].as_array_mut().unwrap() {
        control["id"] = json!(uuid::Uuid::new_v4().to_string());
        if control["recipe"]["kind"] == "Absolute" {
            control["recipe"]["address"] = json!(0);
        }
    }
    let old = profile["automaticHelperId"].clone();
    let mut automatic = old.clone();
    for helper in profile["helpers"].as_array_mut().unwrap() {
        let id = json!(uuid::Uuid::new_v4().to_string());
        if old == helper["id"] {
            automatic = id.clone();
        }
        helper["id"] = id;
        for field in helper["fields"].as_array_mut().unwrap() {
            field["id"] = json!(uuid::Uuid::new_v4().to_string());
        }
    }
    profile["automaticHelperId"] = automatic;
    clear_sessions(profile);
}
pub fn export(args: &Value) -> Result<Value> {
    let mut profile = args["profile"].clone();
    validate(&profile)?;
    let mut entries = HashMap::new();
    if let Some(path) = profile["iconPath"].as_str().filter(|p| !p.is_empty()) {
        let (extension, bytes) = assets::icon(Path::new(path))?;
        let entry = format!("icon.{extension}");
        entries.insert(entry.clone(), bytes);
        profile["iconPath"] = json!(entry);
    }
    for file in profile["files"].as_array_mut().unwrap() {
        files::verify(file)?;
        let entry = format!(
            "files/{}/{}",
            validation::identity(file, "id")?.simple(),
            string(file, "relativePath")?.replace('\\', "/")
        );
        let bytes = io::read_bounded(Path::new(string(file, "storedPath")?), files::MAX_FILE)?;
        if Some(bytes.len() as u64) != file["size"].as_u64()
            || !io::hash(&bytes).eq_ignore_ascii_case(string(file, "sha256")?)
        {
            return Err("A project file changed during export.".into());
        }
        entries.insert(entry.clone(), bytes);
        let mut aliases = array(file, "referenceAliases")?.clone();
        aliases.push(file["storedPath"].clone());
        let mut seen = HashSet::new();
        aliases.retain(|v| seen.insert(v.as_str().unwrap_or_default().to_lowercase()));
        if aliases.len() > 32 {
            aliases.drain(..aliases.len() - 32);
        }
        file["referenceAliases"] = json!(aliases);
        file["storedPath"] = json!(entry);
    }
    let mut adapter_total = 0u64;
    for adapter in profile["adapters"].as_array_mut().unwrap() {
        if array(adapter, "assets")?.is_empty() {
            adapter["assetRoot"] = json!("");
            continue;
        }
        assets::verify_adapter(adapter)?;
        let prefix = format!("adapters/{}", validation::identity(adapter, "id")?.simple());
        for asset in array(adapter, "assets")? {
            let path = io::asset_path(
                Path::new(string(adapter, "assetRoot")?),
                string(asset, "relativePath")?,
            )?;
            let bytes = io::read_bounded(&path, 32 * 1024 * 1024)?;
            adapter_total += bytes.len() as u64;
            if adapter_total > 128 * 1024 * 1024 {
                return Err("Packaged adapters exceed 128 MB.".into());
            }
            entries.insert(
                format!("{prefix}/{}", string(asset, "relativePath")?),
                bytes,
            );
        }
        adapter["assetRoot"] = json!(prefix);
    }
    clear_sessions(&mut profile);
    let document = json!({"schemaVersion":validation::required_schema(&profile),"profile":profile});
    let bytes = serde_json::to_vec_pretty(&document).map_err(|e| e.to_string())?;
    if bytes.len() > 8 * 1024 * 1024 {
        return Err("Packaged project exceeds 8 MB.".into());
    }
    entries.insert("project.json".into(), bytes);
    let destination = io::absolute(Path::new(string(args, "path")?))?;
    io::no_links(&destination)?;
    fs::create_dir_all(destination.parent().unwrap()).map_err(|e| e.to_string())?;
    let temporary = destination.parent().unwrap().join(format!(
        ".trainer-export-{}.tmp",
        uuid::Uuid::new_v4().simple()
    ));
    let result = archive::write(&temporary, &entries)
        .and_then(|_| io::replace(&temporary, &destination, None));
    if temporary.exists() {
        let _ = fs::remove_file(&temporary);
    }
    result?;
    Ok(json!({"success":true,"message":"Trainer package exported."}))
}
pub fn import(args: &Value) -> Result<Value> {
    let executable = io::absolute(Path::new(string(args, "executablePath")?))?;
    if !Path::new(string(args, "executablePath")?).is_absolute() || !executable.is_file() {
        return Err("Choose an existing local game executable before importing.".into());
    }
    let entries = archive::read(
        Path::new(string(args, "path")?),
        MAXIMUM,
        3074,
        files::MAX_FILE,
    )?;
    let bytes = entries
        .get("project.json")
        .ok_or("Package contains no project.json")?;
    if bytes.len() > 8 * 1024 * 1024 {
        return Err("Packaged project exceeds 8 MB.".into());
    }
    let document: Value = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    if !matches!(document["schemaVersion"].as_u64(), Some(1..=3)) {
        return Err("Unsupported package schema.".into());
    }
    let mut profile = document["profile"].clone();
    validation::normalize_profile(&mut profile);
    validate(&profile)?;
    let mut required = HashSet::from(["project.json".to_string()]);
    let mut icon = None;
    if let Some(name) = profile["iconPath"].as_str().filter(|p| !p.is_empty()) {
        let extension = name
            .strip_prefix("icon.")
            .ok_or("Invalid packaged icon name")?;
        let data = entries.get(name).ok_or("Packaged icon is missing")?;
        if data.len() > 4 * 1024 * 1024 {
            return Err("Packaged icon exceeds 4 MB.".into());
        }
        assets::validate_icon(extension, data)?;
        icon = Some((extension.to_owned(), data.clone()));
        required.insert(name.into());
    }
    for file in array(&profile, "files")? {
        let expected = format!(
            "files/{}/{}",
            validation::identity(file, "id")?.simple(),
            string(file, "relativePath")?.replace('\\', "/")
        );
        if string(file, "storedPath")? != expected || !required.insert(expected.clone()) {
            return Err("Packaged project file path is not manifest-owned.".into());
        }
        let bytes = entries
            .get(&expected)
            .ok_or("Packaged project file is missing")?;
        if Some(bytes.len() as u64) != file["size"].as_u64()
            || !io::hash(bytes).eq_ignore_ascii_case(string(file, "sha256")?)
        {
            return Err("Packaged project file failed its size or hash check.".into());
        }
    }
    let mut total = 0usize;
    for adapter in array(&profile, "adapters")? {
        let prefix = format!("adapters/{}", validation::identity(adapter, "id")?.simple());
        let listed = array(adapter, "assets")?;
        if string(adapter, "assetRoot")? != if listed.is_empty() { "" } else { &prefix } {
            return Err("Packaged adapter path is not manifest-owned.".into());
        }
        for asset in listed {
            let name = format!("{prefix}/{}", string(asset, "relativePath")?);
            if !io::safe_relative(&name) || !required.insert(name.clone()) {
                return Err("Invalid packaged adapter path.".into());
            }
            let data = entries
                .get(&name)
                .ok_or("Packaged adapter asset is missing")?;
            total += data.len();
            if data.len() > 32 * 1024 * 1024
                || total > 128 * 1024 * 1024
                || !io::hash(data).eq_ignore_ascii_case(string(asset, "sha256")?)
            {
                return Err("Packaged adapter asset failed its size or hash check.".into());
            }
        }
    }
    if entries.len() != required.len() {
        return Err("Package contains an unreferenced or unexpected file.".into());
    }
    profile["executablePath"] = json!(executable);
    profile["launchExecutablePath"] = profile["executablePath"].clone();
    profile["launchArguments"] = json!("");
    profile["workingDirectory"] = json!(executable.parent().unwrap());
    profile["sourceRoot"] = json!("");
    profile["monoEndpoint"] = json!("127.0.0.1:10000");
    profile["expectedSha256"] = Value::Null;
    profile["iconPath"] = json!("");
    reidentify(&mut profile);
    let root = io::absolute(Path::new(string(args, "root")?))?;
    io::no_links(&root)?;
    let id = validation::identity(&profile, "id")?;
    let file_root = root
        .join("project-files")
        .join(id.simple().to_string())
        .join(format!("import-{}", uuid::Uuid::new_v4().simple()));
    let adapter_root = root
        .join("adapters")
        .join(format!("import-{}", uuid::Uuid::new_v4().simple()));
    for file in profile["files"].as_array_mut().unwrap() {
        let data = entries
            .get(string(file, "storedPath")?)
            .ok_or("Packaged project file is missing")?;
        let path = io::asset_path(&file_root, string(file, "relativePath")?)?;
        io::atomic_write(&path, data, None)?;
        file["storedPath"] = json!(path);
        files::verify(file)?;
    }
    for adapter in profile["adapters"].as_array_mut().unwrap() {
        let prefix = string(adapter, "assetRoot")?.to_owned();
        if prefix.is_empty() {
            continue;
        }
        let destination =
            adapter_root.join(validation::identity(adapter, "id")?.simple().to_string());
        for asset in array(adapter, "assets")? {
            let relative = string(asset, "relativePath")?;
            io::atomic_write(
                &io::asset_path(&destination, relative)?,
                entries
                    .get(&format!("{prefix}/{relative}"))
                    .ok_or("Packaged adapter asset is missing")?,
                None,
            )?;
        }
        adapter["assetRoot"] = json!(destination);
        assets::verify_adapter(adapter)?;
    }
    if let Some((extension, data)) = icon {
        let path = root.join("icons").join(format!("{id}.{extension}"));
        io::atomic_write(&path, &data, None)?;
        profile["iconPath"] = json!(path);
    }
    validate(&profile)?;
    Ok(profile)
}
pub fn duplicate(args: &Value) -> Result<Value> {
    let mut profile = args["profile"].clone();
    validate(&profile)?;
    let original = profile.clone();
    reidentify(&mut profile);
    profile["displayName"] = json!(format!("{} (copy)", string(&original, "displayName")?));
    let root = io::absolute(Path::new(string(args, "root")?))?;
    profile["files"] = files::copy(
        array(&original, "files")?,
        &root
            .join("project-files")
            .join(validation::identity(&profile, "id")?.simple().to_string())
            .join(uuid::Uuid::new_v4().simple().to_string()),
    )?;
    if let Some(icon) = original["iconPath"].as_str().filter(|p| !p.is_empty()) {
        let (extension, bytes) = assets::icon(Path::new(icon))?;
        let target = root
            .join("icons")
            .join(format!("{}.{}", string(&profile, "id")?, extension));
        io::atomic_write(&target, &bytes, None)?;
        profile["iconPath"] = json!(target);
    }
    Ok(profile)
}
