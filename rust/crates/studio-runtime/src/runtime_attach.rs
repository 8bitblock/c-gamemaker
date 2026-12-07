//! Verified provider staging and one-time target initialization. The original
//! loader executables are never invoked; Rust owns the complete attachment state.
use crate::{Result, RuntimeError, asset_io as io, memory::Memory, windows::ProcessMemory};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{Arc, Mutex, OnceLock, atomic::AtomicBool},
    time::{Duration, Instant},
};
pub const SIDECAR: &str = "studio_managed_target.dll";
#[derive(Default)]
struct State {
    attempted: HashSet<String>,
    ready: HashSet<String>,
    initialized: HashSet<String>,
    proof: HashMap<String, (String, String)>,
}
type States = Mutex<HashMap<(u32, i64, String), Arc<Mutex<State>>>>;
fn states() -> &'static States {
    static STATES: OnceLock<States> = OnceLock::new();
    STATES.get_or_init(|| Mutex::new(HashMap::new()))
}
fn check(memory: &ProcessMemory, cancel: &AtomicBool, writes: bool) -> Result<()> {
    crate::memory::check_cancel(cancel)?;
    memory.check(None)?;
    if writes && (!memory.can_write || memory.paused()) {
        return Err(RuntimeError::invalid(
            "Runtime attachment is unavailable while writes are paused or the target is read-only.",
        ));
    }
    Ok(())
}
fn with_state<T>(
    memory: &ProcessMemory,
    runtime: &str,
    cancel: &AtomicBool,
    action: impl FnOnce(&mut State) -> Result<T>,
) -> Result<T> {
    let state = {
        let mut states = states()
            .lock()
            .map_err(|_| RuntimeError::invalid("The runtime attachment state was interrupted."))?;
        states.retain(|(pid, started, _), _| {
            crate::windows::process_identity(*pid)
                .is_ok_and(|identity| identity["startTimeUtcTicks"] == *started)
        });
        states
            .entry((memory.process_id, memory.started, runtime.into()))
            .or_default()
            .clone()
    };
    let mut action = Some(action);
    loop {
        check(memory, cancel, false)?;
        match state.try_lock() {
            Ok(mut state) => return action.take().unwrap()(&mut state),
            Err(std::sync::TryLockError::Poisoned(_)) => {
                return Err(RuntimeError::invalid(
                    "The runtime attachment state was interrupted.",
                ));
            }
            Err(_) => std::thread::sleep(Duration::from_millis(20)),
        }
    }
}
pub fn directory() -> Result<PathBuf> {
    let path = std::env::var_os("TRAINER_STUDIO_RUNTIME")
        .map(PathBuf::from)
        .or_else(|| {
            std::env::current_exe()
                .ok()
                .and_then(|path| path.parent().map(Path::to_path_buf))
        })
        .ok_or_else(|| RuntimeError::invalid("The native runtime directory is unavailable."))?;
    io::absolute(&path)
}
fn components(root: &Path, names: &[&str], rust_backend: bool) -> Result<Vec<(String, Vec<u8>)>> {
    let manifest = io::json(&root.join("components.json"), 65536)?;
    let entries = manifest["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::invalid("The runtime component manifest is empty."))?;
    if manifest["schemaVersion"] != 1
        || entries.len() != names.len()
        || entries
            .iter()
            .map(|file| io::text(file, "relativePath"))
            .collect::<HashSet<_>>()
            != names.iter().copied().collect::<HashSet<_>>()
    {
        return Err(RuntimeError::invalid(
            "The runtime components are incomplete or ambiguous. Restore the complete Rust package.",
        ));
    }
    if rust_backend && manifest["backend"] != "rust-native-v1" {
        return Err(RuntimeError::invalid(
            "This runtime package contains an older target backend. Restore the complete Rust package; the legacy service will not be loaded.",
        ));
    }
    let mut result = Vec::new();
    for entry in entries {
        let path = io::asset(root, io::text(entry, "relativePath"))?;
        io::verify(&path, entry)?;
        let bytes = io::read(&path, io::MAX_FILE)?;
        if !io::hash(&bytes).eq_ignore_ascii_case(io::text(entry, "sha256")) {
            return Err(RuntimeError::invalid(
                "A runtime component changed during staging.",
            ));
        }
        result.push((io::text(entry, "relativePath").into(), bytes));
    }
    Ok(result)
}
fn content_id(files: &[(String, Vec<u8>)]) -> String {
    let mut identities = files
        .iter()
        .map(|(name, bytes)| format!("{name}|{}|{}", io::hash(bytes), bytes.len()))
        .collect::<Vec<_>>();
    identities.sort();
    io::hash(identities.join("\n").as_bytes())
}
fn stage(
    root: &Path,
    memory: &ProcessMemory,
    family: &str,
    files: &[(String, Vec<u8>)],
) -> Result<PathBuf> {
    let identity = content_id(files);
    let folder = root
        .join("helper-runtime")
        .join(family)
        .join(format!("{}-{}", memory.process_id, memory.started))
        .join(&identity[..16]);
    for (name, bytes) in files {
        io::immutable(&io::asset(&folder, name)?, bytes)?;
    }
    io::immutable(&folder.join("snapshot.sha256"), identity.as_bytes())?;
    Ok(folder)
}
fn provider_files(assets: &Value, binding: &str, runtime: &str) -> Result<Vec<(String, Vec<u8>)>> {
    let entries = crate::providers::resolve(assets, binding, runtime)?;
    if !entries.iter().any(|file| {
        Path::new(io::text(file, "relativePath"))
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case(SIDECAR))
    }) {
        return Err(RuntimeError::invalid(
            "This helper contains a legacy managed runtime. Generate the helper again to include the Rust target engine before runtime setup or attachment.",
        ));
    }
    entries
        .into_iter()
        .map(|file| {
            let path = io::project_file(&file)?;
            let bytes = io::read(&path, io::MAX_FILE)?;
            if !io::hash(&bytes).eq_ignore_ascii_case(io::text(&file, "sha256")) {
                return Err(RuntimeError::invalid(
                    "A runtime provider changed while being staged.",
                ));
            }
            Ok((
                path.file_name().unwrap().to_string_lossy().into_owned(),
                bytes,
            ))
        })
        .collect()
}
pub fn require_migrated(files: &[Value]) -> Result<()> {
    if files.iter().any(|file| {
        Path::new(io::text(file, "relativePath"))
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case(SIDECAR))
    }) {
        Ok(())
    } else {
        Err(RuntimeError::invalid(
            "This helper's runtime predates the Rust target engine. Generate the helper again before setup; legacy runtime execution is disabled.",
        ))
    }
}
pub fn ensure(
    memory: &ProcessMemory,
    catalog: &Value,
    assets: &Value,
    root: &Path,
    cancel: &AtomicBool,
) -> Result<()> {
    let runtime = io::text(catalog, "runtime");
    let binding = io::text(catalog, "bindingId");
    let package = directory()?;
    with_state(memory, runtime, cancel, |state| {
        if state.ready.contains(binding) {
            return Ok(());
        }
        check(memory, cancel, true)?;
        let pipe = helper_pipe(memory);
        if state.attempted.contains(binding) {
            if state.initialized.contains(binding)
                && verified_engine(memory, state, binding)?
                && crate::pipe::available(
                    &pipe,
                    memory.process_id,
                    memory.started,
                    cancel,
                    Duration::from_millis(500),
                )?
            {
                state.ready.insert(binding.into());
                return Ok(());
            }
            return Err(RuntimeError::invalid(
                "Runtime initialization was already attempted for this process and binding. Inspect its log or restart the game; no second loader was started.",
            ));
        }
        match runtime {
            "Barotrauma" => {
                let files = provider_files(assets, binding, runtime)?;
                let hash = io::hash(&files.iter().find(|(name, _)| name == SIDECAR).unwrap().1);
                let loaded = memory
                    .modules()?
                    .into_iter()
                    .filter(|module| module.name.eq_ignore_ascii_case(SIDECAR))
                    .collect::<Vec<_>>();
                if loaded.len() != 1
                    || !io::file_hash(Path::new(&loaded[0].path), io::MAX_FILE)?
                        .eq_ignore_ascii_case(&hash)
                {
                    return Err(RuntimeError::invalid(
                        "Launch the game through this trainer after installing its matching Rust runtime. An older or absent target engine cannot serve this helper.",
                    ));
                }
            }
            "ClrFramework" => {
                if memory.pointer_size() != 4 {
                    return Err(RuntimeError::invalid(
                        "The CLR provider requires its verified x86 game.",
                    ));
                }
                let mut files = provider_files(assets, binding, runtime)?;
                let directory = package.join("helper-runtime/attach/ClrFramework");
                files.extend(components(
                    &directory,
                    &[
                        "TrainerStudio.ClrAttach.Bootstrap.dll",
                        "TrainerStudio.ClrAttach.exe",
                        "TrainerStudio.ClrAttach.Native.dll",
                    ],
                    false,
                )?);
                files.push((
                    "bindings/catalog.runtime.json".into(),
                    serde_json::to_vec(catalog).map_err(io::error)?,
                ));
                let folder = stage(root, memory, "clr-attached", &files)?;
                state.proof.insert(
                    binding.into(),
                    (
                        SIDECAR.into(),
                        io::hash(&files.iter().find(|(name, _)| name == SIDECAR).unwrap().1),
                    ),
                );
                let bootstrap = folder.join("TrainerStudio.ClrAttach.Bootstrap.dll");
                if bootstrap.as_os_str().len() >= 260
                    || folder
                        .join("bindings/catalog.runtime.json")
                        .as_os_str()
                        .len()
                        >= 260
                {
                    return Err(RuntimeError::invalid(
                        "The private CLR runtime path exceeds the game's path limit.",
                    ));
                }
                state.attempted.insert(binding.into());
                crate::injection::inject_clr(
                    memory,
                    &folder.join("TrainerStudio.ClrAttach.Native.dll"),
                    &bootstrap,
                    &folder,
                    cancel,
                )?;
            }
            "UnityMono" => {
                let mut component_root = package.join("helper-runtime/attach/UnityMono");
                if memory.pointer_size() == 4 {
                    component_root = component_root.join("x86");
                }
                let files = components(
                    &component_root,
                    &[
                        "TrainerStudio.MonoRuntime.Native.dll",
                        "TrainerStudio.HelperRuntime.UnityMonoAttach.dll",
                        "TrainerStudio.HelperRuntime.dll",
                        "Newtonsoft.Json.dll",
                        SIDECAR,
                    ],
                    false,
                )?;
                let folder = stage(root, memory, "mono-attached", &files)?;
                state.proof.insert(
                    binding.into(),
                    (
                        SIDECAR.into(),
                        io::hash(&files.iter().find(|(name, _)| name == SIDECAR).unwrap().1),
                    ),
                );
                let catalog_path = folder
                    .join("bindings")
                    .join(format!("{}.runtime.json", binding.to_ascii_uppercase()));
                io::immutable(
                    &catalog_path,
                    &serde_json::to_vec(catalog).map_err(io::error)?,
                )?;
                let config = folder.join(format!("runtime-{}.config", &binding[..16]));
                let text = format!(
                    "pid={}\nstarted={}\nbinding={}\nbindings={}\ngame={}\nlog={}\n",
                    memory.process_id,
                    memory.started,
                    binding.to_ascii_uppercase(),
                    folder.join("bindings").display(),
                    Path::new(&memory.path).parent().unwrap().display(),
                    folder.join("runtime.log").display()
                );
                io::immutable(&config, text.as_bytes())?;
                state.attempted.insert(binding.into());
                crate::injection::inject(
                    memory,
                    &folder.join("TrainerStudio.MonoRuntime.Native.dll"),
                    &config,
                    Duration::from_secs(120),
                    cancel,
                )?;
            }
            "UnityIl2Cpp" => {
                if memory.pointer_size() != 8 {
                    return Err(RuntimeError::invalid(
                        "The IL2CPP provider requires an x64 game.",
                    ));
                }
                let files = components(
                    &package.join("helper-runtime/attach/UnityIl2Cpp"),
                    &["TrainerStudio.Il2CppRuntime.Native.dll"],
                    true,
                )?;
                let folder = stage(root, memory, "il2cpp-attached", &files)?;
                state.proof.insert(
                    binding.into(),
                    (
                        "TrainerStudio.Il2CppRuntime.Native.dll".into(),
                        io::hash(&files[0].1),
                    ),
                );
                let catalog_path = folder.join(format!("catalog-{}.runtime.json", &binding[..16]));
                io::immutable(
                    &catalog_path,
                    &serde_json::to_vec(catalog).map_err(io::error)?,
                )?;
                let config = folder.join(format!("runtime-{}.config", &binding[..16]));
                let text = format!(
                    "pipe=\\\\.\\pipe\\{pipe}\npid={}\nstarted={}\ncatalog={}\nlog={}\nbinding={}\n",
                    memory.process_id,
                    memory.started,
                    catalog_path.display(),
                    folder.join("runtime.log").display(),
                    binding.to_ascii_uppercase()
                );
                io::immutable(&config, text.as_bytes())?;
                state.attempted.insert(binding.into());
                crate::injection::inject(
                    memory,
                    &folder.join("TrainerStudio.Il2CppRuntime.Native.dll"),
                    &config,
                    Duration::from_secs(40),
                    cancel,
                )?;
            }
            _ => {
                return Err(RuntimeError::argument(
                    "The helper runtime provider is unsupported.",
                ));
            }
        }
        if state.proof.contains_key(binding) && !verified_engine(memory, state, binding)? {
            return Err(RuntimeError::invalid(
                "The loaded target runtime does not match its verified Rust engine. An older backend cannot serve this helper.",
            ));
        }
        state.initialized.insert(binding.into());
        let deadline = Instant::now() + Duration::from_secs(8);
        while Instant::now() < deadline {
            check(memory, cancel, true)?;
            if crate::pipe::available(
                &pipe,
                memory.process_id,
                memory.started,
                cancel,
                Duration::from_millis(150),
            )? {
                state.ready.insert(binding.into());
                return Ok(());
            }
            std::thread::sleep(Duration::from_millis(100));
        }
        Err(RuntimeError::invalid(
            "The Rust target runtime initialized but its connection did not become ready. Inspect its runtime log.",
        ))
    })
}
fn verified_engine(memory: &ProcessMemory, state: &State, binding: &str) -> Result<bool> {
    let Some((name, hash)) = state.proof.get(binding) else {
        return Ok(false);
    };
    let loaded = memory
        .modules()?
        .into_iter()
        .filter(|module| module.name.eq_ignore_ascii_case(name))
        .collect::<Vec<_>>();
    Ok(loaded.len() == 1
        && io::file_hash(Path::new(&loaded[0].path), io::MAX_FILE)?.eq_ignore_ascii_case(hash))
}
pub fn helper_pipe(memory: &ProcessMemory) -> String {
    format!(
        "TrainerStudio.HelperRuntime.v1.{}.{}",
        memory.process_id, memory.started
    )
}
pub fn native(
    memory: &ProcessMemory,
    module: &str,
    hash: &str,
    root: &Path,
    cancel: &AtomicBool,
) -> Result<String> {
    let package = directory()?;
    let files = components(
        &package.join("helper-runtime/attach/NativeGame"),
        &["TrainerStudio.NativeGameRuntime.dll"],
        true,
    )?;
    let folder = stage(root, memory, "native-attached", &files)?;
    let config = folder.join("runtime.json");
    let token = if config.exists() {
        let old = io::json(&config, 65536)?;
        if old["protocolVersion"] != 1
            || old["processId"] != memory.process_id
            || old["processStartTimeUtcTicks"] != memory.started
            || !io::same_path(
                Path::new(io::text(&old, "executablePath")),
                Path::new(&memory.path),
            )
            || !io::text(&old, "executableSha256").eq_ignore_ascii_case(hash)
            || !io::valid_hash(io::text(&old, "runtimeToken"))
            || !io::same_path(
                Path::new(io::text(&old, "logPath")),
                &folder.join("runtime.log"),
            )
        {
            return Err(RuntimeError::invalid(
                "The cached native runtime configuration changed or belongs to another process.",
            ));
        }
        io::text(&old, "runtimeToken").into()
    } else {
        let token = random_token()?;
        let value = json!({"protocolVersion":1,"processId":memory.process_id,"processStartTimeUtcTicks":memory.started,"executablePath":memory.path,"executableSha256":hash.to_ascii_uppercase(),"runtimeToken":token,"logPath":folder.join("runtime.log")});
        io::atomic(
            &config,
            &serde_json::to_vec(&value).map_err(io::error)?,
            false,
        )?;
        token
    };
    with_state(memory, "NativeGame", cancel, |state| {
        if state.ready.contains(hash) {
            return Ok(());
        }
        if state.attempted.contains(hash) {
            return Ok(());
        }
        if !Path::new(&memory.path)
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case(module))
            || memory.pointer_size() != 8
        {
            return Err(RuntimeError::invalid(
                "The native runtime belongs to a different executable or architecture.",
            ));
        }
        crate::native_target::verify(
            memory,
            &json!({"expectedModule":module,"expectedSha256":hash}),
            cancel,
        )?;
        state.attempted.insert(hash.into());
        crate::injection::inject(
            memory,
            &folder.join("TrainerStudio.NativeGameRuntime.dll"),
            &config,
            Duration::from_secs(20),
            cancel,
        )?;
        state.ready.insert(hash.into());
        Ok(())
    })?;
    Ok(token)
}

fn random_token() -> Result<String> {
    #[link(name = "advapi32")]
    unsafe extern "system" {
        fn SystemFunction036(buffer: *mut std::ffi::c_void, length: u32) -> u8;
    }
    let mut bytes = [0u8; 32];
    if unsafe { SystemFunction036(bytes.as_mut_ptr().cast(), bytes.len() as u32) } == 0 {
        return Err(crate::windows::error(
            "Cannot obtain a cryptographic runtime session token",
        ));
    }
    Ok(bytes.iter().map(|byte| format!("{byte:02X}")).collect())
}
