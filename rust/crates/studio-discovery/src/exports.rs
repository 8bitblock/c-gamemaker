//! Direct executable exports suitable for a target-architecture ABI entry point.
use crate::{
    Result,
    pe::{Image, read16, read32},
};
use std::path::Path;
pub fn export_rva(path: &Path, x64: bool, name: &str) -> Result<u32> {
    let image = Image::read(path, 128 * 1024 * 1024)?;
    resolve(&image, x64, name)
}
pub fn export_rva_bytes(path: &Path, bytes: Vec<u8>, x64: bool, name: &str) -> Result<u32> {
    resolve(&Image::parse(path, bytes)?, x64, name)
}
fn resolve(image: &Image, x64: bool, name: &str) -> Result<u32> {
    if image.x64 != x64 || name.is_empty() || name.len() > 512 || !name.is_ascii() {
        return Err("A runtime entry point requires an exact target-architecture image and ASCII export name.".into());
    }
    let (rva, size) = image.directory(0);
    if size < 40 {
        return Err("The runtime image has no complete export directory.".into());
    }
    let directory = image.map(rva, 40)?;
    let count = read32(&image.bytes, directory + 20)?;
    let names = read32(&image.bytes, directory + 24)?;
    if count > 100_000 || names > 100_000 {
        return Err("The runtime export table exceeds its entry limit.".into());
    }
    let functions = image.map(
        read32(&image.bytes, directory + 28)?,
        count.checked_mul(4).ok_or("Export size overflow.")?,
    )?;
    let strings = image.map(
        read32(&image.bytes, directory + 32)?,
        names.checked_mul(4).ok_or("Export size overflow.")?,
    )?;
    let ordinals = image.map(
        read32(&image.bytes, directory + 36)?,
        names.checked_mul(2).ok_or("Export size overflow.")?,
    )?;
    let mut found = None;
    for index in 0..names as usize {
        if image.string(read32(&image.bytes, strings + index * 4)?)? != name {
            continue;
        }
        let ordinal = u32::from(read16(&image.bytes, ordinals + index * 2)?);
        if ordinal >= count {
            return Err("An export ordinal exceeds its function table.".into());
        }
        let entry = read32(&image.bytes, functions + ordinal as usize * 4)?;
        if entry == 0
            || u64::from(entry) >= u64::from(rva)
                && u64::from(entry) < u64::from(rva) + u64::from(size)
            || !image.section(entry, 1).is_some_and(|section| {
                section.executable() && entry - section.rva < section.virtual_size
            })
        {
            return Err(format!(
                "The '{name}' export is forwarded or is not executable."
            ));
        }
        if found.replace(entry).is_some() {
            return Err("The runtime export name is ambiguous.".into());
        }
    }
    found.ok_or_else(|| {
        format!(
            "{} has no executable '{name}' export.",
            image.path.display()
        )
    })
}
#[cfg(all(test, windows))]
mod tests {
    use super::*;
    #[test]
    fn direct_system_export_matches_architecture_and_missing_exports_fail() {
        let root = std::env::var_os("SystemRoot").unwrap();
        let path = Path::new(&root).join("System32/KernelBase.dll");
        assert!(export_rva(&path, true, "LoadLibraryW").unwrap() > 0);
        assert!(export_rva(&path, false, "LoadLibraryW").is_err());
        assert!(export_rva(&path, true, "TrainerStudioMissingExport").is_err());
    }
}
