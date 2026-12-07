//! Bounded, identity-checked runtime assets. Immutable snapshots never heal or
//! overwrite changed files, and setup writes are committed with an atomic rename.
use crate::{Result, RuntimeError};
use serde_json::Value;
use sha2::{Digest, Sha256};
#[cfg(windows)]
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::{
    fs::{self, File, OpenOptions},
    io::{Read, Write},
    path::{Path, PathBuf},
};
pub const MAX_FILE: u64 = 128 * 1024 * 1024;
pub fn error(error: impl std::fmt::Display) -> RuntimeError {
    RuntimeError::new("io", error.to_string())
}
pub fn hash(bytes: &[u8]) -> String {
    format!("{:X}", Sha256::digest(bytes))
}
pub fn valid_hash(hash: &str) -> bool {
    hash.len() == 64 && hash.bytes().all(|byte| byte.is_ascii_hexdigit())
}
pub fn text<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or("")
}
pub fn absolute(path: &Path) -> Result<PathBuf> {
    std::path::absolute(path).map_err(error)
}
fn normalized_path(path: &Path) -> Result<String> {
    let value = absolute(path)?.to_string_lossy().replace('/', "\\");
    if value
        .get(..8)
        .is_some_and(|prefix| prefix.eq_ignore_ascii_case("\\\\?\\UNC\\"))
    {
        Ok(format!("\\\\{}", &value[8..]))
    } else {
        Ok(value.strip_prefix("\\\\?\\").unwrap_or(&value).to_owned())
    }
}
pub fn same_path(left: &Path, right: &Path) -> bool {
    normalized_path(left)
        .ok()
        .zip(normalized_path(right).ok())
        .is_some_and(|(left, right)| left.eq_ignore_ascii_case(&right))
}
pub fn relative(path: &str) -> bool {
    !path.trim().is_empty()
        && path.encode_utf16().count() <= 240
        && !path
            .chars()
            .any(|c| c.is_control() || matches!(c, ':' | '\\' | '*' | '?' | '"' | '<' | '>' | '|'))
        && path.split('/').all(|part| {
            !part.is_empty()
                && part != "."
                && part != ".."
                && !part.ends_with(['.', ' '])
                && !matches!(
                    part.split('.')
                        .next()
                        .unwrap_or("")
                        .to_ascii_uppercase()
                        .as_str(),
                    "CON"
                        | "PRN"
                        | "AUX"
                        | "NUL"
                        | "COM1"
                        | "COM2"
                        | "COM3"
                        | "COM4"
                        | "COM5"
                        | "COM6"
                        | "COM7"
                        | "COM8"
                        | "COM9"
                        | "LPT1"
                        | "LPT2"
                        | "LPT3"
                        | "LPT4"
                        | "LPT5"
                        | "LPT6"
                        | "LPT7"
                        | "LPT8"
                        | "LPT9"
                )
        })
}
pub fn refuse_links(path: &Path) -> Result<()> {
    for ancestor in absolute(path)?.ancestors() {
        match fs::symlink_metadata(ancestor) {
            Ok(metadata) => {
                #[cfg(windows)]
                let link = metadata.file_attributes() & 0x400 != 0;
                #[cfg(not(windows))]
                let link = metadata.file_type().is_symlink();
                if link {
                    return Err(RuntimeError::invalid(
                        "Runtime files cannot traverse filesystem links.",
                    ));
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(cause) => return Err(error(cause)),
        }
    }
    Ok(())
}
pub fn asset(root: &Path, name: &str) -> Result<PathBuf> {
    if !relative(name) {
        return Err(RuntimeError::argument(
            "A runtime asset must use a safe relative path.",
        ));
    }
    let path = absolute(root)?.join(name);
    refuse_links(&path)?;
    Ok(path)
}
pub fn open(path: &Path) -> Result<File> {
    refuse_links(path)?;
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    options.share_mode(1);
    options
        .open(path)
        .map_err(|cause| RuntimeError::new("io", format!("{}: {cause}", path.display())))
}
pub fn read(path: &Path, limit: u64) -> Result<Vec<u8>> {
    let mut file = open(path)?;
    let size = file.metadata().map_err(error)?.len();
    if size > limit {
        return Err(RuntimeError::argument(format!(
            "Runtime asset exceeds its {}-byte limit: {}",
            limit,
            path.display()
        )));
    }
    let mut bytes = Vec::with_capacity(size as usize);
    Read::by_ref(&mut file)
        .take(limit + 1)
        .read_to_end(&mut bytes)
        .map_err(error)?;
    if bytes.len() as u64 != size {
        return Err(RuntimeError::invalid(
            "A runtime asset changed while it was read.",
        ));
    }
    Ok(bytes)
}
pub fn file_hash(path: &Path, limit: u64) -> Result<String> {
    let mut file = open(path)?;
    if file.metadata().map_err(error)?.len() > limit {
        return Err(RuntimeError::argument(
            "Runtime asset exceeds its size limit.",
        ));
    }
    let mut digest = Sha256::new();
    let mut buffer = [0u8; 65536];
    loop {
        let count = file.read(&mut buffer).map_err(error)?;
        if count == 0 {
            break;
        }
        digest.update(&buffer[..count]);
    }
    Ok(format!("{:X}", digest.finalize()))
}
pub fn verify(path: &Path, expected: &Value) -> Result<()> {
    let size = expected["size"]
        .as_u64()
        .filter(|size| (1..=MAX_FILE).contains(size))
        .ok_or_else(|| RuntimeError::argument("A runtime asset has an invalid size."))?;
    let digest = text(expected, "sha256");
    if !valid_hash(digest) {
        return Err(RuntimeError::argument(
            "A runtime asset has an invalid SHA-256 identity.",
        ));
    }
    let bytes = read(path, MAX_FILE)?;
    if bytes.len() as u64 != size || !hash(&bytes).eq_ignore_ascii_case(digest) {
        return Err(RuntimeError::invalid(format!(
            "A runtime component changed: {}",
            path.display()
        )));
    }
    Ok(())
}
pub fn project_file(file: &Value) -> Result<PathBuf> {
    let path = PathBuf::from(text(file, "storedPath"));
    if !path.is_absolute() {
        return Err(RuntimeError::argument(
            "A registered runtime asset needs an absolute stored path.",
        ));
    }
    verify(&path, file)?;
    Ok(path)
}
pub fn json(path: &Path, limit: u64) -> Result<Value> {
    serde_json::from_slice(&read(path, limit)?).map_err(error)
}
pub fn atomic(path: &Path, bytes: &[u8], replace: bool) -> Result<()> {
    refuse_links(path)?;
    let parent = path
        .parent()
        .ok_or_else(|| RuntimeError::argument("Runtime file has no directory."))?;
    fs::create_dir_all(parent).map_err(error)?;
    refuse_links(parent)?;
    let temporary = path.with_file_name(format!(
        "{}.{}.tmp",
        path.file_name().unwrap_or_default().to_string_lossy(),
        uuid::Uuid::new_v4()
    ));
    let result = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)
            .map_err(error)?;
        file.write_all(bytes)
            .and_then(|()| file.sync_all())
            .map_err(error)?;
        drop(file);
        refuse_links(path)?;
        #[cfg(windows)]
        {
            use windows_sys::Win32::Storage::FileSystem::{
                MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH, MoveFileExW,
            };
            let from = extended_path(&temporary)?;
            let to = extended_path(path)?;
            let flags = MOVEFILE_WRITE_THROUGH
                | if replace {
                    MOVEFILE_REPLACE_EXISTING
                } else {
                    0
                };
            if unsafe { MoveFileExW(from.as_ptr(), to.as_ptr(), flags) } == 0 {
                return Err(error(std::io::Error::last_os_error()));
            }
        }
        #[cfg(not(windows))]
        {
            if !replace && path.exists() {
                return Err(RuntimeError::invalid(
                    "An immutable runtime asset already exists.",
                ));
            }
            fs::rename(&temporary, path).map_err(error)?;
        }
        Ok(())
    })();
    let _ = fs::remove_file(temporary);
    result
}
pub fn immutable(path: &Path, bytes: &[u8]) -> Result<()> {
    if path.exists() {
        if read(path, MAX_FILE)? != bytes {
            return Err(RuntimeError::invalid(
                "An immutable helper runtime artifact changed. Generate into a fresh helper cache.",
            ));
        }
        return Ok(());
    }
    atomic(path, bytes, false)
}
pub fn fingerprint(executable: &Path) -> Result<String> {
    let executable = absolute(executable)?;
    let parent = executable
        .parent()
        .ok_or_else(|| RuntimeError::argument("The game executable has no directory."))?;
    let mut paths = vec![executable.clone()];
    let companion = executable.with_extension("dll");
    if companion.is_file() && !same_path(&companion, &executable) {
        paths.push(companion);
    }
    if parent.join("UnityPlayer.dll").is_file() && parent.join("GameAssembly.dll").is_file() {
        assert!(same_path(
            Path::new(r"\\server\share\file"),
            Path::new(r"\\?\UNC\server\share\file")
        ));
        for path in [
            parent.join("UnityPlayer.dll"),
            parent.join("GameAssembly.dll"),
        ] {
            if !paths.iter().any(|known| same_path(known, &path)) {
                paths.push(path);
            }
        }
    }
    let mut digest = Sha256::new();
    let mut buffer = [0u8; 65536];
    for path in paths {
        let mut file = open(&path)?;
        loop {
            let count = file.read(&mut buffer).map_err(error)?;
            if count == 0 {
                break;
            }
            digest.update(&buffer[..count]);
        }
    }
    Ok(format!("{:X}", digest.finalize()))
}
#[cfg(windows)]
fn extended_path(path: &Path) -> Result<Vec<u16>> {
    use std::os::windows::ffi::OsStrExt;
    let absolute = absolute(path)?;
    let text = absolute
        .as_os_str()
        .encode_wide()
        .map(|unit| if unit == 47 { 92 } else { unit })
        .collect::<Vec<_>>();
    let prefix = "\\\\?\\".encode_utf16().collect::<Vec<_>>();
    let mut result = if text.starts_with(&prefix) {
        text
    } else if text.starts_with(&[92, 92]) {
        "\\\\?\\UNC\\"
            .encode_utf16()
            .chain(text.into_iter().skip(2))
            .collect()
    } else {
        prefix.into_iter().chain(text).collect()
    };
    result.push(0);
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_aliases_and_preserves_immutable_assets() {
        for path in [
            "../game.dll",
            "a/../game.dll",
            "C:/game.dll",
            "a\\game.dll",
            "CON.txt",
            "a./b",
        ] {
            assert!(!relative(path));
        }
        let root = std::env::temp_dir().join(format!("studio-assets-{}", uuid::Uuid::new_v4()));
        let file = root.join("owned");
        immutable(&file, b"first").unwrap();
        assert!(immutable(&file, b"changed").is_err());
        assert_eq!(read(&file, 1024).unwrap(), b"first");
        atomic(&file, b"second", true).unwrap();
        assert_eq!(read(&file, 1024).unwrap(), b"second");
        let long = root
            .join("a".repeat(120))
            .join("b".repeat(120))
            .join("snapshot-".to_owned() + &"c".repeat(100));
        immutable(&long, b"long path").unwrap();
        assert_eq!(read(&long, 1024).unwrap(), b"long path");
        fs::remove_dir_all(root).unwrap();
    }
}
