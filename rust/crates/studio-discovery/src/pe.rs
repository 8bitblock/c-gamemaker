use crate::Result;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};
#[derive(Clone, Debug)]
pub struct Section {
    pub name: String,
    pub rva: u32,
    pub virtual_size: u32,
    pub raw_offset: u32,
    pub raw_size: u32,
    pub flags: u32,
}
impl Section {
    pub fn span(&self) -> u32 {
        if self.virtual_size == 0 {
            self.raw_size
        } else {
            self.virtual_size
        }
    }
    pub fn readable(&self) -> bool {
        self.flags & 0x40000000 != 0
    }
    pub fn writable(&self) -> bool {
        self.flags & 0x80000000 != 0
    }
    pub fn executable(&self) -> bool {
        self.flags & 0x20000000 != 0
    }
    pub fn json(&self) -> Value {
        json!({"name":self.name,"rva":self.rva,"virtualSize":self.virtual_size,"rawOffset":self.raw_offset,"rawSize":self.raw_size,"readable":self.readable(),"writable":self.writable(),"executable":self.executable()})
    }
}
pub struct Image {
    pub path: PathBuf,
    pub bytes: Vec<u8>,
    pub x64: bool,
    pub image_base: u64,
    pub image_size: u32,
    pub headers: u32,
    pub entry: u32,
    pub sections: Vec<Section>,
    pub directories: Vec<(u32, u32)>,
}
impl Image {
    pub fn read(path: &Path, limit: u64) -> Result<Self> {
        crate::operation::checkpoint()?;
        let meta = std::fs::metadata(path).map_err(|e| format!("{}: {e}", path.display()))?;
        if meta.len() == 0 || meta.len() > limit {
            return Err("PE file is empty or exceeds its bounded size limit".into());
        }
        let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
        crate::operation::checkpoint()?;
        if bytes.len() as u64 != meta.len() {
            return Err("The binary changed while it was read".into());
        }
        Self::parse(path, bytes)
    }
    pub fn parse(path: &Path, bytes: Vec<u8>) -> Result<Self> {
        if bytes.get(..2) != Some(b"MZ") {
            return Err("The selected file is not a Windows PE image".into());
        }
        let pe = read32(&bytes, 0x3c)? as usize;
        if bytes.get(pe..pe + 4) != Some(b"PE\0\0") {
            return Err("Invalid PE signature".into());
        }
        let machine = read16(&bytes, pe + 4)?;
        let count = read16(&bytes, pe + 6)? as usize;
        let optional = pe + 24;
        let optional_size = read16(&bytes, pe + 20)? as usize;
        let magic = read16(&bytes, optional)?;
        let x64 = match (machine, magic) {
            (0x8664, 0x20b) => true,
            (0x14c, 0x10b) => false,
            _ => return Err("PE discovery supports Windows x86 and x64 images".into()),
        };
        let image_base = if x64 {
            read64(&bytes, optional + 24)?
        } else {
            u64::from(read32(&bytes, optional + 28)?)
        };
        let image_size = read32(&bytes, optional + 56)?;
        let headers = read32(&bytes, optional + 60)?;
        let entry = read32(&bytes, optional + 16)?;
        if !(1..=96).contains(&count)
            || image_size == 0
            || headers == 0
            || headers as usize > bytes.len()
            || image_base.checked_add(u64::from(image_size)).is_none()
        {
            return Err("Invalid PE image bounds".into());
        }
        let mut sections = Vec::new();
        for n in 0..count {
            let p = optional + optional_size + n * 40;
            let name = bytes.get(p..p + 8).ok_or("Truncated PE section table")?;
            let section = Section {
                name: String::from_utf8_lossy(name.split(|b| *b == 0).next().unwrap_or_default())
                    .into(),
                virtual_size: read32(&bytes, p + 8)?,
                rva: read32(&bytes, p + 12)?,
                raw_size: read32(&bytes, p + 16)?,
                raw_offset: read32(&bytes, p + 20)?,
                flags: read32(&bytes, p + 36)?,
            };
            if u64::from(section.rva) + u64::from(section.span()) > u64::from(image_size)
                || (section.span() > 0 && section.rva < headers)
                || (section.raw_size > 0
                    && (u64::from(section.raw_offset) + u64::from(section.raw_size)
                        > bytes.len() as u64
                        || section.raw_offset < headers))
            {
                return Err("A PE section exceeds the image/file or overlaps its headers".into());
            }
            if sections.iter().any(|old: &Section| {
                overlaps(section.rva, section.span(), old.rva, old.span())
                    || overlaps(
                        section.raw_offset,
                        section.raw_size,
                        old.raw_offset,
                        old.raw_size,
                    )
            }) {
                return Err("Overlapping PE sections are ambiguous".into());
            }
            sections.push(section);
        }
        let directory_offset = if x64 { 112 } else { 96 };
        let declared = read32(&bytes, optional + directory_offset - 4)? as usize;
        let mut directories = Vec::new();
        for n in 0..declared.min(16) {
            if directory_offset + (n + 1) * 8 > optional_size {
                return Err("Truncated PE data directories".into());
            }
            directories.push((
                read32(&bytes, optional + directory_offset + n * 8)?,
                read32(&bytes, optional + directory_offset + n * 8 + 4)?,
            ));
        }
        let path = absolute(path)?;
        Ok(Self {
            path,
            bytes,
            x64,
            image_base,
            image_size,
            headers,
            entry,
            sections,
            directories,
        })
    }
    pub fn directory(&self, index: usize) -> (u32, u32) {
        self.directories.get(index).copied().unwrap_or_default()
    }
    pub fn section(&self, rva: u32, size: u32) -> Option<&Section> {
        let end = u64::from(rva) + u64::from(size);
        if size == 0 || end > u64::from(self.image_size) {
            return None;
        }
        self.sections
            .iter()
            .find(|s| rva >= s.rva && end <= u64::from(s.rva) + u64::from(s.span()))
    }
    pub fn map(&self, rva: u32, size: u32) -> Result<usize> {
        let end = u64::from(rva) + u64::from(size);
        if size > 0 && end <= u64::from(self.headers) && end <= self.bytes.len() as u64 {
            return Ok(rva as usize);
        }
        let s = self
            .section(rva, size)
            .ok_or_else(|| format!("RVA 0x{rva:08X} is outside file-backed PE data"))?;
        let offset = u64::from(rva) - u64::from(s.rva);
        if offset + u64::from(size) > u64::from(s.raw_size) {
            return Err("RVA lies in virtual-only PE data".into());
        }
        Ok((u64::from(s.raw_offset) + offset) as usize)
    }
    pub fn string(&self, rva: u32) -> Result<String> {
        let start = self.map(rva, 1)?;
        for len in 0..4096u32 {
            let offset = self.map(rva.checked_add(len).ok_or("RVA overflow")?, 1)?;
            if offset != start + len as usize {
                return Err("PE string crosses a section boundary".into());
            }
            if self.bytes[offset] == 0 {
                return Ok(String::from_utf8_lossy(&self.bytes[start..offset]).into());
            }
        }
        Err("PE string is not terminated within4096bytes".into())
    }
    pub fn hash(&self) -> String {
        format!("{:X}", Sha256::digest(&self.bytes))
    }
    pub fn has_metadata(&self) -> bool {
        let (rva, size) = self.directory(14);
        rva != 0
            && size >= 16
            && self
                .map(rva, 16)
                .is_ok_and(|offset| read32(&self.bytes, offset + 8).unwrap_or(0) != 0)
    }
}
fn overlaps(a: u32, alen: u32, b: u32, blen: u32) -> bool {
    alen > 0
        && blen > 0
        && u64::from(a) < u64::from(b) + u64::from(blen)
        && u64::from(b) < u64::from(a) + u64::from(alen)
}
pub fn absolute(path: &Path) -> Result<PathBuf> {
    let path = std::fs::canonicalize(path).map_err(|e| format!("{}: {e}", path.display()))?;
    Ok(PathBuf::from(
        path.to_string_lossy().trim_start_matches("\\\\?\\"),
    ))
}
pub fn read16(b: &[u8], p: usize) -> Result<u16> {
    Ok(u16::from_le_bytes(
        b.get(p..p + 2)
            .ok_or("Truncated binary")?
            .try_into()
            .map_err(|_| "Truncated uint16")?,
    ))
}
pub fn read32(b: &[u8], p: usize) -> Result<u32> {
    Ok(u32::from_le_bytes(
        b.get(p..p + 4)
            .ok_or("Truncated binary")?
            .try_into()
            .map_err(|_| "Truncated uint32")?,
    ))
}
pub fn read64(b: &[u8], p: usize) -> Result<u64> {
    Ok(u64::from_le_bytes(
        b.get(p..p + 8)
            .ok_or("Truncated binary")?
            .try_into()
            .map_err(|_| "Truncated uint64")?,
    ))
}
