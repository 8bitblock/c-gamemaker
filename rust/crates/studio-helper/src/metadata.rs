//! The small ECMA-335 physical-format writer used by the helper compiler.
//! It writes only declared metadata; no managed compiler or runtime is involved.
use std::collections::HashMap;

pub type Result<T> = std::result::Result<T, String>;

pub fn u16le(out: &mut Vec<u8>, value: u16) {
    out.extend(value.to_le_bytes());
}
pub fn u32le(out: &mut Vec<u8>, value: u32) {
    out.extend(value.to_le_bytes());
}
pub fn u64le(out: &mut Vec<u8>, value: u64) {
    out.extend(value.to_le_bytes());
}
pub fn align(out: &mut Vec<u8>, boundary: usize) {
    out.resize(out.len().div_ceil(boundary) * boundary, 0);
}
pub fn patch32(out: &mut [u8], offset: usize, value: u32) {
    out[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

pub fn compressed(out: &mut Vec<u8>, value: u32) -> Result<()> {
    if value <= 0x7f {
        out.push(value as u8);
    } else if value <= 0x3fff {
        out.extend(((value as u16) | 0x8000).to_be_bytes());
    } else if value <= 0x1fff_ffff {
        out.extend((value | 0xc000_0000).to_be_bytes());
    } else {
        return Err("Metadata compressed integer exceeds 29 bits".into());
    }
    Ok(())
}

pub fn compressed_signed(out: &mut Vec<u8>, value: i32) -> Result<()> {
    let (bits, bytes) = if (-64..=63).contains(&value) {
        (7, 1)
    } else if (-8192..=8191).contains(&value) {
        (14, 2)
    } else if (-268_435_456..=268_435_455).contains(&value) {
        (29, 4)
    } else {
        return Err("Signed metadata integer is out of range".into());
    };
    let mask = (1u32 << bits) - 1;
    let rotated = (((value as u32) << 1) & mask) | u32::from(value < 0);
    match bytes {
        1 => out.push(rotated as u8),
        2 => out.extend(((rotated as u16) | 0x8000).to_be_bytes()),
        _ => out.extend((rotated | 0xc000_0000).to_be_bytes()),
    }
    Ok(())
}

#[derive(Default)]
pub struct Heaps {
    pub strings: Vec<u8>,
    pub blob: Vec<u8>,
    pub user_strings: Vec<u8>,
    pub guid: Vec<u8>,
    strings_map: HashMap<String, u32>,
    blobs_map: HashMap<Vec<u8>, u32>,
    user_map: HashMap<String, u32>,
}

impl Heaps {
    pub fn new() -> Self {
        Self {
            strings: vec![0],
            blob: vec![0],
            user_strings: vec![0],
            ..Self::default()
        }
    }
    pub fn string(&mut self, value: &str) -> Result<u32> {
        if value.contains('\0') {
            return Err("Metadata names cannot contain NUL".into());
        }
        if value.is_empty() {
            return Ok(0);
        }
        if let Some(index) = self.strings_map.get(value) {
            return Ok(*index);
        }
        let index = self.strings.len() as u32;
        self.strings.extend(value.as_bytes());
        self.strings.push(0);
        self.strings_map.insert(value.into(), index);
        Ok(index)
    }
    pub fn blob(&mut self, value: &[u8]) -> Result<u32> {
        if value.is_empty() {
            return Ok(0);
        }
        if let Some(index) = self.blobs_map.get(value) {
            return Ok(*index);
        }
        let index = self.blob.len() as u32;
        compressed(
            &mut self.blob,
            u32::try_from(value.len()).map_err(|_| "Blob too large")?,
        )?;
        self.blob.extend(value);
        self.blobs_map.insert(value.to_vec(), index);
        Ok(index)
    }
    pub fn user_string(&mut self, value: &str) -> Result<u32> {
        if let Some(index) = self.user_map.get(value) {
            return Ok(*index);
        }
        let index = self.user_strings.len() as u32;
        if index > 0x00ff_ffff {
            return Err("User-string heap exceeds IL token capacity".into());
        }
        let units: Vec<u16> = value.encode_utf16().collect();
        compressed(
            &mut self.user_strings,
            (units.len() * 2 + 1)
                .try_into()
                .map_err(|_| "String too large")?,
        )?;
        let special = units.iter().any(|c| {
            *c > 0xff
                || (1..=8).contains(c)
                || (0x0e..=0x1f).contains(c)
                || matches!(*c, 0x27 | 0x2d | 0x7f)
        });
        for unit in units {
            u16le(&mut self.user_strings, unit);
        }
        self.user_strings.push(u8::from(special));
        self.user_map.insert(value.into(), index);
        Ok(index)
    }
    pub fn guid(&mut self, value: [u8; 16]) -> u32 {
        if let Some(index) = self.guid.chunks_exact(16).position(|chunk| chunk == value) {
            return index as u32 + 1;
        }
        self.guid.extend(value);
        (self.guid.len() / 16) as u32
    }
}

#[derive(Clone, Copy, Debug)]
pub enum Coded {
    TypeDefOrRef,
    ResolutionScope,
    MemberRefParent,
    HasConstant,
    HasSemantics,
    MethodDefOrRef,
    TypeOrMethodDef,
    Implementation,
    HasCustomDebugInformation,
}
impl Coded {
    fn shape(self) -> (usize, &'static [usize]) {
        match self {
            Self::TypeDefOrRef => (2, &[2, 1, 27]),
            Self::ResolutionScope => (2, &[0, 26, 35, 1]),
            Self::MemberRefParent => (3, &[2, 1, 26, 6, 27]),
            Self::HasConstant => (2, &[4, 8, 23]),
            Self::HasSemantics => (1, &[20, 23]),
            Self::MethodDefOrRef => (1, &[6, 10]),
            Self::TypeOrMethodDef => (1, &[2, 6]),
            Self::Implementation => (2, &[38, 35, 39]),
            Self::HasCustomDebugInformation => (
                5,
                &[
                    6, 4, 1, 2, 8, 9, 10, 0, 14, 23, 20, 17, 26, 27, 32, 35, 38, 39, 40, 42, 44,
                    43, 48, 50, 51, 52, 53,
                ],
            ),
        }
    }
    pub fn encode(self, table: usize, row: u32) -> Result<u32> {
        if row == 0 {
            return Ok(0);
        }
        let (bits, tables) = self.shape();
        let tag = tables
            .iter()
            .position(|item| *item == table)
            .ok_or_else(|| format!("Table {table} is invalid for {self:?}"))?;
        row.checked_shl(bits as u32)
            .map(|value| value | tag as u32)
            .ok_or_else(|| "Coded index overflow".into())
    }
    fn wide(self, counts: &[usize; 64]) -> bool {
        let (bits, tables) = self.shape();
        tables
            .iter()
            .any(|table| counts[*table] >= (1 << (16 - bits)))
    }
}

#[derive(Clone, Debug)]
pub enum Cell {
    U16(u16),
    U32(u32),
    String(u32),
    Blob(u32),
    Guid(u32),
    Index(usize, u32),
    Code(Coded, u32),
}
pub struct Tables {
    pub rows: [Vec<Vec<Cell>>; 64],
    pub external: [usize; 64],
}
impl Default for Tables {
    fn default() -> Self {
        Self {
            rows: std::array::from_fn(|_| Vec::new()),
            external: [0; 64],
        }
    }
}
impl Tables {
    pub fn push(&mut self, table: usize, row: Vec<Cell>) -> Result<u32> {
        if self.rows[table].len() >= 0x00ff_ffff {
            return Err(format!("Metadata table {table} exceeds token capacity"));
        }
        self.rows[table].push(row);
        Ok(self.rows[table].len() as u32)
    }
    pub fn encode(&self, heaps: &Heaps) -> Result<Vec<u8>> {
        let counts = std::array::from_fn(|i| self.rows[i].len().max(self.external[i]));
        let mut output = vec![0, 0, 0, 0, 2, 0];
        let strings_wide = heaps.strings.len() >= 65536;
        let guid_wide = heaps.guid.len() / 16 >= 65536;
        let blob_wide = heaps.blob.len() >= 65536;
        output
            .push(u8::from(strings_wide) | (u8::from(guid_wide) << 1) | (u8::from(blob_wide) << 2));
        output.push(1);
        let valid = self.rows.iter().enumerate().fold(0u64, |mask, (i, rows)| {
            if rows.is_empty() {
                mask
            } else {
                mask | (1 << i)
            }
        });
        u64le(&mut output, valid);
        // ECMA-335 requires these tables to be sorted, and readers require the
        // corresponding sorted-mask bit even when a table has only one row.
        let sorted = [9, 11, 21, 24, 25, 41, 42, 44, 55]
            .into_iter()
            .fold(0u64, |mask, table| mask | (1u64 << table));
        u64le(&mut output, valid & sorted);
        for rows in &self.rows {
            if !rows.is_empty() {
                u32le(&mut output, rows.len() as u32);
            }
        }
        for (table, rows) in self.rows.iter().enumerate() {
            let mut ordered: Vec<_> = rows.iter().collect();
            let column = match table {
                11 => Some(1),
                24 | 42 => Some(2),
                9 | 21 | 25 | 41 | 44 | 55 => Some(0),
                _ => None,
            };
            if let Some(column) = column {
                let key = |cell: &Cell| match cell {
                    Cell::U16(n) => u32::from(*n),
                    Cell::U32(n)
                    | Cell::String(n)
                    | Cell::Blob(n)
                    | Cell::Guid(n)
                    | Cell::Index(_, n)
                    | Cell::Code(_, n) => *n,
                };
                // GenericParam rows were already sorted before constraints were
                // created, so this retains their token identities.
                ordered.sort_by_key(|row| {
                    (
                        key(&row[column]),
                        if table == 42 { key(&row[0]) } else { 0 },
                    )
                });
            }
            for row in ordered {
                for cell in row {
                    let (value, wide) = match *cell {
                        Cell::U16(value) => {
                            u16le(&mut output, value);
                            continue;
                        }
                        Cell::U32(value) => {
                            u32le(&mut output, value);
                            continue;
                        }
                        Cell::String(value) => (value, strings_wide),
                        Cell::Blob(value) => (value, blob_wide),
                        Cell::Guid(value) => (value, guid_wide),
                        Cell::Index(table, value) => (value, counts[table] >= 65536),
                        Cell::Code(kind, value) => (value, kind.wide(&counts)),
                    };
                    if wide {
                        u32le(&mut output, value);
                    } else {
                        u16le(
                            &mut output,
                            value
                                .try_into()
                                .map_err(|_| "Metadata index unexpectedly exceeds 16 bits")?,
                        );
                    }
                }
            }
        }
        Ok(output)
    }
}

pub fn root(streams: &[(&str, &[u8])], pdb: bool) -> Result<Vec<u8>> {
    root_version(streams, if pdb { "PDB v1.0" } else { "v4.0.30319" })
}
pub fn root_version(streams: &[(&str, &[u8])], version: &str) -> Result<Vec<u8>> {
    let mut version = version.as_bytes().to_vec();
    version.push(0);
    align(&mut version, 4);
    let mut out = Vec::new();
    u32le(&mut out, 0x424a_5342);
    u16le(&mut out, 1);
    u16le(&mut out, 1);
    u32le(&mut out, 0);
    u32le(&mut out, version.len() as u32);
    out.extend(version);
    u16le(&mut out, 0);
    u16le(&mut out, streams.len() as u16);
    let mut patches = Vec::new();
    for (name, value) in streams {
        patches.push(out.len());
        u32le(&mut out, 0);
        u32le(
            &mut out,
            value
                .len()
                .try_into()
                .map_err(|_| "Metadata stream too large")?,
        );
        out.extend(name.as_bytes());
        out.push(0);
        align(&mut out, 4);
    }
    for ((_, value), offset) in streams.iter().zip(patches) {
        align(&mut out, 4);
        let start = out.len() as u32;
        patch32(&mut out, offset, start);
        out.extend(*value);
    }
    Ok(out)
}

pub fn hex(value: &str) -> Result<Vec<u8>> {
    if !value.len().is_multiple_of(2) || !value.is_ascii() {
        return Err("Invalid hexadecimal bytes".into());
    }
    value
        .as_bytes()
        .chunks(2)
        .map(|bytes| {
            let digit = |b: u8| {
                char::from(b)
                    .to_digit(16)
                    .ok_or_else(|| "Invalid hexadecimal byte".to_string())
            };
            Ok(((digit(bytes[0])? << 4) | digit(bytes[1])?) as u8)
        })
        .collect()
}

pub fn guid_literal(value: &str) -> [u8; 16] {
    let mut bytes: [u8; 16] = hex(&value.replace('-', ""))
        .expect("fixed GUID")
        .try_into()
        .expect("GUID size");
    bytes[..4].reverse();
    bytes[4..6].reverse();
    bytes[6..8].reverse();
    bytes
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn compressed_boundaries() {
        let mut data = Vec::new();
        for n in [0x7f, 0x80, 0x3fff, 0x4000, 0x1fff_ffff] {
            compressed(&mut data, n).unwrap();
        }
        assert_eq!(
            data,
            [
                0x7f, 0x80, 0x80, 0xbf, 0xff, 0xc0, 0x00, 0x40, 0x00, 0xdf, 0xff, 0xff, 0xff
            ]
        );
        assert!(compressed(&mut data, 0x2000_0000).is_err());
    }
    #[test]
    fn coded_width_changes_at_the_tag_boundary() {
        let mut counts = [0; 64];
        counts[2] = 16383;
        assert!(!Coded::TypeDefOrRef.wide(&counts));
        counts[2] = 16384;
        assert!(Coded::TypeDefOrRef.wide(&counts));
        assert_eq!(Coded::TypeDefOrRef.encode(1, 5).unwrap(), 21);
    }
    #[test]
    fn unicode_user_strings_are_utf16_and_deduplicated() {
        let mut heaps = Heaps::new();
        let id = heaps.user_string("🎮日本").unwrap();
        assert_eq!(id, 1);
        assert_eq!(heaps.user_string("🎮日本").unwrap(), id);
        assert_eq!(*heaps.user_strings.last().unwrap(), 1);
    }

    #[test]
    fn required_sorted_tables_publish_the_sorted_mask() {
        let mut tables = Tables::default();
        tables
            .push(
                55,
                vec![
                    Cell::Code(Coded::HasCustomDebugInformation, 54),
                    Cell::Guid(1),
                    Cell::Blob(1),
                ],
            )
            .unwrap();
        let bytes = tables.encode(&Heaps::new()).unwrap();
        let sorted = u64::from_le_bytes(bytes[16..24].try_into().unwrap());
        assert_ne!(
            sorted & (1u64 << 55),
            0,
            "Portable PDB readers reject a missing sorted bit even with one CDI row"
        );
    }
}
