use crate::{Result, native::MAX_FILE, pe::Image};
use iced_x86::{Decoder, DecoderOptions, Formatter, IntelFormatter, OpKind, Register};
use serde_json::{Value, json};
use std::path::Path;
pub fn resolve_module(executable: &Path, binary: &Value) -> Result<Value> {
    if !executable.is_absolute() || !executable.is_file() {
        return Err(
            "Choose the selected game's existing executable before creating a native memory draft."
                .into(),
        );
    }
    let recovered = verify(binary)?;
    let module = binary["module"]
        .as_str()
        .ok_or("The recovered binary has no module identity.")?;
    let root = executable
        .parent()
        .ok_or("The game executable has no directory.")?;
    let mut pending = vec![(root.to_path_buf(), 0usize)];
    let mut directories = 0;
    let mut files = 0;
    let mut matches = Vec::new();
    while let Some((directory, depth)) = pending.pop() {
        directories += 1;
        if directories > 4096 || depth > 12 {
            return Err("The game-folder inventory exceeds its bounds. Module uniqueness could not be established.".into());
        }
        if std::fs::symlink_metadata(&directory)
            .map_err(|e| e.to_string())?
            .file_type()
            .is_symlink()
        {
            continue;
        }
        for entry in std::fs::read_dir(&directory).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            let metadata = std::fs::symlink_metadata(entry.path()).map_err(|e| e.to_string())?;
            if metadata.file_type().is_symlink() {
                continue;
            }
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                if metadata.file_attributes() & 0x400 != 0 {
                    continue;
                }
            }
            if metadata.is_dir() {
                if depth >= 12 || directories + pending.len() >= 4096 {
                    return Err("The game-folder inventory exceeds its directory/depth bounds. Module uniqueness could not be established.".into());
                }
                pending.push((entry.path(), depth + 1));
            } else {
                files += 1;
                if files > 100000 {
                    return Err("The game-folder inventory exceeds its file limit. Module uniqueness could not be established.".into());
                }
                if entry
                    .file_name()
                    .to_string_lossy()
                    .eq_ignore_ascii_case(module)
                {
                    matches.push(entry.path());
                }
            }
        }
    }
    if matches.len() != 1 {
        return Err(if matches.is_empty(){"This binary is not a module in the selected game's folder. It can be inspected and exported, but cannot create this game's memory draft."}else{"Multiple game files have this module name. A unique module is required before creating a memory draft."}.into());
    }
    let selected = Image::read(&matches[0], MAX_FILE)?;
    if selected.hash() != recovered.hash() {
        return Err("The selected game's module differs from the recovered binary. Open the current game module again.".into());
    }
    Ok(json!({"path":selected.path,"module":module,"sha256":selected.hash()}))
}
fn verify(binary: &Value) -> Result<Image> {
    let hash = binary["sha256"]
        .as_str()
        .ok_or("The selected binary has no valid SHA-256 identity.")?;
    if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err("The selected binary has no valid SHA-256 identity.".into());
    }
    let image = Image::read(
        Path::new(binary["path"].as_str().ok_or("A binary path is required")?),
        MAX_FILE,
    )?;
    if !image.hash().eq_ignore_ascii_case(hash)
        || binary["architecture"] != if image.x64 { "X64" } else { "X86" }
        || binary["imageBase"].as_u64() != Some(image.image_base)
        || binary["imageSize"].as_u64() != Some(u64::from(image.image_size))
        || !image
            .path
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .eq_ignore_ascii_case(binary["module"].as_str().unwrap_or_default())
    {
        return Err("The native binary changed or its identity no longer matches. Open it again before inspecting or creating a helper.".into());
    }
    Ok(image)
}
pub fn data(binary: &Value, rva: u32, size: u32, writable: bool) -> Result<Value> {
    if !matches!(size, 1 | 2 | 4 | 8) {
        return Err("A scalar target must be 1, 2, 4, or 8 bytes.".into());
    }
    let image = verify(binary)?;
    let section=image.section(rva,size).filter(|s|s.readable()&&!s.executable()).ok_or("A value target must fit completely inside a readable, non-executable PE data section. Code RVAs and field offsets are not value addresses.")?;
    if writable && !section.writable() {
        return Err("The selected PE data section is read-only. Choose a writable data target or create a read-only watch.".into());
    }
    let offset = image.map(rva, size).ok();
    let bytes = offset
        .map(|p| {
            image.bytes[p..p + size as usize]
                .iter()
                .map(|b| format!("{b:02X}"))
                .collect::<String>()
        })
        .unwrap_or_default();
    Ok(
        json!({"module":image.path.file_name().unwrap_or_default().to_string_lossy(),"sha256":image.hash(),"rva":rva,"size":size,"section":section.name,"canWrite":section.writable(),"isFileBacked":offset.is_some(),"bytesHex":bytes}),
    )
}
pub fn disassemble(binary: &Value, rva: u32, count: u32) -> Result<Value> {
    if count == 0 || count > 65536 {
        return Err("Select between 1 and 65,536 bytes.".into());
    }
    let image = verify(binary)?;
    let section = image
        .section(rva, 1)
        .filter(|s| s.executable())
        .ok_or("Disassembly requires an RVA inside an executable PE section.")?;
    let offset = image.map(rva, 1)?;
    let available = section.rva + section.raw_size.min(section.span()) - rva;
    let length = count.min(available) as usize;
    let mut warnings = Vec::new();
    if length < count as usize {
        warnings.push("The selected window ends at the file-backed section boundary.");
    }
    if !binary["functions"]
        .as_array()
        .is_some_and(|a| a.iter().any(|f| f["rva"].as_u64() == Some(u64::from(rva))))
    {
        warnings.push("This RVA is not a discovered function start. Instruction alignment and function boundaries are unverified.");
    }
    let module = image
        .path
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .replace(['\r', '\n'], " ");
    let hash = image.hash();
    let architecture = if image.x64 { "X64" } else { "X86" };
    let mut text = format!(
        "; Native x86/x64 assembly from file bytes; not recovered C# or verified original source.\n; Module: {module}; SHA-256: {hash}\n; Architecture: {architecture}; preferred image base: 0x{:X}; start RVA: 0x{rva:08X}\n",
        image.image_base
    );
    let mut decoder = Decoder::with_ip(
        if image.x64 { 64 } else { 32 },
        &image.bytes[offset..offset + length],
        image.image_base + u64::from(rva),
        DecoderOptions::NONE,
    );
    let mut formatter = IntelFormatter::new();
    formatter.options_mut().set_hex_prefix("0x");
    formatter.options_mut().set_hex_suffix("");
    let mut consumed = 0;
    let mut count = 0;
    while consumed < length && count < 4096 && decoder.can_decode() {
        let instruction = decoder.decode();
        if instruction.len() == 0 {
            break;
        }
        let bytes = instruction.len().min(length - consumed);
        let hex = image.bytes[offset + consumed..offset + consumed + bytes]
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<String>();
        let mut formatted = String::new();
        formatter.format(&instruction, &mut formatted);
        text.push_str(&format!(
            "RVA {:08X}  {hex:30}  {formatted}",
            rva + consumed as u32
        ));
        for i in 0..instruction.op_count() {
            let address = match instruction.op_kind(i) {
                OpKind::NearBranch16 | OpKind::NearBranch32 | OpKind::NearBranch64 => {
                    Some((instruction.near_branch_target(), "branch"))
                }
                OpKind::Memory
                    if !matches!(instruction.memory_segment(), Register::FS | Register::GS) =>
                {
                    if instruction.is_ip_rel_memory_operand() {
                        Some((instruction.ip_rel_memory_address(), "operand"))
                    } else if instruction.memory_base() == Register::None
                        && instruction.memory_index() == Register::None
                    {
                        Some((instruction.memory_displacement64(), "operand"))
                    } else {
                        None
                    }
                }
                _ => None,
            };
            if let Some((address, kind)) = address
                && let Some(target) = address
                    .checked_sub(image.image_base)
                    .filter(|a| *a < u64::from(image.image_size))
                && let Some(section) = image.section(target as u32, 1)
            {
                text.push_str(&format!(
                    "  ; {kind} RVA 0x{target:08X} ({})",
                    section.name.replace(['\r', '\n'], " ")
                ));
            }
        }
        text.push('\n');
        consumed += bytes;
        count += 1;
        if instruction.is_invalid() {
            warnings.push("Decoding stopped at an invalid or incomplete instruction. The selected bytes may be data, an instruction fragment, or unsupported code.");
            break;
        }
    }
    if count == 4096 && consumed < length {
        warnings.push("Disassembly stopped at the 4,096 instruction limit.");
    }
    for warning in &warnings {
        text.push_str(&format!("; Warning: {warning}\n"));
    }
    Ok(
        json!({"text":text,"binaryPath":image.path,"module":module,"sha256":hash,"startRva":rva,"warnings":warnings}),
    )
}
