use crate::{
    Result,
    pe::{Image, read16, read32, read64},
};
use std::collections::HashMap;

#[derive(Clone, Debug, Default)]
pub struct Identity {
    pub assembly: String,
    pub name: String,
    pub limitation: String,
    pub primitive: bool,
    pub element: Option<Box<Identity>>,
    pub collection: &'static str,
}
impl Identity {
    pub fn new(assembly: impl Into<String>, name: impl Into<String>) -> Self {
        Self {
            assembly: assembly.into(),
            name: name.into(),
            ..Self::default()
        }
    }
    pub fn key(&self) -> String {
        format!("{}\0{}", self.assembly, self.name)
    }
}
#[derive(Clone, Copy)]
enum Col {
    U16,
    U32,
    Str,
    Blob,
    Guid,
    Table(usize),
    Coded(u8, &'static [usize]),
}
const TDOR: &[usize] = &[2, 1, 27];
const RESOLUTION: &[usize] = &[0, 26, 35, 1];
const MEMBER_PARENT: &[usize] = &[2, 1, 26, 6, 27];
const HAS_CONSTANT: &[usize] = &[4, 8, 23];
const HAS_ATTRIBUTE: &[usize] = &[
    6, 4, 1, 2, 8, 9, 10, 0, 14, 23, 20, 17, 26, 27, 32, 35, 38, 39, 40, 42, 44, 43,
];
fn schema(table: usize) -> Vec<Col> {
    use Col::*;
    match table {
        0 => vec![U16, Str, Guid, Guid, Guid],
        1 => vec![Coded(2, RESOLUTION), Str, Str],
        2 => vec![U32, Str, Str, Coded(2, TDOR), Table(4), Table(6)],
        3 => vec![Table(4)],
        4 => vec![U16, Str, Blob],
        5 => vec![Table(6)],
        6 => vec![U32, U16, U16, Str, Blob, Table(8)],
        7 => vec![Table(8)],
        8 => vec![U16, U16, Str],
        9 => vec![Table(2), Coded(2, TDOR)],
        10 => vec![Coded(3, MEMBER_PARENT), Str, Blob],
        11 => vec![U16, Coded(2, HAS_CONSTANT), Blob],
        12 => vec![
            Coded(5, HAS_ATTRIBUTE),
            Coded(3, &[usize::MAX, usize::MAX, 6, 10]),
            Blob,
        ],
        13 => vec![Coded(1, &[4, 8]), Blob],
        14 => vec![U16, Coded(2, &[2, 6, 32]), Blob],
        15 => vec![U16, U32, Table(2)],
        16 => vec![U32, Table(4)],
        17 => vec![Blob],
        18 => vec![Table(2), Table(20)],
        19 => vec![Table(20)],
        20 => vec![U16, Str, Coded(2, TDOR)],
        21 => vec![Table(2), Table(23)],
        22 => vec![Table(23)],
        23 => vec![U16, Str, Blob],
        24 => vec![U16, Table(6), Coded(1, &[20, 23])],
        25 => vec![Table(2), Coded(1, &[6, 10]), Coded(1, &[6, 10])],
        26 => vec![Str],
        27 => vec![Blob],
        28 => vec![U16, Coded(1, &[4, 6]), Str, Table(26)],
        29 => vec![U32, Table(4)],
        30 => vec![U32, U32],
        31 => vec![U32],
        32 => vec![U32, U16, U16, U16, U16, U32, Blob, Str, Str],
        33 => vec![U32],
        34 => vec![U32, U32, U32],
        35 => vec![U16, U16, U16, U16, U32, Blob, Str, Str, Blob],
        36 => vec![U32, Table(35)],
        37 => vec![U32, U32, U32, Table(35)],
        38 => vec![U32, Str, Blob],
        39 => vec![U32, U32, Str, Str, Coded(2, &[38, 35, 39])],
        40 => vec![U32, U32, Str, Coded(2, &[38, 35, 39])],
        41 => vec![Table(2), Table(2)],
        42 => vec![U16, U16, Coded(1, &[2, 6]), Str],
        43 => vec![Coded(1, &[6, 10]), Blob],
        44 => vec![Table(42), Coded(2, TDOR)],
        _ => Vec::new(),
    }
}

pub struct Metadata<'a> {
    pub assembly: String,
    bytes: &'a [u8],
    strings: &'a [u8],
    guids: &'a [u8],
    blobs: &'a [u8],
    rows: [u32; 64],
    offsets: [usize; 64],
    widths: Vec<Vec<usize>>,
    row_sizes: [usize; 64],
    nested: HashMap<u32, u32>,
    attributes: HashMap<(usize, u32), Vec<String>>,
    constants: HashMap<u32, Option<String>>,
    generics: HashMap<(usize, u32), usize>,
    method_owners: Vec<u32>,
}
impl<'a> Metadata<'a> {
    pub fn new(image: &'a Image) -> Result<Self> {
        let (clr, size) = image.directory(14);
        if size < 16 {
            return Err("No CLR metadata".into());
        }
        let clr = image.map(clr, 16)?;
        let metadata_rva = read32(&image.bytes, clr + 8)?;
        let metadata_size = read32(&image.bytes, clr + 12)?;
        let start = image.map(metadata_rva, metadata_size)?;
        let b = &image.bytes[start..start + metadata_size as usize];
        if b.get(..4) != Some(b"BSJB") {
            return Err("Invalid CLR metadata signature".into());
        }
        let version = read32(b, 12)? as usize;
        let mut at = (16usize
            .checked_add(version)
            .ok_or("Metadata version overflow")?
            + 3)
            & !3;
        let streams = read16(b, at + 2)? as usize;
        at += 4;
        if streams > 64 {
            return Err("Metadata stream count exceeds 64".into());
        }
        let mut tables = None;
        let mut strings = &[][..];
        let mut guids = &[][..];
        let mut blobs = &[][..];
        for _ in 0..streams {
            let offset = read32(b, at)? as usize;
            let size = read32(b, at + 4)? as usize;
            let name_start = at + 8;
            let len = b
                .get(name_start..)
                .ok_or("Truncated metadata stream")?
                .iter()
                .take(32)
                .position(|x| *x == 0)
                .ok_or("Invalid metadata stream name")?;
            let name = &b[name_start..name_start + len];
            at = (name_start + len + 1 + 3) & !3;
            let data = b
                .get(offset..offset.checked_add(size).ok_or("Metadata stream overflow")?)
                .ok_or("Metadata stream exceeds image")?;
            match name {
                b"#~" | b"#-" => tables = Some(data),
                b"#Strings" => strings = data,
                b"#GUID" => guids = data,
                b"#Blob" => blobs = data,
                _ => {}
            }
        }
        let bytes = tables.ok_or("Missing CLR tables stream")?;
        let heap = *bytes.get(6).ok_or("Truncated metadata table header")?;
        let valid = read64(bytes, 8)?;
        let mut rows = [0u32; 64];
        let mut at = 24;
        for (i, row) in rows.iter_mut().enumerate() {
            if valid & (1 << i) != 0 {
                *row = read32(bytes, at)?;
                at += 4;
                if i > 44 && *row > 0 {
                    return Err(format!("Unsupported metadata table {i}"));
                }
            }
        }
        let mut widths = Vec::new();
        let mut offsets = [0; 64];
        let mut row_sizes = [0usize; 64];
        for i in 0..64 {
            let w: Vec<_> = schema(i)
                .iter()
                .map(|c| match c {
                    Col::U16 => 2,
                    Col::U32 => 4,
                    Col::Str => {
                        if heap & 1 != 0 {
                            4
                        } else {
                            2
                        }
                    }
                    Col::Guid => {
                        if heap & 2 != 0 {
                            4
                        } else {
                            2
                        }
                    }
                    Col::Blob => {
                        if heap & 4 != 0 {
                            4
                        } else {
                            2
                        }
                    }
                    Col::Table(t) => {
                        if rows[*t] >= 65536 {
                            4
                        } else {
                            2
                        }
                    }
                    Col::Coded(bits, tables) => {
                        if tables
                            .iter()
                            .filter_map(|t| rows.get(*t))
                            .copied()
                            .max()
                            .unwrap_or(0)
                            >= (1u32 << (16 - bits))
                        {
                            4
                        } else {
                            2
                        }
                    }
                })
                .collect();
            row_sizes[i] = w.iter().sum();
            offsets[i] = at;
            at = at
                .checked_add(
                    row_sizes[i]
                        .checked_mul(rows[i] as usize)
                        .ok_or("Metadata table overflow")?,
                )
                .ok_or("Metadata table overflow")?;
            if at > bytes.len() {
                return Err("Metadata tables exceed their stream".into());
            }
            widths.push(w);
        }
        let mut m = Self {
            assembly: String::new(),
            bytes,
            strings,
            guids,
            blobs,
            rows,
            offsets,
            widths,
            row_sizes,
            nested: HashMap::new(),
            attributes: HashMap::new(),
            constants: HashMap::new(),
            generics: HashMap::new(),
            method_owners: vec![0; rows[6] as usize + 1],
        };
        if rows[32] != 1 {
            return Err("Managed netmodules require their containing assembly".into());
        }
        m.assembly = m.string(m.row(32, 1)?[7])?;
        for owner in 1..=rows[2] {
            for method in m.members(owner, false)? {
                let slot = m
                    .method_owners
                    .get_mut(method as usize)
                    .ok_or("Invalid metadata method owner")?;
                if *slot != 0 {
                    return Err("A method has multiple declaring types".into());
                }
                *slot = owner;
            }
        }
        for i in 1..=rows[41] {
            let r = m.row(41, i)?;
            m.nested.insert(r[0], r[1]);
        }
        for i in 1..=rows[42] {
            let r = m.row(42, i)?;
            let owner = (if r[2] & 1 == 0 { 2 } else { 6 }, r[2] >> 1);
            *m.generics.entry(owner).or_default() += 1;
        }
        for i in 1..=rows[11] {
            let r = m.row(11, i)?;
            if r[1] & 3 == 0 {
                m.constants
                    .insert(r[1] >> 2, m.constant(r[0] as u8, r[2]).ok());
            }
        }
        for i in 1..=rows[12] {
            let r = m.row(12, i)?;
            let parent = decode(r[0], 5, HAS_ATTRIBUTE)?;
            let constructor = decode(r[1], 3, &[usize::MAX, usize::MAX, 6, 10])?;
            let owner = if constructor.0 == 10 {
                let member = m.row(10, constructor.1)?;
                let parent = decode(member[0], 3, MEMBER_PARENT)?;
                m.handle(parent.0, parent.1, 0)
            } else if constructor.0 == 6 {
                let owner = m.method_owner(constructor.1);
                m.definition(owner, 0)
            } else {
                continue;
            };
            if let Ok(owner) = owner {
                m.attributes.entry(parent).or_default().push(owner.name);
            }
        }
        Ok(m)
    }
    pub fn count(&self, table: usize) -> u32 {
        self.rows[table]
    }
    pub fn row(&self, table: usize, index: u32) -> Result<Vec<u32>> {
        crate::operation::checkpoint()?;
        if index == 0 || index > self.rows[table] {
            return Err(format!("Invalid metadata row {table}:{index}"));
        }
        let mut p = self.offsets[table] + self.row_sizes[table] * (index as usize - 1);
        self.widths[table]
            .iter()
            .map(|w| {
                let value = if *w == 2 {
                    u32::from(read16(self.bytes, p)?)
                } else {
                    read32(self.bytes, p)?
                };
                p += w;
                Ok(value)
            })
            .collect()
    }
    pub fn string(&self, index: u32) -> Result<String> {
        let data = self
            .strings
            .get(index as usize..)
            .ok_or("String heap offset exceeds stream")?;
        let n = data
            .iter()
            .position(|x| *x == 0)
            .ok_or("Unterminated metadata string")?;
        String::from_utf8(data[..n].to_vec()).map_err(|_| "Invalid UTF-8 in metadata string".into())
    }
    pub fn blob(&self, index: u32) -> Result<&[u8]> {
        if index == 0 {
            return Ok(&[]);
        }
        let mut p = index as usize;
        let n = compressed(self.blobs, &mut p)? as usize;
        self.blobs
            .get(p..p.checked_add(n).ok_or("Blob length overflow")?)
            .ok_or_else(|| "Blob exceeds heap".into())
    }
    pub fn has_attr(&self, table: usize, index: u32, name: &str) -> bool {
        self.attributes
            .get(&(table, index))
            .is_some_and(|a| a.iter().any(|s| s == name))
    }
    pub fn generic(&self, table: usize, index: u32) -> bool {
        self.generics.contains_key(&(table, index))
    }
    pub fn generic_count(&self, table: usize, index: u32) -> usize {
        self.generics.get(&(table, index)).copied().unwrap_or(0)
    }
    pub fn mvid(&self) -> Result<String> {
        let index = self.row(0, 1)?[2];
        if index == 0 {
            return Ok("00000000-0000-0000-0000-000000000000".into());
        }
        let start = (index as usize - 1)
            .checked_mul(16)
            .ok_or("GUID heap overflow")?;
        let b = self
            .guids
            .get(start..start + 16)
            .ok_or("GUID heap index exceeds stream")?;
        Ok(format!(
            "{:08x}-{:04x}-{:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
            read32(b, 0)?,
            read16(b, 4)?,
            read16(b, 6)?,
            b[8],
            b[9],
            b[10],
            b[11],
            b[12],
            b[13],
            b[14],
            b[15]
        ))
    }
    pub fn field_constant(&self, index: u32) -> Option<String> {
        self.constants.get(&index).cloned().flatten()
    }
    pub fn definition(&self, index: u32, depth: usize) -> Result<Identity> {
        if depth > 64 {
            return Err("Nested metadata types exceed depth 64".into());
        }
        let r = self.row(2, index)?;
        let name = self.string(r[1])?;
        let name = if let Some(parent) = self.nested.get(&index) {
            format!("{}+{name}", self.definition(*parent, depth + 1)?.name)
        } else {
            let namespace = self.string(r[2])?;
            if namespace.is_empty() {
                name
            } else {
                format!("{namespace}.{name}")
            }
        };
        Ok(Identity::new(&self.assembly, name))
    }
    pub fn handle(&self, table: usize, index: u32, depth: usize) -> Result<Identity> {
        if index == 0 {
            return Ok(Identity::default());
        }
        if depth > 64 {
            return Err("Metadata type signature exceeds depth 64".into());
        }
        match table {
            2 => self.definition(index, depth + 1),
            1 => {
                let r = self.row(1, index)?;
                let (scope, row) = decode(r[0], 2, RESOLUTION)?;
                let name = self.string(r[1])?;
                let ns = self.string(r[2])?;
                if scope == 1 && row > 0 {
                    let parent = self.handle(1, row, depth + 1)?;
                    Ok(Identity::new(
                        parent.assembly,
                        format!("{}+{name}", parent.name),
                    ))
                } else {
                    let assembly = if scope == 35 && row > 0 {
                        self.string(self.row(35, row)?[6])?
                    } else {
                        self.assembly.clone()
                    };
                    Ok(Identity::new(
                        assembly,
                        if ns.is_empty() {
                            name
                        } else {
                            format!("{ns}.{name}")
                        },
                    ))
                }
            }
            27 => {
                let b = self.blob(self.row(27, index)?[0])?;
                self.signature_type(b, &mut 0, depth + 1)
            }
            _ => Ok(Identity::default()),
        }
    }
    pub fn coded_type(&self, index: u32) -> Result<Identity> {
        let (table, row) = decode(index, 2, TDOR)?;
        self.handle(table, row, 0)
    }
    pub fn field_type(&self, index: u32) -> Result<Identity> {
        let b = self.blob(index)?;
        if b.first() != Some(&6) {
            return Err("Invalid field signature".into());
        }
        self.signature_type(b, &mut 1, 0)
    }
    pub fn method_signature(&self, index: u32) -> Result<(u8, Identity, Vec<Identity>)> {
        let b = self.blob(index)?;
        let mut p = 0;
        let header = take(b, &mut p)?;
        if header & 0x10 != 0 {
            compressed(b, &mut p)?;
        }
        let count = compressed(b, &mut p)?;
        if count > 65535 {
            return Err("Method parameter count exceeds limit".into());
        }
        let ret = self.signature_type(b, &mut p, 0)?;
        let mut args = Vec::new();
        for _ in 0..count {
            if b.get(p) == Some(&0x41) {
                p += 1;
            }
            args.push(self.signature_type(b, &mut p, 0)?);
        }
        Ok((header, ret, args))
    }
    fn signature_type(&self, b: &[u8], p: &mut usize, depth: usize) -> Result<Identity> {
        if depth > 64 {
            return Err("Metadata signature exceeds depth 64".into());
        }
        let tag = take(b, p)?;
        let primitive = match tag {
            1 => Some("Void"),
            2 => Some("Boolean"),
            3 => Some("Char"),
            4 => Some("SByte"),
            5 => Some("Byte"),
            6 => Some("Int16"),
            7 => Some("UInt16"),
            8 => Some("Int32"),
            9 => Some("UInt32"),
            10 => Some("Int64"),
            11 => Some("UInt64"),
            12 => Some("Single"),
            13 => Some("Double"),
            14 => Some("String"),
            22 => Some("TypedReference"),
            24 => Some("IntPtr"),
            25 => Some("UIntPtr"),
            28 => Some("Object"),
            _ => None,
        };
        if let Some(name) = primitive {
            return Ok(Identity {
                primitive: true,
                ..Identity::new("System.Private.CoreLib", format!("System.{name}"))
            });
        }
        match tag {
            0x11 | 0x12 => {
                let (table, row) = decode(compressed(b, p)?, 2, TDOR)?;
                self.handle(table, row, depth + 1)
            }
            0x0f | 0x10 | 0x1d => {
                let element = self.signature_type(b, p, depth + 1)?;
                let suffix = match tag {
                    0xf => "*",
                    0x10 => "&",
                    _ => "[]",
                };
                let limitation = match tag {
                    0xf => "Native pointer fields require a pointer recipe",
                    0x10 => "By-reference fields are unsupported",
                    _ => "Arrays require an element selector",
                };
                Ok(Identity {
                    assembly: element.assembly.clone(),
                    name: format!("{}{suffix}", element.name),
                    limitation: limitation.into(),
                    element: if tag == 0x1d {
                        Some(Box::new(element))
                    } else {
                        None
                    },
                    collection: if tag == 0x1d { "ArrayElement" } else { "" },
                    ..Identity::default()
                })
            }
            0x13 | 0x1e => {
                let n = compressed(b, p)?;
                Ok(Identity {
                    limitation: "Open generic parameter".into(),
                    ..Identity::new("", format!("{}{n}", if tag == 0x13 { "!" } else { "!!" }))
                })
            }
            0x14 => {
                let element = self.signature_type(b, p, depth + 1)?;
                let rank = compressed(b, p)?;
                if rank > 64 {
                    return Err("Array rank exceeds 64".into());
                }
                let sizes = compressed(b, p)?;
                if sizes > 64 {
                    return Err("Array dimensions exceed 64".into());
                }
                for _ in 0..sizes {
                    compressed(b, p)?;
                }
                let lower = compressed(b, p)?;
                if lower > 64 {
                    return Err("Array bounds exceed 64".into());
                }
                for _ in 0..lower {
                    compressed(b, p)?;
                }
                Ok(Identity {
                    limitation: "Arrays require an element selector".into(),
                    ..Identity::new(
                        element.assembly,
                        format!(
                            "{}[{}]",
                            element.name,
                            ",".repeat(rank.saturating_sub(1) as usize)
                        ),
                    )
                })
            }
            0x15 => {
                let generic = self.signature_type(b, p, depth + 1)?;
                let count = compressed(b, p)?;
                if count > 1024 {
                    return Err("Generic arguments exceed 1024".into());
                }
                let mut args = Vec::new();
                for _ in 0..count {
                    args.push(self.signature_type(b, p, depth + 1)?);
                }
                let list = generic.name == "System.Collections.Generic.List`1" && args.len() == 1;
                Ok(Identity {
                    assembly: generic.assembly,
                    name: format!(
                        "{}<{}>",
                        generic.name,
                        args.iter()
                            .map(|a| a.name.as_str())
                            .collect::<Vec<_>>()
                            .join(",")
                    ),
                    limitation: "Generic fields and collections require an explicit resolver"
                        .into(),
                    element: if list {
                        Some(Box::new(args.remove(0)))
                    } else {
                        None
                    },
                    collection: if list { "ListElement" } else { "" },
                    ..Identity::default()
                })
            }
            0x1b => {
                let header = take(b, p)?;
                if header & 0x10 != 0 {
                    compressed(b, p)?;
                }
                let count = compressed(b, p)?;
                if count > 65535 {
                    return Err("Function pointer argument count exceeds limit".into());
                }
                self.signature_type(b, p, depth + 1)?;
                for _ in 0..count {
                    if b.get(*p) == Some(&0x41) {
                        *p += 1;
                    }
                    self.signature_type(b, p, depth + 1)?;
                }
                Ok(Identity {
                    limitation: "Function pointers are unsupported".into(),
                    ..Identity::new("", "delegate*")
                })
            }
            0x1f | 0x20 => {
                compressed(b, p)?;
                self.signature_type(b, p, depth + 1)
            }
            0x45 => self.signature_type(b, p, depth + 1),
            _ => Err(format!(
                "Unsupported metadata signature element 0x{tag:02X}"
            )),
        }
    }
    pub fn members(&self, type_index: u32, field: bool) -> Result<Vec<u32>> {
        let col = if field { 4 } else { 5 };
        let table = if field { 4 } else { 6 };
        let ptr = table - 1;
        let start = self.row(2, type_index)?[col];
        let end = if type_index < self.rows[2] {
            self.row(2, type_index + 1)?[col]
        } else {
            self.rows[if self.rows[ptr] > 0 { ptr } else { table }] + 1
        };
        if start == 0
            || end < start
            || end > self.rows[if self.rows[ptr] > 0 { ptr } else { table }] + 1
        {
            return Err("Invalid metadata member range".into());
        }
        (start..end)
            .map(|n| {
                if self.rows[ptr] > 0 {
                    Ok(self.row(ptr, n)?[0])
                } else {
                    Ok(n)
                }
            })
            .collect()
    }
    pub fn properties(&self, type_index: u32) -> Result<Vec<String>> {
        for i in 1..=self.rows[21] {
            let r = self.row(21, i)?;
            if r[0] != type_index {
                continue;
            }
            let end = if i < self.rows[21] {
                self.row(21, i + 1)?[1]
            } else {
                self.rows[23] + 1
            };
            if end < r[1] || end > self.rows[23] + 1 {
                return Err("Invalid metadata property range".into());
            }
            let mut output = Vec::new();
            for n in r[1]..end {
                let index = if self.rows[22] > 0 {
                    self.row(22, n)?[0]
                } else {
                    n
                };
                let name = self.string(self.row(23, index)?[1])?;
                if !output.contains(&name) {
                    output.push(name);
                }
                if output.len() == 4096 {
                    break;
                }
            }
            return Ok(output);
        }
        Ok(Vec::new())
    }
    pub fn parameter_names(&self, method: u32, count: usize) -> Result<Vec<Option<String>>> {
        let mut names = vec![None; count];
        let start = self.row(6, method)?[5];
        let end = if method < self.rows[6] {
            self.row(6, method + 1)?[5]
        } else {
            self.rows[8] + 1
        };
        if start == 0 || end < start || end > self.rows[8] + 1 {
            return Err("Invalid metadata parameter range".into());
        }
        for i in start..end {
            let index = if self.rows[7] > 0 {
                self.row(7, i)?[0]
            } else {
                i
            };
            let r = self.row(8, index)?;
            if r[1] > 0 && (r[1] as usize) <= count {
                names[r[1] as usize - 1] = Some(self.string(r[2])?);
            }
        }
        Ok(names)
    }
    pub fn method_owner(&self, method: u32) -> u32 {
        self.method_owners
            .get(method as usize)
            .copied()
            .unwrap_or(0)
    }
    fn constant(&self, kind: u8, index: u32) -> Result<String> {
        let b = self.blob(index)?;
        Ok(match kind {
            2 => if b.first() == Some(&0) {
                "False"
            } else {
                "True"
            }
            .into(),
            3 => char::from_u32(u32::from(read16(b, 0)?))
                .unwrap_or('\u{fffd}')
                .to_string(),
            4 => (*b.first().ok_or("Truncated constant")? as i8).to_string(),
            5 => b.first().ok_or("Truncated constant")?.to_string(),
            6 => (read16(b, 0)? as i16).to_string(),
            7 => read16(b, 0)?.to_string(),
            8 => (read32(b, 0)? as i32).to_string(),
            9 => read32(b, 0)?.to_string(),
            10 => (read64(b, 0)? as i64).to_string(),
            11 => read64(b, 0)?.to_string(),
            12 => f32::from_bits(read32(b, 0)?).to_string(),
            13 => f64::from_bits(read64(b, 0)?).to_string(),
            _ => String::new(),
        })
    }
}
fn decode(value: u32, bits: u8, tables: &[usize]) -> Result<(usize, u32)> {
    let table = *tables
        .get((value & ((1 << bits) - 1)) as usize)
        .ok_or("Invalid coded metadata token")?;
    if table == usize::MAX {
        return Err("Invalid coded metadata token tag".into());
    }
    Ok((table, value >> bits))
}
pub fn compressed(b: &[u8], p: &mut usize) -> Result<u32> {
    let a = take(b, p)?;
    if a & 0x80 == 0 {
        Ok(u32::from(a))
    } else if a & 0xc0 == 0x80 {
        Ok((u32::from(a & 0x3f) << 8) | u32::from(take(b, p)?))
    } else if a & 0xe0 == 0xc0 {
        Ok((u32::from(a & 0x1f) << 24)
            | (u32::from(take(b, p)?) << 16)
            | (u32::from(take(b, p)?) << 8)
            | u32::from(take(b, p)?))
    } else {
        Err("Invalid compressed metadata integer".into())
    }
}
fn take(b: &[u8], p: &mut usize) -> Result<u8> {
    let result = *b.get(*p).ok_or("Truncated metadata signature")?;
    *p += 1;
    Ok(result)
}
