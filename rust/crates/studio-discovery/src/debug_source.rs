use crate::{
    Result,
    il2cpp_bindings::{ensure_directory, read_bounded, reject_link},
};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs,
    path::{Path, PathBuf},
};
use uuid::Uuid;
pub fn read_source(path: &Path, expected: Option<&str>) -> Result<Value> {
    let bytes = read_bounded(path, 4 * 1024 * 1024).map_err(|e| {
        if e.contains("bounded file size") {
            "The source file is larger than 4 MiB.".into()
        } else {
            e
        }
    })?;
    let verified = expected.is_some_and(|expected| checksum(&bytes, expected).is_some());
    let text = if bytes.starts_with(&[0xef, 0xbb, 0xbf]) {
        String::from_utf8_lossy(&bytes[3..]).into_owned()
    } else if bytes.starts_with(&[0xff, 0xfe, 0, 0]) {
        utf32(&bytes[4..], true)
    } else if bytes.starts_with(&[0, 0, 0xfe, 0xff]) {
        utf32(&bytes[4..], false)
    } else if bytes.starts_with(&[0xff, 0xfe]) {
        String::from_utf16_lossy(
            &bytes[2..]
                .chunks_exact(2)
                .map(|x| u16::from_le_bytes([x[0], x[1]]))
                .collect::<Vec<_>>(),
        )
    } else if bytes.starts_with(&[0xfe, 0xff]) {
        String::from_utf16_lossy(
            &bytes[2..]
                .chunks_exact(2)
                .map(|x| u16::from_be_bytes([x[0], x[1]]))
                .collect::<Vec<_>>(),
        )
    } else {
        String::from_utf8_lossy(&bytes).into_owned()
    };
    Ok(json!({"path":path,"text":text,"verified":verified}))
}
fn utf32(bytes: &[u8], little: bool) -> String {
    bytes
        .chunks_exact(4)
        .map(|b| {
            let a = [b[0], b[1], b[2], b[3]];
            char::from_u32(if little {
                u32::from_le_bytes(a)
            } else {
                u32::from_be_bytes(a)
            })
            .unwrap_or(char::REPLACEMENT_CHARACTER)
        })
        .collect()
}
pub fn checksum(bytes: &[u8], expected: &str) -> Option<String> {
    if !expected.bytes().all(|b| b.is_ascii_hexdigit()) || expected.bytes().all(|b| b == b'0') {
        return None;
    }
    let full = match expected.len() {
        32 => format!("{:X}", md5::Md5::digest(bytes)),
        40 => format!("{:X}", sha1::Sha1::digest(bytes)),
        64 => format!("{:X}", Sha256::digest(bytes)),
        _ => return None,
    };
    if full.eq_ignore_ascii_case(expected) {
        return Some(full);
    }
    // Older Mono transports a Roslyn digest in its 16-byte field as length plus fifteen digest bytes.
    if expected.len() == 32 && matches!(&expected[..2], "14" | "20") {
        let digest = if &expected[..2] == "14" {
            format!("{:X}", sha1::Sha1::digest(bytes))
        } else {
            format!("{:X}", Sha256::digest(bytes))
        };
        if digest[..30].eq_ignore_ascii_case(&expected[2..]) {
            return Some(digest);
        }
    }
    None
}
pub fn resolve_source(document: &str, root: &str, expected: &str) -> (String, Option<String>) {
    let mut candidates = vec![PathBuf::from(document)];
    let normalized = document.replace('\\', "/");
    let parts = normalized
        .split('/')
        .filter(|p| !p.is_empty() && *p != ".." && *p != ".")
        .collect::<Vec<_>>();
    if !root.is_empty() {
        for index in 0..parts.len() {
            let suffix = parts[index..]
                .iter()
                .fold(PathBuf::from(root), |path, part| path.join(part));
            candidates.push(suffix);
        }
    }
    let mut seen = HashSet::new();
    for path in candidates {
        if !seen.insert(path.to_string_lossy().to_lowercase()) {
            continue;
        }
        if let Ok(bytes) = read_bounded(&path, 4 * 1024 * 1024)
            && let Some(sum) = checksum(&bytes, expected)
        {
            return (path.to_string_lossy().into_owned(), Some(sum));
        }
    }
    (document.into(), None)
}
pub fn matches_document(requested: &str, document: &str, root: &str, expected: &str) -> bool {
    if !Path::new(requested).file_name().is_some_and(|name| {
        Path::new(document)
            .file_name()
            .is_some_and(|other| name.eq_ignore_ascii_case(other))
    }) {
        return false;
    }
    let normalized = document.replace('\\', "/");
    let parts = normalized
        .split('/')
        .filter(|part| !part.is_empty() && *part != "." && *part != "..")
        .collect::<Vec<_>>();
    let mapped = requested.eq_ignore_ascii_case(document)
        || (!root.is_empty()
            && (0..parts.len()).any(|index| {
                parts[index..]
                    .iter()
                    .fold(PathBuf::from(root), |path, part| path.join(part))
                    .to_string_lossy()
                    .eq_ignore_ascii_case(requested)
            }));
    mapped
        && read_bounded(Path::new(requested), 4 * 1024 * 1024)
            .is_ok_and(|bytes| checksum(&bytes, expected).is_some())
}
pub fn resolve_mono_source(document: &str, root: &str, expected: &str) -> (String, Option<String>) {
    let direct = resolve_source(document, root, expected);
    if direct.1.is_some() {
        return direct;
    }
    if Path::new(document).is_file() {
        return (document.into(), None);
    }
    if root.is_empty() || !Path::new(root).is_dir() {
        return direct;
    }
    let name = Path::new(document).file_name().unwrap_or_default();
    let mut pending = vec![(PathBuf::from(root), 0usize)];
    let mut candidates = Vec::new();
    let mut visited = 0;
    while let Some((directory, depth)) = pending.pop() {
        if depth > 24 || visited > 8192 {
            break;
        }
        visited += 1;
        if reject_link(&directory).is_err() {
            continue;
        }
        let Ok(entries) = fs::read_dir(directory) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if reject_link(&path).is_err() {
                continue;
            }
            if entry.file_type().is_ok_and(|t| t.is_dir()) {
                pending.push((path, depth + 1));
            } else if entry.file_name().eq_ignore_ascii_case(name) {
                candidates.push(path);
                if candidates.len() >= 5000 {
                    break;
                }
            }
        }
        if candidates.len() >= 5000 {
            break;
        }
    }
    let normalize = |s: &str| s.replace('\\', "/").to_lowercase();
    let requested = normalize(document);
    candidates.sort_by_key(|p| {
        let candidate = normalize(&p.to_string_lossy());
        std::cmp::Reverse(
            candidate
                .chars()
                .rev()
                .zip(requested.chars().rev())
                .take_while(|(a, b)| a == b)
                .count(),
        )
    });
    for path in &candidates {
        if let Ok(bytes) = read_bounded(path, 4 * 1024 * 1024)
            && let Some(sum) = checksum(&bytes, expected)
        {
            return (path.to_string_lossy().into_owned(), Some(sum));
        }
    }
    let score = |path: &Path| {
        normalize(&path.to_string_lossy())
            .chars()
            .rev()
            .zip(requested.chars().rev())
            .take_while(|(a, b)| a == b)
            .count()
    };
    if let Some(first) = candidates.first()
        && (candidates.len() == 1 || score(first) > score(&candidates[1]))
    {
        return (first.to_string_lossy().into_owned(), None);
    }
    direct
}
pub fn preference_path(root: &Path, project: &str) -> Result<PathBuf> {
    let id = Uuid::parse_str(project).map_err(|_| "A saved project is required.")?;
    if id.is_nil() {
        return Err("A saved project is required.".into());
    }
    Ok(root.join("debugger").join(format!("{id}.json")))
}
pub fn default_preferences() -> Value {
    json!({"schemaVersion":1,"breakOnThrown":false,"breakpoints":[],"watches":[]})
}
pub fn load_preferences(root: &Path, project: &str) -> Result<Value> {
    let path = preference_path(root, project)?;
    if !path.exists() {
        return Ok(default_preferences());
    }
    let bytes = read_bounded(&path, 4 * 1024 * 1024)?;
    let value = serde_json::from_slice(&bytes).map_err(
        |_| "Debugger preferences are empty or damaged; the original file was preserved.",
    )?;
    validate_preferences(&value)?;
    Ok(value)
}
pub fn validate_preferences(value: &Value) -> Result<()> {
    let breakpoints = value["breakpoints"]
        .as_array()
        .ok_or("Unsupported or damaged debugger preferences; the original file was preserved.")?;
    let watches = value["watches"]
        .as_array()
        .ok_or("Unsupported or damaged debugger preferences; the original file was preserved.")?;
    if value["schemaVersion"] != 1 || breakpoints.len() > 10000 || watches.len() > 10000 {
        return Err(
            "Unsupported or damaged debugger preferences; the original file was preserved.".into(),
        );
    }
    let mut ids = HashSet::new();
    for bp in breakpoints {
        let id = bp["id"].as_str().and_then(|s| Uuid::parse_str(s).ok());
        let token = bp["methodToken"].as_u64().unwrap_or(0);
        if id.is_none_or(|id| id.is_nil() || !ids.insert(id))
            || bp["path"]
                .as_str()
                .is_none_or(|s| !Path::new(s).is_absolute())
            || bp["ilOffset"].as_i64().unwrap_or(0) < 0
            || (if token != 0 {
                token & 0xff000000 != 0x06000000
            } else {
                bp["line"].as_i64().unwrap_or(0) < 1
            })
        {
            return Err(
                "A saved debugger breakpoint is malformed; the original file was preserved.".into(),
            );
        }
    }
    if watches
        .iter()
        .any(|v| v.as_str().is_none_or(|s| s.trim().is_empty()))
    {
        return Err("A saved watch expression is empty; the original file was preserved.".into());
    }
    Ok(())
}
pub fn save_preferences(root: &Path, project: &str, value: &Value) -> Result<()> {
    validate_preferences(value)?;
    let path = preference_path(root, project)?;
    ensure_directory(path.parent().ok_or("Invalid preference path")?)?;
    reject_link(&path)?;
    let temporary = path.with_extension(format!("{}.tmp", Uuid::new_v4().simple()));
    let result = (|| {
        fs::write(
            &temporary,
            serde_json::to_vec_pretty(value).map_err(|e| e.to_string())?,
        )
        .map_err(|e| e.to_string())?;
        if path.exists() {
            atomic_replace(&temporary, &path, &path.with_extension("json.bak"))
        } else {
            fs::rename(&temporary, &path).map_err(|e| e.to_string())
        }
    })();
    let _ = fs::remove_file(temporary);
    result
}
#[cfg(windows)]
fn atomic_replace(source: &Path, target: &Path, backup: &Path) -> Result<()> {
    use windows_sys::Win32::Storage::FileSystem::ReplaceFileW;
    reject_link(backup)?;
    let wide = |p: &Path| {
        p.as_os_str()
            .to_string_lossy()
            .encode_utf16()
            .chain(Some(0))
            .collect::<Vec<_>>()
    };
    let source = wide(source);
    let target = wide(target);
    let backup = wide(backup);
    if unsafe {
        ReplaceFileW(
            target.as_ptr(),
            source.as_ptr(),
            backup.as_ptr(),
            0,
            std::ptr::null(),
            std::ptr::null(),
        )
    } == 0
    {
        Err(std::io::Error::last_os_error().to_string())
    } else {
        Ok(())
    }
}
#[cfg(not(windows))]
fn atomic_replace(source: &Path, target: &Path, backup: &Path) -> Result<()> {
    reject_link(backup)?;
    fs::copy(target, backup).map_err(|e| e.to_string())?;
    fs::rename(source, target).map_err(|e| e.to_string())
}
