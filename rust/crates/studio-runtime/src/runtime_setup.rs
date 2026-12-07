//! Explicit helper installation and launch configuration. The journal owns only
//! files created or replaced by this service; unrelated game files are preserved.
use crate::{Result, RuntimeError, asset_io as io, providers, runtime_catalog as catalog};
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, HashSet},
    fs,
    path::{Path, PathBuf},
    sync::Mutex,
};
static SETUP: Mutex<()> = Mutex::new(());
const JOURNAL: &str = ".trainerstudio-helper-runtime.json";
const CLR_BOOTSTRAP: &str = "TrainerStudio.HelperRuntime.ClrFramework.dll";
const CLR_DIRECTORY: &str = "TrainerStudio.HelperRuntime/ClrFramework";
const CLR_MANAGER: &str = "TrainerStudio.HelperRuntime.ClrFramework.GameAppDomainManager";
pub fn dispatch(method: &str, parameters: &Value, data_root: &Path) -> Result<Value> {
    let profile = &parameters["profile"];
    let binding = io::text(parameters, "bindingId");
    match method{
    "helper.runtime.inspect"=>Ok(inspect(profile,binding,data_root).unwrap_or_else(|error|json!({"installed":false,"canInstall":false,"runtime":"Unavailable","componentVersion":"","message":error.message,"changes":[]}))),
    "helper.runtime.install"=>{let _gate=SETUP.lock().map_err(|_|RuntimeError::invalid("Runtime setup was interrupted."))?;install(profile,binding,data_root)},
    "helper.runtime.remove"=>{let _gate=SETUP.lock().map_err(|_|RuntimeError::invalid("Runtime setup was interrupted."))?;remove(profile,data_root)},
    _=>Err(RuntimeError::argument("Unknown helper runtime setup operation."))}
}
pub fn registration_path(data_root: &Path, executable: &Path) -> Result<PathBuf> {
    let path = io::absolute(executable)?;
    let identity = io::hash(path.to_string_lossy().to_uppercase().as_bytes());
    io::asset(
        data_root,
        &format!("helper-runtime/registrations/{identity}.json"),
    )
}
fn installation_root(profile: &Value, runtime: &str, data_root: &Path) -> Result<PathBuf> {
    let executable = io::absolute(Path::new(io::text(profile, "executablePath")))?;
    match runtime {
        "ClrFramework" => executable
            .parent()
            .map(Path::to_path_buf)
            .ok_or_else(|| RuntimeError::argument("The game has no directory.")),
        "Barotrauma" => {
            let identity = registration_path(data_root, &executable)?;
            io::asset(
                data_root,
                &format!(
                    "helper-runtime/installed/{}",
                    identity.file_stem().unwrap().to_string_lossy()
                ),
            )
        }
        _ => Err(RuntimeError::argument(
            "This helper runtime needs no installation.",
        )),
    }
}
fn running(executable: &Path) -> Result<bool> {
    Ok(crate::windows::process_list()?
        .as_array()
        .unwrap()
        .iter()
        .any(|process| io::same_path(Path::new(io::text(process, "executablePath")), executable)))
}
fn require_stopped(executable: &Path) -> Result<()> {
    if running(executable)? {
        return Err(RuntimeError::invalid(
            "Close the game before changing its helper runtime setup.",
        ));
    }
    Ok(())
}
fn load_catalog(profile: &Value, binding: &str) -> Result<Value> {
    if !io::valid_hash(binding) {
        return Err(RuntimeError::argument(
            "Generate this project's helper before runtime setup.",
        ));
    }
    let catalog = catalog::load(profile, binding)?;
    let executable = Path::new(io::text(profile, "executablePath"));
    catalog::verify_target(&catalog, executable)?;
    if catalog["runtime"] == "ClrFramework" {
        verify_framework(executable)?;
    }
    Ok(catalog)
}
fn attached(runtime: &str) -> Value {
    let il2cpp = runtime == "UnityIl2Cpp";
    json!({"installed":true,"canInstall":false,"runtime":runtime,"componentVersion":if il2cpp{"Attached native IL2CPP runtime"}else{"Attached Mono runtime"},"message":"No setup is needed. Start the game normally, attach, then run a control. The matching runtime is loaded on first use.","changes":["The exact game build and helper binding are verified before loading runtime files from Trainer Studio's private data folder.","No game files or existing mod loader are changed.","The runtime stays loaded until the game exits. Restart the game to unload it."]})
}
fn read_journal(path: &Path, executable: &Path) -> Result<Value> {
    let journal = io::json(path, 2 * 1024 * 1024)?;
    let files = journal["files"]
        .as_array()
        .ok_or_else(|| RuntimeError::invalid("The helper runtime setup journal is unreadable."))?;
    let mut names = HashSet::new();
    if !io::same_path(Path::new(io::text(&journal, "executablePath")), executable)
        || files.len() > 4096
        || !matches!(
            journal["runtime"].as_str(),
            Some("Barotrauma" | "ClrFramework")
        )
        || !io::valid_hash(io::text(&journal, "bindingId"))
        || files.iter().any(|file| {
            !io::relative(io::text(file, "relativePath"))
                || !io::valid_hash(io::text(file, "sha256"))
                || !names.insert(io::text(file, "relativePath").to_lowercase())
        })
    {
        return Err(RuntimeError::invalid(
            "Invalid helper runtime setup journal.",
        ));
    }
    Ok(journal)
}
fn verify_owned(root: &Path, journal: &Value) -> Result<()> {
    for file in journal["files"].as_array().unwrap() {
        let path = io::asset(root, io::text(file, "relativePath"))?;
        if path.exists()
            && !io::file_hash(&path, io::MAX_FILE)?.eq_ignore_ascii_case(io::text(file, "sha256"))
        {
            return Err(RuntimeError::invalid(format!(
                "A setup-owned file changed: {}. Preserve your edits before removing or updating setup.",
                io::text(file, "relativePath")
            )));
        }
    }
    Ok(())
}
fn inspect(profile: &Value, binding: &str, data_root: &Path) -> Result<Value> {
    let catalog = load_catalog(profile, binding)?;
    let runtime = io::text(&catalog, "runtime");
    if matches!(runtime, "UnityMono" | "UnityIl2Cpp") {
        return Ok(attached(runtime));
    }
    let executable = Path::new(io::text(profile, "executablePath"));
    let root = installation_root(profile, runtime, data_root)?;
    let path = root.join(JOURNAL);
    let mut installed = false;
    if path.exists() {
        let journal = read_journal(&path, executable)?;
        verify_owned(&root, &journal)?;
        installed = journal["bindingId"]
            .as_str()
            .is_some_and(|id| id.eq_ignore_ascii_case(binding))
            && journal["files"].as_array().unwrap().iter().all(|file| {
                io::asset(&root, io::text(file, "relativePath")).is_ok_and(|path| path.is_file())
            });
        if installed {
            let registration = registration_path(data_root, executable)?;
            installed = registration.is_file();
            if installed {
                launch_environment(data_root, executable, executable)?;
            }
        }
    }
    let running = running(executable)?;
    let version = if runtime == "ClrFramework" {
        "Terraria 1.4.5.8 / .NET Framework"
    } else if catalog["modules"]
        .as_array()
        .unwrap()
        .iter()
        .any(|module| io::text(module, "sha256").eq_ignore_ascii_case(catalog::BAROTRAUMA[1]))
    {
        "Barotrauma 1.13.5.0"
    } else {
        "Barotrauma 1.13.4.0"
    };
    Ok(
        json!({"installed":installed,"canInstall":!running,"runtime":runtime,"componentVersion":version,"message":if running{"Close the game before installing or removing its helper runtime."}else if installed{"Runtime files are installed. Start the game, attach, and run an inspection to verify the connection."}else if runtime=="ClrFramework"{"Launch the verified Terraria build normally, then attach. The exact runtime can load on first use; optional legacy startup setup applies only to launches through Trainer Studio."}else{"Install the helper runtime separately, then start the game and attach to test your code."},"changes":["Uses the exact runtime snapshot registered with this helper.","Preserves the original executable, launch configuration and unrelated game files.","Records hashes of its own files so removal refuses changed content."]}),
    )
}
struct InstallFile {
    name: String,
    bytes: Vec<u8>,
    hash: String,
}
fn install(profile: &Value, binding: &str, data_root: &Path) -> Result<Value> {
    let catalog = load_catalog(profile, binding)?;
    let runtime = io::text(&catalog, "runtime");
    if matches!(runtime, "UnityMono" | "UnityIl2Cpp") {
        return Ok(attached(runtime));
    }
    let executable = io::absolute(Path::new(io::text(profile, "executablePath")))?;
    require_stopped(&executable)?;
    let root = installation_root(profile, runtime, data_root)?;
    let journal_path = root.join(JOURNAL);
    let previous = if journal_path.exists() {
        let previous = read_journal(&journal_path, &executable)?;
        if previous["runtime"] != runtime {
            return Err(RuntimeError::invalid(
                "A different helper runtime is already installed for this game. Remove it before changing runtime families.",
            ));
        }
        verify_owned(&root, &previous)?;
        Some(previous)
    } else {
        None
    };
    providers::validate_selection(profile)?;
    let selected = providers::selected(profile);
    let provider_files = providers::resolve(&selected, binding, runtime)?;
    crate::runtime_attach::require_migrated(&provider_files)?;
    let destination = |name: &str| {
        if runtime == "ClrFramework" && name != CLR_BOOTSTRAP {
            format!("{CLR_DIRECTORY}/{name}")
        } else {
            name.to_owned()
        }
    };
    let mut files = Vec::new();
    for file in provider_files {
        let source = io::project_file(&file)?;
        let bytes = io::read(&source, io::MAX_FILE)?;
        let hash = io::hash(&bytes);
        if !hash.eq_ignore_ascii_case(io::text(&file, "sha256")) {
            return Err(RuntimeError::invalid(
                "A runtime provider changed during setup.",
            ));
        }
        files.push(InstallFile {
            name: destination(
                source
                    .file_name()
                    .unwrap()
                    .to_str()
                    .ok_or_else(|| RuntimeError::argument("A runtime filename is invalid."))?,
            ),
            hash,
            bytes,
        });
    }
    let bytes = serde_json::to_vec(&catalog).map_err(io::error)?;
    files.push(InstallFile {
        name: destination(&format!("bindings/{binding}.runtime.json")),
        hash: io::hash(&bytes),
        bytes,
    });
    let prior = previous
        .as_ref()
        .and_then(|previous| previous["files"].as_array())
        .cloned()
        .unwrap_or_default();
    let obsolete = prior
        .iter()
        .filter(|file| {
            io::text(file, "relativePath")
                .to_ascii_lowercase()
                .ends_with(".runtime.json")
                && !files.iter().any(|next| {
                    next.name
                        .eq_ignore_ascii_case(io::text(file, "relativePath"))
                })
        })
        .cloned()
        .collect::<Vec<_>>();
    let mut changed = Vec::new();
    for file in &files {
        let path = io::asset(&root, &file.name)?;
        if path.exists() {
            let hash = io::file_hash(&path, io::MAX_FILE)?;
            if hash == file.hash {
                continue;
            }
            if !prior.iter().any(|owned| {
                io::text(owned, "relativePath").eq_ignore_ascii_case(&file.name)
                    && io::text(owned, "sha256").eq_ignore_ascii_case(&hash)
            }) {
                return Err(RuntimeError::invalid(format!(
                    "Runtime setup would overwrite an existing file: {}. The file was preserved.",
                    file.name
                )));
            }
        }
        changed.push(file);
    }
    require_stopped(&executable)?;
    let mut owned = BTreeMap::new();
    for file in prior.iter().filter(|file| !obsolete.contains(file)) {
        owned.insert(io::text(file, "relativePath").to_lowercase(), file.clone());
    }
    for file in &changed {
        owned.insert(
            file.name.to_lowercase(),
            json!({"relativePath":file.name,"sha256":file.hash}),
        );
    }
    let next = json!({"executablePath":executable,"runtime":runtime,"bindingId":binding,"files":owned.into_values().collect::<Vec<_>>()});
    let old_journal = if journal_path.exists() {
        Some(io::read(&journal_path, 2 * 1024 * 1024)?)
    } else {
        None
    };
    let mut rollback: Vec<(PathBuf, Option<Vec<u8>>)> = Vec::new();
    let registration_path = registration_path(data_root, &executable)?;
    let transaction = (|| -> Result<()> {
        io::atomic(
            &journal_path,
            &serde_json::to_vec(&next).map_err(io::error)?,
            true,
        )?;
        for file in &changed {
            let path = io::asset(&root, &file.name)?;
            rollback.push((
                path.clone(),
                if path.exists() {
                    Some(io::read(&path, io::MAX_FILE)?)
                } else {
                    None
                },
            ));
            io::atomic(&path, &file.bytes, true)?;
        }
        for file in &obsolete {
            let path = io::asset(&root, io::text(file, "relativePath"))?;
            if path.exists() {
                rollback.push((path.clone(), Some(io::read(&path, io::MAX_FILE)?)));
                fs::remove_file(&path).map_err(io::error)?;
            }
        }
        let bootstrap = root.join(if runtime == "ClrFramework" {
            CLR_BOOTSTRAP
        } else {
            "TrainerStudio.HelperRuntime.Barotrauma.dll"
        });
        let registration = json!({"executablePath":executable,"runtime":runtime,"bindingId":binding,"installationRoot":root,"bootstrapPath":bootstrap,"bootstrapSha256":io::file_hash(&bootstrap,io::MAX_FILE)?,"files":files.iter().map(|file|json!({"relativePath":file.name,"sha256":file.hash,"size":file.bytes.len()})).collect::<Vec<_>>()});
        rollback.push((
            registration_path.clone(),
            if registration_path.exists() {
                Some(io::read(&registration_path, 2 * 1024 * 1024)?)
            } else {
                None
            },
        ));
        io::atomic(
            &registration_path,
            &serde_json::to_vec(&registration).map_err(io::error)?,
            true,
        )?;
        Ok(())
    })();
    if let Err(cause) = transaction {
        let mut errors = Vec::new();
        for (path, bytes) in rollback.into_iter().rev() {
            let result = match bytes {
                Some(bytes) => io::atomic(&path, &bytes, true),
                None => fs::remove_file(&path)
                    .or_else(|e| {
                        if e.kind() == std::io::ErrorKind::NotFound {
                            Ok(())
                        } else {
                            Err(e)
                        }
                    })
                    .map_err(io::error),
            };
            if let Err(error) = result {
                errors.push(error.message);
            }
        }
        let result = match old_journal {
            Some(bytes) => io::atomic(&journal_path, &bytes, true),
            None => fs::remove_file(&journal_path)
                .or_else(|e| {
                    if e.kind() == std::io::ErrorKind::NotFound {
                        Ok(())
                    } else {
                        Err(e)
                    }
                })
                .map_err(io::error),
        };
        if let Err(error) = result {
            errors.push(error.message);
        }
        return Err(if errors.is_empty() {
            cause
        } else {
            RuntimeError::invalid(format!(
                "{} Setup rollback needs review: {}",
                cause.message,
                errors.join("; ")
            ))
        });
    }
    inspect(profile, binding, data_root)
}
fn remove(profile: &Value, data_root: &Path) -> Result<Value> {
    let executable = io::absolute(Path::new(io::text(profile, "executablePath")))?;
    require_stopped(&executable)?;
    let registration_path = registration_path(data_root, &executable)?;
    if !registration_path.exists() {
        return Ok(
            json!({"success":false,"message":"No helper runtime setup is recorded for this game."}),
        );
    }
    let registration = io::json(&registration_path, 2 * 1024 * 1024)?;
    if !io::same_path(
        Path::new(io::text(&registration, "executablePath")),
        &executable,
    ) {
        return Err(RuntimeError::invalid(
            "The runtime registration belongs to another executable.",
        ));
    }
    let root = installation_root(profile, io::text(&registration, "runtime"), data_root)?;
    if !io::same_path(
        &root,
        Path::new(io::text(&registration, "installationRoot")),
    ) {
        return Err(RuntimeError::invalid(
            "The runtime installation root changed.",
        ));
    }
    let journal_path = root.join(JOURNAL);
    let journal = read_journal(&journal_path, &executable)?;
    verify_owned(&root, &journal)?;
    require_stopped(&executable)?;
    let mut directories = Vec::new();
    for file in journal["files"].as_array().unwrap() {
        let path = io::asset(&root, io::text(file, "relativePath"))?;
        if path.exists() {
            fs::remove_file(&path).map_err(io::error)?;
        }
        if let Some(parent) = path.parent() {
            directories.push(parent.to_path_buf());
        }
    }
    directories.sort_by_key(|path| std::cmp::Reverse(path.as_os_str().len()));
    directories.dedup();
    for directory in directories {
        let mut current = directory.as_path();
        while current != root && current.starts_with(&root) && current.exists() {
            if fs::read_dir(current).map_err(io::error)?.next().is_some() {
                break;
            }
            fs::remove_dir(current).map_err(io::error)?;
            let Some(parent) = current.parent() else {
                break;
            };
            current = parent;
        }
    }
    fs::remove_file(journal_path).map_err(io::error)?;
    fs::remove_file(registration_path).map_err(io::error)?;
    Ok(
        json!({"success":true,"message":"Removed unchanged files owned by Trainer Studio's runtime setup. Other loader files and configuration were preserved."}),
    )
}
pub fn verify_framework(executable: &Path) -> Result<()> {
    if !executable
        .file_name()
        .is_some_and(|name| name.eq_ignore_ascii_case("Terraria.exe"))
        || !io::file_hash(executable, u64::MAX)?.eq_ignore_ascii_case(catalog::TERRARIA)
    {
        return Err(RuntimeError::invalid(
            "The CLR runtime provider requires the verified original Terraria 1.4.5.8 build. Regenerate the helper after restoring the supported game build.",
        ));
    }
    let config = PathBuf::from(format!("{}.config", executable.display()));
    if config.exists() {
        let bytes = io::read(&config, 4 * 1024 * 1024)?;
        let mut reader = quick_xml::Reader::from_reader(bytes.as_slice());
        loop {
            match reader.read_event() {
                Ok(
                    quick_xml::events::Event::Start(element)
                    | quick_xml::events::Event::Empty(element),
                ) if matches!(
                    element.local_name().as_ref(),
                    b"appDomainManagerAssembly" | b"appDomainManagerType"
                ) =>
                {
                    return Err(RuntimeError::invalid(
                        "The game already configures an AppDomainManager. Its configuration was preserved; review the existing runtime before setting up this helper.",
                    ));
                }
                Ok(quick_xml::events::Event::DocType(_)) => {
                    return Err(RuntimeError::invalid(
                        "External XML entities are not accepted in game runtime configuration.",
                    ));
                }
                Ok(quick_xml::events::Event::Eof) => break,
                Err(error) => return Err(io::error(error)),
                _ => {}
            }
        }
    }
    Ok(())
}
pub fn launch_environment(
    data_root: &Path,
    executable: &Path,
    launch: &Path,
) -> Result<BTreeMap<String, String>> {
    let registration_path = registration_path(data_root, executable)?;
    let mut environment = BTreeMap::new();
    if !registration_path.exists() {
        return Ok(environment);
    }
    let registration = io::json(&registration_path, 2 * 1024 * 1024)?;
    if !io::same_path(
        Path::new(io::text(&registration, "executablePath")),
        executable,
    ) {
        return Err(RuntimeError::invalid(
            "The runtime registration belongs to another game.",
        ));
    }
    let bootstrap = Path::new(io::text(&registration, "bootstrapPath"));
    if !bootstrap.is_absolute()
        || bootstrap.to_string_lossy().contains(';')
        || !io::valid_hash(io::text(&registration, "bootstrapSha256"))
        || !io::file_hash(bootstrap, io::MAX_FILE)?
            .eq_ignore_ascii_case(io::text(&registration, "bootstrapSha256"))
    {
        return Err(RuntimeError::invalid(
            "The helper runtime bootstrap changed. Open Runtime setup.",
        ));
    }
    match io::text(&registration, "runtime") {
        "Barotrauma" => {
            let root = Path::new(io::text(&registration, "installationRoot"));
            let files = registration["files"].as_array().ok_or_else(|| {
                RuntimeError::invalid("The helper runtime installation is incomplete.")
            })?;
            crate::runtime_attach::require_migrated(files)?;
            for file in files {
                io::verify(&io::asset(root, io::text(file, "relativePath"))?, file)?;
            }
            let module = io::absolute(executable)?
                .parent()
                .unwrap()
                .join("Barotrauma.dll");
            let hash = io::file_hash(&module, u64::MAX)?;
            if !catalog::BAROTRAUMA
                .iter()
                .any(|expected| expected.eq_ignore_ascii_case(&hash))
            {
                return Err(RuntimeError::invalid(
                    "The helper runtime requires an exactly verified Barotrauma 1.13.4.0 or 1.13.5.0 build.",
                ));
            }
            let inherited = std::env::var("DOTNET_STARTUP_HOOKS").unwrap_or_default();
            let mut hooks = inherited
                .split(';')
                .filter(|hook| !hook.is_empty())
                .map(str::to_owned)
                .collect::<Vec<_>>();
            if !hooks
                .iter()
                .any(|hook| io::same_path(Path::new(hook), bootstrap))
            {
                hooks.push(bootstrap.to_string_lossy().into_owned());
            }
            environment.insert("DOTNET_STARTUP_HOOKS".into(), hooks.join(";"));
        }
        "ClrFramework" => {
            verify_framework(executable)?;
            if !io::same_path(launch, executable) {
                return Err(RuntimeError::invalid(
                    "The CLR helper must launch the project's original game executable directly. Set Launch executable to the same path as Target executable.",
                ));
            }
            let executable = io::absolute(executable)?;
            let root = executable.parent().unwrap();
            if !io::same_path(root, Path::new(io::text(&registration, "installationRoot")))
                || !io::same_path(&root.join(CLR_BOOTSTRAP), bootstrap)
                || !io::valid_hash(io::text(&registration, "bindingId"))
            {
                return Err(RuntimeError::invalid(
                    "The CLR runtime registration has invalid paths or identities. Open Runtime setup.",
                ));
            }
            let expected = providers::required("ClrFramework")?
                .into_iter()
                .map(|name| {
                    if name == CLR_BOOTSTRAP {
                        name
                    } else {
                        format!("{CLR_DIRECTORY}/{name}")
                    }
                })
                .chain(Some(format!(
                    "{CLR_DIRECTORY}/bindings/{}.runtime.json",
                    io::text(&registration, "bindingId")
                )))
                .collect::<HashSet<_>>();
            let files = registration["files"].as_array().ok_or_else(|| {
                RuntimeError::invalid("The CLR helper installation is incomplete.")
            })?;
            if files.len() != expected.len()
                || files
                    .iter()
                    .map(|file| io::text(file, "relativePath").to_owned())
                    .collect::<HashSet<_>>()
                    != expected
            {
                return Err(RuntimeError::invalid(
                    "The CLR helper installation is incomplete. Open Runtime setup to restore its exact files.",
                ));
            }
            for file in files {
                io::verify(&io::asset(root, io::text(file, "relativePath"))?, file)?;
            }
            if files
                .iter()
                .find(|file| file["relativePath"] == CLR_BOOTSTRAP)
                .unwrap()["sha256"]
                != registration["bootstrapSha256"]
            {
                return Err(RuntimeError::invalid(
                    "The CLR bootstrap identity differs from its installation manifest.",
                ));
            }
            environment.insert(
                "APPDOMAIN_MANAGER_ASM".into(),
                studio_discovery::assembly_full_name(bootstrap).map_err(RuntimeError::invalid)?,
            );
            environment.insert("APPDOMAIN_MANAGER_TYPE".into(), CLR_MANAGER.into());
            environment.insert(
                "TRAINER_STUDIO_CLR_RUNTIME_ROOT".into(),
                root.join(CLR_DIRECTORY).to_string_lossy().into_owned(),
            );
            for (key, value) in &environment {
                if std::env::var(key)
                    .is_ok_and(|existing| !existing.is_empty() && existing != *value)
                {
                    return Err(RuntimeError::invalid(format!(
                        "An inherited {key} setting conflicts with this game's helper. Its value was preserved."
                    )));
                }
            }
        }
        _ => {
            return Err(RuntimeError::invalid(
                "The recorded helper runtime is unsupported.",
            ));
        }
    }
    Ok(environment)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn changed_owned_files_are_preserved_and_registration_is_target_specific() {
        let root = std::env::temp_dir().join(format!("studio-setup-{}", uuid::Uuid::new_v4()));
        let target = root.join("game.exe");
        let a = registration_path(&root, &target).unwrap();
        assert_ne!(
            a,
            registration_path(&root, &root.join("other.exe")).unwrap()
        );
        let file = root.join("owned.dll");
        io::atomic(&file, b"mine", false).unwrap();
        let journal = json!({"files":[{"relativePath":"owned.dll","sha256":io::hash(b"mine")}]});
        verify_owned(&root, &journal).unwrap();
        io::atomic(&file, b"user changed", true).unwrap();
        assert!(verify_owned(&root, &journal).is_err());
        assert_eq!(io::read(&file, 1024).unwrap(), b"user changed");
        fs::remove_dir_all(root).unwrap();
    }
}
