use crate::{Result, archive, array, assets, files, io, string, validation};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs::{self, File, OpenOptions},
    io::{Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
};
const MAGIC: &[u8; 16] = b"TRAINERBUNDLE01!";
const FOOTER: u64 = 112;
const MAX_TOTAL: u64 = 8 * 1024 * 1024 * 1024;
pub trait Compiler {
    fn validate_scripts(&mut self, profile: &Value) -> Result<Vec<String>>;
    fn check(&self) -> Result<()> {
        Ok(())
    }
}
pub struct NoCompiler;
impl Compiler for NoCompiler {
    fn validate_scripts(&mut self, profile: &Value) -> Result<Vec<String>> {
        if array(profile, "controls")?
            .iter()
            .any(|c| matches!(c["kind"].as_str(), Some("Script" | "ScriptToggle")))
        {
            return Err(
                "The managed script compiler service is required for this project's scripts."
                    .into(),
            );
        }
        Ok(Vec::new())
    }
}
fn selection(request: &Value, profiles: &[Value]) -> Result<Vec<Value>> {
    validation::identity(request, "bundleId")?;
    let ids = array(request, "projectIds")?;
    if ids.is_empty() || ids.len() > 1024 {
        return Err("Choose 1–1024 distinct projects.".into());
    }
    let mut distinct = HashSet::new();
    let mut selected = Vec::new();
    if let Some(files) = request["selectedFileIds"].as_object()
        && (files.len() != ids.len()
            || files
                .keys()
                .any(|key| !ids.iter().any(|id| id.as_str() == Some(key))))
    {
        return Err("File selections must name each selected project exactly once.".into());
    }
    for id in ids {
        let id = id.as_str().ok_or("Invalid project identity")?;
        let parsed = uuid::Uuid::parse_str(id).map_err(|e| e.to_string())?;
        if parsed.is_nil() || !distinct.insert(parsed) {
            return Err("Duplicate or empty selected project identity.".into());
        }
        let mut profile = profiles
            .iter()
            .find(|p| p["id"].as_str() == Some(id))
            .ok_or("Selected project is missing")?
            .clone();
        if profile["archived"].as_bool() == Some(true) {
            return Err("Selected project is archived.".into());
        }
        if let Some(selections) = request["selectedFileIds"].as_object() {
            let ids = selections
                .get(id)
                .and_then(Value::as_array)
                .ok_or("Missing selected-file list")?;
            let mut seen = HashSet::new();
            for fid in ids {
                let id = fid.as_str().ok_or("Invalid selected file identity")?;
                if !seen.insert(id)
                    || uuid::Uuid::parse_str(id)
                        .map_err(|e| e.to_string())?
                        .is_nil()
                {
                    return Err("Duplicate or empty selected file identity.".into());
                }
                let file = array(&profile, "files")?
                    .iter()
                    .find(|file| file["id"] == *fid)
                    .ok_or("Selected file does not belong to this game")?;
                if file["builderOnly"].as_bool() == Some(true) {
                    return Err("Builder-only files cannot be included in the executable.".into());
                }
            }
            for file in profile["files"]
                .as_array_mut()
                .ok_or("Project files missing")?
            {
                file["includeInNextBuild"] =
                    json!(file["builderOnly"].as_bool() != Some(true) && ids.contains(&file["id"]));
            }
        }
        selected.push(profile);
    }
    Ok(selected)
}
fn resources(args: &Value) -> Result<PathBuf> {
    let root = io::absolute(Path::new(string(args, "resources")?))?;
    let template: Value =
        serde_json::from_slice(&io::read_bounded(&root.join("template.json"), 1024 * 1024)?)
            .map_err(|e| e.to_string())?;
    if template["schemaVersion"] != 1
        || template["backend"] != "rust-native"
        || !io::file_hash(&root.join("PortableLauncher.exe"), 512 * 1024 * 1024)?
            .eq_ignore_ascii_case(string(&template, "stubSha256")?)
        || !io::file_hash(&root.join("player-runtime.zip"), MAX_TOTAL)?
            .eq_ignore_ascii_case(string(&template, "runtimeSha256")?)
    {
        return Err("Portable build resources failed their integrity check.".into());
    }
    Ok(root)
}
pub fn validate(args: &Value, compiler: &mut dyn Compiler) -> Result<Value> {
    compiler.check()?;
    let mut errors = Vec::new();
    let request = &args["request"];
    let profiles = match selection(request, array(args, "profiles")?) {
        Ok(p) => p,
        Err(e) => return Ok(json!([e])),
    };
    let output = Path::new(string(request, "outputPath")?);
    if !output.is_absolute()
        || !output
            .extension()
            .is_some_and(|v| v.eq_ignore_ascii_case("exe"))
    {
        errors.push("Choose an absolute output path ending in .exe.".into());
    }
    let full = io::absolute(output)?;
    match resources(args) {
        Ok(resource) => {
            if full == resource.join("PortableLauncher.exe") {
                errors.push("The output cannot replace the portable launcher template.".into());
            }
        }
        Err(e) => errors.push(e),
    }
    for profile in &profiles {
        compiler.check()?;
        let result = (|| {
            validation::profile(profile, true)?;
            for path in std::iter::once(string(profile, "executablePath")?)
                .chain(std::iter::once(
                    profile["launchExecutablePath"].as_str().unwrap_or_default(),
                ))
                .chain(
                    array(profile, "files")?
                        .iter()
                        .filter_map(|f| f["storedPath"].as_str()),
                )
            {
                if Path::new(path).is_absolute() && io::absolute(Path::new(path))? == full {
                    return Err("The portable build cannot replace a game executable or stored project file.".into());
                }
            }
            if !io::file_hash(Path::new(string(profile, "executablePath")?), u64::MAX)?
                .eq_ignore_ascii_case(string(profile, "expectedSha256")?)
            {
                return Err("Current game build has not been accepted.".into());
            }
            if let Some(icon) = profile["iconPath"].as_str().filter(|p| !p.is_empty()) {
                assets::icon(Path::new(icon))?;
            }
            for adapter in array(profile, "adapters")? {
                assets::verify_adapter(adapter)?;
            }
            for file in array(profile, "files")?.iter().filter(|f| {
                f["includeInNextBuild"].as_bool() == Some(true)
                    && f["builderOnly"].as_bool() != Some(true)
            }) {
                files::verify(file)?;
            }
            compiler.validate_scripts(profile)
        })();
        match result {
            Ok(messages) => errors.extend(
                messages
                    .into_iter()
                    .map(|e| format!("{}: {e}", profile["displayName"].as_str().unwrap_or("Game"))),
            ),
            Err(e) => errors.push(format!(
                "{}: {e}",
                profile["displayName"].as_str().unwrap_or("Game")
            )),
        }
    }
    Ok(json!(errors))
}
pub fn build(args: &Value, compiler: &mut dyn Compiler) -> Result<Value> {
    let errors = validate(args, compiler)?;
    if !errors.as_array().unwrap().is_empty() {
        return Err(errors
            .as_array()
            .unwrap()
            .iter()
            .filter_map(Value::as_str)
            .collect::<Vec<_>>()
            .join("\n"));
    }
    let request = &args["request"];
    let mut selected = selection(request, array(args, "profiles")?)?;
    let root = io::absolute(Path::new(string(args, "root")?))?;
    let resources = resources(args)?;
    let history = io::asset_path(
        &root,
        &format!(
            "builds/{}/{}",
            string(request, "bundleId")?,
            uuid::Uuid::new_v4().simple()
        ),
    )?;
    let staging = history.join("staging");
    let symbols = history.join("symbols");
    fs::create_dir_all(&staging).map_err(|e| e.to_string())?;
    assets::copy_tree(&resources.join("symbols"), &symbols)?;
    io::atomic_write(
        &history.join("source/projects.json"),
        &serde_json::to_vec(&selected).map_err(|e| e.to_string())?,
        None,
    )?;
    let built = assets::now();
    for profile in &mut selected {
        compiler.check()?;
        let id = string(profile, "id")?.to_owned();
        let prefix = format!("data/published/{id}");
        let trainer_root = io::asset_path(&staging, &prefix)?;
        fs::create_dir_all(&trainer_root).map_err(|e| e.to_string())?;
        if let Some(icon) = profile["iconPath"].as_str().filter(|s| !s.is_empty()) {
            let (extension, bytes) = assets::icon(Path::new(icon))?;
            let relative = format!("{prefix}/icon.{extension}");
            io::atomic_write(&io::asset_path(&staging, &relative)?, &bytes, None)?;
            profile["iconPath"] = json!(format!("bundle:{relative}"));
        }
        let originals = array(profile, "files")?.clone();
        let include = originals
            .iter()
            .filter(|f| {
                f["includeInNextBuild"].as_bool() == Some(true)
                    && f["builderOnly"].as_bool() != Some(true)
            })
            .cloned()
            .collect::<Vec<_>>();
        profile["files"] = files::copy(&include, &trainer_root.join("files"))?;
        for file in profile["files"].as_array_mut().unwrap() {
            let path = Path::new(string(file, "storedPath")?);
            let relative = path
                .strip_prefix(&staging)
                .map_err(|e| e.to_string())?
                .to_string_lossy()
                .replace('\\', "/");
            file["storedPath"] = json!(format!("bundle:{relative}"));
        }
        for file in originals.iter().filter(|f| {
            f["builderOnly"].as_bool() == Some(true)
                || (f["includeInNextBuild"].as_bool() == Some(true)
                    && f["relativePath"]
                        .as_str()
                        .is_some_and(|p| p.to_lowercase().ends_with(".dll")))
        }) {
            files::verify(file)?;
            let destination = io::asset_path(
                &symbols,
                &format!("projects/{id}/{}", string(file, "relativePath")?),
            )?;
            fs::create_dir_all(destination.parent().unwrap()).map_err(|e| e.to_string())?;
            fs::copy(string(file, "storedPath")?, destination).map_err(|e| e.to_string())?;
        }
        let mut adapters = Vec::new();
        for original in array(profile, "adapters")? {
            assets::verify_adapter(original)?;
            let aid = string(original, "id")?;
            let source_root = history.join("source").join("adapters").join(&id).join(aid);
            io::atomic_write(
                &source_root.join("definition.json"),
                &serde_json::to_vec(original).map_err(|e| e.to_string())?,
                None,
            )?;
            for source in array(original, "sources")? {
                io::atomic_write(
                    &io::asset_path(&source_root.join("source"), string(source, "name")?)?,
                    string(source, "content")?.as_bytes(),
                    None,
                )?;
            }
            for asset in array(original, "assets")?.iter().filter(|a| {
                a["relativePath"].as_str().is_some_and(|p| {
                    p.to_lowercase().ends_with(".pdb") || p.to_lowercase().ends_with(".dll")
                })
            }) {
                let destination = io::asset_path(
                    &symbols,
                    &format!("adapters/{id}/{aid}/{}", string(asset, "relativePath")?),
                )?;
                fs::create_dir_all(destination.parent().unwrap()).map_err(|e| e.to_string())?;
                fs::copy(
                    io::asset_path(
                        Path::new(string(original, "assetRoot")?),
                        string(asset, "relativePath")?,
                    )?,
                    destination,
                )
                .map_err(|e| e.to_string())?;
            }
            let mut runtime = original.clone();
            runtime["sources"] = json!([]);
            runtime["assets"] = json!(
                array(original, "assets")?
                    .iter()
                    .filter(|a| !a["relativePath"]
                        .as_str()
                        .is_some_and(|p| p.to_lowercase().ends_with(".pdb")))
                    .cloned()
                    .collect::<Vec<_>>()
            );
            runtime["builtSourceSha256"] = json!(assets::source_hash(&runtime));
            let mut copied = assets::copy_adapter(&runtime, &trainer_root.join("adapters"))?;
            let relative = Path::new(string(&copied, "assetRoot")?)
                .strip_prefix(&staging)
                .map_err(|e| e.to_string())?
                .to_string_lossy()
                .replace('\\', "/");
            copied["assetRoot"] = json!(format!("bundle:{relative}"));
            adapters.push(copied);
        }
        profile["adapters"] = json!(adapters);
        for control in profile["controls"].as_array_mut().unwrap() {
            control["recipe"]["sessionId"] = Value::Null;
        }
        profile["sourceRoot"] = json!("");
        let snapshot = json!({"schemaVersion":validation::required_schema(profile),"profile":profile,"publishedAt":built});
        io::atomic_write(
            &staging.join("documents").join(format!("{id}.json")),
            &serde_json::to_vec(&snapshot).map_err(|e| e.to_string())?,
            None,
        )?;
    }
    let manifest = json!({"schemaVersion":1,"bundleId":request["bundleId"],"builtAt":built,"projectIds":request["projectIds"]});
    io::atomic_write(
        &staging.join("bundle.json"),
        &serde_json::to_vec(&manifest).map_err(|e| e.to_string())?,
        None,
    )?;
    let content = history.join("content.zip");
    compiler.check()?;
    archive::write_tree(&staging, &content)?;
    let output = io::absolute(Path::new(string(request, "outputPath")?))?;
    io::no_links(&output)?;
    fs::create_dir_all(output.parent().unwrap()).map_err(|e| e.to_string())?;
    let temporary = output.parent().unwrap().join(format!(
        ".trainer-build-{}.tmp",
        uuid::Uuid::new_v4().simple()
    ));
    let built_result = (|| {
        let id = write_bundle(
            &resources.join("PortableLauncher.exe"),
            &resources.join("player-runtime.zip"),
            &content,
            &temporary,
        )?;
        let result = json!({"exePath":output,"buildId":id,"symbolsDirectory":symbols,"diagnostics":["Matching runtime and helper symbols were retained in this build's symbols folder."]});
        io::atomic_write(
            &history.join("build.json"),
            &serde_json::to_vec(&json!({"request":request,"result":result,"builtAt":built}))
                .map_err(|e| e.to_string())?,
            None,
        )?;
        compiler.check()?;
        io::replace(&temporary, &output, None)?;
        Ok(result)
    })();
    if temporary.exists() {
        let _ = fs::remove_file(&temporary);
    }
    built_result
}
#[derive(Clone)]
struct Footer {
    stub: u64,
    runtime: u64,
    content: u64,
    runtime_hash: [u8; 32],
    content_hash: [u8; 32],
}
impl Footer {
    fn id(&self) -> String {
        let mut h = Sha256::new();
        h.update(self.runtime_hash);
        h.update(self.content_hash);
        format!("{:x}", h.finalize())
    }
}
fn digest(path: &Path) -> Result<[u8; 32]> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    let mut buffer = [0u8; 131072];
    loop {
        let n = file.read(&mut buffer).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        hasher.update(&buffer[..n]);
    }
    Ok(hasher.finalize().into())
}
pub fn write_bundle(stub: &Path, runtime: &Path, content: &Path, output: &Path) -> Result<String> {
    for path in [stub, runtime, content, output] {
        io::no_links(path)?;
    }
    let mut source = File::open(stub).map_err(|e| e.to_string())?;
    let mut mz = [0u8; 2];
    source.read_exact(&mut mz).map_err(|e| e.to_string())?;
    if &mz != b"MZ" {
        return Err("Portable stub is not a Windows executable.".into());
    }
    let footer = Footer {
        stub: source.metadata().map_err(|e| e.to_string())?.len(),
        runtime: fs::metadata(runtime).map_err(|e| e.to_string())?.len(),
        content: fs::metadata(content).map_err(|e| e.to_string())?.len(),
        runtime_hash: digest(runtime)?,
        content_hash: digest(content)?,
    };
    if footer.runtime == 0
        || footer.content == 0
        || footer
            .runtime
            .checked_add(footer.content)
            .is_none_or(|v| v > MAX_TOTAL)
    {
        return Err("Portable archives exceed their size limits.".into());
    }
    let mut bytes = [0u8; FOOTER as usize];
    bytes[..16].copy_from_slice(MAGIC);
    bytes[16..20].copy_from_slice(&1i32.to_le_bytes());
    bytes[20..28].copy_from_slice(&footer.stub.to_le_bytes());
    bytes[28..36].copy_from_slice(&footer.runtime.to_le_bytes());
    bytes[36..44].copy_from_slice(&footer.content.to_le_bytes());
    bytes[44..76].copy_from_slice(&footer.runtime_hash);
    bytes[76..108].copy_from_slice(&footer.content_hash);
    let mut target = OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(output)
        .map_err(|e| e.to_string())?;
    for path in [stub, runtime, content] {
        let mut source = File::open(path).map_err(|e| e.to_string())?;
        std::io::copy(&mut source, &mut target).map_err(|e| e.to_string())?;
    }
    target
        .write_all(&bytes)
        .and_then(|_| target.sync_all())
        .map_err(|e| e.to_string())?;
    Ok(footer.id())
}
fn footer(path: &Path) -> Result<Footer> {
    io::no_links(path)?;
    let mut input = File::open(path).map_err(|e| e.to_string())?;
    let len = input.metadata().map_err(|e| e.to_string())?.len();
    if len < FOOTER + 2 {
        return Err("Portable executable is incomplete.".into());
    }
    input
        .seek(SeekFrom::End(-(FOOTER as i64)))
        .map_err(|e| e.to_string())?;
    let mut bytes = [0u8; FOOTER as usize];
    input.read_exact(&mut bytes).map_err(|e| e.to_string())?;
    if bytes[..16] != MAGIC[..]
        || i32::from_le_bytes(bytes[16..20].try_into().unwrap()) != 1
        || bytes[108..] != [0, 0, 0, 0]
    {
        return Err("Portable footer is invalid or uses a newer format.".into());
    }
    let f = Footer {
        stub: u64::from_le_bytes(bytes[20..28].try_into().unwrap()),
        runtime: u64::from_le_bytes(bytes[28..36].try_into().unwrap()),
        content: u64::from_le_bytes(bytes[36..44].try_into().unwrap()),
        runtime_hash: bytes[44..76].try_into().unwrap(),
        content_hash: bytes[76..108].try_into().unwrap(),
    };
    if f.stub < 2
        || f.runtime == 0
        || f.content == 0
        || f.runtime > MAX_TOTAL
        || f.content > MAX_TOTAL
        || f.stub
            .checked_add(f.runtime)
            .and_then(|v| v.checked_add(f.content))
            .and_then(|v| v.checked_add(FOOTER))
            != Some(len)
    {
        return Err("Invalid portable archive boundaries.".into());
    }
    Ok(f)
}
struct Segment {
    input: File,
    start: u64,
    len: u64,
    position: u64,
}
impl Segment {
    fn new(path: &Path, start: u64, len: u64) -> Result<Self> {
        Ok(Self {
            input: File::open(path).map_err(|e| e.to_string())?,
            start,
            len,
            position: 0,
        })
    }
    fn verify(&mut self, expected: &[u8; 32]) -> Result<()> {
        let mut h = Sha256::new();
        let mut buffer = [0u8; 131072];
        loop {
            let n = self.read(&mut buffer).map_err(|e| e.to_string())?;
            if n == 0 {
                break;
            }
            h.update(&buffer[..n]);
        }
        let actual: [u8; 32] = h.finalize().into();
        if actual != *expected {
            return Err("Portable executable archive hash does not match.".into());
        }
        self.seek(SeekFrom::Start(0)).map_err(|e| e.to_string())?;
        Ok(())
    }
}
impl Read for Segment {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        self.input
            .seek(SeekFrom::Start(self.start + self.position))?;
        let size = buffer.len().min((self.len - self.position) as usize);
        let n = self.input.read(&mut buffer[..size])?;
        self.position += n as u64;
        Ok(n)
    }
}
impl Seek for Segment {
    fn seek(&mut self, from: SeekFrom) -> std::io::Result<u64> {
        let next = match from {
            SeekFrom::Start(v) => v as i128,
            SeekFrom::Current(v) => self.position as i128 + v as i128,
            SeekFrom::End(v) => self.len as i128 + v as i128,
        };
        if next < 0 || next > self.len as i128 {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "Archive seek outside its boundaries",
            ));
        }
        self.position = next as u64;
        Ok(self.position)
    }
}
pub fn manifest(args: &Value) -> Result<Value> {
    let path = Path::new(string(args, "path")?);
    let f = footer(path)?;
    let mut segment = Segment::new(path, f.stub + f.runtime, f.content)?;
    segment.verify(&f.content_hash)?;
    let mut zip = zip::ZipArchive::new(segment).map_err(|e| e.to_string())?;
    let mut entry = zip.by_name("bundle.json").map_err(|e| e.to_string())?;
    if entry.size() > 1024 * 1024 {
        return Err("Portable manifest is too large.".into());
    }
    let mut bytes = Vec::new();
    entry.read_to_end(&mut bytes).map_err(|e| e.to_string())?;
    let value: Value = serde_json::from_slice(&bytes).map_err(|e| e.to_string())?;
    if value["schemaVersion"] != 1 || !value["builtAt"].is_string() {
        return Err("Invalid portable manifest.".into());
    }
    validation::identity(&value, "bundleId")?;
    let ids = array(&value, "projectIds")?;
    if ids.is_empty() || ids.len() > 1024 {
        return Err("Invalid portable project list.".into());
    }
    let mut seen = HashSet::new();
    for id in ids {
        let id = uuid::Uuid::parse_str(id.as_str().ok_or("Invalid bundled project")?)
            .map_err(|e| e.to_string())?;
        if id.is_nil() || !seen.insert(id) {
            return Err("Invalid portable project identity.".into());
        }
    }
    Ok(value)
}

pub fn extract(args: &Value) -> Result<Value> {
    let executable = Path::new(string(args, "path")?);
    let root = io::absolute(Path::new(string(args, "cacheRoot")?))?;
    let footer = footer(executable)?;
    let build = footer.id();
    // Windows can read long paths while CreateProcess still rejects a deeply nested EXE.
    // The full build hash remains in the lock/location/manifest; directory names stay short.
    let prefix = &build[..16];
    io::no_links(&root)?;
    fs::create_dir_all(&root).map_err(|e| e.to_string())?;
    let _lock = io::lock(&root.join(format!("{build}.lock")))?;
    let manifest = manifest(&json!({"path":executable}))?;
    let location = root.join(format!("{build}.location"));
    if location.is_file()
        && let Ok(bytes) = io::read_bounded(&location, 256)
        && let Ok(name) = std::str::from_utf8(&bytes)
        && name.starts_with(&format!("{prefix}-"))
        && name.len() == 33
        && name[17..].bytes().all(|b| b.is_ascii_hexdigit())
    {
        let existing = io::asset_path(&root, name)?;
        if valid_cache(&existing, &build) {
            return Ok(extraction(&existing, &build, &manifest));
        }
    }
    let name = format!(
        "{prefix}-{}",
        &uuid::Uuid::new_v4().simple().to_string()[..16]
    );
    let destination = io::asset_path(&root, &name)?;
    let stage = io::asset_path(
        &root,
        &format!(".extract-{}", uuid::Uuid::new_v4().simple()),
    )?;
    fs::create_dir(&stage).map_err(|e| e.to_string())?;
    let mut runtime = Segment::new(executable, footer.stub, footer.runtime)?;
    runtime.verify(&footer.runtime_hash)?;
    archive::extract(
        runtime,
        &stage.join("runtime"),
        MAX_TOTAL,
        20000,
        1024 * 1024 * 1024,
    )?;
    let mut content = Segment::new(executable, footer.stub + footer.runtime, footer.content)?;
    content.verify(&footer.content_hash)?;
    archive::extract(content, &stage, MAX_TOTAL, 20000, 1024 * 1024 * 1024)?;
    for id in array(&manifest, "projectIds")? {
        let id = id.as_str().ok_or("Invalid trainer ID")?;
        let source = io::asset_path(&stage, &format!("documents/{id}.json"))?;
        let mut document: Value =
            serde_json::from_slice(&io::read_bounded(&source, 8 * 1024 * 1024)?)
                .map_err(|e| e.to_string())?;
        relocate_bundle(&mut document, &destination)?;
        if document["profile"]["id"] != id {
            return Err("A bundled trainer has the wrong identity.".into());
        }
        validation::profile(&document["profile"], true)?;
        io::atomic_write(
            &io::asset_path(&stage, &format!("data/published/{id}/trainer.json"))?,
            &serde_json::to_vec(&document).map_err(|e| e.to_string())?,
            None,
        )?;
    }
    require_runtime(&stage)?;
    let mut queue = vec![stage.clone()];
    let mut expected = Vec::new();
    while let Some(path) = queue.pop() {
        io::no_links(&path)?;
        for entry in fs::read_dir(path).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            io::no_links(&entry.path())?;
            let meta = entry.metadata().map_err(|e| e.to_string())?;
            if meta.is_dir() {
                queue.push(entry.path());
            } else {
                if expected.len() >= 24000 {
                    return Err("Portable cache exceeds its file count limit.".into());
                }
                expected.push(json!({"path":entry.path().strip_prefix(&stage).map_err(|e|e.to_string())?.to_string_lossy().replace('\\',"/"),"length":meta.len(),"modified":modified(&meta),"sha256":io::file_hash(&entry.path(),1024*1024*1024)?}));
            }
        }
    }
    io::atomic_write(
        &stage.join(".complete.json"),
        &serde_json::to_vec(&json!({"buildId":build,"files":expected}))
            .map_err(|e| e.to_string())?,
        None,
    )?;
    fs::rename(&stage, &destination).map_err(|e| e.to_string())?;
    io::atomic_write(&location, name.as_bytes(), None)?;
    Ok(extraction(&destination, &build, &manifest))
}
fn extraction(directory: &Path, build: &str, manifest: &Value) -> Value {
    json!({"buildId":build,"bundleId":manifest["bundleId"],"directory":directory,"runtimeDirectory":directory.join("runtime"),"dataDirectory":directory.join("data"),"executablePath":directory.join("runtime/trainer-studio.exe")})
}
fn modified(meta: &fs::Metadata) -> String {
    meta.modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|t| t.as_nanos().to_string())
        .unwrap_or_default()
}
fn valid_cache(directory: &Path, build: &str) -> bool {
    (|| -> Result<()> {
        let record: Value = serde_json::from_slice(&io::read_bounded(
            &directory.join(".complete.json"),
            16 * 1024 * 1024,
        )?)
        .map_err(|e| e.to_string())?;
        let list = array(&record, "files")?;
        if record["buildId"] != build || !(3..=24000).contains(&list.len()) {
            return Err("Invalid portable cache record".into());
        }
        for expected in list {
            let path = io::asset_path(directory, string(expected, "path")?)?;
            let meta = fs::metadata(&path).map_err(|e| e.to_string())?;
            if !meta.is_file()
                || expected["length"] != meta.len()
                || expected["modified"] != modified(&meta)
                    && expected["sha256"] != io::file_hash(&path, 1024 * 1024 * 1024)?
            {
                return Err("Portable cache changed".into());
            }
        }
        require_runtime(directory)
    })()
    .is_ok()
}
fn require_runtime(directory: &Path) -> Result<()> {
    for relative in [
        "runtime/trainer-studio.exe",
        "runtime/trainer-studio-service.exe",
        "runtime/studio_runtime.dll",
        "runtime/compiler/TrainerStudio.CompilerBridge.exe",
    ] {
        if !io::asset_path(directory, relative)?.is_file() {
            return Err(format!(
                "The native portable runtime is incomplete: {relative}"
            ));
        }
    }
    Ok(())
}
fn relocate_bundle(value: &mut Value, root: &Path) -> Result<()> {
    match value {
        Value::String(text) if text.starts_with("bundle:") => {
            *text = io::asset_path(root, &text[7..])?
                .to_string_lossy()
                .into_owned()
        }
        Value::Object(map) => {
            for child in map.values_mut() {
                relocate_bundle(child, root)?;
            }
        }
        Value::Array(items) => {
            for child in items {
                relocate_bundle(child, root)?;
            }
        }
        _ => {}
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;
    #[test]
    fn extraction_relocates_assets_reuses_cache_and_repairs_modified_runtime() {
        let root =
            std::env::temp_dir().join(format!("rust-bundle-extract-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        let id = uuid::Uuid::new_v4().to_string();
        let bundle = uuid::Uuid::new_v4().to_string();
        let mut control = studio_planner::services::default_control();
        control["kind"] = json!("Script");
        let profile = json!({"id":id,"displayName":"Portable test","executablePath":root.join("Game.exe"),"launchExecutablePath":root.join("Game.exe"),"launchArguments":"","workingDirectory":root,"sourceRoot":"","iconPath":"","expectedSha256":"0".repeat(64),"backend":"Auto","monoEndpoint":"127.0.0.1:10000","controls":[control],"helpers":[],"adapters":[],"files":[],"pointerCandidates":[],"automaticHelperId":null});
        let mut contents = HashMap::new();
        contents.insert("bundle.json".into(),serde_json::to_vec(&json!({"schemaVersion":1,"bundleId":bundle,"builtAt":assets::now(),"projectIds":[id]})).unwrap());
        contents.insert(
            format!("documents/{id}.json"),
            serde_json::to_vec(
                &json!({"schemaVersion":1,"publishedAt":assets::now(),"profile":profile}),
            )
            .unwrap(),
        );
        archive::write(&root.join("content.zip"), &contents).unwrap();
        let mut runtime = HashMap::new();
        for name in [
            "trainer-studio.exe",
            "trainer-studio-service.exe",
            "studio_runtime.dll",
            "compiler/TrainerStudio.CompilerBridge.exe",
        ] {
            runtime.insert(name.into(), b"MZfixture".to_vec());
        }
        archive::write(&root.join("runtime.zip"), &runtime).unwrap();
        fs::write(root.join("stub"), b"MZstub").unwrap();
        write_bundle(
            &root.join("stub"),
            &root.join("runtime.zip"),
            &root.join("content.zip"),
            &root.join("bundle.exe"),
        )
        .unwrap();
        let args = json!({"path":root.join("bundle.exe"),"cacheRoot":root.join("cache")});
        let first = extract(&args).unwrap();
        assert_eq!(extract(&args).unwrap(), first);
        let old = PathBuf::from(string(&first, "directory").unwrap());
        assert!(
            old.join(format!("data/published/{id}/trainer.json"))
                .is_file()
        );
        fs::write(old.join("runtime/studio_runtime.dll"), b"changed length").unwrap();
        let repaired = extract(&args).unwrap();
        assert_ne!(repaired["directory"], first["directory"]);
        assert!(old.is_dir());
        assert_eq!(
            fs::read(
                Path::new(string(&repaired, "directory").unwrap())
                    .join("runtime/studio_runtime.dll")
            )
            .unwrap(),
            b"MZfixture"
        );
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn bundle_rejects_modified_archive_and_footer_boundaries() {
        let root = std::env::temp_dir().join(format!("rust-portable-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("stub"), b"MZstub").unwrap();
        fs::write(root.join("runtime"), b"runtime").unwrap();
        let mut entries = HashMap::new();
        entries.insert("bundle.json".into(),serde_json::to_vec(&json!({"schemaVersion":1,"bundleId":uuid::Uuid::new_v4().to_string(),"builtAt":assets::now(),"projectIds":[uuid::Uuid::new_v4().to_string()]})).unwrap());
        archive::write(&root.join("content"), &entries).unwrap();
        write_bundle(
            &root.join("stub"),
            &root.join("runtime"),
            &root.join("content"),
            &root.join("out.exe"),
        )
        .unwrap();
        let args = json!({"path":root.join("out.exe")});
        assert!(manifest(&args).is_ok());
        let mut bytes = fs::read(root.join("out.exe")).unwrap();
        bytes[20] ^= 1;
        fs::write(root.join("out.exe"), &bytes).unwrap();
        assert!(manifest(&args).is_err());
        let last = bytes.len() - 76;
        bytes[last..last + 8].copy_from_slice(&u64::MAX.to_le_bytes());
        fs::write(root.join("out.exe"), &bytes).unwrap();
        assert!(footer(&root.join("out.exe")).is_err());
    }
}
