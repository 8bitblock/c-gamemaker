use crate::{Result, RuntimeError, asset_io as io};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
};
pub const RESOURCE: &str = "TrainerStudio.HelperRuntime.ProviderSnapshot.json";
pub const SUFFIX: &str = ".runtime-provider.json";
fn legacy_required(provider: &str) -> Result<Vec<String>> {
    let mut names = match provider {
        "UnityMono5" | "UnityMono6" | "UnityIl2Cpp" | "Barotrauma" | "ClrFramework" => vec![
            format!("TrainerStudio.HelperRuntime.{provider}.dll"),
            "TrainerStudio.HelperRuntime.dll".into(),
            "Newtonsoft.Json.dll".into(),
        ],
        _ => return Err(RuntimeError::argument("Invalid runtime provider identity.")),
    };
    if provider == "ClrFramework" {
        names.push("0Harmony.dll".into());
    }
    Ok(names)
}
pub fn required(provider: &str) -> Result<Vec<String>> {
    let mut names = legacy_required(provider)?;
    names.push(crate::runtime_attach::SIDECAR.into());
    Ok(names)
}
fn provider(runtime: &str) -> Result<Option<&str>> {
    match runtime {
        "UnityMono" => Ok(None),
        "UnityIl2Cpp" | "Barotrauma" | "ClrFramework" => Ok(Some(runtime)),
        _ => Err(RuntimeError::argument("Invalid helper runtime identity.")),
    }
}
pub fn source_files(runtime: &str, root: &Path) -> Result<Vec<PathBuf>> {
    let Some(provider) = provider(runtime)? else {
        return Ok(Vec::new());
    };
    let directory = root.join("helper-runtime/providers").join(provider);
    required(provider)?.iter().map(|name|{let path=io::asset(&directory,name)?;if !path.is_file(){return Err(RuntimeError::invalid("The required runtime bridge is missing from this app build. Restore the complete package or build its pinned runtime providers."));}Ok(path)}).collect()
}
pub fn snapshot_id(runtime: &str, files: &[Value]) -> Result<String> {
    provider(runtime)?;
    let mut files = files.iter().collect::<Vec<_>>();
    files.sort_by(|a, b| io::text(a, "relativePath").cmp(io::text(b, "relativePath")));
    let entries = files
        .iter()
        .map(|file| {
            format!(
                "{}|{}|{}",
                io::text(file, "relativePath"),
                io::text(file, "sha256").to_ascii_uppercase(),
                file["size"].as_u64().unwrap_or(0)
            )
        })
        .collect::<Vec<_>>()
        .join("\n");
    Ok(io::hash(format!("{runtime}\n{entries}").as_bytes()).to_ascii_lowercase())
}
pub fn capture(runtime: &str, root: &Path) -> Result<Value> {
    let mut files = Vec::new();
    for source in source_files(runtime, root)? {
        let bytes = io::read(&source, io::MAX_FILE)?;
        if bytes.is_empty() {
            return Err(RuntimeError::invalid("A runtime bridge file is empty."));
        }
        files.push(json!({"sourcePath":source,"file":{"relativePath":format!("{runtime}/{}",source.file_name().unwrap().to_string_lossy()),"sha256":io::hash(&bytes),"size":bytes.len()}}));
    }
    let metadata = files
        .iter()
        .map(|entry| entry["file"].clone())
        .collect::<Vec<_>>();
    let id = snapshot_id(runtime, &metadata)?;
    let resource = json!({"runtime":runtime,"snapshotId":id,"files":metadata});
    Ok(
        json!({"runtime":runtime,"snapshotId":id,"files":files,"resource":STANDARD.encode(serde_json::to_vec(&resource).map_err(io::error)?)}),
    )
}
pub fn stage(directory: &Path, catalog: &Value, snapshot: &Value) -> Result<Value> {
    let runtime = io::text(snapshot, "runtime");
    let entries = snapshot["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("A runtime bridge snapshot is required."))?;
    let files = entries
        .iter()
        .map(|entry| entry["file"].clone())
        .collect::<Vec<_>>();
    validate_files(runtime, &files)?;
    let id = snapshot_id(runtime, &files)?;
    let binding = io::text(catalog, "bindingId");
    if runtime != io::text(catalog, "runtime")
        || snapshot["snapshotId"] != id
        || !io::valid_hash(binding)
    {
        return Err(RuntimeError::argument(
            "The bridge snapshot identity is invalid or targets another runtime.",
        ));
    }
    let directory = io::absolute(directory)?.join("runtime-provider");
    let manifest_path = io::asset(&directory, &format!("{binding}{SUFFIX}"))?;
    let existing = manifest_path.exists();
    if existing {
        let previous = io::json(&manifest_path, 65536)?;
        let mut old = previous["files"].as_array().cloned().unwrap_or_default();
        let mut current = files.clone();
        let sort =
            |a: &Value, b: &Value| io::text(a, "relativePath").cmp(io::text(b, "relativePath"));
        old.sort_by(sort);
        current.sort_by(sort);
        if previous["schemaVersion"] != 1
            || previous["runtime"] != runtime
            || previous["bindingId"] != binding
            || previous["snapshotId"] != id
            || old != current
        {
            return Err(RuntimeError::invalid(
                "An immutable helper directory has a different runtime bridge snapshot.",
            ));
        }
    }
    for entry in entries {
        let file = &entry["file"];
        let target = io::asset(&directory, io::text(file, "relativePath"))?;
        if target.exists() {
            io::verify(&target, file)?;
            continue;
        }
        if existing {
            return Err(RuntimeError::invalid(format!(
                "An immutable helper runtime bridge file is missing: {}",
                io::text(file, "relativePath")
            )));
        }
        let source = Path::new(io::text(entry, "sourcePath"));
        let bytes = io::read(source, io::MAX_FILE)?;
        if bytes.len() as u64 != file["size"].as_u64().unwrap_or(0)
            || !io::hash(&bytes).eq_ignore_ascii_case(io::text(file, "sha256"))
        {
            return Err(RuntimeError::invalid(
                "A runtime bridge changed during snapshot staging.",
            ));
        }
        io::immutable(&target, &bytes)?;
    }
    if !existing {
        let manifest = json!({"schemaVersion":1,"runtime":runtime,"bindingId":binding,"snapshotId":id,"createdUtc":crate::windows::utc_now(),"files":files});
        io::atomic(
            &manifest_path,
            &serde_json::to_vec(&manifest).map_err(io::error)?,
            false,
        )?;
    }
    Ok(json!({"success":true,"manifestPath":manifest_path,"snapshotId":id}))
}
fn validate_files(runtime: &str, files: &[Value]) -> Result<()> {
    provider(runtime)?;
    if !(3..=10).contains(&files.len()) {
        return Err(RuntimeError::argument(
            "The runtime bridge snapshot has an invalid file count.",
        ));
    }
    let mut actual = HashSet::new();
    let mut insensitive = HashSet::new();
    let mut families = HashSet::new();
    for file in files {
        let relative = io::text(file, "relativePath");
        if !io::relative(relative)
            || !io::valid_hash(io::text(file, "sha256"))
            || file["size"]
                .as_u64()
                .is_none_or(|size| !(1..=io::MAX_FILE).contains(&size))
            || !insensitive.insert(relative.to_ascii_lowercase())
        {
            return Err(RuntimeError::argument(
                "The runtime bridge snapshot has invalid files.",
            ));
        }
        let family = relative.split('/').next().unwrap_or("");
        if !(runtime == "UnityMono" && matches!(family, "UnityMono5" | "UnityMono6")
            || runtime == family && runtime != "UnityMono")
        {
            return Err(RuntimeError::argument(
                "The runtime bridge snapshot targets another runtime family.",
            ));
        }
        families.insert(family);
        actual.insert(relative.to_owned());
    }
    let mut expected = HashSet::new();
    for family in families {
        let names = if actual.contains(&format!("{family}/{}", crate::runtime_attach::SIDECAR)) {
            required(family)?
        } else {
            legacy_required(family)?
        };
        for name in names {
            expected.insert(format!("{family}/{name}"));
        }
    }
    if actual != expected {
        return Err(RuntimeError::argument(
            "The runtime bridge snapshot is incomplete or has unexpected files.",
        ));
    }
    Ok(())
}
fn read_manifest(file: &Value) -> Result<Value> {
    let path = io::project_file(file)?;
    let manifest = io::json(&path, 65536)?;
    let runtime = io::text(&manifest, "runtime");
    let files = manifest["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("The runtime bridge manifest is empty."))?;
    validate_files(runtime, files)?;
    let binding = io::text(&manifest, "bindingId");
    if manifest["schemaVersion"] != 1
        || !io::valid_hash(binding)
        || manifest["snapshotId"] != snapshot_id(runtime, files)?
        || !io::text(file, "relativePath")
            .to_ascii_lowercase()
            .ends_with(&format!("/{binding}{SUFFIX}").to_ascii_lowercase())
        || !valid_time(io::text(&manifest, "createdUtc"))
    {
        return Err(RuntimeError::invalid(
            "The runtime bridge manifest is invalid or changed.",
        ));
    }
    Ok(manifest)
}
fn valid_time(value: &str) -> bool {
    value.len() >= 20
        && value
            .bytes()
            .all(|c| c.is_ascii_digit() || b"-:TZ+.".contains(&c))
        && value.as_bytes().get(10) == Some(&b'T')
}
pub fn resolve(assets: &Value, binding: &str, wanted: &str) -> Result<Vec<Value>> {
    if !io::valid_hash(binding) {
        return Err(RuntimeError::argument("Invalid runtime provider identity."));
    }
    required(wanted)?;
    let files = assets["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Runtime assets are required."))?;
    let mut candidates = Vec::new();
    for file in files {
        let relative = io::text(file, "relativePath").replace('\\', "/");
        if relative.to_ascii_lowercase().starts_with("helpers/")
            && relative.to_ascii_lowercase().contains("/runtime-provider/")
            && relative
                .to_ascii_lowercase()
                .ends_with(&format!("/{binding}{SUFFIX}").to_ascii_lowercase())
        {
            candidates.push((file, read_manifest(file)?));
        }
    }
    candidates.sort_by(|a, b| io::text(&b.1, "createdUtc").cmp(io::text(&a.1, "createdUtc")));
    let Some((file, manifest)) = candidates.first() else {
        return Err(RuntimeError::invalid(
            "Select this helper's matching runtime bridge snapshot, or generate its helper again.",
        ));
    };
    if candidates.iter().any(|(_, candidate)| {
        candidate["createdUtc"] == manifest["createdUtc"]
            && candidate["snapshotId"] != manifest["snapshotId"]
    }) {
        return Err(RuntimeError::invalid(
            "This helper has ambiguous runtime snapshots. Generate its helper again before setup.",
        ));
    }
    resolve_files(files, file, manifest, wanted)
}
fn resolve_files(
    files: &[Value],
    file: &Value,
    manifest: &Value,
    wanted: &str,
) -> Result<Vec<Value>> {
    if !(io::text(manifest, "runtime") == wanted
        || io::text(manifest, "runtime") == "UnityMono"
            && matches!(wanted, "UnityMono5" | "UnityMono6"))
    {
        return Err(RuntimeError::invalid(
            "The requested runtime bridge does not match this helper's runtime family.",
        ));
    }
    let relative = io::text(file, "relativePath");
    let prefix = &relative[..relative.rfind('/').unwrap() + 1];
    let mut result = Vec::new();
    for expected in manifest["files"]
        .as_array()
        .unwrap()
        .iter()
        .filter(|file| io::text(file, "relativePath").starts_with(&format!("{wanted}/")))
    {
        let expected_path = format!("{prefix}{}", io::text(expected, "relativePath"));
        let matching = files
            .iter()
            .filter(|file| io::text(file, "relativePath").eq_ignore_ascii_case(&expected_path))
            .collect::<Vec<_>>();
        if matching.len() != 1 {
            return Err(RuntimeError::invalid(format!(
                "A required runtime bridge file is missing or ambiguous: {}",
                io::text(expected, "relativePath")
            )));
        }
        let file = matching[0];
        let stored = io::project_file(file)?;
        io::verify(&stored, expected)?;
        result.push(file.clone());
    }
    let actual = result
        .iter()
        .map(|file| {
            io::text(file, "relativePath")
                .rsplit('/')
                .next()
                .unwrap_or("")
                .to_owned()
        })
        .collect::<HashSet<_>>();
    if actual != required(wanted)?.into_iter().collect()
        && actual != legacy_required(wanted)?.into_iter().collect()
    {
        return Err(RuntimeError::invalid(
            "This helper is missing the requested provider snapshot.",
        ));
    }
    Ok(result)
}
pub fn native_components(root: &Path) -> Result<Vec<PathBuf>> {
    let directory = root.join("helper-runtime/attach/NativeGame");
    let manifest_path = directory.join("components.json");
    let manifest = io::json(&manifest_path, 65536)?;
    let files = manifest["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::invalid("The native runtime component manifest is empty."))?;
    if manifest["schemaVersion"] != 1
        || files.len() != 1
        || files[0]["relativePath"] != "TrainerStudio.NativeGameRuntime.dll"
        || files[0]["size"]
            .as_u64()
            .is_none_or(|size| size == 0 || size > 64 * 1024 * 1024)
    {
        return Err(RuntimeError::invalid(
            "The native runtime component manifest is incomplete or ambiguous.",
        ));
    }
    let path = directory.join("TrainerStudio.NativeGameRuntime.dll");
    io::verify(&path, &files[0])?;
    Ok(vec![manifest_path, path])
}
pub fn selected(profile: &Value) -> Value {
    json!({"files":profile["files"].as_array().into_iter().flatten().filter(|file|file["includeInNextBuild"]!=false&&file["builderOnly"]!=true).cloned().collect::<Vec<_>>(),"strict":true})
}
pub fn validate_selection(profile: &Value) -> Result<()> {
    let selected = selected(profile);
    let files = selected["files"].as_array().unwrap();
    let is_provider = |file: &Value| {
        let relative = io::text(file, "relativePath")
            .replace('\\', "/")
            .to_ascii_lowercase();
        relative.starts_with("helpers/") && relative.contains("/runtime-provider/")
    };
    for helper in files {
        let relative = io::text(helper, "relativePath").replace('\\', "/");
        let parts = relative.split('/').collect::<Vec<_>>();
        if parts.len() != 3
            || !parts[0].eq_ignore_ascii_case("helpers")
            || !parts[1].eq_ignore_ascii_case(io::text(helper, "sha256"))
            || !parts[2].to_ascii_lowercase().ends_with(".dll")
        {
            continue;
        }
        let path = io::project_file(helper)?;
        let resource = studio_discovery::embedded_resource(&path, RESOURCE, 65536)
            .map_err(RuntimeError::invalid)?;
        if let Some(bytes) = resource {
            let requirement: Value = serde_json::from_slice(&bytes).map_err(io::error)?;
            if !io::valid_hash(io::text(&requirement, "snapshotId")) {
                return Err(RuntimeError::invalid(
                    "Invalid embedded runtime bridge snapshot identity.",
                ));
            }
            let prefix = format!("helpers/{}/runtime-provider/", parts[1]);
            let manifests = files
                .iter()
                .filter(|file| {
                    io::text(file, "relativePath")
                        .to_ascii_lowercase()
                        .starts_with(&prefix.to_ascii_lowercase())
                        && io::text(file, "relativePath")
                            .to_ascii_lowercase()
                            .ends_with(SUFFIX)
                })
                .collect::<Vec<_>>();
            if manifests.len() != 1 {
                return Err(RuntimeError::invalid(format!(
                    "Select the matching runtime bridge snapshot required by '{relative}' before building or setup."
                )));
            }
            if read_manifest(manifests[0])?["snapshotId"] != requirement["snapshotId"] {
                return Err(RuntimeError::invalid(
                    "The selected runtime snapshot does not match its helper DLL.",
                ));
            }
        }
    }
    for manifest_file in profile["files"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|file| {
            is_provider(file)
                && io::text(file, "relativePath")
                    .to_ascii_lowercase()
                    .ends_with(SUFFIX)
        })
    {
        let relative = io::text(manifest_file, "relativePath");
        let lower = relative.to_ascii_lowercase();
        let prefix = &relative[..lower.find("/runtime-provider/").unwrap()];
        if !files.iter().any(|file| {
            io::text(file, "relativePath")
                .to_ascii_lowercase()
                .starts_with(&(prefix.to_ascii_lowercase() + "/"))
                && !is_provider(file)
                && io::text(file, "relativePath")
                    .to_ascii_lowercase()
                    .ends_with(".dll")
        }) {
            continue;
        }
        let manifest = read_manifest(manifest_file)?;
        if !files.iter().any(|file| file["id"] == manifest_file["id"]) {
            return Err(RuntimeError::invalid(
                "Select the runtime bridge manifest required by this helper before building.",
            ));
        }
        let families = manifest["files"]
            .as_array()
            .unwrap()
            .iter()
            .map(|file| {
                io::text(file, "relativePath")
                    .split('/')
                    .next()
                    .unwrap_or("")
            })
            .collect::<HashSet<_>>();
        for family in families {
            resolve_files(files, manifest_file, &manifest, family)?;
        }
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn snapshot_is_content_addressed_and_missing_committed_files_are_not_healed() {
        let root = std::env::temp_dir().join(format!("studio-provider-{}", uuid::Uuid::new_v4()));
        let provider = root.join("helper-runtime/providers/UnityIl2Cpp");
        for name in required("UnityIl2Cpp").unwrap() {
            io::atomic(&provider.join(&name), name.as_bytes(), false).unwrap();
        }
        let snapshot = capture("UnityIl2Cpp", &root).unwrap();
        let catalog = json!({"runtime":"UnityIl2Cpp","bindingId":"A".repeat(64)});
        let output = root.join("out");
        let first = stage(&output, &catalog, &snapshot).unwrap();
        let path = Path::new(first["manifestPath"].as_str().unwrap());
        let original = io::read(path, 65536).unwrap();
        stage(&output, &catalog, &snapshot).unwrap();
        assert_eq!(original, io::read(path, 65536).unwrap());
        std::fs::remove_file(output.join("runtime-provider/UnityIl2Cpp/Newtonsoft.Json.dll"))
            .unwrap();
        assert!(stage(&output, &catalog, &snapshot).is_err());
        std::fs::remove_dir_all(root).unwrap();
    }
}
