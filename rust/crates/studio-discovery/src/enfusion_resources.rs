use crate::{Result, operation::checkpoint};
use std::{
    fs::{self, File, Metadata},
    io::Read,
    path::{Path, PathBuf},
};

const MAX_DATABASE_BYTES: u64 = 64 * 1024 * 1024;
const MAX_INSTALL_BYTES: u64 = 128 * 1024 * 1024;
const MAX_RECORDS: usize = 250_000;
const MAX_INSTALL_RESOURCES: usize = 500_000;
const MAX_ADDONS: usize = 64;

#[derive(Debug)]
pub(super) struct Resource {
    pub path: String,
    pub guid: u64,
}

impl Resource {
    pub fn is_item(&self) -> bool {
        let path = self.path.to_ascii_lowercase();
        path.ends_with(".et")
            && [
                "prefabs/items/",
                "prefabs/weapons/",
                "prefabs/characters/headgear/",
                "prefabs/characters/uniforms/",
                "prefabs/characters/vests/",
                "prefabs/characters/handwear/",
                "prefabs/characters/footwear/",
                "prefabs/characters/eyewear/",
            ]
            .iter()
            .any(|prefix| path.starts_with(prefix))
    }
}

pub(super) struct Addon {
    pub name: String,
    pub resources: Vec<Resource>,
}

pub(super) fn read_install(executable: &Path, warnings: &mut Vec<String>) -> Result<Vec<Addon>> {
    let addons = executable
        .parent()
        .ok_or("Select the Arma Reforger executable.")?
        .join("addons");
    let folders = match addon_folders(&addons) {
        Ok(folders) => folders,
        Err(error) => {
            warnings.push(format!("Cannot read installed add-ons: {error}"));
            return Ok(Vec::new());
        }
    };
    if !folders.iter().any(|folder| {
        folder
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case("data"))
    }) {
        warnings.push("The main data add-on is missing.".into());
    }
    let mut total_bytes = 0;
    let mut total_resources = 0;
    let mut loaded = Vec::new();
    for folder in folders {
        checkpoint()?;
        let name = folder
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
        let file = folder.join("resourceDatabase.rdb");
        let result = read_database(&file, &mut total_bytes);
        checkpoint()?;
        match result {
            Ok(resources) if total_resources + resources.len() <= MAX_INSTALL_RESOURCES => {
                total_resources += resources.len();
                loaded.push(Addon { name, resources });
            }
            Ok(_) => warnings.push(format!("Skipped {name}: the resource catalog reached its {MAX_INSTALL_RESOURCES}-entry limit.")),
            Err(error) => warnings.push(format!("{name}/resourceDatabase.rdb: {error}")),
        }
    }
    Ok(loaded)
}

fn addon_folders(root: &Path) -> Result<Vec<PathBuf>> {
    if !real_metadata(root)?.is_dir() {
        return Err("The addons directory is missing.".into());
    }
    let mut folders = Vec::new();
    for entry in fs::read_dir(root).map_err(|error| error.to_string())? {
        let path = entry.map_err(|error| error.to_string())?.path();
        let meta = fs::symlink_metadata(&path).map_err(|error| error.to_string())?;
        if meta.is_dir() && !is_link(&meta) {
            folders.push(path);
            if folders.len() > MAX_ADDONS {
                return Err(format!(
                    "The installation exceeds {MAX_ADDONS} add-on directories."
                ));
            }
        }
    }
    folders.sort_by_cached_key(|p| p.as_os_str().to_string_lossy().to_lowercase());
    Ok(folders)
}

fn is_link(meta: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if meta.file_attributes() & 0x400 != 0 {
            return true;
        }
    }
    meta.file_type().is_symlink()
}

fn real_metadata(path: &Path) -> Result<Metadata> {
    let meta = fs::symlink_metadata(path).map_err(|error| error.to_string())?;
    if is_link(&meta) {
        return Err("Filesystem links are excluded from the resource scan.".into());
    }
    Ok(meta)
}

fn read_database(path: &Path, total_bytes: &mut u64) -> Result<Vec<Resource>> {
    let metadata = real_metadata(path)?;
    if !metadata.is_file() || metadata.len() > MAX_DATABASE_BYTES {
        return Err("Expected a regular resource database of at most 64 MiB.".into());
    }
    if *total_bytes + metadata.len() > MAX_INSTALL_BYTES {
        return Err("The resource scan reached its 128 MiB installation limit.".into());
    }
    *total_bytes += metadata.len();
    let file = File::open(path).map_err(|error| error.to_string())?;
    let mut bytes = Vec::with_capacity(metadata.len() as usize);
    file.take(metadata.len() + 1)
        .read_to_end(&mut bytes)
        .map_err(|error| error.to_string())?;
    if bytes.len() as u64 != metadata.len()
        || real_metadata(path)?.modified().ok() != metadata.modified().ok()
    {
        return Err("The resource database changed while it was being read. Refresh after the update finishes.".into());
    }
    parse(&bytes)
}

struct Reader<'a>(&'a [u8]);

impl<'a> Reader<'a> {
    fn take(&mut self, length: usize) -> Result<&'a [u8]> {
        let (head, tail) = self
            .0
            .split_at_checked(length)
            .ok_or("Truncated resource database.")?;
        self.0 = tail;
        Ok(head)
    }
    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }
    fn u64(&mut self) -> Result<u64> {
        Ok(u64::from_le_bytes(self.take(8)?.try_into().unwrap()))
    }
    fn string(&mut self) -> Result<&'a str> {
        let length = self.u32()? as usize;
        if !(1..=4096).contains(&length) {
            return Err("Invalid resource string length.".into());
        }
        let bytes = self
            .take(length)?
            .strip_suffix(&[0])
            .ok_or("Unterminated resource string.")?;
        let text = std::str::from_utf8(bytes).map_err(|_| "Invalid UTF-8 in resource string.")?;
        if text.chars().any(char::is_control) {
            return Err("Control character in resource string.".into());
        }
        Ok(text)
    }
}

fn parse(bytes: &[u8]) -> Result<Vec<Resource>> {
    let mut read = Reader(bytes);
    if read.take(4)? != b"FORM"
        || u64::from(u32::from_be_bytes(read.take(4)?.try_into().unwrap())) + 8
            != bytes.len() as u64
        || read.take(4)? != b"RDBC"
        || read.u32()? != 7
        || read.u64()? != bytes.len() as u64
    {
        return Err("Unsupported resource database header, version or size.".into());
    }
    let tags = read.u32()?;
    if tags > 256 {
        return Err("Too many resource database tags.".into());
    }
    for _ in 0..tags {
        read.string()?;
    }
    let rows = read.u32()? as usize;
    if rows > MAX_RECORDS {
        return Err("Too many resource database records.".into());
    }
    let mut resources = Vec::new();
    for index in 0..rows {
        if index.is_multiple_of(1024) {
            checkpoint()?;
        }
        let path = read.string()?;
        let flags = u16::from_le_bytes(read.take(2)?.try_into().unwrap());
        if !matches!(flags, 4 | 5 | 6 | 7 | 22) {
            return Err(format!("Unknown resource record flags 0x{flags:X}."));
        }
        read.take(4)?; // Tag/metadata bits.
        let guid = read.u64()?;
        if flags & 2 != 0 {
            read.take(8)?;
        }
        if !(path.is_empty() && flags & 1 != 0)
            && (path.contains(['\\', ':'])
                || path.split('/').any(|part| matches!(part, "" | "." | "..")))
        {
            return Err("Invalid virtual resource path.".into());
        }
        if matches!(flags, 6 | 22) && guid != 0 {
            resources.push(Resource {
                path: path.to_owned(),
                guid,
            });
        }
    }
    if !read.0.is_empty() {
        return Err("Unexpected bytes after the final resource record.".into());
    }
    Ok(resources)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn database(records: &[(&str, u16, u64)]) -> Vec<u8> {
        let mut bytes = b"FORM\0\0\0\0RDBC".to_vec();
        bytes.extend(7_u32.to_le_bytes());
        bytes.extend([0; 8]);
        bytes.extend(1_u32.to_le_bytes());
        bytes.extend(5_u32.to_le_bytes());
        bytes.extend(b"test\0");
        bytes.extend((records.len() as u32).to_le_bytes());
        for &(path, flags, guid) in records {
            bytes.extend((path.len() as u32 + 1).to_le_bytes());
            bytes.extend(path.as_bytes());
            bytes.push(0);
            bytes.extend(flags.to_le_bytes());
            bytes.extend(0_u32.to_le_bytes());
            bytes.extend(guid.to_le_bytes());
            if flags & 2 != 0 {
                bytes.extend(0_u64.to_le_bytes());
            }
        }
        let len = bytes.len();
        bytes[4..8].copy_from_slice(&((len - 8) as u32).to_be_bytes());
        bytes[16..24].copy_from_slice(&(len as u64).to_le_bytes());
        bytes
    }

    #[test]
    fn extracts_only_direct_nonzero_files_and_classifies_item_prefabs() {
        let input = database(&[
            ("", 5, 0),
            ("Prefabs", 7, 42),
            ("Scripts/Game.c", 4, 32),
            ("Scripts/Empty.c", 6, 0),
            (
                "Prefabs/Weapons/Rifles/M16/Rifle_M16A2.et",
                6,
                0x3E413771E1834D2F,
            ),
            ("Prefabs/Characters/Uniforms/Test.et", 22, 0x1234),
            ("Prefabs/Structures/Target.et", 6, 0x4567),
        ]);
        let records = parse(&input).unwrap();
        assert_eq!(records.len(), 3);
        assert_eq!(records[0].guid, 0x3E413771E1834D2F);
        assert!(records[0].is_item() && records[1].is_item() && !records[2].is_item());
    }

    #[test]
    fn rejects_truncation_unknown_versions_flags_and_unsafe_paths_as_a_whole() {
        let cases = [
            ("../external.et", 6),
            ("Prefabs//bad.et", 6),
            ("A\\B.et", 6),
            ("valid.et", 10),
        ];
        for (path, flags) in cases {
            assert!(parse(&database(&[("safe.et", 6, 1), (path, flags, 2)])).is_err());
        }
        let input = database(&[("safe.et", 6, 1)]);
        for length in [1, 25, input.len() - 1] {
            assert!(parse(&input[..length]).is_err());
        }
        let mut variant = input.clone();
        variant[12] = 8;
        assert!(parse(&variant).is_err());
        let mut trailing = input;
        trailing[37..41].fill(0);
        assert!(parse(&trailing).is_err());
    }

    #[test]
    fn one_broken_addon_does_not_discard_valid_peers() {
        let root = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let addons = root.join("addons");
        fs::create_dir_all(addons.join("data")).unwrap();
        fs::create_dir_all(addons.join("broken")).unwrap();
        fs::write(
            addons.join("data/resourceDatabase.rdb"),
            database(&[("Prefabs/Items/Kit.et", 6, 1)]),
        )
        .unwrap();
        fs::write(addons.join("broken/resourceDatabase.rdb"), b"broken").unwrap();
        let mut warnings = Vec::new();
        let result = read_install(&root.join("ArmaReforgerSteam.exe"), &mut warnings).unwrap();
        assert_eq!(result.len(), 1);
        assert_eq!(result[0].resources[0].guid, 1);
        assert_eq!(warnings.len(), 1);
        assert!(warnings[0].contains("broken"));
        fs::remove_dir_all(root).unwrap();
    }
}
