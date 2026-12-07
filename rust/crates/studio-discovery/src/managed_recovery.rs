use crate::{
    Result,
    metadata::{Metadata, compressed},
    native::MAX_FILE,
    pe::Image,
};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::{collections::HashSet, path::Path};
pub const NOTICE: &str = "Recovered C# is a reconstruction of compiled code, not verified original source. Comments, original local names, and source breakpoint mappings may be unavailable.";
pub fn load(path: &Path) -> Result<Value> {
    let length = std::fs::metadata(path).map_err(|e| e.to_string())?.len();
    if length == 0 {
        return Err("The selected assembly is empty.".into());
    }
    if length > MAX_FILE {
        return Err("The selected assembly exceeds the 256 MB recovery limit.".into());
    }
    let image = Image::read(path, MAX_FILE)?;
    if !image.has_metadata() {
        return Err("This is a native executable, not a managed .NET assembly. Open Native / IL2CPP recovery to inspect native disassembly and IL2CPP type schemas; this .NET reader requires managed IL.".into());
    }
    let metadata = Metadata::new(&image)?;
    validate_size(&metadata)?;
    let mut types = Vec::new();
    for index in 1..=metadata.count(2) {
        let name = metadata.definition(index, 0)?.name;
        if name == "<Module>" {
            continue;
        }
        bounded(&name)?;
        let mut methods = Vec::new();
        for method in metadata.members(index, false)? {
            let row = metadata.row(6, method)?;
            let name = metadata.string(row[3])?;
            bounded(&name)?;
            validate_signature(metadata.blob(row[4])?)?;
            let (_, ret, args) = metadata.method_signature(row[4])?;
            let generic = metadata.generic_count(6, method);
            let suffix = if generic == 0 {
                String::new()
            } else {
                format!(
                    "<{}>",
                    (0..generic)
                        .map(|i| format!("!!{i}"))
                        .collect::<Vec<_>>()
                        .join(", ")
                )
            };
            let display = format!(
                "{name}{suffix}({}) : {}",
                args.iter()
                    .map(|a| csharp_name(&a.name))
                    .collect::<Vec<_>>()
                    .join(", "),
                csharp_name(&ret.name)
            );
            bounded(&display)?;
            methods.push(json!({"metadataToken":0x06000000|method,"name":name,"displayName":display,"hasBody":row[0]!=0}));
        }
        types.push(json!({"metadataToken":0x02000000|index,"fullName":name,"methods":methods}));
    }
    types.sort_by_key(|t| t["fullName"].as_str().unwrap_or_default().to_string());
    Ok(
        json!({"path":image.path,"module":image.path.file_name().unwrap_or_default().to_string_lossy(),"assemblyName":metadata.assembly,"sha256":image.hash(),"mvid":metadata.mvid()?,"types":types,"warnings":[NOTICE]}),
    )
}
pub fn recover(
    assembly: &Value,
    token: u32,
    language: &str,
    invoke: &mut dyn FnMut(&str, Value) -> Result<Value>,
) -> Result<Value> {
    if !matches!(language, "CSharp" | "IL") {
        return Err("Select CSharp or IL recovery.".into());
    }
    let hash = assembly["sha256"]
        .as_str()
        .ok_or("The selected assembly has no valid SHA-256 identity.")?;
    if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err("The selected assembly has no valid SHA-256 identity.".into());
    }
    let path = Path::new(
        assembly["path"]
            .as_str()
            .ok_or("The selected assembly has no path.")?,
    );
    let image = Image::read(path, MAX_FILE)?;
    if !image.hash().eq_ignore_ascii_case(hash) {
        return Err(
            "The assembly changed after it was opened. Open it again before recovering code."
                .into(),
        );
    }
    let metadata = Metadata::new(&image)?;
    validate_size(&metadata)?;
    if metadata.mvid() != Ok(assembly["mvid"].as_str().unwrap_or_default().to_string())
        || metadata.assembly != assembly["assemblyName"].as_str().unwrap_or_default()
    {
        return Err(
            "The selected assembly identity does not match its metadata. Open it again.".into(),
        );
    }
    let row = token & 0xffffff;
    let (type_row, member) = match token >> 24 {
        2 if row > 0 && row <= metadata.count(2) => (row, String::new()),
        6 if row > 0 && row <= metadata.count(6) => (
            metadata.method_owner(row),
            metadata.string(metadata.row(6, row)?[3])?,
        ),
        _ => return Err("Select an existing type or method from this assembly.".into()),
    };
    let type_name = metadata.definition(type_row, 0)?.name;
    if type_name == "<Module>" {
        return Err("Select a declared type or one of its methods.".into());
    }
    let mut warnings = Vec::new();
    let mut references = Vec::new();
    if language == "CSharp" {
        warnings.push(NOTICE.to_string());
        let runtime = invoke("semantic.managed.runtimeReferences", json!({}))?;
        let runtime_paths = runtime.as_array().map(Vec::as_slice).unwrap_or_default();
        let mut seen = HashSet::new();
        let mut pending = std::collections::VecDeque::new();
        let mut total = 0u64;
        for i in 1..=metadata.count(35) {
            let r = metadata.row(35, i)?;
            pending.push_back((
                metadata.string(r[6])?,
                image.path.clone(),
                vec![r[0], r[1], r[2], r[3]],
            ));
        }
        while let Some((name, _, version)) = pending.pop_front() {
            if !seen.insert(name.to_lowercase()) {
                continue;
            }
            if seen.len() > 128 {
                warnings.push("The local dependency limit was reached. C# reconstruction may be incomplete; IL remains available.".into());
                break;
            }
            if name.is_empty()
                || name.len() > 256
                || name.contains(['/', '\\', ':'])
                || name == "."
                || name == ".."
            {
                continue;
            }
            let mut candidates = vec![
                image
                    .path
                    .parent()
                    .unwrap_or(Path::new("."))
                    .join(format!("{name}.dll")),
                image
                    .path
                    .parent()
                    .unwrap_or(Path::new("."))
                    .join(format!("{name}.exe")),
            ];
            candidates.extend(
                runtime_paths
                    .iter()
                    .filter_map(Value::as_str)
                    .map(Path::new)
                    .filter(|p| {
                        p.file_stem()
                            .is_some_and(|s| s.to_string_lossy().eq_ignore_ascii_case(&name))
                    })
                    .map(Path::to_path_buf),
            );
            let mut resolved = false;
            for candidate in candidates {
                if !candidate.is_file() {
                    continue;
                }
                let limit = MAX_FILE.min((512u64 * 1024 * 1024).saturating_sub(total));
                let Ok(reference) = Image::read(&candidate, limit) else {
                    continue;
                };
                let Ok(reader) = Metadata::new(&reference) else {
                    continue;
                };
                if !reader.assembly.eq_ignore_ascii_case(&name) {
                    continue;
                }
                validate_size(&reader)?;
                total += reference.bytes.len() as u64;
                let definition = reader.row(32, 1)?;
                if definition[1..5] != version {
                    warnings.push(format!("Local reference '{name}' uses version {}.{}.{}.{}; the selected assembly expected {}.{}.{}.{}. C# reconstruction may be incomplete; IL remains available.",definition[1],definition[2],definition[3],definition[4],version[0],version[1],version[2],version[3]));
                }
                references.push(json!({"name":name,"path":reference.path,"imageBase64":STANDARD.encode(&reference.bytes)}));
                for i in 1..=reader.count(35) {
                    let r = reader.row(35, i)?;
                    pending.push_back((
                        reader.string(r[6])?,
                        reference.path.clone(),
                        vec![r[0], r[1], r[2], r[3]],
                    ));
                }
                resolved = true;
                break;
            }
            if !resolved {
                warnings.push(format!("Local reference '{name}' was unavailable. C# reconstruction may be incomplete; IL remains available."));
            }
            if warnings.len() > 32 {
                warnings.truncate(32);
            }
        }
    }
    let module = image
        .path
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .replace(['\r', '\n'], " ");
    let notice = if language == "CSharp" {
        NOTICE
    } else {
        "IL disassembly of the selected compiled member; no target code was executed."
    };
    let header = format!(
        "// {notice}\n// Module: {module}; SHA-256: {hash}; MVID: {}; token: 0x{token:08X}\n\n",
        metadata.mvid()?
    );
    let maximum = 2000000usize.saturating_sub(header.encode_utf16().count());
    let response = invoke(
        "semantic.managed.decompile",
        json!({"path":image.path,"imageBase64":STANDARD.encode(&image.bytes),"metadataToken":token,"language":language,"references":references,"maximumCharacters":maximum}),
    )?;
    let body = response["text"]
        .as_str()
        .ok_or("The semantic engine returned no recovered text.")?;
    if response["truncated"] == true {
        warnings.push("Output was truncated at 2,000,000 characters. Select an individual method to recover a smaller document.".into());
    }
    if body.encode_utf16().count() > maximum {
        return Err("The semantic engine exceeded its output bound.".into());
    }
    let text = format!("{header}{body}");
    Ok(
        json!({"text":text,"language":language,"assemblyPath":image.path,"sha256":hash,"typeFullName":type_name,"memberName":member,"warnings":warnings}),
    )
}
fn validate_size(metadata: &Metadata<'_>) -> Result<()> {
    if metadata.count(2) > 50000 || metadata.count(6) > 250000 {
        return Err(
            "The assembly exceeds recovery limits (50,000 types or 250,000 methods).".into(),
        );
    }
    Ok(())
}
fn validate_signature(b: &[u8]) -> Result<()> {
    if b.len() > 16384 {
        return Err("A method signature exceeds the recovery limit.".into());
    }
    let header = *b
        .first()
        .ok_or("A method has an invalid signature header.")?;
    if header & 0xf > 5 {
        return Err("A method has an invalid signature header.".into());
    }
    let mut p = 1;
    let generic = if header & 0x10 != 0 {
        compressed(b, &mut p)?
    } else {
        0
    };
    let count = compressed(b, &mut p)?;
    if generic > 256 || count > 4096 || count as usize >= b.len().saturating_sub(p) {
        return Err("A method signature exceeds the recovery limit of 256 generic parameters or 4,096 parameters, or its declared counts do not fit its data.".into());
    }
    Ok(())
}
fn bounded(s: &str) -> Result<()> {
    if s.encode_utf16().count() > 16384 {
        return Err("A metadata name exceeds the recovery limit.".into());
    }
    Ok(())
}
fn csharp_name(name: &str) -> String {
    let aliases = [
        ("System.TypedReference", "TypedReference"),
        ("System.Boolean", "bool"),
        ("System.SByte", "sbyte"),
        ("System.Byte", "byte"),
        ("System.Char", "char"),
        ("System.Int16", "short"),
        ("System.UInt16", "ushort"),
        ("System.Int32", "int"),
        ("System.UInt32", "uint"),
        ("System.Int64", "long"),
        ("System.UInt64", "ulong"),
        ("System.Single", "float"),
        ("System.Double", "double"),
        ("System.String", "string"),
        ("System.Object", "object"),
        ("System.IntPtr", "nint"),
        ("System.UIntPtr", "nuint"),
        ("System.Void", "void"),
    ];
    let mut result = name.replace("delegate*", "methodptr").replace(',', ", ");
    for (from, to) in aliases {
        result = result.replace(from, to);
    }
    result
}
