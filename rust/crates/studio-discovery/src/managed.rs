use crate::{
    Result,
    metadata::{Identity, Metadata},
    pe::Image,
};
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
};
#[derive(Clone)]
pub struct Options {
    pub assemblies: usize,
    pub types: usize,
    pub fields: usize,
    pub candidates: usize,
    pub depth: usize,
    pub assembly_bytes: u64,
    pub total_bytes: u64,
    pub root_type: String,
    pub root_module: String,
    pub target_type: String,
    pub target_module: String,
    pub included: Option<HashSet<String>>,
    pub paths: bool,
}
impl Options {
    pub fn parse(v: &Value) -> Result<Self> {
        fn bound(v: &Value, k: &str, d: u64, max: u64) -> Result<u64> {
            let n = match v.get(k) {
                None => d,
                Some(n) => n
                    .as_u64()
                    .ok_or_else(|| format!("{k} must be a positive integer"))?,
            };
            if n == 0 || n > max {
                return Err(format!(
                    "{k} exceeds bounded positive metadata discovery limits"
                ));
            }
            Ok(n)
        }
        fn filter(v: &Value, k: &str, module: bool) -> Result<String> {
            let text = match v.get(k) {
                None | Some(Value::Null) => "",
                Some(Value::String(s)) => s,
                _ => return Err(format!("{k} must be a string")),
            };
            if text.encode_utf16().count() > 1024
                || text.chars().any(char::is_control)
                || (module && text.contains(['/', '\\', ':']))
            {
                return Err(format!(
                    "{k} must be an exact metadata {} name",
                    if module { "module basename" } else { "type" }
                ));
            }
            Ok(text.into())
        }
        let included = match v.get("includedModules") {
            None | Some(Value::Null) => None,
            Some(Value::Array(a)) => {
                if a.is_empty() || a.len() > 1024 {
                    return Err("Use at most 1024 exact module basenames".into());
                }
                let mut names = HashSet::new();
                for n in a {
                    let n = n.as_str().ok_or("Module names must be strings")?;
                    if !safe_name(n, true) {
                        return Err("Use safe exact module basenames".into());
                    }
                    names.insert(n.to_lowercase());
                }
                Some(names)
            }
            _ => return Err("includedModules must be an array".into()),
        };
        Ok(Self {
            assemblies: bound(v, "maximumAssemblies", 128, 1024)? as usize,
            types: bound(v, "maximumTypes", 50000, 200000)? as usize,
            fields: bound(v, "maximumFields", 250000, 1000000)? as usize,
            candidates: bound(v, "maximumCandidates", 5000, 50000)? as usize,
            depth: bound(v, "maximumDepth", 6, 12)? as usize,
            assembly_bytes: bound(
                v,
                "maximumAssemblyBytes",
                256 * 1024 * 1024,
                i64::MAX as u64,
            )?,
            total_bytes: bound(v, "maximumTotalBytes", 1024 * 1024 * 1024, i64::MAX as u64)?,
            root_type: filter(v, "rootTypeFilter", false)?,
            root_module: filter(v, "rootModuleFilter", true)?,
            target_type: filter(v, "targetTypeFilter", false)?,
            target_module: filter(v, "targetModuleFilter", true)?,
            included,
            paths: v
                .get("planFieldPaths")
                .and_then(Value::as_bool)
                .unwrap_or(true),
        })
    }
}
#[derive(Clone, Debug)]
pub struct Field {
    pub assembly: String,
    pub module: String,
    pub declaring: String,
    pub name: String,
    pub display: String,
    pub ty: Identity,
    pub is_static: bool,
    pub readonly: bool,
    pub literal: bool,
    pub thread_static: bool,
    pub limitation: String,
    pub token: u32,
    pub constant: Option<String>,
}
#[derive(Clone, Debug)]
pub struct Type {
    pub assembly: String,
    pub module: String,
    pub name: String,
    pub base: Identity,
    pub value: bool,
    pub enumeration: bool,
    pub generic: bool,
    pub fields: Vec<Field>,
    pub properties: Vec<String>,
    pub methods: Vec<String>,
    pub signatures: Vec<Value>,
}
impl Type {
    pub fn key(&self) -> String {
        format!("{}\0{}", self.assembly, self.name)
    }
    pub fn public(&self, enums: &HashSet<&str>) -> Value {
        let fields:Vec<_>=self.fields.iter().map(|f|{let mut value=json!({"name":f.name,"displayName":f.display,"fieldType":f.ty.name,"isStatic":f.is_static,"isReadOnly":f.readonly,"isLiteral":f.literal,"isThreadStatic":f.thread_static,"limitation":f.limitation,"metadataToken":f.token,"constantValue":f.constant});if !f.literal&&enums.contains(f.ty.name.as_str()){value["fieldTypeAssembly"]=json!(f.ty.assembly);}value}).collect();
        json!({"assembly":self.assembly,"module":self.module,"fullName":self.name,"baseType":self.base.name,"isValueType":self.value,"isEnum":self.enumeration,"isGeneric":self.generic,"fields":fields,"properties":self.properties,"methods":self.methods,"methodSignatures":self.signatures})
    }
}
pub fn discover(path: &Path, options: &Value) -> Result<Value> {
    let options = Options::parse(options)?;
    let selected = crate::pe::absolute(path)?;
    if !selected.is_file() {
        return Err("Choose an existing game executable or managed assembly".into());
    }
    let (files, mut warnings, mut truncated) = inventory(&selected)?;
    let canonical: HashSet<_> = files
        .iter()
        .filter_map(|p| p.file_stem())
        .map(|s| s.to_string_lossy().to_lowercase())
        .collect();
    let mut assemblies = Vec::new();
    let mut types = Vec::new();
    let mut field_count = 0;
    let mut native = 0;
    let mut framework = 0;
    let mut bytes = 0u64;
    for path in files {
        let module = filename(&path);
        if options
            .included
            .as_ref()
            .is_some_and(|s| !s.contains(&module.to_lowercase()))
        {
            continue;
        }
        if framework_assembly(&stem(&path)) && path != selected {
            framework += 1;
            continue;
        }
        if assemblies.len() >= options.assemblies
            || types.len() >= options.types
            || field_count >= options.fields
        {
            truncated = true;
            warnings.push(
                "The assembly/type/field discovery limit was reached. The catalog is partial."
                    .into(),
            );
            break;
        }
        let work = (|| -> Result<()> {
            let size = std::fs::metadata(&path).map_err(|e| e.to_string())?.len();
            if size > options.assembly_bytes {
                truncated = true;
                warnings.push(format!(
                    "{module}: skipped because the file exceeds the assembly size limit."
                ));
                return Ok(());
            }
            if bytes.saturating_add(size) > options.total_bytes {
                return Err("TOTAL_LIMIT".into());
            }
            bytes += size;
            let image = Image::read(&path, options.assembly_bytes)?;
            if !image.has_metadata() {
                native += 1;
                return Ok(());
            }
            let metadata = Metadata::new(&image)?;
            let assembly = &metadata.assembly;
            if framework_assembly(assembly) && path != selected {
                framework += 1;
                return Ok(());
            }
            if path != selected
                && canonical.contains(&assembly.to_lowercase())
                && !stem(&path).eq_ignore_ascii_case(assembly)
            {
                warnings.push(format!("{module}: skipped because it is a renamed copy of {assembly}; the game loads that assembly from its own file."));
                return Ok(());
            }
            let before = types.len();
            for i in 1..=metadata.count(2) {
                let name = metadata.definition(i, 0)?.name;
                if name == "<Module>" {
                    continue;
                }
                if types.len() >= options.types || field_count >= options.fields {
                    truncated = true;
                    break;
                }
                let row = metadata.row(2, i)?;
                let base = metadata.coded_type(row[3])?;
                let enumeration = base.name == "System.Enum";
                let value = enumeration || base.name == "System.ValueType";
                let generic = metadata.generic(2, i) || name.contains('`');
                let mut fields = Vec::new();
                for f in metadata.members(i, true)? {
                    if field_count >= options.fields {
                        truncated = true;
                        break;
                    }
                    let row = metadata.row(4, f)?;
                    let field_name = metadata.string(row[1])?;
                    let mut ty = metadata.field_type(row[2]).unwrap_or_else(|_| Identity {
                        limitation: "invalid metadata".into(),
                        ..Identity::new("", "<invalid signature>")
                    });
                    if metadata.has_attr(
                        4,
                        f,
                        "System.Runtime.CompilerServices.FixedBufferAttribute",
                    ) {
                        ty.limitation = "Fixed buffers require an element selector".into();
                    }
                    let literal = row[0] & 0x40 != 0;
                    let thread_static = metadata.has_attr(4, f, "System.ThreadStaticAttribute");
                    let limitation = if literal {
                        "Constant: no writable runtime field".into()
                    } else if thread_static {
                        "Thread-local field: choose a thread explicitly".into()
                    } else {
                        ty.limitation.clone()
                    };
                    fields.push(Field {
                        assembly: assembly.clone(),
                        module: module.clone(),
                        declaring: name.clone(),
                        display: friendly(&field_name),
                        name: field_name,
                        ty,
                        is_static: row[0] & 0x10 != 0,
                        readonly: row[0] & 0x20 != 0,
                        literal,
                        thread_static,
                        limitation,
                        token: 0x04000000 | f,
                        constant: metadata.field_constant(f),
                    });
                    field_count += 1;
                }
                let method_rows = metadata.members(i, false)?;
                if method_rows.len() > 4096 {
                    truncated = true;
                    warnings.push(format!(
                        "{name}: the first 4,096 declared methods were catalogued."
                    ));
                }
                let mut signatures = Vec::new();
                let mut methods = Vec::new();
                for m in method_rows.into_iter().take(4096) {
                    let result = (|| -> Result<Value> {
                        let row = metadata.row(6, m)?;
                        let (header, ret, args) = metadata.method_signature(row[4])?;
                        let state = [
                            "AsyncStateMachineAttribute",
                            "AsyncIteratorStateMachineAttribute",
                            "IteratorStateMachineAttribute",
                        ]
                        .iter()
                        .any(|a| {
                            metadata.has_attr(6, m, &format!("System.Runtime.CompilerServices.{a}"))
                        });
                        let limitation = if state
                            || ret.name == "UnityEngine.Coroutine"
                            || ret.name == "System.Collections.IEnumerator"
                            || ret.name.starts_with("System.Threading.Tasks.Task")
                            || ret.name.starts_with("System.Threading.Tasks.ValueTask")
                        {
                            "Asynchronous and coroutine methods are not supported"
                        } else if header & 0xf == 5 {
                            "Variable argument methods are unsupported"
                        } else {
                            ""
                        };
                        let method_name = metadata.string(row[3])?;
                        let names = metadata.parameter_names(m, args.len())?;
                        Ok(
                            json!({"name":method_name,"returnType":ret.name,"parameterTypes":args.iter().map(|a|&a.name).collect::<Vec<_>>(),"isStatic":row[2]&0x10!=0,"isGeneric":metadata.generic(6,m),"metadataToken":0x06000000|m,"limitation":limitation,"parameterNames":names}),
                        )
                    })();
                    match result {
                        Ok(signature) => {
                            let n = signature["name"].as_str().unwrap_or_default().to_string();
                            if !methods.contains(&n) {
                                methods.push(n);
                            }
                            signatures.push(signature)
                        }
                        Err(_) => {
                            warnings.push(format!("{name}: a method signature could not be read."))
                        }
                    }
                }
                types.push(Type {
                    assembly: assembly.clone(),
                    module: module.clone(),
                    name,
                    base,
                    value,
                    enumeration,
                    generic,
                    fields,
                    properties: metadata.properties(i)?,
                    methods,
                    signatures,
                });
            }
            assemblies.push(
                json!({"name":assembly,"module":module,"path":path,"typeCount":types.len()-before}),
            );
            Ok(())
        })();
        if let Err(e) = work {
            if e == "TOTAL_LIMIT" {
                truncated = true;
                warnings.push(
                    "The total assembly-byte limit was reached. The catalog is partial.".into(),
                );
                break;
            }
            warnings.push(format!("{module}: metadata could not be read: {e}"));
        }
    }
    if native > 0 {
        warnings.push(format!("Skipped {native} native executable/DLL file(s); managed field metadata is unavailable in those files."));
    }
    if truncated && (types.len() >= options.types || field_count >= options.fields) {
        warnings.push(
            "The metadata type/field limit was reached. The searchable type catalog is partial."
                .into(),
        );
    }
    if framework > 0 {
        warnings.push(format!("Skipped {framework} framework/runtime assemblies; this catalog focuses on game and game-library metadata."));
    }
    if selected
        .parent()
        .is_some_and(|p| p.join("GameAssembly.dll").exists())
    {
        warnings.push("GameAssembly.dll was found. Unity IL2CPP/native game code is not supported by the managed field resolver; any managed catalog entries are metadata only.".into());
    }
    if assemblies.is_empty() {
        warnings.push("No supported managed game assemblies were found beside this executable or in its Unity Managed folders. Native/IL2CPP games need a different resolver.".into());
    }
    let (candidates, collections, objects) = if options.paths {
        crate::paths::plan(&types, &options, &mut warnings, &mut truncated)
    } else {
        (Vec::new(), Vec::new(), Vec::new())
    };
    let enums: HashSet<_> = types
        .iter()
        .filter(|t| t.enumeration)
        .map(|t| t.name.as_str())
        .collect();
    let mut seen = HashSet::new();
    warnings.retain(|w| seen.insert(w.clone()));
    warnings.truncate(256);
    Ok(
        json!({"assemblies":assemblies,"types":types.iter().map(|t|t.public(&enums)).collect::<Vec<_>>(),"candidates":candidates,"warnings":warnings,"truncated":truncated,"collections":collections,"objectCollections":objects}),
    )
}
pub fn input_files(path: &Path) -> Result<Value> {
    Ok(json!(inventory(&crate::pe::absolute(path)?)?.0))
}
fn inventory(selected: &Path) -> Result<(Vec<PathBuf>, Vec<String>, bool)> {
    let root = selected
        .parent()
        .ok_or("The selected path has no parent directory")?;
    let mut directories = vec![root.to_path_buf()];
    let unity = root
        .join(format!("{}_Data", stem(selected)))
        .join("Managed");
    if unity.is_dir() {
        directories.push(unity);
    }
    let mut warnings = Vec::new();
    let mut truncated = false;
    match std::fs::read_dir(root) {
        Ok(entries) => {
            let folders: Vec<_> = entries
                .filter_map(std::result::Result::ok)
                .filter(|e| {
                    e.file_type().is_ok_and(|t| t.is_dir())
                        && e.file_name().to_string_lossy().ends_with("_Data")
                })
                .take(33)
                .collect();
            if folders.len() > 32 {
                truncated = true;
                warnings.push("The Unity data-folder inventory limit was reached; some Managed folders were omitted.".into());
            }
            for f in folders.into_iter().take(32) {
                let p = f.path().join("Managed");
                if p.is_dir() {
                    directories.push(p);
                }
            }
        }
        Err(e) => warnings.push(format!("Some game folders could not be enumerated: {e}")),
    }
    let mut seen = HashSet::new();
    directories.retain(|d| seen.insert(d.to_string_lossy().to_lowercase()));
    let mut files = vec![selected.to_path_buf()];
    let mut seen = HashSet::from([selected.to_string_lossy().to_lowercase()]);
    for folder in directories {
        match std::fs::read_dir(&folder) {
            Ok(entries) => {
                let entries: Vec<_> = entries
                    .filter_map(std::result::Result::ok)
                    .filter(|e| e.file_type().is_ok_and(|t| t.is_file()))
                    .take(8193)
                    .collect();
                if entries.len() > 8192 {
                    truncated = true;
                    warnings.push(format!("The file-inventory limit was reached in {}; some assemblies may be omitted.",folder.display()));
                }
                let loaded = if folder == root {
                    None
                } else {
                    unity_scripting(&folder)
                };
                let mut unloaded = Vec::new();
                for e in entries.into_iter().take(8192) {
                    let p = e.path();
                    if p != selected
                        && p == root.join("TrainerStudio.HelperRuntime.ClrFramework.dll")
                    {
                        continue;
                    }
                    if !matches!(
                        p.extension()
                            .and_then(|e| e.to_str())
                            .map(str::to_ascii_lowercase)
                            .as_deref(),
                        Some("dll" | "exe")
                    ) {
                        continue;
                    }
                    if loaded
                        .as_ref()
                        .is_some_and(|names| !names.contains(&filename(&p).to_lowercase()))
                        && !framework_assembly(&stem(&p))
                    {
                        unloaded.push(filename(&p));
                        continue;
                    }
                    if seen.insert(p.to_string_lossy().to_lowercase()) {
                        files.push(p);
                    }
                }
                if !unloaded.is_empty() {
                    unloaded.sort_by_key(|s| s.to_lowercase());
                    warnings.push(format!("Skipped {} file(s) in {}/Managed that are not among the game assemblies listed in ScriptingAssemblies.json: {}{}.",unloaded.len(),folder.parent().map(filename).unwrap_or_default(),unloaded.iter().take(8).cloned().collect::<Vec<_>>().join(", "),if unloaded.len()>8{", …"}else{""}));
                }
            }
            Err(e) => warnings.push(format!("Could not enumerate {}: {e}", folder.display())),
        }
    }
    let selected_stem = stem(selected);
    files.sort_by_key(|p| {
        let s = stem(p);
        let rank = if p == selected {
            0
        } else if s.eq_ignore_ascii_case(&selected_stem) {
            1
        } else if filename(p).to_lowercase().starts_with("assembly-csharp") {
            2
        } else if engine(&s) {
            4
        } else {
            3
        };
        (rank, p.to_string_lossy().to_lowercase())
    });
    Ok((files, warnings, truncated))
}
fn unity_scripting(folder: &Path) -> Option<HashSet<String>> {
    let file = folder.parent()?.join("ScriptingAssemblies.json");
    if std::fs::metadata(&file).ok()?.len() > 4 * 1024 * 1024 {
        return None;
    }
    let value: Value = serde_json::from_slice(&std::fs::read(file).ok()?).ok()?;
    let names: HashSet<_> = value["names"]
        .as_array()?
        .iter()
        .filter_map(Value::as_str)
        .filter(|n| !n.is_empty() && !n.contains(['/', '\\']))
        .map(str::to_lowercase)
        .collect();
    if names.is_empty() { None } else { Some(names) }
}
pub fn safe_name(s: &str, module: bool) -> bool {
    !s.trim().is_empty()
        && s.encode_utf16().count() <= 1024
        && !s.chars().any(char::is_control)
        && (!module || (!s.contains(['/', '\\', ':']) && s != "." && s != ".."))
}
pub fn friendly(s: &str) -> String {
    if s.starts_with('<') && s.ends_with(">k__BackingField") {
        s[1..s.find('>').unwrap_or(s.len())].into()
    } else {
        s.into()
    }
}
fn filename(p: &Path) -> String {
    p.file_name().unwrap_or_default().to_string_lossy().into()
}
fn stem(p: &Path) -> String {
    p.file_stem().unwrap_or_default().to_string_lossy().into()
}
fn framework_assembly(s: &str) -> bool {
    let s = s.to_lowercase();
    matches!(
        s.as_str(),
        "mscorlib"
            | "netstandard"
            | "windowsbase"
            | "presentationcore"
            | "presentationframework"
            | "system"
    ) || [
        "system.",
        "microsoft.net",
        "microsoft.win32",
        "microsoft.csharp",
        "microsoft.visualbasic",
    ]
    .iter()
    .any(|p| s.starts_with(p))
}
fn engine(s: &str) -> bool {
    let s = s.to_lowercase();
    s == "unityengine" || s.starts_with("unityengine.") || s.starts_with("unity.")
}
