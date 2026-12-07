use crate::Result;
use sha2::{Digest, Sha256};
use std::{
    fs::{self, File, OpenOptions},
    io::{Read, Write},
    path::{Component, Path, PathBuf},
    time::{Duration, Instant},
};

pub fn hash(bytes: &[u8]) -> String {
    format!("{:X}", Sha256::digest(bytes))
}
pub fn absolute(path: &Path) -> Result<PathBuf> {
    let full = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .map_err(|e| e.to_string())?
            .join(path)
    };
    let mut result = PathBuf::new();
    for component in full.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                if !result.pop() {
                    return Err("Path escapes its filesystem root.".into());
                }
            }
            _ => result.push(component.as_os_str()),
        }
    }
    Ok(result)
}
pub fn no_links(path: &Path) -> Result<()> {
    let path = absolute(path)?;
    for part in path.ancestors() {
        match fs::symlink_metadata(part) {
            Ok(metadata) => {
                #[cfg(windows)]
                {
                    use std::os::windows::fs::MetadataExt;
                    if metadata.file_attributes() & 0x400 != 0 {
                        return Err(format!(
                            "Filesystem links are not allowed: {}",
                            part.display()
                        ));
                    }
                }
                if metadata.file_type().is_symlink() {
                    return Err(format!(
                        "Filesystem links are not allowed: {}",
                        part.display()
                    ));
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.to_string()),
        }
    }
    Ok(())
}
pub fn safe_relative(value: &str) -> bool {
    if value.trim().is_empty()
        || value.len() > 512
        || value.chars().any(char::is_control)
        || value.contains(':')
    {
        return false;
    }
    value.replace('\\', "/").split('/').all(|part| {
        if part.is_empty()
            || matches!(part, "." | "..")
            || part.ends_with(['.', ' '])
            || part.contains(['<', '>', '"', '|', '?', '*'])
        {
            return false;
        }
        let stem = part.split('.').next().unwrap_or("").to_uppercase();
        !matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL")
            && !(stem.len() == 4
                && (stem.starts_with("COM") || stem.starts_with("LPT"))
                && matches!(stem.as_bytes()[3], b'1'..=b'9'))
    })
}
pub fn asset_path(root: &Path, relative: &str) -> Result<PathBuf> {
    if !safe_relative(relative) {
        return Err("Project file paths must stay inside their folder.".into());
    }
    let root = absolute(root)?;
    let path = root.join(relative.replace('\\', "/"));
    no_links(&path)?;
    Ok(path)
}
pub fn read_bounded(path: &Path, maximum: u64) -> Result<Vec<u8>> {
    no_links(path)?;
    let file = File::open(path).map_err(|e| format!("{}: {e}", path.display()))?;
    if !file.metadata().map_err(|e| e.to_string())?.is_file()
        || file.metadata().map_err(|e| e.to_string())?.len() > maximum
    {
        return Err("File exceeds its size limit.".into());
    }
    let mut bytes = Vec::new();
    file.take(maximum.saturating_add(1))
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    if bytes.len() as u64 > maximum {
        return Err("File exceeds its size limit.".into());
    }
    Ok(bytes)
}
pub fn file_hash(path: &Path, maximum: u64) -> Result<String> {
    no_links(path)?;
    let mut input = File::open(path).map_err(|e| e.to_string())?;
    if input.metadata().map_err(|e| e.to_string())?.len() > maximum {
        return Err("File exceeds its size limit.".into());
    }
    let mut digest = Sha256::new();
    let mut buffer = [0u8; 131072];
    let mut total = 0u64;
    loop {
        let count = input.read(&mut buffer).map_err(|e| e.to_string())?;
        if count == 0 {
            break;
        }
        total = total
            .checked_add(count as u64)
            .ok_or("File size overflow")?;
        if total > maximum {
            return Err("File exceeds its size limit.".into());
        }
        digest.update(&buffer[..count]);
    }
    Ok(format!("{:X}", digest.finalize()))
}
pub fn lock(path: &Path) -> Result<File> {
    no_links(path)?;
    let started = Instant::now();
    loop {
        let mut options = OpenOptions::new();
        options.read(true).write(true).create(true).truncate(false);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            options.share_mode(0);
        }
        match options.open(path) {
            Ok(file) => return Ok(file),
            Err(e)
                if matches!(e.raw_os_error(), Some(32 | 33))
                    && started.elapsed() < Duration::from_secs(5) =>
            {
                std::thread::sleep(Duration::from_millis(40))
            }
            Err(e) => return Err(e.to_string()),
        }
    }
}
pub fn atomic_write(path: &Path, bytes: &[u8], backup: Option<&Path>) -> Result<()> {
    no_links(path)?;
    if let Some(backup) = backup {
        no_links(backup)?;
    }
    let parent = path.parent().ok_or("File has no parent directory")?;
    fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    let temporary = parent.join(format!(".studio-{}.tmp", uuid::Uuid::new_v4().simple()));
    let result = (|| {
        let mut output = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)
            .map_err(|e| e.to_string())?;
        output
            .write_all(bytes)
            .and_then(|_| output.sync_all())
            .map_err(|e| e.to_string())?;
        drop(output);
        replace(&temporary, path, backup)
    })();
    if temporary.exists() {
        let _ = fs::remove_file(&temporary);
    }
    result
}
pub fn replace(source: &Path, target: &Path, backup: Option<&Path>) -> Result<()> {
    no_links(source)?;
    no_links(target)?;
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{
            MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH, MoveFileExW, ReplaceFileW,
        };
        let wide = |p: &Path| {
            let text = p.to_string_lossy().replace('/', "\\");
            let extended = if text.starts_with("\\\\?\\") {
                text
            } else if let Some(unc) = text.strip_prefix("\\\\") {
                format!("\\\\?\\UNC\\{unc}")
            } else {
                format!("\\\\?\\{text}")
            };
            std::ffi::OsStr::new(&extended)
                .encode_wide()
                .chain(Some(0))
                .collect::<Vec<_>>()
        };
        let src = wide(source);
        let dst = wide(target);
        let bak = backup.map(wide);
        let ok = unsafe {
            if target.exists() {
                ReplaceFileW(
                    dst.as_ptr(),
                    src.as_ptr(),
                    bak.as_ref().map_or(std::ptr::null(), |b| b.as_ptr()),
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                )
            } else {
                MoveFileExW(
                    src.as_ptr(),
                    dst.as_ptr(),
                    MOVEFILE_WRITE_THROUGH | MOVEFILE_REPLACE_EXISTING,
                )
            }
        };
        if ok == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        if target.exists() {
            if let Some(backup) = backup {
                fs::copy(target, backup).map_err(|e| e.to_string())?;
            }
        }
        fs::rename(source, target).map_err(|e| e.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn atomic_replacement_handles_deep_paths_and_preserves_backup() {
        let root = std::env::temp_dir().join(format!("rust-atomic-{}", uuid::Uuid::new_v4()));
        let path = root
            .join("nested-assets".repeat(8))
            .join("generated-helper".repeat(7))
            .join("library.json");
        assert!(path.as_os_str().len() > 260);
        atomic_write(&path, b"first", None).unwrap();
        let backup = path.with_extension("bak");
        atomic_write(&path, b"second", Some(&backup)).unwrap();
        assert_eq!(fs::read(path).unwrap(), b"second");
        assert_eq!(fs::read(backup).unwrap(), b"first");
        fs::remove_dir_all(root).unwrap();
    }
}
