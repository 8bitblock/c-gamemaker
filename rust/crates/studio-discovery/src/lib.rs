//! Bounded, metadata-only discovery. Target code is never loaded or executed.
pub mod debug_source;
pub mod debugger;
mod enfusion_game_data;
mod enfusion_resources;
pub mod il2cpp;
pub use debugger::DebuggerSession;
pub mod il2cpp_bindings;
mod managed;
pub mod managed_recovery;
mod metadata;
mod native;
pub mod native_recovery;
mod operation;
pub mod semantic;
pub mod session;
pub mod value_lookup;
pub use session::{DiscoveryCancellation, DiscoverySession};
mod paths;
pub mod pe;
mod providers;
pub use paths::{dotnet_json, stable_guid};
pub use providers::{EnfusionBuild, enfusion_build};
use serde_json::Value;
use std::path::Path;
pub type Result<T> = std::result::Result<T, String>;
pub fn discover(path: &Path, options: &Value) -> Result<Value> {
    managed::discover(path, options)
}
pub fn input_files(path: &Path) -> Result<Value> {
    managed::input_files(path)
}
pub fn native_load(path: &Path) -> Result<Value> {
    native::load(path)
}
/// Names of AssemblyRef rows, without loading target code. Native PE files have no references.
pub fn assembly_references(path: &Path) -> Result<Vec<String>> {
    let image = pe::Image::read(path, 256 * 1024 * 1024)?;
    if image.directory(14).1 == 0 {
        return Ok(Vec::new());
    }
    let metadata = metadata::Metadata::new(&image)?;
    (1..=metadata.count(35))
        .map(|index| {
            let row = metadata.row(35, index)?;
            metadata.string(row[6])
        })
        .collect()
}
pub fn embedded_resource(path: &Path, name: &str, limit: usize) -> Result<Option<Vec<u8>>> {
    let image = pe::Image::read(path, 256 * 1024 * 1024)?;
    if image.directory(14).1 == 0 {
        return Ok(None);
    }
    let metadata = metadata::Metadata::new(&image)?;
    let clr = image.map(image.directory(14).0, 32)?;
    let rva = pe::read32(&image.bytes, clr + 24)?;
    let size = pe::read32(&image.bytes, clr + 28)?;
    for row in 1..=metadata.count(40) {
        let row = metadata.row(40, row)?;
        if metadata.string(row[2])? != name {
            continue;
        }
        if row[3] != 0 {
            return Err("The requested resource is external to its assembly.".into());
        }
        if row[0].checked_add(4).is_none_or(|end| end > size) {
            return Err("Invalid managed resource offset.".into());
        }
        let offset = image.map(
            rva.checked_add(row[0])
                .ok_or("Managed resource RVA overflow")?,
            4,
        )?;
        let length = pe::read32(&image.bytes, offset)? as usize;
        if length > limit || u64::from(row[0]) + 4 + length as u64 > u64::from(size) {
            return Err("The managed resource exceeds its bounded size.".into());
        }
        let start = image.map(
            rva.checked_add(row[0])
                .and_then(|r| r.checked_add(4))
                .ok_or("Managed resource RVA overflow")?,
            u32::try_from(length).map_err(|_| "Resource size overflow")?,
        )?;
        return Ok(Some(image.bytes[start..start + length].to_vec()));
    }
    Ok(None)
}
pub fn assembly_full_name(path: &Path) -> Result<String> {
    use sha1::{Digest, Sha1};
    let image = pe::Image::read(path, 256 * 1024 * 1024)?;
    let metadata = metadata::Metadata::new(&image)?;
    let row = metadata.row(32, 1)?;
    let key = metadata.blob(row[6])?;
    let token = if key.is_empty() {
        "null".into()
    } else {
        let hash = Sha1::digest(key);
        hash[hash.len() - 8..]
            .iter()
            .rev()
            .map(|b| format!("{b:02x}"))
            .collect::<String>()
    };
    let name = metadata.string(row[7])?;
    let culture = metadata.string(row[8])?;
    let quoted = if name.contains([',', '=', '"', '\\']) || name.trim() != name {
        format!("\"{}\"", name.replace('\\', "\\\\").replace('"', "\\\""))
    } else {
        name
    };
    let mut result = format!(
        "{quoted}, Version={}.{}.{}.{}, Culture={}, PublicKeyToken={token}",
        row[1],
        row[2],
        row[3],
        row[4],
        if culture.is_empty() {
            "neutral"
        } else {
            &culture
        }
    );
    if row[5] & 0x100 != 0 {
        result.push_str(", Retargetable=Yes");
    }
    if row[5] & 0xe00 == 0x200 {
        result.push_str(", ContentType=WindowsRuntime");
    }
    Ok(result)
}
pub fn dispatch(request: &Value) -> Result<Value> {
    if request["method"] == "managed.recovery.recover" {
        let options = &request["options"];
        let token = u32::try_from(
            options["metadataToken"]
                .as_u64()
                .ok_or("Select a metadata token")?,
        )
        .map_err(|_| "Invalid metadata token")?;
        let mut bridge = semantic::SemanticProcess::from_environment()?;
        return managed_recovery::recover(
            &options["assembly"],
            token,
            options["language"].as_str().unwrap_or("CSharp"),
            &mut |method, parameters| bridge.invoke(method, parameters),
        );
    }
    if matches!(
        request["method"].as_str(),
        Some("native.disassemble" | "native.data")
    ) {
        let options = &request["options"];
        let rva = u32::try_from(options["rva"].as_u64().ok_or("A bounded RVA is required")?)
            .map_err(|_| "RVA exceeds 32 bits")?;
        return if request["method"] == "native.disassemble" {
            native_recovery::disassemble(
                &options["binary"],
                rva,
                u32::try_from(options["byteCount"].as_u64().unwrap_or(512))
                    .map_err(|_| "Byte count exceeds 32 bits")?,
            )
        } else {
            native_recovery::data(
                &options["binary"],
                rva,
                u32::try_from(
                    options["size"]
                        .as_u64()
                        .ok_or("A scalar size is required")?,
                )
                .map_err(|_| "Size exceeds 32 bits")?,
                options["requireWritable"].as_bool().unwrap_or(false),
            )
        };
    }
    let path = Path::new(
        request["executablePath"]
            .as_str()
            .or_else(|| request["path"].as_str())
            .ok_or("An executablePath is required")?,
    );
    match request["method"]
        .as_str()
        .ok_or("A discovery method is required")?
    {
        "managed.discover" => discover(path, &request["options"]),
        "managed.inputs" => input_files(path),
        "managed.recovery.load" => managed_recovery::load(path),
        "native.load" => native_load(path),
        "native.identity" => native::identity(path),
        "native.apex" => native::apex(path),
        "native.enfusion" => native::enfusion(path),
        "native.enfusion.inspect" => providers::inspect(path),
        method => Err(format!("Unknown Rust discovery method: {method}")),
    }
}

pub mod exports;
