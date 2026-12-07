use crate::{
    Result,
    native::MAX_FILE,
    pe::{Image, read32},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{collections::HashSet, path::Path};
const LIMITATIONS: [&str; 5] = [
    "Offline IL2CPP metadata and native-file analysis. No target code was executed and no running process was accessed.",
    "Recovered declarations are not original C# source or managed IL. Native method bodies require separate native disassembly or decompilation.",
    "Field offsets are relative to an object, value payload, or static storage block; they are not module-relative addresses or reusable live-object paths.",
    "Method RVAs are static file mappings. Generic sharing, stripped methods, or missing registrations can leave addresses unavailable; no method can be invoked by this reader.",
    "Numeric storage does not establish a safe writable game value. Protected or encoded wrappers and game invariants still require separate evidence.",
];
pub fn valid_version(s: &str) -> bool {
    regex::Regex::new(r"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}[abcfpx][0-9]{1,5}$")
        .is_ok_and(|r| r.is_match(s))
}
pub fn load(
    binary: &Path,
    metadata: &Path,
    version: &str,
    invoke: &mut dyn FnMut(&str, Value) -> Result<Value>,
) -> Result<Value> {
    let (raw, image, metadata_hash, metadata_version) =
        parse(binary, metadata, version, None, None, None, invoke)?;
    let raw_types = array(&raw, "types");
    if raw_types.len() > 50000
        || number(&raw, "methodCount") > 1000000
        || number(&raw, "fieldCount") > 1000000
        || array(&raw, "images").len() > 4096
    {
        return Err("The IL2CPP catalog exceeds the type, field, method, or image limits.".into());
    }
    let mut owners = vec![-1i64; raw_types.len()];
    let mut images = Vec::new();
    for (index, image) in array(&raw, "images").iter().enumerate() {
        let start = number(image, "firstTypeIndex") as usize;
        let count = number(image, "typeCount") as usize;
        if count > 0 && (start > owners.len() || start.saturating_add(count) > owners.len()) {
            return Err("An image's type range is outside the metadata table.".into());
        }
        if count > 0 {
            for owner in &mut owners[start..start + count] {
                if *owner != -1 {
                    return Err("Assembly images overlap the same type definition.".into());
                }
                *owner = index as i64;
            }
        }
        images.push(json!({"index":index,"name":text(s(image,"name"),"image",4096)?}));
    }
    let mut types = Vec::new();
    for (index, ty) in raw_types.iter().enumerate() {
        types.push(json!({"index":index,"imageIndex":owners[index],"namespace":text(s(ty,"namespace"),"",4096)?,"name":text(s(ty,"name"),"type",4096)?,"fullName":type_name(raw_types,index)?}));
    }
    let mut warnings = warnings(metadata_version);
    if owners.contains(&-1) {
        warnings.push("Some type definitions have no assembly image owner; those rows keep an explicit unassigned image index.".into());
    }
    Ok(
        json!({"binaryPath":image.path,"metadataPath":crate::pe::absolute(metadata)?,"catalog":{"binarySha256":image.hash(),"metadataSha256":metadata_hash,"unityVersion":version,"metadataVersion":metadata_version,"images":images,"types":types,"warnings":warnings}}),
    )
}
pub fn recover_type(
    snapshot: &Value,
    index: usize,
    invoke: &mut dyn FnMut(&str, Value) -> Result<Value>,
) -> Result<Value> {
    let summary = array(&snapshot["catalog"], "types")
        .iter()
        .find(|t| t["index"].as_u64() == Some(index as u64))
        .ok_or("Select a type from this recovered metadata catalog.")?;
    let (raw, image, _, metadata_version) = parse(
        Path::new(s(snapshot, "binaryPath")),
        Path::new(s(snapshot, "metadataPath")),
        s(&snapshot["catalog"], "unityVersion"),
        Some(index),
        Some(s(&snapshot["catalog"], "binarySha256")),
        Some(s(&snapshot["catalog"], "metadataSha256")),
        invoke,
    )?;
    let selected = &raw["selectedType"];
    if number(selected, "index") != index as u64 {
        return Err("The IL2CPP engine returned a different selected type.".into());
    }
    let mut warnings = warnings(metadata_version);
    let mut fields = Vec::new();
    let mut field_ids = HashSet::new();
    for f in array(selected, "fields") {
        if fields.len() == 4096 {
            break;
        }
        let id = number(f, "index");
        if !field_ids.insert(id) {
            return Err("The recovered IL2CPP fields contain duplicate identities.".into());
        }
        let attributes = number(f, "attributes");
        let type_name = text(s(f, "typeName"), "unresolved type", 4096)?;
        let offset = f["offset"].as_i64().filter(|o| *o >= 0);
        fields.push(json!({"index":id,"name":text(s(f,"name"),"field",4096)?,"typeName":type_name,"offset":offset,"isStatic":attributes&0x10!=0,"isReadOnly":attributes&0x20!=0,"isLiteral":attributes&0x40!=0,"numericKind":numeric_kind(&type_name)}));
    }
    let mut methods = Vec::new();
    let mut method_ids = HashSet::new();
    for m in array(selected, "methods") {
        if methods.len() == 4096 {
            break;
        }
        let id = number(m, "index");
        if !method_ids.insert(id) {
            return Err("The recovered IL2CPP methods contain duplicate identities.".into());
        }
        let name = text(s(m, "name"), "method", 4096)?;
        let parameters = array(m, "parameters");
        let signature = if m["error"].is_null() && parameters.len() <= 256 {
            let args = parameters
                .iter()
                .map(|p| {
                    Ok(format!(
                        "{} {}",
                        text(s(p, "typeName"), "parameter type", 4096)?,
                        text(s(p, "name"), "parameter", 4096)?
                    ))
                })
                .collect::<Result<Vec<_>>>()?;
            format!(
                "{}{} {name}({})",
                if m["isStatic"] == true { "static " } else { "" },
                text(s(m, "returnType"), "return type", 4096)?,
                args.join(", ")
            )
        } else {
            format!("{name}(<unresolved signature>)")
        };
        text(&signature, "signature", 16384)?;
        let rva = m["rva"]
            .as_u64()
            .filter(|r| *r <= u64::from(u32::MAX))
            .map(|r| r as u32)
            .filter(|r| {
                image.section(*r, 1).is_some_and(|s| s.executable()) && image.map(*r, 1).is_ok()
            });
        methods.push(
            json!({"index":id,"name":name,"signature":signature,"token":m["token"],"rva":rva}),
        );
    }
    if number(selected, "fieldCount") > 4096 {
        warnings.push(format!(
            "Only the first 4096 of {} fields are shown.",
            number(selected, "fieldCount")
        ));
    }
    if number(selected, "methodCount") > 4096 {
        warnings.push(format!(
            "Only the first 4096 of {} methods are shown.",
            number(selected, "methodCount")
        ));
    }
    let partial_fields = array(selected, "fields")
        .iter()
        .filter(|f| !f["error"].is_null())
        .count();
    let partial_methods = array(selected, "methods")
        .iter()
        .filter(|f| !f["error"].is_null())
        .count();
    if partial_fields > 0 {
        warnings.push(format!("{partial_fields} field(s) have unresolved type, attributes, or offset information; missing values are not usable address recipes."));
    }
    if partial_methods > 0 {
        warnings.push(format!("{partial_methods} method signature(s) could not be completely resolved from this file pair."));
    }
    if fields
        .iter()
        .any(|f| f["offset"].is_null() && f["isLiteral"] != true)
    {
        warnings.push("Some field offsets are unavailable (including possible thread-static, generic, or stripped storage).".into());
    }
    if methods.iter().any(|m| m["rva"].is_null()) {
        warnings.push("Some methods have no verified executable RVA in this native file.".into());
    }
    let image_name = array(&snapshot["catalog"], "images")
        .iter()
        .find(|i| i["index"] == summary["imageIndex"])
        .map(|i| s(i, "name"))
        .unwrap_or("<unassigned image>");
    Ok(
        json!({"index":index,"fullName":summary["fullName"],"imageName":image_name,"fields":fields,"methods":methods,"warnings":warnings}),
    )
}
fn parse(
    binary: &Path,
    metadata: &Path,
    version: &str,
    index: Option<usize>,
    expected_binary: Option<&str>,
    expected_metadata: Option<&str>,
    invoke: &mut dyn FnMut(&str, Value) -> Result<Value>,
) -> Result<(Value, Image, String, u32)> {
    if !valid_version(version) {
        return Err("Enter the exact Unity version, for example 6000.3.23f1.".into());
    }
    let metadata_bytes = snapshot(metadata)?;
    let metadata_hash = format!("{:X}", Sha256::digest(&metadata_bytes));
    if expected_metadata.is_some_and(|h| !h.eq_ignore_ascii_case(&metadata_hash)) {
        return Err("The metadata changed after selection. Open recovery again.".into());
    }
    let metadata_version = validate_header(&metadata_bytes)?;
    let binary_bytes = snapshot(binary)?;
    let image = Image::parse(binary, binary_bytes)?;
    if image.has_metadata() {
        return Err("IL2CPP recovery requires a native Windows x86/x64 PE GameAssembly.dll and matching global-metadata.dat.".into());
    }
    if expected_binary.is_some_and(|h| !h.eq_ignore_ascii_case(&image.hash())) {
        return Err("The native assembly changed after selection. Open recovery again.".into());
    }
    let raw = invoke(
        "semantic.il2cpp.parse",
        json!({"binaryBase64":STANDARD.encode(&image.bytes),"metadataBase64":STANDARD.encode(&metadata_bytes),"unityVersion":version,"typeIndex":index,"maximumTypeMembers":4096}),
    )?;
    if number(&raw, "metadataVersion") != u64::from(metadata_version) {
        return Err("The IL2CPP semantic engine returned a different metadata version.".into());
    }
    Ok((raw, image, metadata_hash, metadata_version))
}
pub fn validate_header(bytes: &[u8]) -> Result<u32> {
    if bytes.len() < 8 || read32(bytes, 0)? != 0xfab11baf {
        return Err("The selected metadata has no plain IL2CPP metadata header.".into());
    }
    let version = read32(bytes, 4)?;
    if !matches!(
        version,
        23 | 24 | 27 | 29 | 31 | 35 | 38 | 39 | 104 | 105 | 106
    ) {
        return Err(format!(
            "Metadata version {version} is not supported by this pinned recovery engine."
        ));
    }
    if version >= 38 {
        let sections = if version >= 104 { 32 } else { 31 };
        let minimum = 8 + sections * 12;
        if bytes.len() < minimum {
            return Err("The IL2CPP metadata header is truncated.".into());
        }
        for i in 0..sections {
            let at = 8 + i * 12;
            let offset = read32(bytes, at)? as i32;
            let size = read32(bytes, at + 4)? as i32;
            let count = read32(bytes, at + 8)? as i32;
            if offset < 0
                || size < 0
                || count < 0
                || (offset as u64 + size as u64) > bytes.len() as u64
                || size > 0 && (offset as usize) < minimum
            {
                return Err("An IL2CPP metadata section is outside the input file.".into());
            }
            if i == 19 && count > 50000 || matches!(i, 5 | 10 | 11) && count > 1000000 {
                return Err(
                    "The metadata declares more types or members than the recovery limits permit."
                        .into(),
                );
            }
        }
    }
    Ok(version)
}
fn snapshot(path: &Path) -> Result<Vec<u8>> {
    if !path.is_absolute() {
        return Err("Recovery requires absolute native-assembly and metadata file paths.".into());
    }
    let meta = std::fs::symlink_metadata(path).map_err(|e| e.to_string())?;
    if !meta.is_file() || meta.file_type().is_symlink() || meta.len() < 8 || meta.len() > MAX_FILE {
        return Err(
            "Offline recovery requires regular files containing 8 bytes to 256 MiB.".into(),
        );
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if meta.file_attributes() & 0x400 != 0 {
            return Err("Offline recovery requires regular files.".into());
        }
    }
    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
    if bytes.len() as u64 != meta.len() {
        return Err("The recovery input changed while reading.".into());
    }
    Ok(bytes)
}
fn type_name(types: &[Value], index: usize) -> Result<String> {
    let mut seen = HashSet::new();
    let mut parts = Vec::new();
    let mut current = index;
    loop {
        if !seen.insert(current) || parts.len() >= 64 {
            return Err("A nested type hierarchy is cyclic or exceeds 64 levels.".into());
        }
        let ty = types
            .get(current)
            .ok_or("A nested type index exceeds the metadata table.")?;
        parts.push(text(s(ty, "name"), "type", 4096)?);
        if let Some(parent) = ty["declaringTypeIndex"].as_u64() {
            current = parent as usize;
        } else {
            let ns = text(s(ty, "namespace"), "", 4096)?;
            parts.reverse();
            return text(
                &format!(
                    "{}{}{}",
                    ns,
                    if ns.is_empty() { "" } else { "." },
                    parts.join("+")
                ),
                "type",
                16384,
            );
        }
    }
}
fn warnings(version: u32) -> Vec<String> {
    let mut w = LIMITATIONS
        .iter()
        .map(|s| s.to_string())
        .collect::<Vec<_>>();
    if version != 39 {
        w.push(format!("Metadata version {version} was parsed by LibCpp2IL 2022.1.0-pre-release.21; layout support depends on the exact Unity version and file pairing."));
    }
    w
}
fn text(value: &str, label: &str, max: usize) -> Result<String> {
    if value.encode_utf16().count() > max {
        return Err("A recovered metadata name exceeds its bounded length.".into());
    }
    Ok(if value.is_empty() && !label.is_empty() {
        format!("<unnamed {label}>")
    } else {
        value.into()
    })
}
fn numeric_kind(name: &str) -> Option<&'static str> {
    Some(match name {
        "System.SByte" => "Int8",
        "System.Byte" => "UInt8",
        "System.Int16" => "Int16",
        "System.UInt16" => "UInt16",
        "System.Int32" => "Int32",
        "System.UInt32" => "UInt32",
        "System.Int64" => "Int64",
        "System.UInt64" => "UInt64",
        "System.Single" => "Float32",
        "System.Double" => "Float64",
        _ => return None,
    })
}
pub fn format_type(snapshot: &Value, ty: &Value) -> String {
    let one = |s: &str| s.replace(['\r', '\n'], " ");
    let c = &snapshot["catalog"];
    let mut text = format!(
        "// IL2CPP type layout recovered from native registration tables and metadata.\n// This is a reference schema, not original C# or reconstructed method bodies.\n// Instance/static field offsets are layout offsets, NOT module RVAs or live addresses.\n// A field name or offset does not establish that changing it is valid gameplay behavior.\n// Binary: {}\n// Binary SHA-256: {}\n// Metadata: {}\n// Metadata SHA-256: {}\n// Unity {}; metadata {}; image {}; type index {}\n",
        one(s(snapshot, "binaryPath")),
        s(c, "binarySha256"),
        one(s(snapshot, "metadataPath")),
        s(c, "metadataSha256"),
        s(c, "unityVersion"),
        c["metadataVersion"],
        one(s(ty, "imageName")),
        ty["index"]
    );
    let mut seen = HashSet::new();
    for warning in array(c, "warnings").iter().chain(array(ty, "warnings")) {
        let warning = warning.as_str().unwrap_or_default();
        if seen.insert(warning) {
            text.push_str(&format!("// {}\n", one(warning)));
        }
    }
    text.push_str(&format!("\n{}\n{{\n", one(s(ty, "fullName"))));
    for f in array(ty, "fields") {
        let offset = f["offset"]
            .as_u64()
            .map(|n| format!("0x{n:X}"))
            .unwrap_or("unresolved".into());
        text.push_str(&format!(
            "    {}{}{}{} {}; // {} offset {offset}; field index {}\n",
            if f["isStatic"] == true { "static " } else { "" },
            if f["isReadOnly"] == true {
                "readonly "
            } else {
                ""
            },
            if f["isLiteral"] == true { "const " } else { "" },
            one(s(f, "typeName")),
            one(s(f, "name")),
            if f["isStatic"] == true {
                "static storage"
            } else {
                "instance layout"
            },
            f["index"]
        ));
    }
    for m in array(ty, "methods") {
        let rva = m["rva"]
            .as_u64()
            .map(|n| format!("0x{n:X}"))
            .unwrap_or("unresolved/shared/abstract".into());
        text.push_str(&format!(
            "    {}; // token 0x{:08X}; native RVA {rva}; method index {}\n",
            one(s(m, "signature")),
            number(m, "token"),
            m["index"]
        ));
    }
    text.push_str("}\n");
    text
}
fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v[k].as_str().unwrap_or_default()
}
fn array<'a>(v: &'a Value, k: &str) -> &'a [Value] {
    v[k].as_array().map(Vec::as_slice).unwrap_or_default()
}
fn number(v: &Value, k: &str) -> u64 {
    v[k].as_u64().unwrap_or_default()
}
