//! Rust-owned helper generation transaction, cache validation and artifact inspection.
use crate::{Result, array, files, helper_assets, host::Platform, io, string};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeMap,
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::Instant,
};

const VERSION: &str = "rust-cil-1";
const PIPELINE: &str = "rust-native-services-1";
const BAROTRAUMA: [&str; 2] = [
    "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756",
    "4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5",
];
const TERRARIA: &str = "960A03BFF6050CF7BE16DFC1A7B19E10FC2C4F8F835A6A3B135A50DD9E6BA2F3";
#[derive(Clone)]
pub struct Operation {
    pub project: String,
    pub id: String,
    pub cancelled: Arc<AtomicBool>,
    pub committing: Arc<AtomicBool>,
}
#[derive(Default)]
pub struct Operations(Mutex<Option<Operation>>);
impl Operations {
    pub fn begin(&self, p: &Value) -> Result<Operation> {
        let project = crate::validation::identity(p, "projectId")?.to_string();
        let id = crate::validation::identity(p, "operationId")?.to_string();
        let mut state = self.0.lock().map_err(|_| "Helper operation lock failed")?;
        if state.is_some() {
            return Err("A helper is already being prepared.".into());
        }
        let op = Operation {
            project,
            id,
            cancelled: Arc::default(),
            committing: Arc::default(),
        };
        *state = Some(op.clone());
        Ok(op)
    }
    pub fn cancel(&self, p: &Value) -> Result<Value> {
        let state = self.0.lock().map_err(|_| "Helper operation lock failed")?;
        let Some(op) = state
            .as_ref()
            .filter(|op| p["projectId"] == op.project && p["operationId"] == op.id)
        else {
            return Ok(
                json!({"success":false,"message":"This helper operation is no longer running."}),
            );
        };
        if op.committing.load(Ordering::Acquire) {
            return Ok(json!({"success":false,"message":"The helper is already being saved."}));
        }
        op.cancelled.store(true, Ordering::Release);
        Ok(json!({"success":true,"message":"Helper cancellation requested."}))
    }
    pub fn finish(&self, op: &Operation) {
        if let Ok(mut state) = self.0.lock()
            && state.as_ref().is_some_and(|s| s.id == op.id)
        {
            *state = None;
        }
    }
    pub fn commit(&self, op: &Operation) -> Result<()> {
        let state = self.0.lock().map_err(|_| "Helper operation lock failed")?;
        if state.as_ref().is_none_or(|s| s.id != op.id) {
            return Err("The helper operation changed.".into());
        }
        op.check()?;
        op.committing.store(true, Ordering::Release);
        Ok(())
    }
    pub fn cancel_all(&self) {
        if let Ok(state) = self.0.lock()
            && let Some(op) = state
                .as_ref()
                .filter(|o| !o.committing.load(Ordering::Acquire))
        {
            op.cancelled.store(true, Ordering::Release);
        }
    }
}
impl Operation {
    pub fn check(&self) -> Result<()> {
        if self.cancelled.load(Ordering::Acquire) {
            Err("Helper generation cancelled.".into())
        } else {
            Ok(())
        }
    }
    fn progress(&self, platform: &dyn Platform, stage: &str, message: &str) -> Result<()> {
        self.check()?;
        platform.event(
            "maker.helper.progress",
            json!({"projectId":self.project,"operationId":self.id,"stage":stage,"message":message}),
        );
        Ok(())
    }
}
fn text<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or_default()
}
fn provider_version(runtime: &str) -> u32 {
    match runtime {
        "HitmanGlacier" | "TheHunterApex" => 2,
        "ArmaReforgerEnfusion" => 3,
        "Native" => 2,
        _ => 0,
    }
}
#[derive(PartialEq)]
struct DetectedRuntime {
    runtime: &'static str,
    executable_hash: Option<String>,
}

impl DetectedRuntime {
    fn check_catalog(&self, catalog: &Value) -> Result<()> {
        if self.executable_hash.as_deref() != catalog["sha256"].as_str() {
            return Err(
                "The native executable changed during helper discovery. Create its helper again."
                    .into(),
            );
        }
        Ok(())
    }
}

fn detect(executable: &Path) -> Result<DetectedRuntime> {
    let executable = io::absolute(executable)?;
    io::no_links(&executable)?;
    let parent = executable.parent().ok_or("Executable has no directory")?;
    let stem = executable
        .file_stem()
        .ok_or("Executable has no file name")?
        .to_string_lossy();
    let data = parent.join(format!("{stem}_Data"));
    if parent.join("GameAssembly.dll").is_file() && data.join("il2cpp_data").is_dir() {
        return Ok(DetectedRuntime {
            runtime: "UnityIl2Cpp",
            executable_hash: None,
        });
    }
    if data.join("Managed").is_dir() {
        return Ok(DetectedRuntime {
            runtime: "UnityMono",
            executable_hash: None,
        });
    }
    if executable.with_extension("runtimeconfig.json").is_file()
        && executable.with_extension("dll").is_file()
    {
        let companion = studio_discovery::dispatch(
            &json!({"method":"native.identity","executablePath":executable.with_extension("dll")}),
        );
        if companion.is_ok_and(|v| v["kind"] == "Managed") {
            return Ok(DetectedRuntime {
                runtime: "Clr",
                executable_hash: None,
            });
        }
    }
    let identity = studio_discovery::dispatch(
        &json!({"method":"native.identity","executablePath":executable}),
    )?;
    let runtime = match text(&identity, "kind") {
        "Managed" => "Clr",
        "HitmanGlacier" => "HitmanGlacier",
        "TheHunterApex" => "TheHunterApex",
        "ArmaReforgerEnfusion" => "ArmaReforgerEnfusion",
        _ => "Native",
    };
    Ok(DetectedRuntime {
        runtime,
        executable_hash: Some(string(&identity, "sha256")?.to_owned()),
    })
}
fn provider_runtime(runtime: &str, executable: &Path, inputs: &[Value]) -> Option<&'static str> {
    match runtime {
        "UnityMono" => Some("UnityMono"),
        "UnityIl2Cpp" => Some("UnityIl2Cpp"),
        "Native" | "HitmanGlacier" | "TheHunterApex" | "ArmaReforgerEnfusion" => None,
        _ => {
            if executable
                .file_name()
                .is_some_and(|n| n.to_string_lossy().eq_ignore_ascii_case("Terraria.exe"))
                && inputs.iter().any(|v| {
                    crate::host::same_path(text(v, "path"), &executable.to_string_lossy())
                        && text(v, "sha256").eq_ignore_ascii_case(TERRARIA)
                })
            {
                Some("ClrFramework")
            } else if inputs.iter().any(|v| {
                Path::new(text(v, "path"))
                    .file_name()
                    .is_some_and(|n| n.to_string_lossy().eq_ignore_ascii_case("Barotrauma.dll"))
                    && BAROTRAUMA
                        .iter()
                        .any(|h| h.eq_ignore_ascii_case(text(v, "sha256")))
            }) {
                Some("Barotrauma")
            } else {
                None
            }
        }
    }
}
fn inputs(
    executable: &Path,
    detected: &DetectedRuntime,
    runtime_dir: &Path,
    platform: &dyn Platform,
    operation: &Operation,
) -> Result<Vec<Value>> {
    let runtime = detected.runtime;
    let mut paths = BTreeMap::<String, PathBuf>::new();
    let mut add = |p: PathBuf| -> Result<()> {
        let p = io::absolute(&p)?;
        paths.insert(p.to_string_lossy().to_lowercase(), p);
        Ok(())
    };
    add(executable.to_path_buf())?;
    add(std::env::current_exe().map_err(|e| e.to_string())?)?;
    let dependencies = platform.invoke(
        "helper.dependencies",
        json!({"runtimeDirectory":runtime_dir,"runtime":runtime,"executablePath":executable}),
    )?;
    for path in dependencies
        .as_array()
        .ok_or("Invalid helper dependency list")?
    {
        add(PathBuf::from(
            path.as_str().ok_or("Invalid helper dependency path")?,
        ))?;
    }
    if !matches!(
        runtime,
        "Native" | "HitmanGlacier" | "TheHunterApex" | "ArmaReforgerEnfusion"
    ) {
        for path in studio_discovery::input_files(executable)?
            .as_array()
            .ok_or("Invalid game input list")?
        {
            add(PathBuf::from(
                path.as_str().ok_or("Invalid game input path")?,
            ))?;
        }
    }
    let metadata = executable.parent().unwrap().join(format!(
        "{}_Data/il2cpp_data/Metadata/global-metadata.dat",
        executable.file_stem().unwrap().to_string_lossy()
    ));
    if runtime == "UnityIl2Cpp" && metadata.is_file() {
        add(metadata)?;
    }
    if paths.len() > 1024 {
        return Err("The game has more than 1,024 helper input files.".into());
    }
    let mut result = Vec::new();
    for path in paths.into_values() {
        operation.check()?;
        let hash = if path == executable
            && let Some(hash) = &detected.executable_hash
        {
            hash.clone()
        } else {
            io::file_hash(&path, u64::MAX)?
        };
        result.push(json!({"path":path,"sha256":hash}));
    }
    if let Some(provider) = provider_runtime(runtime, executable, &result) {
        let provider_files = platform.invoke(
            "helper.provider.sourceFiles",
            json!({"runtime":provider,"runtimeDirectory":runtime_dir}),
        )?;
        for p in provider_files
            .as_array()
            .ok_or("Invalid provider dependency list")?
        {
            operation.check()?;
            let path = io::absolute(Path::new(p.as_str().ok_or("Invalid provider input path")?))?;
            if !result
                .iter()
                .any(|i| crate::host::same_path(text(i, "path"), &path.to_string_lossy()))
            {
                result.push(json!({"path":path,"sha256":io::file_hash(&path,u64::MAX)?}));
            }
        }
    }
    result.sort_by_key(|v| text(v, "path").to_lowercase());
    Ok(result)
}
fn outputs(directory: &Path) -> Result<Value> {
    Ok(json!(helper_assets::inventory(directory)?.into_iter().map(|path|Ok(json!({"path":path.strip_prefix(directory).map_err(|e|e.to_string())?.to_string_lossy().replace('\\',"/"),"sha256":io::file_hash(&path,files::MAX_FILE)?}))).collect::<Result<Vec<_>>>()?))
}
pub fn current(root: &Path, id: &str) -> Result<Value> {
    Ok(read_manifest(root, id, false)?.0)
}
fn read_manifest(root: &Path, id: &str, allow_older_provider: bool) -> Result<(Value, bool)> {
    crate::validation::identity(&json!({"id":id}), "id")?;
    let path = root.join("helpers").join(id).join("current.json");
    if !path.exists() {
        return Ok((Value::Null, false));
    }
    let validated: Result<(Value, bool)> = (|| {
        let manifest: Value = serde_json::from_slice(&io::read_bounded(&path, 16 * 1024 * 1024)?)
            .map_err(|e| e.to_string())?;
        if manifest["schemaVersion"] != 1
            || manifest["projectId"] != id
            || manifest["generator"] != "rust-cil"
            || manifest["generatorVersion"] != VERSION
            || manifest["pipelineVersion"] != PIPELINE
        {
            return Err("Previous helper generator version".into());
        }
        crate::validation::identity(&manifest, "starterId")?;
        let hash = text(&manifest, "artifactId");
        if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err("Invalid helper identity".into());
        }
        let expected = u64::from(provider_version(text(&manifest, "runtime")));
        let version = manifest["nativeProviderVersion"].as_u64();
        let current_provider = version == Some(expected);
        let eligible_for_migration = allow_older_provider && version.is_some_and(|v| v < expected);
        if !current_provider && !eligible_for_migration {
            return Err("Unsupported helper provider version".into());
        }
        if !io::file_hash(Path::new(string(&manifest, "dllPath")?), files::MAX_FILE)?
            .eq_ignore_ascii_case(hash)
        {
            return Err("Helper DLL changed".into());
        }
        if manifest["outputs"].as_array().is_none_or(|v| v.is_empty())
            || outputs(Path::new(string(&manifest, "directory")?))? != manifest["outputs"]
        {
            return Err("Helper files changed".into());
        }
        Ok((manifest, current_provider))
    })();
    Ok(validated.unwrap_or_default())
}
fn immutable(path: &Path, bytes: &[u8]) -> Result<()> {
    if path.exists() {
        if io::read_bounded(path, files::MAX_FILE)? != bytes {
            return Err(format!(
                "An immutable helper artifact changed: {}",
                path.display()
            ));
        }
        Ok(())
    } else {
        io::atomic_write(path, bytes, None)
    }
}
pub fn emit(response: &Value, destination: &Path, platform: &dyn Platform) -> Result<Value> {
    let mut assembly = response["assemblyPlan"].clone();
    let name = string(&assembly, "assemblyName")?.to_string();
    if name.len() > 160 || !io::safe_relative(&format!("{name}.dll")) || name.contains(['/', '\\'])
    {
        return Err("Invalid generated assembly name".into());
    }
    let companions = format!(
        "{}\n{}",
        text(response, "readme"),
        text(response, "example")
    );
    let source = format!(
        "// Companion artifacts: {}\n// Member index: {}\n{}",
        io::hash(companions.as_bytes()),
        io::hash(text(&response["plan"], "memberIndexJson").as_bytes()),
        text(response, "referenceSource")
    );
    assembly["sourceDocument"] = json!(format!("{name}.cs"));
    assembly["sourceText"] = json!(source);
    if assembly["resources"].is_null() {
        assembly["resources"] = json!([]);
    }
    let support = platform.invoke("helper.supportIdentity", json!({}))?;
    let executable = std::env::current_exe().map_err(|e| e.to_string())?;
    let native_hash = io::file_hash(&executable, u64::MAX)?;
    let provenance = json!({"generator":"rust-cil","generatorVersion":VERSION,"schemaVersion":1,"generatorSha256":native_hash,"plannerSha256":native_hash,"discoverySha256":native_hash,"transportSha256":native_hash,"supportSha256":support["sha256"],"sourceSha256":io::hash(source.as_bytes()),"pipeline":PIPELINE});
    assembly["resources"].as_array_mut().ok_or("Invalid assembly resources")?.push(json!({"name":"TrainerStudio.RustHelper.json","dataBase64":STANDARD.encode(studio_planner::dotnet_json(&provenance))}));
    let plan: studio_helper::model::Plan =
        serde_json::from_value(assembly).map_err(|e| e.to_string())?;
    let timer = Instant::now();
    let emitted = studio_helper::compile(&plan, &format!("{name}.pdb"))?;
    let duration = timer.elapsed().as_millis();
    let dir = destination.join(format!("{name}-{}", &emitted.sha256[..16]));
    let example = format!(
        "#r \"trainer-helper:{}\"\n{}",
        emitted.sha256,
        text(response, "example")
    );
    for (file, bytes) in [
        (format!("{name}.dll"), emitted.dll),
        (format!("{name}.pdb"), emitted.pdb),
        (format!("{name}.il"), emitted.source.into_bytes()),
        (format!("{name}.cs"), source.into_bytes()),
        (
            format!("{name}.xml"),
            text(response, "xmlDocumentation").as_bytes().to_vec(),
        ),
        (
            "README.txt".into(),
            text(response, "readme").as_bytes().to_vec(),
        ),
        ("Example.csx".into(), example.as_bytes().to_vec()),
    ] {
        immutable(&dir.join(file), &bytes)?;
    }
    if !response["plan"]["memberIndexJson"].is_null() {
        immutable(
            &dir.join("members.json"),
            text(&response["plan"], "memberIndexJson").as_bytes(),
        )?;
    }
    if !response["plan"]["runtimeCatalog"].is_null() {
        immutable(
            &dir.join(format!("{name}.runtime.json")),
            studio_planner::dotnet_json(&response["plan"]["runtimeCatalog"]).as_bytes(),
        )?;
    }
    Ok(
        json!({"directory":dir,"dllPath":dir.join(format!("{name}.dll")),"pdbPath":dir.join(format!("{name}.pdb")),"sourcePath":dir.join(format!("{name}.il")),"artifactId":emitted.sha256,"example":example,"emitterDurationMs":duration}),
    )
}
pub fn prepare(
    profile: &Value,
    root: &Path,
    runtime_dir: &Path,
    platform: &dyn Platform,
    operation: &Operation,
    protected: &Value,
) -> Result<Value> {
    operation.progress(
        platform,
        "detect",
        "Identifying the game and checking helper inputs…",
    )?;
    let executable = io::absolute(Path::new(string(profile, "executablePath")?))?;
    let detected = detect(&executable)?;
    let mut runtime = detected.runtime.to_owned();
    let original_inputs = inputs(&executable, &detected, runtime_dir, platform, operation)?;
    let input_hash = io::hash(
        format!(
            "{PIPELINE}\n{VERSION}\n{}\n{runtime}\n{}\n{}",
            text(profile, "displayName"),
            if runtime == "Native" {
                studio_planner::dotnet_json(&profile["helpers"])
            } else {
                String::new()
            },
            studio_planner::dotnet_json(&json!(original_inputs))
        )
        .as_bytes(),
    );
    let (previous, current_provider) = read_manifest(root, &operation.project, true)?;
    let reused = current_provider && previous["inputHash"] == input_hash;
    let mut copy = profile.clone();
    let mut manifest;
    if reused {
        operation.progress(
            platform,
            "reuse",
            "Reusing the verified helper for this game build…",
        )?;
        manifest = previous.clone();
        let directory = Path::new(string(&manifest, "directory")?);
        let original = directory.join(
            Path::new(string(&manifest, "dllPath")?)
                .file_name()
                .ok_or("Invalid helper DLL path")?,
        );
        let registered = helper_assets::register(
            &json!({"profile":copy,"root":root,"directory":directory,"dllPath":original}),
        )?;
        copy = registered["profile"].clone();
        manifest["dllPath"] = registered["dllPath"].clone();
    } else {
        operation.progress(
            platform,
            "discover",
            "Reading game fields, types and runtime metadata…",
        )?;
        let mut response = match runtime.as_str() {
            "Native" => {
                let binary = studio_discovery::native_load(&executable)?;
                detected.check_catalog(&binary)?;
                studio_planner::plan(
                    &json!({"schemaVersion":1,"operation":"native","binary":binary,"profile":profile}),
                )?
            }
            "HitmanGlacier" => studio_planner::plan(
                &json!({"schemaVersion":1,"operation":"qualifiedNative","provider":"Glacier","gameName":profile["displayName"],"executablePath":executable,"expectedSha256":detected.executable_hash}),
            )?,
            "TheHunterApex" | "ArmaReforgerEnfusion" => {
                let apex = runtime == "TheHunterApex";
                let catalog = studio_discovery::dispatch(
                    &json!({"method":if apex{"native.apex"}else{"native.enfusion"},"executablePath":executable}),
                )?;
                detected.check_catalog(&catalog)?;
                studio_planner::plan(
                    &json!({"schemaVersion":1,"operation":"qualifiedNative","provider":if apex{"Apex"}else{"Enfusion"},"catalog":catalog,"gameName":profile["displayName"]}),
                )?
            }
            "UnityIl2Cpp" => {
                let bindings = platform.invoke(
                    "helper.il2cpp.build",
                    json!({"profile":profile,"root":root}),
                )?;
                let mut planned = studio_planner::plan(
                    &json!({"schemaVersion":1,"operation":"runtime","catalog":bindings["catalog"],"gameName":profile["displayName"],"executable":executable,"runtime":runtime,"modules":bindings["inputs"],"interopMetadata":bindings["interopCatalog"]}),
                )?;
                planned["interopDirectory"] = bindings["interopDirectory"].clone();
                planned
            }
            _ => {
                let catalog = studio_discovery::discover(
                    &executable,
                    &json!({"planFieldPaths":runtime!="UnityMono"}),
                )?;
                if let Some(provider) = provider_runtime(&runtime, &executable, &original_inputs) {
                    runtime = provider.into();
                    let game_root = executable.parent().unwrap();
                    let modules=original_inputs.iter().filter(|i|crate::host::same_path(text(i,"path"),&executable.to_string_lossy())||array(&catalog,"assemblies").is_ok_and(|a|a.iter().any(|a|crate::host::same_path(text(i,"path"),text(a,"path"))))||Path::new(text(i,"path")).file_name().is_some_and(|n|n.to_string_lossy().eq_ignore_ascii_case("UnityPlayer.dll"))).map(|i|Ok(json!({"relativePath":Path::new(text(i,"path")).strip_prefix(game_root).map_err(|_|"Runtime module is outside the game folder")?.to_string_lossy().replace('\\',"/"),"sha256":i["sha256"]}))).collect::<Result<Vec<_>>>()?;
                    studio_planner::plan(
                        &json!({"schemaVersion":1,"operation":"runtime","catalog":catalog,"gameName":profile["displayName"],"executable":executable,"runtime":runtime,"modules":modules}),
                    )?
                } else {
                    studio_planner::plan(
                        &json!({"schemaVersion":1,"operation":"direct","catalog":catalog,"gameName":profile["displayName"],"executable":executable}),
                    )?
                }
            }
        };
        operation.check()?;
        let catalog = response["plan"]["runtimeCatalog"].clone();
        let provider = if !catalog.is_null() && catalog["runtime"] != "UnityMono" {
            operation.progress(
                platform,
                "bridge",
                "Saving the matching runtime bridge with the helper…",
            )?;
            let snapshot = platform.invoke(
                "helper.provider.capture",
                json!({"runtime":catalog["runtime"],"runtimeDirectory":runtime_dir}),
            )?;
            let resource = json!({"name":"TrainerStudio.HelperRuntime.ProviderSnapshot.json","dataBase64":snapshot["resource"]});
            response["assemblyPlan"]["resources"]
                .as_array_mut()
                .ok_or("Missing helper resource list")?
                .push(resource);
            Some(snapshot)
        } else {
            None
        };
        operation.progress(
            platform,
            "generate",
            "Emitting the typed helper DLL with Rust…",
        )?;
        let build = emit(
            &response,
            &root
                .join("helpers")
                .join(&operation.project)
                .join("game-helper"),
            platform,
        )?;
        if let Some(snapshot) = provider {
            platform.invoke(
                "helper.provider.stage",
                json!({"directory":build["directory"],"catalog":catalog,"snapshot":snapshot}),
            )?;
        }
        operation.check()?;
        let registered = helper_assets::register(
            &json!({"profile":copy,"root":root,"directory":build["directory"],"dllPath":build["dllPath"]}),
        )?;
        copy = registered["profile"].clone();
        let bytes = Sha256::digest(
            format!("{}|{}", operation.project, text(&registered, "artifactId")).as_bytes(),
        );
        let starter = uuid::Uuid::from_bytes_le(bytes[..16].try_into().unwrap()).to_string();
        let plan = &response["plan"];
        let runtime_members = catalog["members"].as_array().cloned().unwrap_or_default();
        let count = |key: &str| plan[key].as_array().map_or(0, Vec::len);
        let dll = Path::new(string(&build, "dllPath")?);
        manifest = json!({"schemaVersion":1,"generator":"rust-cil","generatorVersion":VERSION,"pipelineVersion":PIPELINE,"emitterDurationMs":build["emitterDurationMs"],"projectId":operation.project,"artifactId":registered["artifactId"],"inputHash":input_hash,"directory":build["directory"],"dllPath":registered["dllPath"],"example":build["example"],"starterId":starter,"starterFingerprint":"","playerValues":plan["playerValueCount"].as_u64().unwrap_or(count("playerMembers") as u64),"rootValues":plan["rootValueCount"].as_u64().unwrap_or(if catalog.is_null(){(count("rootMembers")+count("reachableMembers"))as u64}else{runtime_members.iter().filter(|v|v["kind"]=="Field").count()as u64}),"methodCount":plan["methodCount"].as_u64().unwrap_or(runtime_members.iter().filter(|v|v["kind"]=="Method").count()as u64),"collectionCount":plan["collectionCount"].as_u64().unwrap_or(count("collections")as u64),"playerPath":plan["playerPathOverride"].as_str().unwrap_or(text(&plan["player"],"reason")),"runtime":runtime,"bindingId":text(&catalog,"bindingId"),"interopDirectory":text(&response,"interopDirectory"),"runtimeCatalogPath":if catalog.is_null(){String::new()}else{dll.with_extension("runtime.json").to_string_lossy().into_owned()},"accessInstructions":text(plan,"accessInstructions"),"nativeProviderVersion":provider_version(&runtime),"notes":plan["notes"].as_array().cloned().unwrap_or_default(),"pdbPath":build["pdbPath"],"inputs":original_inputs,"outputs":outputs(Path::new(string(&build,"directory")?))?});
    }
    operation.progress(
        platform,
        "compile",
        "Checking the starter and preparing autocomplete…",
    )?;
    let compiled = platform.invoke(
        "script.compile",
        json!({"code":manifest["example"],"assets":{"files":copy["files"],"strict":false}}),
    )?;
    if compiled["success"] != true {
        return Err(format!(
            "The generated starter did not compile: {}",
            compiled["diagnostics"]
        ));
    }
    let probe = format!("{}\ngame.", text(&manifest, "example"));
    platform.invoke("maker.complete",json!({"profile":copy,"parameters":{"projectId":operation.project,"code":probe,"position":probe.encode_utf16().count(),"includeDescriptions":false}}))?;
    operation.check()?;
    let final_runtime = detect(&executable)?;
    if final_runtime != detected
        || inputs(
            &executable,
            &final_runtime,
            runtime_dir,
            platform,
            operation,
        )? != original_inputs
    {
        return Err("The game files changed during helper generation. Generate again after the update finishes.".into());
    }
    let controls = copy["controls"]
        .as_array_mut()
        .ok_or("Project controls are missing")?;
    if !reused
        && !previous.is_null()
        && !text(&previous, "starterFingerprint").is_empty()
        && previous["starterId"] != *protected
        && let Some(old) = controls
            .iter_mut()
            .find(|c| c["id"] == previous["starterId"])
        && old["script"] == previous["example"]
        && io::hash(studio_planner::dotnet_json(old).as_bytes()) == previous["starterFingerprint"]
    {
        old["script"] = manifest["example"].clone();
        manifest["starterId"] = old["id"].clone();
    } else if !reused
        && !previous.is_null()
        && controls.iter().any(|c| c["id"] == manifest["starterId"])
    {
        // Identical artifacts have the same default starter ID. Keep edited and open controls
        // independent of the new starter so future regeneration only updates generated code.
        manifest["starterId"] = json!(uuid::Uuid::new_v4().to_string());
    }
    if !controls.iter().any(|c| c["id"] == manifest["starterId"]) {
        let stem = format!("{} · Helper starter", text(profile, "displayName"));
        let mut name = stem.clone();
        let mut suffix = 2;
        while controls
            .iter()
            .any(|c| text(c, "name").eq_ignore_ascii_case(&name))
        {
            name = format!("{stem} {suffix}");
            suffix += 1;
        }
        let control=platform.invoke("authoring.normalizeControl",json!({"control":{"id":manifest["starterId"],"name":name,"kind":"Script","script":manifest["example"]}}))?;
        controls.push(control);
    }
    let starter = controls
        .iter()
        .find(|c| c["id"] == manifest["starterId"])
        .unwrap()
        .clone();
    if !reused {
        manifest["starterFingerprint"] =
            json!(io::hash(studio_planner::dotnet_json(&starter).as_bytes()));
    }
    operation.check()?;
    Ok(
        json!({"profile":copy,"starter":starter,"helper":manifest,"reused":reused,"caretPosition":text(&starter,"script").encode_utf16().count(),"compilation":compiled}),
    )
}
pub fn members(profile: &Value, manifest: &Value, p: &Value) -> Result<Value> {
    let artifact = string(manifest, "artifactId")?;
    if artifact.len() != 64 || !artifact.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err("Invalid helper artifact identity".into());
    }
    let query = text(p, "query");
    let kind = text(p, "kind").trim();
    let ty = text(p, "type").trim();
    let offset = p["offset"].as_u64().unwrap_or(0) as usize;
    let limit = p["limit"].as_u64().unwrap_or(100) as usize;
    if query.len() > 1024
        || kind.len() > 256
        || ty.len() > 8192
        || !(1..=200).contains(&limit)
        || p["offset"].as_i64().is_some_and(|v| v < 0)
    {
        return Err("Search with up to 256 characters and request 1–200 members at a time.".into());
    }
    let relative = format!("helpers/{artifact}/members.json");
    let file = array(profile, "files")?
        .iter()
        .find(|f| {
            text(f, "relativePath")
                .replace('\\', "/")
                .eq_ignore_ascii_case(&relative)
        })
        .ok_or("This helper has no saved member index. Create the helper again.")?;
    files::verify(file)?;
    let entries: Vec<Value> = serde_json::from_slice(&io::read_bounded(
        Path::new(string(file, "storedPath")?),
        files::MAX_FILE,
    )?)
    .map_err(|e| e.to_string())?;
    if entries.len() > 1_000_000 {
        return Err("The helper member index exceeds its entry limit.".into());
    }
    let terms = query
        .split_whitespace()
        .map(str::to_lowercase)
        .collect::<Vec<_>>();
    let mut total = 0;
    let mut items = Vec::new();
    for row in entries {
        for key in ["type", "member", "signature", "reason", "module", "kind"] {
            string(&row, key)?;
        }
        if p["available"]
            .as_bool()
            .is_some_and(|v| row["available"] != v)
            || (!kind.is_empty() && !text(&row, "kind").eq_ignore_ascii_case(kind))
            || (!ty.is_empty() && !text(&row, "type").eq_ignore_ascii_case(ty))
        {
            continue;
        }
        let haystack = format!(
            "{} {} {} {} {} {} {} {} 0x{:08X}",
            text(&row, "type"),
            text(&row, "member"),
            text(&row, "signature"),
            text(&row, "helperSignature"),
            text(&row, "helperName"),
            text(&row, "reason"),
            text(&row, "module"),
            text(&row, "kind"),
            row["metadataToken"].as_u64().unwrap_or(0)
        )
        .to_lowercase();
        if !terms.iter().all(|t| haystack.contains(t)) {
            continue;
        }
        if total >= offset && items.len() < limit {
            items.push(row);
        }
        total += 1;
    }
    Ok(json!({"total":total,"offset":offset,"limit":limit,"items":items}))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use uuid::Uuid;

    #[test]
    fn only_verified_older_native_manifests_can_identify_a_previous_starter() {
        let id = Uuid::new_v4().to_string();
        let root = std::env::temp_dir().join(format!("trainer-upgrade-{id}"));
        let project_dir = root.join("helpers").join(&id);
        let artifact_dir = project_dir.join("artifact");
        fs::create_dir_all(&artifact_dir).unwrap();
        let dll = artifact_dir.join("Hunter.dll");
        fs::write(&dll, b"owned helper").unwrap();
        let cache = project_dir.join("current.json");
        let mut manifest = json!({
            "schemaVersion":1, "projectId":id, "generator":"rust-cil", "generatorVersion":VERSION,
            "pipelineVersion":PIPELINE, "runtime":"TheHunterApex", "starterId":Uuid::new_v4().to_string(),
            "artifactId":io::hash(b"owned helper"), "dllPath":dll, "directory":artifact_dir,
            "outputs":outputs(&artifact_dir).unwrap()
        });
        manifest["nativeProviderVersion"] = json!(3);
        fs::write(&cache, manifest.to_string()).unwrap();
        assert!(read_manifest(&root, &id, true).unwrap().0.is_null());
        manifest["nativeProviderVersion"] = json!(1);
        fs::write(&cache, manifest.to_string()).unwrap();
        assert!(current(&root, &id).unwrap().is_null());
        assert_eq!(read_manifest(&root, &id, true).unwrap(), (manifest, false));
        fs::write(&dll, b"changed").unwrap();
        assert!(read_manifest(&root, &id, true).unwrap().0.is_null());
        fs::remove_dir_all(root).unwrap();
    }
}
