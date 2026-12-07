//! Offline IL2CPP preparation. Rust owns input identity, cache transactions and archive policy.
use crate::{Result, pe::absolute};
use base64::Engine;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs::{self, File, OpenOptions},
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::Mutex,
    time::{Duration, Instant},
};
use uuid::Uuid;
pub const TOOLCHAIN_ID: &str = "bepinex-6.0.0-be.791-b782da4";
pub const UNITY_6000_HASH: &str =
    "7FD81244413F3B15281A30AD1E3C28F6EF1FB9C879581111A9E46BAE8A2F5CCF";
const MAX_FILE: u64 = 256 * 1024 * 1024;
static GATE: Mutex<()> = Mutex::new(());
type Invoke<'a> = dyn FnMut(&str, Value) -> Result<Value> + 'a;
pub fn build(
    profile: &Value,
    root: &Path,
    runtime: &Path,
    invoke: &mut Invoke<'_>,
) -> Result<Value> {
    let _gate = GATE
        .lock()
        .map_err(|_| "The IL2CPP generation lock failed")?;
    let started = Instant::now();
    let project = Uuid::parse_str(
        profile["id"]
            .as_str()
            .ok_or("A project identity is required")?,
    )
    .map_err(|_| "Invalid project identity")?;
    let executable = absolute(Path::new(
        profile["executablePath"]
            .as_str()
            .ok_or("Select an executable")?,
    ))?;
    let game = executable.parent().ok_or("The executable has no parent")?;
    let stem = executable
        .file_stem()
        .and_then(|s| s.to_str())
        .ok_or("Invalid executable name")?;
    let binary = game.join("GameAssembly.dll");
    let metadata = game
        .join(format!("{stem}_Data"))
        .join("il2cpp_data/Metadata/global-metadata.dat");
    if !binary.is_file() || !metadata.is_file() {
        return Err("Unity IL2CPP helpers need GameAssembly.dll and this game's matching _Data/il2cpp_data/Metadata/global-metadata.dat.".into());
    }
    let version = detect_version(&binary)?;
    if version.is_empty() {
        return Err(
            "The exact Unity version could not be detected from the installed game.".into(),
        );
    }
    let mut inputs = Vec::new();
    for path in [
        &executable,
        &binary,
        &game.join("UnityPlayer.dll"),
        &metadata,
    ] {
        inputs.push(json!({"relativePath":relative(game,path)?,"sha256":hash(path)?}));
    }
    let key = cache_key(&version, &inputs)?;
    let parent = absolute(root)?
        .join("helpers")
        .join(project.to_string())
        .join("il2cpp-bindings");
    ensure_directory(&parent)?;
    let mut destination = parent.join(&key);
    let notes = if let Some(manifest) = read_cache(&destination, &key)? {
        manifest["notes"].clone()
    } else {
        let unity = resolve_libraries_inner(&version, root, runtime, started)?;
        let staging = parent.join(format!("build-{}", Uuid::new_v4().simple()));
        fs::create_dir(&staging).map_err(error)?;
        let guard = OwnedDirectory(staging.clone());
        let binary_bytes = read_snapshot(&binary, &inputs[1]["sha256"])?;
        let metadata_bytes = read_snapshot(&metadata, &inputs[3]["sha256"])?;
        let snapshot = staging.join("inputs");
        fs::create_dir(&snapshot).map_err(error)?;
        let snapshot_binary = snapshot.join("GameAssembly.dll");
        fs::write(&snapshot_binary, &binary_bytes).map_err(error)?;
        let source = staging.join("source");
        let interop = staging.join("interop");
        fs::create_dir(&source).map_err(error)?;
        fs::create_dir(&interop).map_err(error)?;
        deadline(started)?;
        let assemblies = invoke(
            "semantic.il2cpp.generate.references",
            json!({"binaryBase64":base64::engine::general_purpose::STANDARD.encode(&binary_bytes),"metadataBase64":base64::engine::general_purpose::STANDARD.encode(&metadata_bytes),"unityVersion":version}),
        )?;
        let assemblies = assemblies
            .as_array()
            .ok_or("The IL2CPP library returned no assembly inventory")?;
        if assemblies.is_empty() || assemblies.len() > 512 {
            return Err("The IL2CPP input contains an invalid assembly count.".into());
        }
        let mut names = HashSet::new();
        for (index, assembly) in assemblies.iter().enumerate() {
            let name = format!(
                "{}.dll",
                assembly.as_str().ok_or("Invalid IL2CPP assembly name")?
            );
            if !safe_relative(&name) || name.contains('/') || !names.insert(name.to_lowercase()) {
                return Err("An IL2CPP assembly has an invalid or duplicate output name.".into());
            }
            deadline(started)?;
            invoke(
                "semantic.il2cpp.generate.write",
                json!({"index":index,"path":source.join(name)}),
            )?;
        }
        invoke(
            "semantic.il2cpp.generate.interop",
            json!({"unityLibrariesDirectory":unity,"binarySnapshotPath":snapshot_binary,"interopDirectory":interop}),
        )?;
        deadline(started)?;
        fs::remove_file(snapshot_binary).map_err(error)?;
        fs::remove_dir(snapshot).map_err(error)?;
        let mut files = Vec::new();
        for file in owned_files(&staging)? {
            files.push(json!({"relativePath":relative(&staging,&file)?,"sha256":hash(&file)?}));
        }
        if files.is_empty() || files.len() > 1024 {
            return Err("IL2CPP generation produced an invalid or oversized file set.".into());
        }
        if !files.iter().any(|f| {
            f["relativePath"].as_str().is_some_and(|p| {
                p.starts_with("interop/") && p.to_ascii_lowercase().ends_with(".dll")
            })
        }) {
            return Err("The pinned IL2CPP toolchain produced no interop assemblies.".into());
        }
        let notes = json!([
            "Generated using the pinned BepInEx 6 build 791 toolchain. Runtime setup and a successful bridge handshake are required before testing."
        ]);
        fs::write(
            staging.join("bindings.json"),
            serde_json::to_vec(
                &json!({"key":key,"unityVersion":version,"files":files,"notes":notes}),
            )
            .map_err(error)?,
        )
        .map_err(error)?;
        verify_inputs(game, &inputs)?;
        if destination.exists() {
            destination = parent.join(format!("{key}-{}", Uuid::new_v4().simple()));
        }
        fs::rename(&staging, &destination).map_err(error)?;
        drop(guard);
        notes
    };
    verify_inputs(game, &inputs)?;
    deadline(started)?;
    let source = destination.join("source");
    let interop = destination.join("interop");
    let catalog = crate::discover(&select_entry(&source)?, &json!({}))?;
    let modules = catalog["assemblies"]
        .as_array()
        .ok_or("Invalid recovered assembly inventory")?
        .iter()
        .map(|a| a["module"].clone())
        .collect::<Vec<_>>();
    let interop_catalog = crate::discover(
        &select_entry(&interop)?,
        &json!({"includedModules":modules,"planFieldPaths":false,"maximumAssemblies":512,"maximumTypes":200000,"maximumFields":1000000}),
    )?;
    if catalog["types"].as_array().is_none_or(Vec::is_empty)
        || interop_catalog["types"]
            .as_array()
            .is_none_or(Vec::is_empty)
    {
        return Err("The generated IL2CPP assemblies do not contain usable type metadata.".into());
    }
    Ok(
        json!({"directory":destination,"interopDirectory":interop,"sourceDirectory":source,"catalog":catalog,"interopCatalog":interop_catalog,"inputs":inputs,"notes":notes}),
    )
}
pub fn cache_key(version: &str, inputs: &[Value]) -> Result<String> {
    let lines = inputs
        .iter()
        .map(|input| {
            Ok(format!(
                "{}|{}",
                input["relativePath"].as_str().ok_or("Invalid input path")?,
                input["sha256"].as_str().ok_or("Invalid input hash")?
            ))
        })
        .collect::<Result<Vec<_>>>()?;
    Ok(format!(
        "{:x}",
        Sha256::digest(format!("{TOOLCHAIN_ID}\n{version}\n{}", lines.join("\n")).as_bytes())
    ))
}
pub fn verify_runtime_files(interop: &Path, inputs: &[Value]) -> Result<Vec<PathBuf>> {
    let interop = absolute(interop)?;
    if !interop
        .file_name()
        .is_some_and(|p| p.eq_ignore_ascii_case("interop"))
        || inputs.is_empty()
        || inputs.len() > 128
        || inputs.iter().any(|i| {
            !safe_relative(i["relativePath"].as_str().unwrap_or(""))
                || !valid_hash(i["sha256"].as_str().unwrap_or(""))
        })
    {
        return Err("The IL2CPP runtime files have an invalid generation identity.".into());
    }
    let directory = interop.parent().ok_or("Invalid interop parent")?;
    let manifest_path = directory.join("bindings.json");
    let bytes = read_bounded(&manifest_path, 1024 * 1024)?;
    let identity: Value = serde_json::from_slice(&bytes).map_err(error)?;
    let key = cache_key(
        identity["unityVersion"]
            .as_str()
            .ok_or("Invalid Unity version")?,
        inputs,
    )?;
    let manifest=read_cache(directory,&key)?.ok_or("The IL2CPP runtime files changed or belong to another game build. Generate the helpers again.")?;
    let result = manifest["files"]
        .as_array()
        .ok_or("Invalid manifest files")?
        .iter()
        .filter_map(|f| f["relativePath"].as_str())
        .filter(|p| p.starts_with("interop/"))
        .map(|p| directory.join(p))
        .collect::<Vec<_>>();
    if result.is_empty() {
        return Err("The IL2CPP runtime file manifest contains no assemblies.".into());
    }
    Ok(result)
}
fn read_cache(directory: &Path, key: &str) -> Result<Option<Value>> {
    let attempt = || -> Result<Value> {
        let bytes = read_bounded(&directory.join("bindings.json"), 1024 * 1024)?;
        let manifest: Value = serde_json::from_slice(&bytes).map_err(error)?;
        let files = manifest["files"].as_array().ok_or("Missing cache files")?;
        if manifest["key"] != key || files.is_empty() || files.len() > 1024 {
            return Err("Invalid cache identity".into());
        }
        let mut expected = HashSet::from(["bindings.json".to_string()]);
        for file in files {
            let name = file["relativePath"].as_str().ok_or("Invalid cache path")?;
            if !safe_relative(name)
                || !expected.insert(name.to_lowercase())
                || hash(&directory.join(name))? != file["sha256"]
            {
                return Err("Invalid cache asset".into());
            }
        }
        let actual = owned_files(directory)?
            .iter()
            .map(|p| relative(directory, p).map(|s| s.to_lowercase()))
            .collect::<Result<HashSet<_>>>()?;
        if actual != expected {
            return Err("The cache file set changed".into());
        }
        Ok(manifest)
    };
    Ok(attempt().ok())
}
fn verify_inputs(game: &Path, inputs: &[Value]) -> Result<()> {
    for input in inputs {
        let path = input["relativePath"]
            .as_str()
            .ok_or("Missing module path")?;
        if !safe_relative(path) || hash(&game.join(path))? != input["sha256"] {
            return Err("The game files changed during IL2CPP generation. Generate again after its update finishes.".into());
        }
    }
    Ok(())
}
fn select_entry(directory: &Path) -> Result<PathBuf> {
    let preferred = directory.join("Assembly-CSharp.dll");
    if preferred.is_file() {
        return Ok(preferred);
    }
    let mut paths = fs::read_dir(directory)
        .map_err(error)?
        .map(|e| e.map(|e| e.path()).map_err(error))
        .collect::<Result<Vec<_>>>()?;
    paths.sort_by_key(|p| p.to_string_lossy().to_lowercase());
    paths
        .into_iter()
        .find(|p| {
            p.is_file()
                && p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll"))
                && ![
                    "system",
                    "microsoft",
                    "unity",
                    "il2cpp",
                    "mscorlib",
                    "netstandard",
                ]
                .iter()
                .any(|prefix| {
                    p.file_name()
                        .unwrap_or_default()
                        .to_string_lossy()
                        .to_ascii_lowercase()
                        .starts_with(prefix)
                })
        })
        .ok_or("No game assembly was recovered from the IL2CPP metadata.".into())
}
pub fn resolve_libraries(version: &str, root: &Path, runtime: &Path) -> Result<PathBuf> {
    let _gate = GATE
        .lock()
        .map_err(|_| "The IL2CPP generation lock failed")?;
    resolve_libraries_inner(version, root, runtime, Instant::now())
}
fn resolve_libraries_inner(
    version: &str,
    root: &Path,
    runtime: &Path,
    started: Instant,
) -> Result<PathBuf> {
    let pattern = regex::Regex::new(r"^(\d+\.\d+\.\d+)[abcfpx]\d+$").map_err(error)?;
    let found = pattern
        .captures(version)
        .ok_or("The Unity version has an unsupported format.")?;
    let core = &found[1];
    if core != "6000.3.23" {
        return Err(format!(
            "Unity {version} needs a qualified base-library/toolchain manifest before runnable IL2CPP helpers can be generated."
        ));
    }
    let folder = format!("unity-libs-{core}");
    let cache = absolute(root)?.join("helper-runtime-cache").join(&folder);
    let mut locations = vec![
        runtime.join("helper-runtime/components").join(&folder),
        runtime.join("helper-runtime").join(&folder),
        cache.clone(),
    ];
    for ancestor in runtime.ancestors().take(8) {
        locations.push(
            ancestor
                .join(".cache/helper-runtime-components")
                .join(&folder),
        );
    }
    for location in locations {
        let archive = location.join(format!("{core}.zip"));
        if archive.is_file() && hash(&archive)? == UNITY_6000_HASH {
            return extract_libraries(&archive, &location);
        }
    }
    ensure_directory(&cache)?;
    let temp = cache.join(format!("{}.download", Uuid::new_v4().simple()));
    let file_guard = OwnedFile(temp.clone());
    download_unity(core, &temp, started)?;
    if hash(&temp)? != UNITY_6000_HASH {
        return Err("The downloaded Unity libraries do not match their pinned SHA-256.".into());
    }
    let archive = cache.join(format!("{core}.zip"));
    if archive.exists() {
        fs::remove_file(&archive).map_err(error)?;
    }
    fs::rename(&temp, &archive).map_err(error)?;
    drop(file_guard);
    extract_libraries(&archive, &cache)
}
fn extract_libraries(archive: &Path, cache: &Path) -> Result<PathBuf> {
    let mut archive = zip::ZipArchive::new(File::open(archive).map_err(error)?).map_err(error)?;
    if archive.len() > 512 {
        return Err("The Unity base-library package contains too many entries.".into());
    }
    let directory = cache.join("libraries");
    ensure_directory(&directory)?;
    let mut total = 0u64;
    let mut names = HashSet::new();
    for index in 0..archive.len() {
        let mut entry = archive.by_index(index).map_err(error)?;
        let name = entry.name().to_string();
        if entry.is_dir() {
            continue;
        }
        total = total
            .checked_add(entry.size())
            .ok_or("Expanded archive size overflow")?;
        if !safe_relative(&name)
            || !name.to_ascii_lowercase().ends_with(".dll")
            || entry.unix_mode().is_some_and(|m| m & 0xf000 == 0xa000)
            || entry.size() > 128 * 1024 * 1024
            || total > 512 * 1024 * 1024
            || !names.insert(name.to_lowercase())
        {
            return Err(
                "The Unity base-library package contains an unexpected file or exceeds its limit."
                    .into(),
            );
        }
        let target = directory.join(&name);
        ensure_directory(target.parent().ok_or("Invalid library path")?)?;
        reject_link(&target)?;
        let mut file = OpenOptions::new()
            .write(true)
            .create(true)
            .truncate(true)
            .open(&target)
            .map_err(error)?;
        let copied = std::io::copy(&mut entry.by_ref().take(128 * 1024 * 1024 + 1), &mut file)
            .map_err(error)?;
        if copied != entry.size() {
            return Err("The expanded Unity library has an unexpected length.".into());
        }
    }
    if !directory.join("UnityEngine.CoreModule.dll").is_file() {
        return Err("Matching Unity base libraries are required.".into());
    }
    Ok(directory)
}
pub fn detect_version(binary: &Path) -> Result<String> {
    let directory = binary.parent().ok_or("The binary has no parent")?;
    let mut entries = fs::read_dir(directory)
        .map_err(error)?
        .filter_map(|e| e.ok())
        .filter(|e| e.file_name().to_string_lossy().ends_with("_Data"))
        .take(128)
        .collect::<Vec<_>>();
    entries.sort_by_key(|e| e.file_name());
    for entry in entries {
        if reject_link(&entry.path()).is_err() {
            continue;
        }
        let path = entry.path().join("globalgamemanagers");
        if let Ok(mut file) = File::open(path) {
            let mut header = [0u8; 256];
            let count = file.read(&mut header).map_err(error)?;
            for start in [0x14, 0x30] {
                if let Some(bytes) = header.get(start..count)
                    && let Some(end) = bytes.iter().position(|b| *b == 0)
                {
                    let version = String::from_utf8_lossy(&bytes[..end]);
                    if crate::il2cpp::valid_version(&version) {
                        return Ok(version.into_owned());
                    }
                }
            }
        }
    }
    product_version(&directory.join("UnityPlayer.dll"))
}
pub(crate) fn read_bounded(path: &Path, limit: u64) -> Result<Vec<u8>> {
    reject_link(path)?;
    let mut file = File::open(path).map_err(error)?;
    let length = file.metadata().map_err(error)?.len();
    if length > limit {
        return Err(format!("{} exceeds its bounded file size", path.display()));
    }
    let mut bytes = Vec::with_capacity(length as usize);
    Read::by_ref(&mut file)
        .take(limit + 1)
        .read_to_end(&mut bytes)
        .map_err(error)?;
    if bytes.len() as u64 != length {
        return Err("The file changed while it was read.".into());
    }
    Ok(bytes)
}
fn read_snapshot(path: &Path, expected: &Value) -> Result<Vec<u8>> {
    let bytes = read_bounded(path, MAX_FILE)?;
    if bytes.is_empty()
        || format!("{:X}", Sha256::digest(&bytes))
            != expected.as_str().ok_or("Invalid snapshot hash")?
    {
        return Err("The game changed while its input snapshot was being read.".into());
    }
    Ok(bytes)
}
pub(crate) fn hash(path: &Path) -> Result<String> {
    Ok(format!(
        "{:X}",
        Sha256::digest(read_bounded(path, MAX_FILE)?)
    ))
}
fn valid_hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|c| c.is_ascii_hexdigit())
}
pub(crate) fn safe_relative(value: &str) -> bool {
    !value.is_empty()
        && value.len() < 4096
        && !value.contains(['\\', ':', '\0'])
        && value.split('/').all(|c| {
            !c.is_empty()
                && c != "."
                && c != ".."
                && !c.ends_with(['.', ' '])
                && !c.chars().any(|x| x < ' ' || "<>\"|?*".contains(x))
        })
}
fn relative(root: &Path, path: &Path) -> Result<String> {
    let value = path
        .strip_prefix(root)
        .map_err(error)?
        .to_string_lossy()
        .replace('\\', "/");
    if !safe_relative(&value) {
        return Err("Generated files must stay inside their owned directory.".into());
    }
    Ok(value)
}
pub(crate) fn reject_link(path: &Path) -> Result<()> {
    if let Ok(meta) = fs::symlink_metadata(path) {
        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            if meta.file_attributes() & 0x400 != 0 {
                return Err("Generated files cannot use links.".into());
            }
        }
        if meta.file_type().is_symlink() {
            return Err("Generated files cannot use links.".into());
        }
    }
    Ok(())
}
pub(crate) fn ensure_directory(path: &Path) -> Result<()> {
    for parent in path.ancestors() {
        reject_link(parent)?;
    }
    fs::create_dir_all(path).map_err(error)
}
fn owned_files(directory: &Path) -> Result<Vec<PathBuf>> {
    let mut pending = vec![directory.to_path_buf()];
    let mut result = Vec::new();
    let mut count = 0;
    while let Some(path) = pending.pop() {
        reject_link(&path)?;
        for entry in fs::read_dir(path).map_err(error)? {
            let entry = entry.map_err(error)?;
            count += 1;
            if count > 2048 {
                return Err("The IL2CPP generated file set exceeds its limit.".into());
            }
            let path = entry.path();
            reject_link(&path)?;
            if entry.file_type().map_err(error)?.is_dir() {
                pending.push(path);
            } else {
                result.push(path);
            }
        }
    }
    result.sort_by_key(|p| p.to_string_lossy().to_lowercase());
    Ok(result)
}
fn deadline(started: Instant) -> Result<()> {
    if started.elapsed() > Duration::from_secs(600) {
        Err("IL2CPP binding generation exceeded its ten-minute deadline.".into())
    } else {
        Ok(())
    }
}
fn error(e: impl std::fmt::Display) -> String {
    e.to_string()
}
struct OwnedDirectory(PathBuf);
impl Drop for OwnedDirectory {
    fn drop(&mut self) {
        if self
            .0
            .file_name()
            .is_some_and(|n| n.to_string_lossy().starts_with("build-"))
            && reject_link(&self.0).is_ok()
        {
            let _ = fs::remove_dir_all(&self.0);
        }
    }
}
struct OwnedFile(PathBuf);
impl Drop for OwnedFile {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}

#[cfg(windows)]
fn product_version(path: &Path) -> Result<String> {
    use windows_sys::Win32::Storage::FileSystem::*;
    let wide = wide(&path.to_string_lossy());
    unsafe {
        let size = GetFileVersionInfoSizeW(wide.as_ptr(), std::ptr::null_mut());
        if size == 0 || size > 1024 * 1024 {
            return Ok(String::new());
        }
        let mut bytes = vec![0u8; size as usize];
        if GetFileVersionInfoW(wide.as_ptr(), 0, size, bytes.as_mut_ptr().cast()) == 0 {
            return Ok(String::new());
        }
        let mut translation = std::ptr::null_mut();
        let mut length = 0;
        let name = wide_string("\\VarFileInfo\\Translation");
        if VerQueryValueW(
            bytes.as_ptr().cast(),
            name.as_ptr(),
            &mut translation,
            &mut length,
        ) == 0
            || length < 4
        {
            return Ok(String::new());
        }
        let words = std::slice::from_raw_parts(translation.cast::<u16>(), length as usize / 2);
        for pair in words.chunks_exact(2).take(32) {
            let query = wide_string(&format!(
                "\\StringFileInfo\\{:04x}{:04x}\\ProductVersion",
                pair[0], pair[1]
            ));
            let mut value = std::ptr::null_mut();
            let mut count = 0;
            if VerQueryValueW(
                bytes.as_ptr().cast(),
                query.as_ptr(),
                &mut value,
                &mut count,
            ) != 0
                && count > 0
                && count < 256
            {
                let text = String::from_utf16_lossy(std::slice::from_raw_parts(
                    value.cast::<u16>(),
                    count as usize,
                ));
                let version = text.split([' ', '+', '(', '\0']).next().unwrap_or("");
                if crate::il2cpp::valid_version(version) {
                    return Ok(version.into());
                }
            }
        }
        Ok(String::new())
    }
}
#[cfg(windows)]
fn wide(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(Some(0)).collect()
}
#[cfg(windows)]
fn wide_string(value: &str) -> Vec<u16> {
    wide(value)
}
#[cfg(not(windows))]
fn product_version(_: &Path) -> Result<String> {
    Ok(String::new())
}
#[cfg(windows)]
fn download_unity(version: &str, target: &Path, started: Instant) -> Result<()> {
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::Networking::WinHttp::*;
    struct Handle(*mut std::ffi::c_void);
    impl Drop for Handle {
        fn drop(&mut self) {
            unsafe {
                WinHttpCloseHandle(self.0);
            }
        }
    }
    let check = |value| {
        if value == 0 {
            Err(format!(
                "Unity library download failed: {}",
                std::io::Error::last_os_error()
            ))
        } else {
            Ok(())
        }
    };
    unsafe {
        let session = Handle(WinHttpOpen(
            wide("TrainerStudioRust/1").as_ptr(),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            null(),
            null(),
            0,
        ));
        if session.0.is_null() {
            return Err("Could not open the HTTPS library download.".into());
        }
        check(WinHttpSetTimeouts(session.0, 10000, 10000, 10000, 10000))?;
        let connection = Handle(WinHttpConnect(
            session.0,
            wide("unity.bepinex.dev").as_ptr(),
            443,
            0,
        ));
        if connection.0.is_null() {
            return Err("Could not connect to the qualified Unity library server.".into());
        }
        let request = Handle(WinHttpOpenRequest(
            connection.0,
            wide("GET").as_ptr(),
            wide(&format!("/libraries/{version}.zip")).as_ptr(),
            null(),
            null(),
            null(),
            WINHTTP_FLAG_SECURE,
        ));
        if request.0.is_null() {
            return Err("Could not create the HTTPS request.".into());
        }
        check(WinHttpSendRequest(request.0, null(), 0, null(), 0, 0, 0))?;
        check(WinHttpReceiveResponse(request.0, null_mut()))?;
        let mut status = 0u32;
        let mut length = 4u32;
        check(WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            null(),
            (&mut status as *mut u32).cast(),
            &mut length,
            null_mut(),
        ))?;
        if status != 200 {
            return Err(format!("The Unity library server returned HTTP {status}."));
        }
        let download_started = Instant::now();
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(target)
            .map_err(error)?;
        let mut total = 0u64;
        let mut buffer = [0u8; 65536];
        loop {
            deadline(started)?;
            if download_started.elapsed() > Duration::from_secs(60) {
                return Err("The Unity library download exceeded sixty seconds.".into());
            }
            let mut read = 0;
            check(WinHttpReadData(
                request.0,
                buffer.as_mut_ptr().cast(),
                buffer.len() as u32,
                &mut read,
            ))?;
            if read == 0 {
                break;
            }
            total += u64::from(read);
            if total > 128 * 1024 * 1024 {
                return Err("The Unity base-library package exceeds 128 MiB.".into());
            }
            file.write_all(&buffer[..read as usize]).map_err(error)?;
        }
        Ok(())
    }
}
#[cfg(not(windows))]
fn download_unity(_: &str, _: &Path, _: Instant) -> Result<()> {
    Err("Automatic Unity library download is supported by the Windows desktop build.".into())
}
