use crate::{
    NumberKind, Result, RuntimeError,
    memory::{self, Memory, Module, Region},
};
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    sync::atomic::AtomicBool,
    time::{Duration, Instant},
};

pub fn create(memory: &dyn Memory, request: &Value, cancel: &AtomicBool) -> Result<Value> {
    if request["sessionId"].as_str() != Some(memory.id()) {
        return Err(RuntimeError::invalid(
            "The attachment changed. Create the signature again.",
        ));
    }
    memory::check_cancel(cancel)?;
    let bounded = Deadline {
        memory,
        until: Instant::now() + Duration::from_secs(3),
    };
    match capture(&bounded, request, cancel) {
        Ok(result) => Ok(result),
        Err(error) if error.kind == "cancelled" => Err(error),
        Err(error) if error.kind == "timeout" => Ok(
            json!({"recipe":null,"message":"Signature discovery reached its three-second limit; the existing recipe was retained.","sessionId":memory.id(),"value":null}),
        ),
        Err(error) => Ok(
            json!({"recipe":null,"message":format!("No verified portable signature: {}",error.message),"sessionId":memory.id(),"value":null}),
        ),
    }
}
struct Deadline<'a> {
    memory: &'a dyn Memory,
    until: Instant,
}
impl Deadline<'_> {
    fn check(&self) -> Result<()> {
        if Instant::now() >= self.until {
            Err(RuntimeError::new("timeout", "Signature deadline reached."))
        } else {
            Ok(())
        }
    }
}
impl Memory for Deadline<'_> {
    fn id(&self) -> &str {
        self.memory.id()
    }
    fn pointer_size(&self) -> usize {
        self.memory.pointer_size()
    }
    fn read(&self, address: u64, count: usize) -> Result<Vec<u8>> {
        self.check()?;
        self.memory.read(address, count)
    }
    fn write(&self, _: u64, _: &[u8]) -> Result<()> {
        Err(RuntimeError::invalid(
            "Signature creation never writes memory.",
        ))
    }
    fn modules(&self) -> Result<Vec<Module>> {
        self.check()?;
        self.memory.modules()
    }
    fn regions(&self, start: u64, end: u64, writable: bool, complete: bool) -> Result<Vec<Region>> {
        self.check()?;
        self.memory.regions(start, end, writable, complete)
    }
}
fn capture(memory: &dyn Memory, request: &Value, cancel: &AtomicBool) -> Result<Value> {
    let original = &request["recipe"];
    if !original.is_object() {
        return Err(RuntimeError::argument(
            "A known address recipe is required.",
        ));
    }
    let kind = NumberKind::parse(request["valueKind"].as_str().unwrap_or("Int32"))?;
    let size = memory::size(kind);
    let modules = memory.modules()?;
    let recipe_kind = original["kind"].as_str().unwrap_or("Absolute");
    let (module, root) = if recipe_kind == "Absolute" {
        if original["sessionId"].as_str() != Some(memory.id()) {
            return Err(RuntimeError::argument(
                "The raw address belongs to an earlier attachment.",
            ));
        }
        let address = crate::unsigned(&original["address"])?;
        let matches: Vec<_> = modules
            .iter()
            .filter(|module| contains(module, address, size))
            .collect();
        if matches.len() != 1 {
            return Err(RuntimeError::argument(
                "The value is outside a unique loaded module. Find a module-rooted pointer path first.",
            ));
        }
        (matches[0], address)
    } else {
        let module = memory::find_module(&modules, original["module"].as_str().unwrap_or(""))?;
        (
            module,
            if matches!(recipe_kind, "Pattern" | "PatternPointerChain") {
                module.address
            } else {
                memory::add_offset(module.address, original["offset"].as_i64().unwrap_or(0))?
            },
        )
    };
    if module.name.trim().is_empty()
        || module.name.contains(['/', '\\', ':'])
        || modules
            .iter()
            .filter(|other| other.name.eq_ignore_ascii_case(&module.name))
            .count()
            != 1
    {
        return Err(RuntimeError::argument(
            "The module basename is ambiguous; a machine-specific path cannot become a portable signature.",
        ));
    }
    let expected = memory::resolve(memory, original, cancel)?;
    if request["expectedAddress"]
        .as_u64()
        .is_some_and(|selected| selected != expected)
    {
        return Err(RuntimeError::invalid(
            "This recipe no longer reaches the selected value. Search again.",
        ));
    }
    if matches!(recipe_kind, "Pattern" | "PatternPointerChain") {
        let mut portable = original.clone();
        portable["module"] = json!(module.name);
        portable["address"] = json!(0);
        portable["sessionId"] = Value::Null;
        portable["offset"] = json!(0);
        if recipe_kind == "Pattern" {
            portable["pointerOffsets"] = json!([]);
        }
        if memory::resolve(memory, &portable, cancel)? != expected {
            return Err(RuntimeError::invalid(
                "The target moved during verification. Try again when the value is stable.",
            ));
        }
        return result(
            memory,
            Some(portable),
            "Existing signature resolved uniquely and the numeric value was readable. It will be checked again on use.",
            Some((expected, kind)),
        );
    }
    if !matches!(recipe_kind, "Absolute" | "ModuleOffset" | "PointerChain") {
        return Err(RuntimeError::argument(
            "This recipe cannot be converted to a signature.",
        ));
    }
    let pointer = recipe_kind == "PointerChain";
    let root_size = if pointer { memory.pointer_size() } else { size };
    if !contains(module, root, root_size) {
        return Err(RuntimeError::argument(
            "The value or pointer root is outside its module. A fixed offset into a heap is not portable.",
        ));
    }
    let first = root - (root - module.address).min(127);
    let last = root + (module.address + u64::from(module.size) - root).min(128);
    let (mut span_start, mut span_end) = (first, first);
    for region in memory.regions(first, last, false, true)? {
        memory::check_cancel(cancel)?;
        let start = first.max(region.address);
        let end = last.min(region.address + region.size);
        if end <= start {
            continue;
        }
        if start > span_end {
            if start > root {
                break;
            }
            span_start = start;
        }
        span_end = end;
        if span_end == last {
            break;
        }
    }
    if span_end < root + root_size as u64 {
        return Err(RuntimeError::invalid(
            "The complete value or pointer root must be inside contiguous readable module memory.",
        ));
    }
    let masked = if pointer {
        (span_end - root).min(8) as usize
    } else {
        size
    };
    let mut tried = HashSet::new();
    let mut last_failure = "No sufficiently distinctive surrounding bytes were found.";
    for size in [32, 48, 64, 96, 128] {
        memory::check_cancel(cancel)?;
        let size = (span_end - span_start).min(size) as usize;
        if !tried.insert(size) || size < masked + 16 {
            continue;
        }
        let before = (root - span_start).min(((size - masked) / 2) as u64);
        let start = (root - before).min(span_end - size as u64);
        let mask = (root - start) as usize;
        let bytes = memory.read(start, size)?;
        let fixed: Vec<_> = bytes
            .iter()
            .enumerate()
            .filter(|(index, _)| *index < mask || *index >= mask + masked)
            .map(|(_, byte)| *byte)
            .collect();
        if fixed.len() < 16
            || fixed.iter().copied().collect::<HashSet<_>>().len() < 6
            || fixed
                .iter()
                .filter(|byte| !matches!(**byte, 0 | 255))
                .count()
                < 8
        {
            continue;
        }
        let pattern = bytes
            .iter()
            .enumerate()
            .map(|(index, byte)| {
                if index >= mask && index < mask + masked {
                    "??".into()
                } else {
                    format!("{byte:02X}")
                }
            })
            .collect::<Vec<_>>()
            .join(" ");
        let recipe = json!({"kind":if pointer{"PatternPointerChain"}else{"Pattern"},"module":module.name,"pattern":pattern,"patternOffset":mask,"pointerOffsets":if pointer{original["pointerOffsets"].clone()}else{json!([])},"patternRelative32":false,"address":0,"offset":0,"sessionId":null});
        match memory::resolve(memory, &recipe, cancel) {
            Ok(actual) => {
                if actual != expected || memory::resolve(memory, original, cancel)? != expected {
                    return Err(RuntimeError::invalid(
                        "The target moved during signature verification. Try again when the value is stable.",
                    ));
                }
                return result(
                    memory,
                    Some(recipe),
                    "Created a unique signature with the value/root bytes wildcarded. It can follow relocated data while its surrounding layout remains recognizable.",
                    Some((actual, kind)),
                );
            }
            Err(error) if error.message.contains("matches multiple locations") => {
                last_failure = "The surrounding bytes match more than one location."
            }
            Err(error) => return Err(error),
        }
    }
    result(
        memory,
        None,
        &format!("{last_failure} The existing recipe was retained."),
        None,
    )
}
fn result(
    memory: &dyn Memory,
    recipe: Option<Value>,
    message: &str,
    value: Option<(u64, NumberKind)>,
) -> Result<Value> {
    let value = value
        .map(|(address, kind)| {
            memory
                .read(address, memory::size(kind))
                .and_then(|bytes| memory::decode(&bytes, kind))
                .map(|number| number.text())
        })
        .transpose()?;
    Ok(json!({"recipe":recipe,"message":message,"sessionId":memory.id(),"value":value}))
}
fn contains(module: &Module, address: u64, count: usize) -> bool {
    address >= module.address
        && count as u64 <= u64::from(module.size)
        && address - module.address <= u64::from(module.size) - count as u64
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::memory::tests::BufferMemory;
    #[test]
    fn generated_signature_masks_live_value_and_survives_its_change() {
        let mut seed = 0xA1234567u32;
        let mut bytes: Vec<_> = (0..512)
            .map(|_| {
                seed ^= seed << 13;
                seed ^= seed >> 17;
                seed ^= seed << 5;
                seed as u8
            })
            .collect();
        bytes[120..124].copy_from_slice(&100i32.to_le_bytes());
        let memory = BufferMemory::new(bytes);
        let request = json!({"sessionId":memory.id(),"valueKind":"Int32","recipe":{"kind":"ModuleOffset","module":"fixture.exe","offset":120,"pointerOffsets":[]}});
        let cancel = AtomicBool::new(false);
        let result = create(&memory, &request, &cancel).unwrap();
        assert!(!result["recipe"].is_null(), "{result}");
        memory
            .write(memory.base + 120, &731i32.to_le_bytes())
            .unwrap();
        assert_eq!(
            memory::resolve(&memory, &result["recipe"], &cancel).unwrap(),
            memory.base + 120
        );
    }
}
