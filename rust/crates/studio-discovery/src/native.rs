use crate::{
    Result,
    pe::{Image, read16, read32, read64},
};
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, HashSet},
    path::Path,
};
pub const MAX_FILE: u64 = 256 * 1024 * 1024;
const HUNTER_HASH: &str = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
pub fn load(path: &Path) -> Result<Value> {
    if !matches!(
        path.extension()
            .and_then(|s| s.to_str())
            .map(str::to_lowercase)
            .as_deref(),
        Some("exe" | "dll")
    ) {
        return Err("Choose a Windows .exe or .dll PE file.".into());
    }
    let image = Image::read(path, MAX_FILE)?;
    let mut warnings=vec!["Native assembly is machine code, not recovered C# or verified original source. Function names and boundaries are limited to available PE metadata.".into()];
    if image.has_metadata() {
        warn(
            &mut warnings,
            "This PE also contains CLR metadata. Use managed recovery for its C# and IL methods.",
        );
    }
    let imports = imports(&image, &mut warnings);
    let exports = exports(&image, &mut warnings);
    let functions = functions(&image, &exports, &mut warnings);
    let strings = strings(&image, &mut warnings);
    let type_names = type_names(&image, &mut warnings);
    Ok(
        json!({"path":image.path,"module":image.path.file_name().unwrap_or_default().to_string_lossy(),"sha256":image.hash(),"architecture":if image.x64{"X64"}else{"X86"},"imageBase":image.image_base,"imageSize":image.image_size,"entryPointRva":image.entry,"sections":image.sections.iter().map(|s|s.json()).collect::<Vec<_>>(),"imports":imports,"exports":exports,"functions":functions,"strings":strings,"typeNames":type_names,"warnings":warnings}),
    )
}
fn add(a: u32, b: u32) -> Result<u32> {
    a.checked_add(b)
        .ok_or_else(|| "A PE RVA overflowed its address range.".into())
}
fn warn(w: &mut Vec<String>, message: impl Into<String>) {
    let message = message.into();
    if w.len() < 32 && !w.contains(&message) {
        w.push(message);
    }
}
fn exports(image: &Image, warnings: &mut Vec<String>) -> Vec<Value> {
    let mut result = Vec::new();
    let (rva, size) = image.directory(0);
    if rva == 0 || size == 0 {
        return result;
    }
    let work = (|| -> Result<()> {
        if size < 40 {
            return Err("The export directory is truncated.".into());
        }
        let p = image.map(rva, 40)?;
        let ordinal_base = read32(&image.bytes, p + 16)?;
        let count = read32(&image.bytes, p + 20)?;
        let names = read32(&image.bytes, p + 24)?;
        let addresses = read32(&image.bytes, p + 28)?;
        let name_addresses = read32(&image.bytes, p + 32)?;
        let ordinals = read32(&image.bytes, p + 36)?;
        if count > 100000 || names > 100000 {
            return Err("The export table exceeds the 100,000 entry limit.".into());
        }
        let mut labels: BTreeMap<u32, Vec<String>> = BTreeMap::new();
        for i in 0..names {
            let ordinal = u32::from(read16(&image.bytes, image.map(add(ordinals, i * 2)?, 2)?)?);
            if ordinal >= count {
                return Err("An export name has an invalid ordinal.".into());
            }
            let string = read32(&image.bytes, image.map(add(name_addresses, i * 4)?, 4)?)?;
            labels
                .entry(ordinal)
                .or_default()
                .push(image.string(string)?);
        }
        for i in 0..count {
            let address = read32(&image.bytes, image.map(add(addresses, i * 4)?, 4)?)?;
            if address == 0 {
                continue;
            }
            let ordinal = add(ordinal_base, i)?;
            let forwarded = address >= rva && u64::from(address) < u64::from(rva) + u64::from(size);
            if !forwarded && image.section(address, 1).is_none() {
                return Err("An export RVA is outside the image sections.".into());
            }
            let forwarder = if forwarded {
                Some(image.string(address)?)
            } else {
                None
            };
            for name in labels
                .remove(&i)
                .unwrap_or_else(|| vec![format!("#{ordinal}")])
            {
                if result.len() == 100000 {
                    return Err("The export list reached the 100,000 entry limit.".into());
                }
                result.push(
                    json!({"name":name,"ordinal":ordinal,"rva":address,"forwarder":forwarder}),
                );
            }
        }
        Ok(())
    })();
    if let Err(e) = work {
        warn(warnings, format!("Exports are incomplete: {e}"));
    }
    result
}
fn imports(image: &Image, warnings: &mut Vec<String>) -> Vec<Value> {
    let mut result = Vec::new();
    let (rva, size) = image.directory(1);
    if image.directory(13).1 > 0 {
        warn(
            warnings,
            "Delay-loaded imports are not included in the standard import list.",
        );
    }
    if rva == 0 || size == 0 {
        return result;
    }
    let work = (|| -> Result<()> {
        let mut terminated = false;
        for index in 0..(size / 20).min(4096) {
            let p = image.map(add(rva, index * 20)?, 20)?;
            let original = read32(&image.bytes, p)?;
            let name_rva = read32(&image.bytes, p + 12)?;
            let first = read32(&image.bytes, p + 16)?;
            if original == 0 && name_rva == 0 && first == 0 {
                terminated = true;
                break;
            }
            if name_rva == 0 || first == 0 {
                return Err("An import descriptor is incomplete.".into());
            }
            let module = image.string(name_rva)?;
            let thunk = if original == 0 { first } else { original };
            let width = if image.x64 { 8 } else { 4 };
            let mut thunk_terminated = false;
            for n in 0..100000 {
                let p = image.map(add(thunk, n * width)?, width)?;
                let value = if width == 8 {
                    read64(&image.bytes, p)?
                } else {
                    u64::from(read32(&image.bytes, p)?)
                };
                if value == 0 {
                    thunk_terminated = true;
                    break;
                }
                let flag = if width == 8 {
                    0x8000000000000000u64
                } else {
                    0x80000000
                };
                let name = if value & flag != 0 {
                    format!("#{}", value & 0xffff)
                } else {
                    if value > u64::from(u32::MAX) {
                        return Err(
                            "An import name RVA is invalid or its table is already bound.".into(),
                        );
                    }
                    image.string(add(value as u32, 2)?)?
                };
                let iat = add(first, n * width)?;
                if image.section(iat, width).is_none() {
                    return Err("An import address slot is outside the image.".into());
                }
                result.push(json!({"module":module,"name":name,"iatRva":iat}));
                if result.len() == 100000 {
                    return Err("The import table reached the 100,000 entry limit.".into());
                }
            }
            if !thunk_terminated {
                return Err(
                    "An import thunk table was not terminated within the entry limit.".into(),
                );
            }
        }
        if !terminated {
            return Err("The import descriptors were not terminated within their bounds.".into());
        }
        Ok(())
    })();
    if let Err(e) = work {
        warn(warnings, format!("Imports are incomplete: {e}"));
    }
    result
}
fn functions(image: &Image, exports: &[Value], warnings: &mut Vec<String>) -> Vec<Value> {
    let mut result = BTreeMap::new();
    let (rva, size) = image.directory(3);
    if image.x64 && rva != 0 && size != 0 {
        let work = (|| -> Result<()> {
            if size % 12 != 0 {
                warn(
                    warnings,
                    "The x64 exception directory has an incomplete trailing runtime-function entry.",
                );
            }
            if size / 12 > 250000 {
                warn(
                    warnings,
                    "Function discovery reached its 250,000 entry limit.",
                );
            }
            for i in 0..(size / 12).min(250000) {
                let p = image.map(add(rva, i * 12)?, 12)?;
                let begin = read32(&image.bytes, p)?;
                let end = read32(&image.bytes, p + 4)?;
                let unwind = read32(&image.bytes, p + 8)?;
                if begin == 0 && end == 0 && unwind == 0 {
                    continue;
                }
                if end <= begin
                    || !image
                        .section(begin, end - begin)
                        .is_some_and(|s| s.executable())
                    || image.map(begin, end - begin).is_err()
                    || image.map(unwind, 4).is_err()
                {
                    warn(
                        warnings,
                        "Some x64 exception entries have invalid code or unwind ranges and were skipped.",
                    );
                    continue;
                }
                result.entry(begin).or_insert_with(||json!({"name":format!("sub_{begin:08X}"),"rva":begin,"size":end-begin,"source":"x64 exception table"}));
            }
            Ok(())
        })();
        if let Err(e) = work {
            warn(warnings, format!("Function discovery is incomplete: {e}"));
        }
    }
    for export in exports {
        let rva = export["rva"].as_u64().unwrap_or_default() as u32;
        if !export["forwarder"].is_null() || !image.section(rva, 1).is_some_and(|s| s.executable())
        {
            continue;
        }
        if let Some(known) = result.get_mut(&rva) {
            if known["source"] == "x64 exception table" {
                known["name"] = export["name"].clone();
                known["source"] = json!("export; x64 exception table");
            } else if known["name"].as_str().unwrap_or_default().starts_with('#')
                && !export["name"].as_str().unwrap_or_default().starts_with('#')
            {
                known["name"] = export["name"].clone();
            }
        } else if result.len() < 250000 {
            result.insert(
                rva,
                json!({"name":export["name"],"rva":rva,"size":0,"source":"export; length unknown"}),
            );
        }
    }
    if image.entry != 0
        && image
            .section(image.entry, 1)
            .is_some_and(|s| s.executable())
        && result.len() < 250000
    {
        result.entry(image.entry).or_insert_with(||json!({"name":"entry_point","rva":image.entry,"size":0,"source":"PE entry point; length unknown"}));
    }
    if !image.x64 {
        warn(
            warnings,
            "x86 function discovery lists exports and the entry point; other function boundaries require symbols or additional analysis.",
        );
    }
    if result.is_empty() {
        warn(
            warnings,
            "No function entries were found. Executable section RVAs can still be inspected, with unverified instruction alignment.",
        );
    }
    result.into_values().collect()
}
fn type_names(image: &Image, warnings: &mut Vec<String>) -> Vec<Value> {
    let mut result = Vec::new();
    let mut seen = HashSet::new();
    let mut remaining = 64 * 1024 * 1024;
    for section in image
        .sections
        .iter()
        .filter(|s| s.readable() && !s.executable() && s.raw_size > 0)
    {
        let mapped = if section.virtual_size == 0 {
            section.raw_size
        } else {
            section.raw_size.min(section.virtual_size)
        } as usize;
        if mapped > remaining {
            warn(
                warnings,
                "Native type-name scanning reached the 64 MiB data limit.",
            );
        }
        let size = mapped.min(remaining);
        remaining -= size;
        let start = section.raw_offset as usize;
        let data = &image.bytes[start..start + size];
        for (offset, byte) in data.iter().enumerate() {
            if *byte != b'.' || (offset > 0 && data[offset - 1] != 0) {
                continue;
            }
            let candidate = &data[offset..];
            if !(candidate.starts_with(b".?AV")
                || candidate.starts_with(b".?AU")
                || candidate.starts_with(b".?AW4"))
            {
                continue;
            }
            let Some(end) = candidate[..candidate.len().min(257)]
                .iter()
                .position(|b| *b == 0)
            else {
                continue;
            };
            let name = &candidate[..end];
            if end < 7
                || !name.ends_with(b"@@")
                || !name.iter().all(u8::is_ascii_graphic)
                || !seen.insert(name)
            {
                continue;
            }
            result.push(json!({"rva":section.rva + offset as u32,"text":String::from_utf8_lossy(name),"encoding":"ASCII"}));
            if result.len() == 4096 {
                warn(
                    warnings,
                    "Native type-name results reached the 4,096 distinct-name limit.",
                );
                return result;
            }
        }
    }
    result
}

fn strings(image: &Image, warnings: &mut Vec<String>) -> Vec<Value> {
    let mut result = Vec::new();
    let mut scanned = 0;
    for section in image
        .sections
        .iter()
        .filter(|s| s.readable() && !s.executable() && s.raw_size > 0)
    {
        if scanned >= 64 * 1024 * 1024 || result.len() >= 20000 {
            break;
        }
        let size = (section.raw_size.min(section.span()) as usize).min(64 * 1024 * 1024 - scanned);
        scanned += size;
        let bytes = &image.bytes[section.raw_offset as usize..section.raw_offset as usize + size];
        let mut i = 0;
        while i < size && result.len() < 20000 {
            let mut end = i;
            while end < size && (32..=126).contains(&bytes[end]) {
                end += 1;
            }
            let length = end - i;
            if (4..=256).contains(&length) && end < size && bytes[end] == 0 {
                result.push(json!({"rva":section.rva+i as u32,"text":String::from_utf8_lossy(&bytes[i..end]),"encoding":"ASCII"}));
            }
            i = (i + 1).max(end + 1);
        }
        let mut i = 0;
        while i + 1 < size && result.len() < 20000 {
            let mut end = i;
            while end + 1 < size && (32..=126).contains(&bytes[end]) && bytes[end + 1] == 0 {
                end += 2;
            }
            let length = (end - i) / 2;
            if (4..=256).contains(&length)
                && end + 1 < size
                && bytes[end] == 0
                && bytes[end + 1] == 0
            {
                let text: String = (i..end).step_by(2).map(|n| char::from(bytes[n])).collect();
                result.push(json!({"rva":section.rva+i as u32,"text":text,"encoding":"UTF-16LE"}));
            }
            i = (i + 1).max(end);
        }
    }
    if result.len() >= 20000 {
        warn(warnings, "String results reached the 20,000 item limit.");
    }
    if scanned >= 64 * 1024 * 1024 {
        warn(
            warnings,
            "String scanning stopped after 64 MB of readable, non-executable section data.",
        );
    }
    warn(
        warnings,
        "Strings include null-terminated printable ASCII and Latin UTF-16LE sequences of 4–256 characters; encoded, longer, and other Unicode strings are not listed.",
    );
    result.sort_by_key(|s| {
        (
            s["rva"].as_u64().unwrap_or_default(),
            s["encoding"].as_str().unwrap_or_default().to_string(),
        )
    });
    result
}
pub fn identity(path: &Path) -> Result<Value> {
    let image = Image::read(path, MAX_FILE)?;
    let hash = image.hash();
    if image.has_metadata() {
        return Ok(
            json!({"kind":"Managed","executablePath":image.path,"sha256":hash,"architecture":if image.x64{"X64"}else{"X86"},"verifiedBuild":false,"evidence":["The PE contains CLR metadata."]}),
        );
    }
    let markers = [
        "ZHitman5",
        "ZEntityRef",
        ".?AVZTypeRegistry@@",
        "theHunterCotW",
        "const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CPlayer>(const char *)",
        "const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CAnimalGroup>(const char *)",
        "EnfusionBasedGame",
        "Enfusion.timestamps.v1",
        ".?AVEnforceScriptContext@enf@@",
    ];
    let mut found = [None; 9];
    let mut remaining = 64 * 1024 * 1024usize;
    let mut truncated = false;
    for section in image
        .sections
        .iter()
        .filter(|s| s.readable() && !s.executable() && s.raw_size > 0)
    {
        let requested = section.raw_size.min(if section.virtual_size == 0 {
            section.raw_size
        } else {
            section.virtual_size
        }) as usize;
        truncated |= requested > remaining;
        let size = requested.min(remaining);
        remaining -= size;
        let bytes = &image.bytes[section.raw_offset as usize..section.raw_offset as usize + size];
        for (i, marker) in markers.iter().enumerate() {
            if found[i].is_some() {
                continue;
            }
            let needle = format!("\0{marker}\0");
            if let Some(position) = bytes
                .windows(needle.len())
                .position(|b| b == needle.as_bytes())
            {
                found[i] = Some(section.raw_offset as usize + position + 1);
            }
        }
    }
    let hitman = found[..3].iter().all(Option::is_some);
    let hunter = found[3..6].iter().all(Option::is_some);
    let enfusion = found[6..].iter().all(Option::is_some);
    let families = usize::from(hitman) + usize::from(hunter) + usize::from(enfusion);
    let kind = if image.x64 && families == 1 {
        if hitman {
            "HitmanGlacier"
        } else if hunter {
            "TheHunterApex"
        } else {
            "ArmaReforgerEnfusion"
        }
    } else {
        "Native"
    };
    let mut evidence = Vec::new();
    for (i, offset) in found.iter().enumerate() {
        if let Some(offset) = offset {
            evidence.push(format!(
                "{} at file offset 0x{offset:X} in readable, non-executable PE data.",
                markers[i]
            ));
        }
    }
    if truncated {
        evidence.push("Identity marker scanning reached the 64 MiB non-executable data limit; detection is partial.".into());
    }
    if families > 1 {
        evidence.push(
            "Conflicting game-family markers were found; no engine-specific helper was selected."
                .into(),
        );
    } else if kind == "Native" {
        evidence.push(
            if !image.x64 && families != 0 {
                "Engine-specific helpers require an x64 target; this file is x86."
            } else {
                "No supported game-family marker combination matched the scanned PE data."
            }
            .into(),
        );
    }
    let data: Value =
        serde_json::from_str(include_str!("native_builds.json")).map_err(|e| e.to_string())?;
    let verified = match kind {
        "TheHunterApex" => hash == HUNTER_HASH,
        "HitmanGlacier" => data["glacierHashes"]
            .as_array()
            .is_some_and(|a| a.iter().any(|v| v.as_str() == Some(&hash))),
        "ArmaReforgerEnfusion" => crate::enfusion_build(&hash)?.is_some(),
        _ => false,
    };
    if verified {
        evidence.push("SHA-256 matches a statically qualified executable. Live access is not established by static identity.".into());
    }
    Ok(
        json!({"kind":kind,"executablePath":image.path,"sha256":hash,"architecture":if image.x64{"X64"}else{"X86"},"verifiedBuild":verified,"evidence":evidence}),
    )
}
pub fn apex(path: &Path) -> Result<Value> {
    crate::providers::apex(path)
}
pub fn enfusion(path: &Path) -> Result<Value> {
    crate::providers::enfusion(path)
}
