use crate::{Number, NumberKind, Result, RuntimeError, unsigned};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::sync::atomic::{AtomicBool, Ordering};

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Module {
    pub name: String,
    pub path: String,
    pub address: u64,
    pub size: u32,
}
#[derive(Clone, Debug)]
pub struct Region {
    pub address: u64,
    pub size: u64,
    pub writable: bool,
}
pub trait Memory: Send + Sync {
    fn id(&self) -> &str;
    fn pointer_size(&self) -> usize;
    fn read(&self, address: u64, count: usize) -> Result<Vec<u8>>;
    fn write(&self, address: u64, bytes: &[u8]) -> Result<()>;
    fn modules(&self) -> Result<Vec<Module>>;
    fn regions(&self, start: u64, end: u64, writable: bool, complete: bool) -> Result<Vec<Region>>;
}
pub fn check_cancel(cancel: &AtomicBool) -> Result<()> {
    if cancel.load(Ordering::Acquire) {
        Err(RuntimeError::new(
            "cancelled",
            "The operation was cancelled.",
        ))
    } else {
        Ok(())
    }
}
pub fn add_offset(address: u64, offset: i64) -> Result<u64> {
    address.checked_add_signed(offset).ok_or_else(|| {
        RuntimeError::new(
            "overflow",
            "The address offset exceeds the target address range.",
        )
    })
}
pub fn find_module<'a>(modules: &'a [Module], name: &str) -> Result<&'a Module> {
    let mut matches = modules.iter().filter(|module| {
        module.name.eq_ignore_ascii_case(name) || module.path.eq_ignore_ascii_case(name)
    });
    let first = matches
        .next()
        .ok_or_else(|| RuntimeError::invalid(format!("Module '{name}' was not found.")))?;
    if matches.next().is_some() {
        return Err(RuntimeError::invalid(format!(
            "Module name '{name}' is ambiguous. Use its full path."
        )));
    }
    Ok(first)
}
pub fn parse_pattern(pattern: &str) -> Result<Vec<Option<u8>>> {
    if pattern.encode_utf16().count() > 16_384 {
        return Err(RuntimeError::argument(
            "Use a byte pattern containing 1–4096 bytes.",
        ));
    }
    let values = pattern
        .split(' ')
        .map(str::trim)
        .filter(|part| !part.is_empty())
        .map(|part| match part {
            "?" | "??" => Ok(None),
            part if part.len() == 2 && part.bytes().all(|byte| byte.is_ascii_hexdigit()) => {
                u8::from_str_radix(part, 16)
                    .map(Some)
                    .map_err(|error| RuntimeError::argument(error.to_string()))
            }
            _ => Err(RuntimeError::argument(
                "Use two hexadecimal digits or ?? per byte.",
            )),
        })
        .collect::<Result<Vec<_>>>()?;
    if values.is_empty() || values.len() > 4096 || values.iter().all(Option::is_none) {
        return Err(RuntimeError::argument(
            "Use a byte pattern with at least one concrete byte (maximum 4096 bytes).",
        ));
    }
    Ok(values)
}
pub fn unique_pattern(
    memory: &dyn Memory,
    module: &Module,
    pattern: &str,
    cancel: &AtomicBool,
) -> Result<u64> {
    let pattern = parse_pattern(pattern)?;
    let mut anchor_start = 0;
    let mut anchor_length = 0;
    let mut run = 0;
    for (index, byte) in pattern.iter().enumerate() {
        run = if byte.is_some() { run + 1 } else { 0 };
        if run > anchor_length {
            anchor_start = index + 1 - run;
            anchor_length = run;
        }
    }
    let anchor: Vec<_> = pattern[anchor_start..anchor_start + anchor_length]
        .iter()
        .flatten()
        .copied()
        .collect();
    let mut found = None;
    let mut tail = Vec::new();
    let mut previous_end = 0;
    let end = module
        .address
        .checked_add(u64::from(module.size))
        .ok_or_else(|| RuntimeError::new("overflow", "Module range overflow."))?;
    for region in memory.regions(module.address, end, false, true)? {
        check_cancel(cancel)?;
        if region.address != previous_end {
            tail.clear();
        }
        let mut cursor = region.address;
        let end = region.address + region.size;
        while cursor < end {
            check_cancel(cancel)?;
            let count = (end - cursor).min(65_536) as usize;
            let block = memory.read(cursor, count).map_err(|error| RuntimeError::invalid(format!("The module could not be scanned completely; a unique signature cannot be confirmed. {}", error.message)))?;
            if block.len() != count {
                return Err(RuntimeError::invalid(
                    "The module scan returned an incomplete read. A unique signature cannot be confirmed.",
                ));
            }
            let base = cursor - tail.len() as u64;
            let mut data = std::mem::take(&mut tail);
            data.extend_from_slice(&block);
            if data.len() >= pattern.len() {
                let final_start = data.len() - pattern.len();
                let mut start = 0;
                while start <= final_start {
                    check_cancel(cancel)?;
                    let Some(hit) = data
                        [start + anchor_start..final_start + anchor_start + anchor_length]
                        .windows(anchor_length)
                        .position(|slice| slice == anchor)
                    else {
                        break;
                    };
                    let candidate = start + hit;
                    if pattern.iter().enumerate().all(|(index, byte)| {
                        byte.is_none_or(|byte| data[candidate + index] == byte)
                    }) {
                        let address = base + candidate as u64;
                        if found.is_some_and(|earlier| earlier != address) {
                            return Err(RuntimeError::invalid(
                                "The byte pattern matches multiple locations. Refine it before writing.",
                            ));
                        }
                        found = Some(address);
                    }
                    start = candidate + 1;
                }
            }
            let keep = (pattern.len() - 1).min(data.len());
            tail.extend_from_slice(&data[data.len() - keep..]);
            cursor += count as u64;
            previous_end = cursor;
        }
    }
    check_cancel(cancel)?;
    found.ok_or_else(|| RuntimeError::invalid("The byte pattern did not match this build."))
}
pub fn resolve(memory: &dyn Memory, recipe: &Value, cancel: &AtomicBool) -> Result<u64> {
    check_cancel(cancel)?;
    let kind = recipe["kind"].as_str().unwrap_or("Absolute");
    if !matches!(
        kind,
        "Absolute" | "ModuleOffset" | "PointerChain" | "Pattern" | "PatternPointerChain"
    ) {
        return Err(RuntimeError::argument(
            "The address recipe kind is not supported.",
        ));
    }
    let relative = recipe["patternRelative32"] == true;
    if relative && kind != "PatternPointerChain" {
        return Err(RuntimeError::argument(
            "Relative displacements require a pattern pointer recipe.",
        ));
    }
    if kind == "Absolute" {
        if recipe["sessionId"].as_str() != Some(memory.id()) {
            return Err(RuntimeError::invalid(
                "Absolute addresses are valid only in the session where they were discovered.",
            ));
        }
        let address = unsigned(&recipe["address"])?;
        memory.read(address, 1)?;
        return Ok(address);
    }
    let offsets = recipe["pointerOffsets"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("The recipe pointer offsets are missing."))?;
    if offsets.len() > 32
        || kind == "PointerChain" && offsets.is_empty()
        || kind == "PatternPointerChain" && offsets.is_empty() && !relative
    {
        return Err(RuntimeError::argument(
            "A pointer recipe needs 1–32 offsets; relative pattern recipes accept zero offsets.",
        ));
    }
    let modules = memory.modules()?;
    let module = find_module(&modules, recipe["module"].as_str().unwrap_or(""))?;
    let mut address = if matches!(kind, "Pattern" | "PatternPointerChain") {
        let found = unique_pattern(
            memory,
            module,
            recipe["pattern"].as_str().unwrap_or(""),
            cancel,
        )?;
        let address = add_offset(found, recipe["patternOffset"].as_i64().unwrap_or(0))?;
        if relative {
            check_cancel(cancel)?;
            let value = memory.read(address, 4)?;
            let displacement = i32::from_le_bytes(value[..4].try_into().unwrap());
            add_offset(
                address
                    .checked_add(4)
                    .ok_or_else(|| RuntimeError::new("overflow", "Address overflow."))?,
                i64::from(displacement),
            )?
        } else {
            address
        }
    } else {
        add_offset(module.address, recipe["offset"].as_i64().unwrap_or(0))?
    };
    if matches!(kind, "PointerChain" | "PatternPointerChain") {
        for offset in offsets {
            check_cancel(cancel)?;
            let data = memory.read(address, memory.pointer_size())?;
            let pointer = if memory.pointer_size() == 4 {
                u64::from(u32::from_le_bytes(data[..4].try_into().unwrap()))
            } else {
                u64::from_le_bytes(data[..8].try_into().unwrap())
            };
            if pointer == 0 {
                return Err(RuntimeError::invalid(
                    "The pointer path is currently unavailable (null pointer).",
                ));
            }
            address = add_offset(
                pointer,
                offset.as_i64().ok_or_else(|| {
                    RuntimeError::argument("A pointer offset is not a signed integer.")
                })?,
            )?;
        }
    }
    check_cancel(cancel)?;
    memory.read(address, 1)?;
    Ok(address)
}
pub fn kind_name(kind: NumberKind) -> &'static str {
    match kind {
        NumberKind::I8 => "Int8",
        NumberKind::U8 => "UInt8",
        NumberKind::I16 => "Int16",
        NumberKind::U16 => "UInt16",
        NumberKind::I32 => "Int32",
        NumberKind::U32 => "UInt32",
        NumberKind::I64 => "Int64",
        NumberKind::U64 => "UInt64",
        NumberKind::F32 => "Float32",
        NumberKind::F64 => "Float64",
        NumberKind::Bool => "Boolean",
    }
}
pub fn size(kind: NumberKind) -> usize {
    match kind {
        NumberKind::I8 | NumberKind::U8 | NumberKind::Bool => 1,
        NumberKind::I16 | NumberKind::U16 => 2,
        NumberKind::I32 | NumberKind::U32 | NumberKind::F32 => 4,
        _ => 8,
    }
}
pub fn decode(bytes: &[u8], kind: NumberKind) -> Result<Number> {
    if bytes.len() < size(kind) {
        return Err(RuntimeError::argument(
            "The numeric memory read is incomplete.",
        ));
    }
    Ok(match kind {
        NumberKind::I8 => Number::Signed(i128::from(bytes[0] as i8), kind),
        NumberKind::U8 => Number::Unsigned(u128::from(bytes[0]), kind),
        NumberKind::I16 => Number::Signed(
            i128::from(i16::from_le_bytes(bytes[..2].try_into().unwrap())),
            kind,
        ),
        NumberKind::U16 => Number::Unsigned(
            u128::from(u16::from_le_bytes(bytes[..2].try_into().unwrap())),
            kind,
        ),
        NumberKind::I32 => Number::Signed(
            i128::from(i32::from_le_bytes(bytes[..4].try_into().unwrap())),
            kind,
        ),
        NumberKind::U32 => Number::Unsigned(
            u128::from(u32::from_le_bytes(bytes[..4].try_into().unwrap())),
            kind,
        ),
        NumberKind::I64 => Number::Signed(
            i128::from(i64::from_le_bytes(bytes[..8].try_into().unwrap())),
            kind,
        ),
        NumberKind::U64 => Number::Unsigned(
            u128::from(u64::from_le_bytes(bytes[..8].try_into().unwrap())),
            kind,
        ),
        NumberKind::F32 => Number::Float(
            f64::from(f32::from_le_bytes(bytes[..4].try_into().unwrap())),
            kind,
        ),
        NumberKind::F64 => Number::Float(f64::from_le_bytes(bytes[..8].try_into().unwrap()), kind),
        NumberKind::Bool => Number::Bool(bytes[0] != 0),
    })
}
pub fn encode(value: &str, kind: NumberKind) -> Result<Vec<u8>> {
    // Memory scanning supports IEEE special values; helper arithmetic uses the stricter Number parser.
    let number = match kind {
        NumberKind::F32 | NumberKind::F64 => Number::Float(
            value
                .trim()
                .parse()
                .map_err(|_| RuntimeError::argument("Invalid floating-point value."))?,
            kind,
        ),
        _ => Number::with_kind(kind, value)?,
    };
    let bytes = match number {
        Number::Signed(value, _) => value.to_le_bytes().to_vec(),
        Number::Unsigned(value, _) => value.to_le_bytes().to_vec(),
        Number::Float(value, NumberKind::F32) => (value as f32).to_le_bytes().to_vec(),
        Number::Float(value, _) => value.to_le_bytes().to_vec(),
        Number::Bool(value) => vec![u8::from(value)],
    };
    Ok(bytes[..size(kind)].to_vec())
}
pub fn memory_value(address: u64, bytes: &[u8], kind: NumberKind) -> Result<Value> {
    Ok(json!({"address":address,"value":decode(bytes,kind)?.text(),"valueKind":kind_name(kind)}))
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::sync::Mutex;
    pub struct BufferMemory {
        pub bytes: Mutex<Vec<u8>>,
        pub base: u64,
        pub modules: Vec<Module>,
    }
    impl BufferMemory {
        pub fn new(bytes: Vec<u8>) -> Self {
            Self {
                modules: vec![Module {
                    name: "fixture.exe".into(),
                    path: "fixture.exe".into(),
                    address: 0x10000,
                    size: bytes.len() as u32,
                }],
                base: 0x10000,
                bytes: Mutex::new(bytes),
            }
        }
    }
    impl Memory for BufferMemory {
        fn id(&self) -> &str {
            "11111111-1111-4111-8111-111111111111"
        }
        fn pointer_size(&self) -> usize {
            8
        }
        fn read(&self, address: u64, count: usize) -> Result<Vec<u8>> {
            let bytes = self.bytes.lock().unwrap();
            let start = address
                .checked_sub(self.base)
                .ok_or_else(|| RuntimeError::invalid("outside buffer"))?
                as usize;
            bytes
                .get(start..start + count)
                .map(<[u8]>::to_vec)
                .ok_or_else(|| RuntimeError::invalid("outside buffer"))
        }
        fn write(&self, address: u64, data: &[u8]) -> Result<()> {
            let mut bytes = self.bytes.lock().unwrap();
            let start = (address - self.base) as usize;
            bytes[start..start + data.len()].copy_from_slice(data);
            Ok(())
        }
        fn modules(&self) -> Result<Vec<Module>> {
            Ok(self.modules.clone())
        }
        fn regions(&self, start: u64, end: u64, _: bool, _: bool) -> Result<Vec<Region>> {
            let first = start.max(self.base);
            let last = if end == 0 {
                self.base + self.bytes.lock().unwrap().len() as u64
            } else {
                end.min(self.base + self.bytes.lock().unwrap().len() as u64)
            };
            Ok(if first < last {
                vec![Region {
                    address: first,
                    size: last - first,
                    writable: true,
                }]
            } else {
                vec![]
            })
        }
    }
    #[test]
    fn pattern_spans_read_chunks_and_refuses_ambiguity() {
        let mut bytes = vec![0; 131_072];
        bytes[65_534..65_538].copy_from_slice(&[0x13, 0x37, 0x42, 0x99]);
        let memory = BufferMemory::new(bytes);
        let cancel = AtomicBool::new(false);
        assert_eq!(
            unique_pattern(&memory, &memory.modules[0], "13 37 ?? 99", &cancel).unwrap(),
            memory.base + 65_534
        );
        memory
            .write(memory.base + 100, &[0x13, 0x37, 0x42, 0x99])
            .unwrap();
        assert!(
            unique_pattern(&memory, &memory.modules[0], "13 37 ?? 99", &cancel)
                .unwrap_err()
                .message
                .contains("multiple")
        );
    }
    #[test]
    fn absolute_address_requires_exact_session() {
        let memory = BufferMemory::new(vec![0; 32]);
        let cancel = AtomicBool::new(false);
        assert!(
            resolve(
                &memory,
                &json!({"kind":"Absolute","address":memory.base,"sessionId":"stale"}),
                &cancel
            )
            .is_err()
        );
        assert_eq!(
            resolve(
                &memory,
                &json!({"kind":"Absolute","address":memory.base,"sessionId":memory.id()}),
                &cancel
            )
            .unwrap(),
            memory.base
        );
    }
    #[test]
    fn pointer_re_resolves_live_slot_and_checks_overflow() {
        let memory = BufferMemory::new(vec![0; 64]);
        memory
            .write(memory.base, &(memory.base + 16).to_le_bytes())
            .unwrap();
        let recipe =
            json!({"kind":"PointerChain","module":"fixture.exe","offset":0,"pointerOffsets":[4]});
        let cancel = AtomicBool::new(false);
        assert_eq!(
            resolve(&memory, &recipe, &cancel).unwrap(),
            memory.base + 20
        );
        memory
            .write(memory.base, &(memory.base + 32).to_le_bytes())
            .unwrap();
        assert_eq!(
            resolve(&memory, &recipe, &cancel).unwrap(),
            memory.base + 36
        );
        assert!(add_offset(0, -1).is_err());
    }
}
