use crate::{Result, io};
use std::{
    collections::{HashMap, HashSet},
    fs,
    io::{Read, Seek, Write},
    path::Path,
};
use zip::{ZipArchive, ZipWriter, write::SimpleFileOptions};
pub fn read(
    path: &Path,
    maximum: u64,
    max_entries: usize,
    max_entry: u64,
) -> Result<HashMap<String, Vec<u8>>> {
    io::no_links(path)?;
    let input = fs::File::open(path).map_err(|e| e.to_string())?;
    if input.metadata().map_err(|e| e.to_string())?.len() > maximum {
        return Err("Archive exceeds its size limit.".into());
    }
    read_stream(input, maximum, max_entries, max_entry)
}
pub fn read_stream<R: Read + Seek>(
    input: R,
    maximum: u64,
    max_entries: usize,
    max_entry: u64,
) -> Result<HashMap<String, Vec<u8>>> {
    let mut zip = ZipArchive::new(input).map_err(|e| e.to_string())?;
    if zip.len() > max_entries {
        return Err("Archive contains too many entries.".into());
    }
    let mut names = HashSet::new();
    let mut files = HashMap::new();
    let mut total = 0u64;
    for index in 0..zip.len() {
        let mut item = zip.by_index(index).map_err(|e| e.to_string())?;
        let name = item.name().to_string();
        if !io::safe_relative(name.trim_end_matches('/'))
            || !names.insert(name.to_lowercase())
            || item.unix_mode().is_some_and(|mode| mode & 0xf000 == 0xa000)
        {
            return Err("Archive contains unsafe, duplicate, or linked entries.".into());
        }
        if item.is_dir() {
            continue;
        }
        let size = item.size();
        total = total.checked_add(size).ok_or("Archive size overflow")?;
        if size > max_entry || total > maximum {
            return Err("Archive exceeds its expanded size limit.".into());
        }
        let mut data = Vec::new();
        (&mut item)
            .take(size + 1)
            .read_to_end(&mut data)
            .map_err(|e| e.to_string())?;
        if data.len() as u64 != size {
            return Err("Archive entry differs from its declared length.".into());
        }
        files.insert(name, data);
    }
    Ok(files)
}
pub fn write(path: &Path, files: &HashMap<String, Vec<u8>>) -> Result<()> {
    io::no_links(path)?;
    let output = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(path)
        .map_err(|e| e.to_string())?;
    let mut zip = ZipWriter::new(output);
    let options = SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
    let mut entries = files.iter().collect::<Vec<_>>();
    entries.sort_by_key(|(name, _)| *name);
    for (name, data) in entries {
        if !io::safe_relative(name) {
            return Err("Archive path is not safe.".into());
        }
        zip.start_file(name, options).map_err(|e| e.to_string())?;
        zip.write_all(data).map_err(|e| e.to_string())?;
    }
    zip.finish()
        .and_then(|f| f.sync_all().map_err(zip::result::ZipError::Io))
        .map_err(|e| e.to_string())?;
    Ok(())
}
pub fn tree(
    path: &Path,
    root: &Path,
    files: &mut HashMap<String, Vec<u8>>,
    total: &mut u64,
) -> Result<()> {
    io::no_links(path)?;
    for item in fs::read_dir(path).map_err(|e| e.to_string())? {
        let item = item.map_err(|e| e.to_string())?;
        io::no_links(&item.path())?;
        if item.file_type().map_err(|e| e.to_string())?.is_dir() {
            tree(&item.path(), root, files, total)?;
        } else {
            let name = item
                .path()
                .strip_prefix(root)
                .map_err(|e| e.to_string())?
                .to_string_lossy()
                .replace('\\', "/");
            let data = io::read_bounded(&item.path(), 1024 * 1024 * 1024)?;
            *total += data.len() as u64;
            if *total > 8 * 1024 * 1024 * 1024 {
                return Err("Archive exceeds its total size limit.".into());
            }
            if files.insert(name, data).is_some() {
                return Err("Duplicate archive entry.".into());
            }
        }
    }
    Ok(())
}
/// Streams a bounded directory into ZIP without retaining whole archives in memory.
pub fn write_tree(root: &Path, output: &Path) -> Result<()> {
    let mut pending = vec![root.to_path_buf()];
    let mut paths = Vec::new();
    let mut total = 0u64;
    while let Some(directory) = pending.pop() {
        io::no_links(&directory)?;
        for entry in fs::read_dir(&directory).map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            io::no_links(&entry.path())?;
            if entry.file_type().map_err(|e| e.to_string())?.is_dir() {
                pending.push(entry.path());
            } else {
                let size = entry.metadata().map_err(|e| e.to_string())?.len();
                total = total.checked_add(size).ok_or("Archive size overflow")?;
                if paths.len() >= 20000
                    || size > 1024 * 1024 * 1024
                    || total > 8 * 1024 * 1024 * 1024
                {
                    return Err("Archive exceeds its entry or size limit.".into());
                }
                paths.push((entry.path(), size));
            }
        }
    }
    paths.sort_by(|a, b| a.0.cmp(&b.0));
    io::no_links(output)?;
    let target = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(output)
        .map_err(|e| e.to_string())?;
    let mut zip = ZipWriter::new(target);
    let options = SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
    for (path, size) in paths {
        let name = path
            .strip_prefix(root)
            .map_err(|e| e.to_string())?
            .to_string_lossy()
            .replace('\\', "/");
        if !io::safe_relative(&name) {
            return Err("Archive path is unsafe".into());
        }
        zip.start_file(name, options).map_err(|e| e.to_string())?;
        let mut source = fs::File::open(&path)
            .map_err(|e| e.to_string())?
            .take(size + 1);
        let copied = std::io::copy(&mut source, &mut zip).map_err(|e| e.to_string())?;
        if copied != size {
            return Err("An input file changed during archive creation.".into());
        }
    }
    zip.finish()
        .and_then(|file| file.sync_all().map_err(zip::result::ZipError::Io))
        .map_err(|e| e.to_string())?;
    Ok(())
}
pub fn extract<R: Read + Seek>(
    input: R,
    destination: &Path,
    maximum: u64,
    max_entries: usize,
    max_entry: u64,
) -> Result<()> {
    io::no_links(destination)?;
    let mut zip = ZipArchive::new(input).map_err(|e| e.to_string())?;
    if zip.len() > max_entries {
        return Err("Archive contains too many entries.".into());
    }
    let mut names = HashSet::new();
    let mut total = 0u64;
    for index in 0..zip.len() {
        let mut entry = zip.by_index(index).map_err(|e| e.to_string())?;
        let name = entry.name().trim_end_matches('/');
        if !io::safe_relative(name)
            || !names.insert(name.to_lowercase())
            || entry.unix_mode().is_some_and(|m| m & 0xf000 == 0xa000)
        {
            return Err("Archive contains duplicate, unsafe, or linked entries.".into());
        }
        let output = io::asset_path(destination, name)?;
        if entry.is_dir() {
            fs::create_dir_all(output).map_err(|e| e.to_string())?;
            continue;
        }
        let size = entry.size();
        total = total.checked_add(size).ok_or("Archive size overflow")?;
        if size > max_entry || total > maximum {
            return Err("Archive exceeds its expanded size limit.".into());
        }
        fs::create_dir_all(output.parent().unwrap()).map_err(|e| e.to_string())?;
        let mut target = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(output)
            .map_err(|e| e.to_string())?;
        let copied = std::io::copy(&mut (&mut entry).take(size + 1), &mut target)
            .map_err(|e| e.to_string())?;
        if copied != size {
            return Err("Archive entry differs from its declared length.".into());
        }
        target.sync_all().map_err(|e| e.to_string())?;
    }
    Ok(())
}
