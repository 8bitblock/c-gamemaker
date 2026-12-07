//! Asset selection, integrity and transitive reference policy. Roslyn receives only approved maps.
use crate::{adapters, compiler, util::*};
use serde_json::{Map, Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    fs,
    path::Path,
};
fn norm(s: &str) -> String {
    s.replace('\\', "/").to_lowercase()
}
fn directory(s: &str) -> String {
    s.replace('\\', "/")
        .rsplit_once('/')
        .map(|(a, _)| a.to_owned())
        .unwrap_or_default()
}
fn simple(s: &str) -> bool {
    !s.contains(['/', '\\', ':'])
}
fn assembly_name(s: &str) -> String {
    let name = s.split(',').next().unwrap_or(s).trim();
    name.strip_suffix(".dll")
        .or_else(|| name.strip_suffix(".exe"))
        .unwrap_or(name)
        .to_ascii_lowercase()
}
fn provider(file: &Value) -> bool {
    let name = norm(s(file, "relativePath"));
    name.starts_with("helpers/") && name.contains("/runtime-provider/")
}
pub fn verify(file: &Value) -> Result<()> {
    let path = s(file, "storedPath");
    let metadata = fs::metadata(path).map_err(|e| format!("{}: {e}", s(file, "relativePath")))?;
    if !metadata.is_file()
        || metadata.len() > 128 * 1024 * 1024
        || file
            .get("size")
            .and_then(Value::as_u64)
            .is_some_and(|size| size != metadata.len())
    {
        return Err(format!(
            "Project file '{}' size changed or exceeds 128 MiB",
            s(file, "relativePath")
        ));
    }
    let actual = format!(
        "{:X}",
        Sha256::digest(fs::read(path).map_err(|e| e.to_string())?)
    );
    if !actual.eq_ignore_ascii_case(s(file, "sha256")) {
        return Err(format!(
            "Project file '{}' hash changed",
            s(file, "relativePath")
        ));
    }
    Ok(())
}
fn owned_relative(parent: &str, path: &str) -> Option<String> {
    let mut parts = vec![];
    let combined = format!("{}/{}", directory(parent), path.replace('\\', "/"));
    for part in combined.split('/') {
        match part {
            "" | "." => {}
            ".." => {
                parts.pop()?;
            }
            _ => parts.push(part),
        }
    }
    Some(parts.join("/"))
}
pub fn find<'a>(
    files: &'a [Value],
    reference: &str,
    base: Option<&str>,
) -> Result<Option<&'a Value>> {
    if let Some(hash) = reference.strip_prefix("trainer-helper:") {
        if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Ok(None);
        }
        let mut copies = files
            .iter()
            .filter(|f| {
                s(f, "sha256").eq_ignore_ascii_case(hash)
                    && norm(s(f, "relativePath")).ends_with(".dll")
            })
            .collect::<Vec<_>>();
        copies.sort_by_key(|f| {
            (
                !norm(s(f, "relativePath"))
                    .starts_with(&format!("helpers/{}/", hash.to_lowercase())),
                norm(s(f, "relativePath")),
            )
        });
        return Ok(copies.first().copied());
    }
    if let Some(parent) = base.and_then(|base| {
        files
            .iter()
            .find(|f| s(f, "storedPath").eq_ignore_ascii_case(base))
    }) && !reference.contains(':')
        && !reference.starts_with(['/', '\\'])
    {
        if let Some(relative) = owned_relative(s(parent, "relativePath"), reference) {
            if let Some(sibling) = files
                .iter()
                .find(|f| norm(s(f, "relativePath")) == norm(&relative))
            {
                return Ok(Some(sibling));
            }
        } else {
            return Ok(None);
        }
    }
    let key = norm(reference);
    let matches = files
        .iter()
        .filter(|f| {
            norm(s(f, "relativePath")) == key
                || norm(s(f, "storedPath")) == key
                || a(f, "referenceAliases")
                    .iter()
                    .any(|v| norm(string(v)) == key)
        })
        .collect::<Vec<_>>();
    if matches.len() > 1 {
        return Err(format!("Project file reference '{reference}' is ambiguous"));
    }
    Ok(matches.first().copied())
}
fn find_assembly<'a>(files: &'a [Value], name: &str, base: Option<&str>) -> Option<&'a Value> {
    let mut matches = files
        .iter()
        .filter(|f| {
            !provider(f)
                && norm(s(f, "relativePath")).ends_with(".dll")
                && assembly_name(file_name(s(f, "relativePath"))) == assembly_name(name)
        })
        .collect::<Vec<_>>();
    if matches.len() > 1
        && let Some(owner) =
            base.and_then(|p| files.iter().find(|f| norm(s(f, "storedPath")) == norm(p)))
    {
        let parent = directory(s(owner, "relativePath"));
        matches.retain(|f| directory(s(f, "relativePath")).eq_ignore_ascii_case(&parent));
    }
    if matches.len() == 1 {
        Some(matches[0])
    } else {
        None
    }
}
fn text(path: &str) -> Result<String> {
    let bytes = fs::read(path).map_err(|e| e.to_string())?;
    if let Some(bytes) = bytes.strip_prefix(&[0xff, 0xfe]) {
        if bytes.len() % 2 != 0 {
            return Err("Malformed UTF-16 source".into());
        }
        return String::from_utf16(
            &bytes
                .chunks_exact(2)
                .map(|b| u16::from_le_bytes([b[0], b[1]]))
                .collect::<Vec<_>>(),
        )
        .map_err(|e| e.to_string());
    }
    String::from_utf8(
        bytes
            .strip_prefix(&[0xef, 0xbb, 0xbf])
            .unwrap_or(&bytes)
            .to_vec(),
    )
    .map_err(|e| e.to_string())
}
struct Context<'a> {
    files: &'a [Value],
    all: &'a [Value],
    strict: bool,
    frameworks: Vec<String>,
    references: Map<String, Value>,
    sources: Map<String, Value>,
    visited: HashSet<String>,
    assemblies: HashMap<String, Value>,
    profile: Option<&'a Value>,
}
impl Context<'_> {
    fn framework(&self, name: &str) -> bool {
        self.frameworks.iter().any(|n| {
            n.eq_ignore_ascii_case(name) || simple(name) && assembly_name(n) == assembly_name(name)
        })
    }
    fn reference(&mut self, name: &str, path: &str) -> Result<()> {
        if let Some(previous) = self.references.get(name)
            && !string(previous).eq_ignore_ascii_case(path)
        {
            return Err(format!(
                "Assembly reference '{name}' resolves to conflicting files"
            ));
        }
        self.references.insert(name.into(), json!(path));
        Ok(())
    }
    fn source(&mut self, code: &str, base: Option<&str>) -> Result<()> {
        let syntax = compiler::syntax(code)?;
        if self.strict
            && let Some(profile) = self.profile
        {
            self.paths(&syntax, profile)?;
        }
        for d in a(&syntax, "directives").iter().filter(|d| b(d, "active")) {
            let path = s(d, "path");
            let load = b(d, "load");
            let intended = find(self.all, path, base)?.or_else(|| {
                (!load && simple(path))
                    .then(|| find_assembly(self.all, path, base))
                    .flatten()
            });
            if self.strict
                && !path.starts_with("trainer-helper:")
                && intended
                    .is_some_and(|f| !self.files.iter().any(|selected| selected["id"] == f["id"]))
            {
                return Err(format!("'{path}' is not selected for this build"));
            }
            let file = find(self.files, path, base)?
                .or_else(|| {
                    (!load && simple(path))
                        .then(|| find_assembly(self.files, path, base))
                        .flatten()
                })
                .cloned();
            let Some(file) = file else {
                if !load && self.framework(path) {
                    continue;
                }
                if !self.strict && !path.starts_with("trainer-helper:") {
                    let actual = if Path::new(path).is_absolute() {
                        Path::new(path).to_path_buf()
                    } else {
                        base.and_then(|p| Path::new(p).parent())
                            .unwrap_or(Path::new("."))
                            .join(path)
                    };
                    if actual.is_file() {
                        let actual = actual.canonicalize().map_err(|e| e.to_string())?;
                        let actual = actual.to_string_lossy().into_owned();
                        if fs::metadata(&actual).map_err(|e| e.to_string())?.len()
                            > 128 * 1024 * 1024
                        {
                            return Err("External source/reference exceeds 128 MiB".into());
                        }
                        if load {
                            self.sources
                                .insert(format!("{}|{path}", base.unwrap_or("")), json!(actual));
                            if self.visited.insert(norm(&actual)) {
                                self.source(&text(&actual)?, Some(&actual))?;
                            }
                        } else {
                            self.reference(path, &actual)?;
                        }
                        continue;
                    }
                }
                return Err(format!(
                    "'{path}' is not stored in the project's selected files"
                ));
            };
            if provider(&file) {
                return Err("Game-side runtime bridge files cannot be referenced or loaded by trainer scripts; reference the helper DLL instead".into());
            }
            verify(&file)?;
            let stored = s(&file, "storedPath");
            if load {
                self.sources
                    .insert(format!("{}|{path}", base.unwrap_or("")), json!(stored));
                if self.visited.insert(norm(stored)) {
                    if self.visited.len() > 512 {
                        return Err("Too many loaded source files".into());
                    }
                    self.source(&text(stored)?, Some(stored))?;
                }
            } else {
                self.reference(path, stored)?;
                self.reference(&assembly_name(file_name(s(&file, "relativePath"))), stored)?;
                self.assemblies.insert(norm(stored), file);
            }
        }
        Ok(())
    }
    fn dependencies(&mut self) -> Result<()> {
        let mut queue: VecDeque<_> = self.assemblies.values().cloned().collect();
        while let Some(file) = queue.pop_front() {
            for name in studio_discovery::assembly_references(Path::new(s(&file, "storedPath")))? {
                if self.framework(&name) {
                    continue;
                }
                let dependency = find_assembly(self.files, &name, Some(s(&file, "storedPath")))
                    .ok_or_else(|| {
                        format!(
                            "'{}' requires '{name}.dll'; import and select it",
                            s(&file, "relativePath")
                        )
                    })?
                    .clone();
                verify(&dependency)?;
                let path = s(&dependency, "storedPath").to_owned();
                self.reference(&name, &path)?;
                if self
                    .assemblies
                    .insert(norm(&path), dependency.clone())
                    .is_none()
                {
                    queue.push_back(dependency);
                }
            }
        }
        Ok(())
    }
    fn paths(&self, syntax: &Value, profile: &Value) -> Result<()> {
        let literal = |e: &Value| -> Result<()> {
            if s(e, "kind") != "literal" {
                return Ok(());
            }
            let Some(path) = e["value"].as_str() else {
                return Ok(());
            };
            if !Path::new(path).is_absolute() {
                return Ok(());
            }
            let path = norm(path);
            let game = norm(s(profile, "executablePath"));
            let root = directory(&game);
            if path != game && !path.starts_with(&(root + "/")) {
                return Err(format!(
                    "Script accesses external path '{path}'; import and select it, then use AssetPath so the trainer works without the builder's files"
                ));
            }
            Ok(())
        };
        for call in a(syntax, "calls") {
            let name = s(call, "name");
            let args = a(call, "arguments");
            if name == "AssetPath" {
                if let Some(e) = args.first().map(|a| &a["expression"])
                    && s(e, "kind") == "literal"
                    && let Some(path) = e["value"].as_str()
                    && (!adapters::safe_relative(path) || find(self.files, path, None)?.is_none())
                {
                    return Err(format!(
                        "AssetPath(\"{path}\") is missing or not selected for this build"
                    ));
                }
                continue;
            }
            let owner = s(call, "receiver").rsplit('.').next().unwrap_or("");
            if matches!(owner, "File" | "Directory")
                || owner == "Assembly" && matches!(name, "LoadFrom" | "LoadFile")
                || owner == "NativeLibrary" && name == "Load"
                || owner == "Process" && name == "Start"
            {
                let count = if matches!(owner, "File" | "Directory")
                    && matches!(name, "Copy" | "Move" | "Replace")
                {
                    2
                } else {
                    1
                };
                for arg in args.iter().take(count) {
                    literal(&arg["expression"])?;
                }
            }
        }
        for creation in a(syntax, "creations") {
            if matches!(
                s(creation, "type").rsplit('.').next().unwrap_or(""),
                "ProcessStartInfo"
                    | "FileStream"
                    | "FileInfo"
                    | "DirectoryInfo"
                    | "StreamReader"
                    | "StreamWriter"
            ) {
                if let Some(arg) = a(creation, "arguments").first() {
                    literal(arg)?;
                }
                for assignment in a(creation, "assignments") {
                    if matches!(s(assignment, "name"), "FileName" | "WorkingDirectory") {
                        literal(&assignment["expression"])?;
                    }
                }
            }
        }
        Ok(())
    }
}
pub fn prepare(code: &str, assets: &Value) -> Result<Value> {
    let files = a(assets, "files");
    let mut context = Context {
        files,
        all: files,
        strict: b(assets, "strict"),
        frameworks: compiler::frameworks()?,
        references: Map::new(),
        sources: Map::new(),
        visited: HashSet::new(),
        assemblies: HashMap::new(),
        profile: None,
    };
    context.source(code, None)?;
    context.dependencies()?;
    Ok(
        json!({"code":code,"referenceMap":context.references,"sourceMap":context.sources,"frameworkReferences":context.frameworks,"assets":assets}),
    )
}
pub fn dependencies(profile: &Value) -> Result<Vec<String>> {
    let all = a(profile, "files");
    let files: Vec<_> = all
        .iter()
        .filter(|f| b(f, "includeInNextBuild") && !b(f, "builderOnly"))
        .cloned()
        .collect();
    let mut errors = vec![];
    #[cfg(windows)]
    if let Err(error) = studio_runtime::providers::validate_selection(profile) {
        errors.push(error.to_string());
    }
    let mut context = Context {
        files: &files,
        all,
        strict: true,
        frameworks: compiler::frameworks()?,
        references: Map::new(),
        sources: Map::new(),
        visited: HashSet::new(),
        assemblies: HashMap::new(),
        profile: Some(profile),
    };
    for file in &files {
        if let Err(e) = verify(file) {
            errors.push(e);
        }
        if !provider(file) && norm(s(file, "relativePath")).ends_with(".dll") {
            context
                .assemblies
                .insert(norm(s(file, "storedPath")), file.clone());
        }
    }
    for control in a(profile, "controls") {
        if matches!(s(control, "kind"), "Script" | "ScriptToggle") {
            for field in if s(control, "kind") == "ScriptToggle" {
                &["script", "disableScript"][..]
            } else {
                &["script"][..]
            } {
                if let Err(e) = context.source(s(control, field), None) {
                    errors.push(format!("'{}': {e}", s(control, "name")));
                }
            }
        }
    }
    if let Err(e) = context.dependencies() {
        errors.push(e);
    }
    errors.sort();
    errors.dedup();
    Ok(errors)
}

#[cfg(all(test, windows))]
mod provider_tests {
    use super::*;
    use crate::build_tools::{OwnedDirectory, hash_file};
    #[test]
    fn selected_helper_requires_its_complete_exact_provider_bundle() {
        let root = std::env::temp_dir().join(format!(
            "studio-provider-selection-{}",
            uuid::Uuid::new_v4()
        ));
        std::fs::create_dir(&root).unwrap();
        let _owned = OwnedDirectory(root.clone());
        let directory = root.join("runtime/helper-runtime/providers/UnityIl2Cpp");
        std::fs::create_dir_all(&directory).unwrap();
        for name in studio_runtime::providers::required("UnityIl2Cpp").unwrap() {
            std::fs::write(directory.join(&name), name.as_bytes()).unwrap();
        }
        let snapshot =
            studio_runtime::providers::capture("UnityIl2Cpp", &root.join("runtime")).unwrap();
        let plan:studio_helper::model::Plan=serde_json::from_value(json!({"schemaVersion":1,"assemblyName":"ProviderFixture","types":[{"id":"fixture","name":"Fixture","methods":[{"id":"ready","name":"Ready","static":true,"returnType":"bool","body":[{"op":"ldc.i4","value":1},{"op":"ret"}]}]}],"resources":[{"name":studio_runtime::providers::RESOURCE,"dataBase64":snapshot["resource"]}]})).unwrap();
        let artifact = studio_helper::compile(&plan, "ProviderFixture.pdb").unwrap();
        let helper_root = root.join("helpers").join(&artifact.sha256);
        std::fs::create_dir_all(&helper_root).unwrap();
        let helper = helper_root.join("ProviderFixture.dll");
        std::fs::write(&helper, &artifact.dll).unwrap();
        let binding = "A".repeat(64);
        let staged = studio_runtime::providers::stage(
            &helper_root,
            &json!({"runtime":"UnityIl2Cpp","bindingId":binding}),
            &snapshot,
        )
        .unwrap();
        let file = |path: &Path| json!({"id":uuid::Uuid::new_v4().to_string(),"relativePath":path.strip_prefix(&root).unwrap().to_string_lossy().replace('\\',"/"),"storedPath":path,"size":std::fs::metadata(path).unwrap().len(),"sha256":hash_file(path).unwrap(),"includeInNextBuild":true,"builderOnly":false});
        let mut files = vec![file(&helper), file(Path::new(s(&staged, "manifestPath")))];
        for entry in a(&snapshot, "files") {
            files.push(file(
                &helper_root
                    .join("runtime-provider")
                    .join(s(&entry["file"], "relativePath")),
            ));
        }
        let mut profile = json!({"files":files});
        studio_runtime::providers::validate_selection(&profile).unwrap();
        assert!(
            studio_runtime::providers::resolve(
                &studio_runtime::providers::selected(&profile),
                &binding,
                "Barotrauma"
            )
            .is_err()
        );
        let missing = profile["files"]
            .as_array()
            .unwrap()
            .iter()
            .position(|f| s(f, "relativePath").ends_with("Newtonsoft.Json.dll"))
            .unwrap();
        profile["files"][missing]["includeInNextBuild"] = json!(false);
        assert!(studio_runtime::providers::validate_selection(&profile).is_err());
        profile["files"][missing]["includeInNextBuild"] = json!(true);
        profile["files"][1]["includeInNextBuild"] = json!(false);
        assert!(studio_runtime::providers::validate_selection(&profile).is_err());
        profile["files"][0]["includeInNextBuild"] = json!(false);
        studio_runtime::providers::validate_selection(&profile).unwrap();
    }
}
