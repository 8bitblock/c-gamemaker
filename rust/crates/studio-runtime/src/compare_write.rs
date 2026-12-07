//! A bounded, stopped-target compare/commit/rollback transaction. Failed writes
//! are never replayed, and cancellation cannot interrupt restoration.
use crate::{
    Result, RuntimeError,
    memory::{Memory, Module},
};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::time::{Duration, Instant};

#[derive(Clone, Debug)]
struct Range {
    address: u64,
    expected: Vec<u8>,
    replacement: Option<Vec<u8>>,
}
#[derive(Clone, Debug)]
struct Code {
    module: String,
    rva: u64,
    length: u64,
    sha: Option<String>,
}
fn parse(request: &Value) -> Result<(Vec<Range>, Vec<Code>)> {
    let entries = request["ranges"]
        .as_array()
        .filter(|items| (1..=64).contains(&items.len()))
        .ok_or_else(|| RuntimeError::argument("A compare-write needs 1–64 byte ranges."))?;
    let mut ranges = Vec::new();
    let mut total = 0usize;
    for entry in entries {
        let address = crate::unsigned(&entry["address"])?;
        let expected = bytes(&entry["expected"])?;
        if expected.is_empty()
            || expected.len() > 4096
            || address == 0
            || address >= 0x0000_8000_0000_0000
            || address
                .checked_add(expected.len() as u64)
                .is_none_or(|end| end > 0x0000_8000_0000_0000)
        {
            return Err(RuntimeError::argument(
                "Each compare range needs 1–4096 bytes within a valid user address span.",
            ));
        }
        total += expected.len();
        if total > 4096 {
            return Err(RuntimeError::argument(
                "A compare-write may inspect at most 4096 total bytes.",
            ));
        }
        let replacement = if entry["replacement"].is_null() {
            None
        } else {
            Some(bytes(&entry["replacement"])?)
        };
        if replacement
            .as_ref()
            .is_some_and(|bytes| bytes.len() != expected.len())
        {
            return Err(RuntimeError::argument(
                "Replacement bytes must have exactly the expected length; storage cannot be resized.",
            ));
        }
        ranges.push(Range {
            address,
            expected,
            replacement,
        });
    }
    if !ranges.iter().any(|range| range.replacement.is_some()) {
        return Err(RuntimeError::argument(
            "A compare-write needs at least one replacement range.",
        ));
    }
    for (index, first) in ranges.iter().enumerate() {
        for second in &ranges[index + 1..] {
            let start = first.address.max(second.address);
            let end = (first.address + first.expected.len() as u64)
                .min(second.address + second.expected.len() as u64);
            if start >= end {
                continue;
            }
            if first.replacement.is_some() && second.replacement.is_some() {
                return Err(RuntimeError::argument(
                    "Replacement ranges must not overlap.",
                ));
            }
            let length = (end - start) as usize;
            let a = (start - first.address) as usize;
            let b = (start - second.address) as usize;
            if first.expected[a..a + length] != second.expected[b..b + length] {
                return Err(RuntimeError::argument(
                    "Overlapping guards and replacements must agree on all expected bytes.",
                ));
            }
        }
    }
    let code = if request["forbiddenCodeRanges"].is_null() {
        Vec::new()
    } else {
        request["forbiddenCodeRanges"]
            .as_array()
            .filter(|items| items.len() <= 64)
            .ok_or_else(|| RuntimeError::argument("At most 64 protected code ranges are allowed."))?
            .clone()
    };
    let mut result = Vec::new();
    let mut hashed = 0u64;
    for item in code {
        let module = item["module"].as_str().unwrap_or("");
        let rva = item["rva"].as_u64().unwrap_or(u64::MAX);
        let length = item["length"].as_u64().unwrap_or(0);
        if module.trim().is_empty()
            || module.len() > 256
            || module.contains(['/', '\\', ':'])
            || module.chars().any(char::is_control)
            || length == 0
            || rva
                .checked_add(length)
                .is_none_or(|end| end > 0x1_0000_0000)
        {
            return Err(RuntimeError::argument(
                "A protected code range requires a module basename and a valid nonempty RVA span.",
            ));
        }
        let sha = if item["expectedSha256"].is_null() {
            None
        } else {
            let hash = item["expectedSha256"].as_str().unwrap_or("");
            if hash.len() != 64 || !hash.bytes().all(|byte| byte.is_ascii_hexdigit()) {
                return Err(RuntimeError::argument(
                    "A protected code hash must contain exactly 64 hexadecimal characters.",
                ));
            }
            hashed += length;
            if hashed > 1024 * 1024 {
                return Err(RuntimeError::argument(
                    "Protected code hashes may cover at most 1 MiB in total.",
                ));
            }
            Some(hash.into())
        };
        result.push(Code {
            module: module.into(),
            rva,
            length,
            sha,
        });
    }
    Ok((ranges, result))
}
fn bytes(value: &Value) -> Result<Vec<u8>> {
    let text = value.as_str().ok_or_else(|| {
        RuntimeError::argument("Compare bytes must use the binary wire encoding.")
    })?;
    if text.len() > 5500 {
        return Err(RuntimeError::argument(
            "Compare bytes exceed their size limit.",
        ));
    }
    STANDARD
        .decode(text)
        .map_err(|_| RuntimeError::argument("Compare bytes have invalid binary encoding."))
}
pub fn validate(request: &Value) -> Result<()> {
    parse(request).map(|_| ())
}
trait CompareMemory {
    fn read(&self, address: u64, count: usize) -> Result<Vec<u8>>;
    fn validate_write(&self, address: u64, count: usize) -> Result<()>;
    fn write(&self, address: u64, bytes: &[u8]) -> Result<()>;
}
fn result(session: &str, outcome: &str, message: impl Into<String>) -> Value {
    json!({"outcome":outcome,"message":message.into(),"sessionId":session,"applied":outcome=="Applied","uncertain":outcome=="Uncertain"})
}
fn commit(
    memory: &dyn CompareMemory,
    ranges: &[Range],
    session: &str,
    authorized: impl Fn() -> bool,
) -> Value {
    let mut patches = Vec::new();
    for range in ranges {
        if !authorized() {
            return result(
                session,
                "NotApplied",
                "The operation is no longer authorized; no changes applied.",
            );
        }
        let prepared = (|| {
            let original = memory.read(range.address, range.expected.len())?;
            if original != range.expected {
                return Err(RuntimeError::invalid(format!(
                    "Expected bytes changed at 0x{:X}; no changes applied.",
                    range.address
                )));
            }
            if let Some(replacement) = &range.replacement {
                memory.validate_write(range.address, replacement.len())?;
                patches.push((range, original));
            }
            Ok(())
        })();
        if let Err(error) = prepared {
            return result(
                session,
                "NotApplied",
                format!("Preflight failed; no changes applied: {}", error.message),
            );
        }
    }
    if !authorized() {
        return result(
            session,
            "NotApplied",
            "The operation is no longer authorized; no changes applied.",
        );
    }
    let mut attempted = 0;
    let applied = (|| {
        for (range, _) in &patches {
            attempted += 1;
            memory.write(range.address, range.replacement.as_ref().unwrap())?;
        }
        for (range, _) in &patches {
            let expected = range.replacement.as_ref().unwrap();
            if memory.read(range.address, expected.len())? != *expected {
                return Err(RuntimeError::invalid(format!(
                    "Read-back differed at 0x{:X}.",
                    range.address
                )));
            }
        }
        Ok(())
    })();
    match applied {
        Ok(()) => result(
            session,
            "Applied",
            "All replacements were applied and read back while the target was stopped.",
        ),
        Err(error) => {
            for (range, original) in patches[..attempted].iter().rev() {
                let _ = memory.write(range.address, original);
            }
            let restored = patches[..attempted].iter().all(|(range, original)| {
                memory
                    .read(range.address, original.len())
                    .is_ok_and(|bytes| bytes == *original)
            });
            result(
                session,
                if restored { "RolledBack" } else { "Uncertain" },
                format!(
                    "{} {}",
                    if restored {
                        "The write failed; original bytes were restored and verified. Do not automatically retry."
                    } else {
                        "The write failed and restoration could not be verified. Target state is uncertain; do not retry."
                    },
                    error.message
                ),
            )
        }
    }
}
#[cfg(windows)]
impl CompareMemory for crate::windows::ProcessMemory {
    fn read(&self, address: u64, count: usize) -> Result<Vec<u8>> {
        Memory::read(self, address, count)
    }
    fn validate_write(&self, address: u64, count: usize) -> Result<()> {
        self.require_data(address, count)
    }
    fn write(&self, address: u64, bytes: &[u8]) -> Result<()> {
        Memory::write(self, address, bytes)
    }
}
fn absolute(code: &[Code], modules: &[Module]) -> Result<Vec<(u64, u64)>> {
    code.iter().map(|range|{let items=modules.iter().filter(|module|module.name.eq_ignore_ascii_case(&range.module)).collect::<Vec<_>>();if items.len()!=1||range.rva+range.length>u64::from(items[0].size){return Err(RuntimeError::invalid("A protected code range is absent, ambiguous, or outside its loaded module; no changes applied."));}let start=items[0].address.checked_add(range.rva).ok_or_else(||RuntimeError::invalid("Protected code address overflow."))?;Ok((start,start.checked_add(range.length).ok_or_else(||RuntimeError::invalid("Protected code address overflow."))?))}).collect()
}
#[cfg(windows)]
pub fn execute(memory: &crate::windows::ProcessMemory, request: &Value) -> Result<Value> {
    let (ranges, code) = parse(request)?;
    memory.check(request["sessionId"].as_str())?;
    if !memory.can_write || memory.paused() {
        return Err(RuntimeError::invalid(
            "Compare-write is unavailable while writes are paused or the process is read-only.",
        ));
    }
    let start = Instant::now();
    let verification = (|| {
        let spans = absolute(&code, &memory.modules()?)?;
        for (range, (address, _)) in code.iter().zip(&spans) {
            if let Some(expected) = &range.sha {
                let mut digest = Sha256::new();
                let mut offset = 0;
                while offset < range.length {
                    crate::transactions::check_cancelled()?;
                    if start.elapsed() > Duration::from_secs(8) {
                        return Err(RuntimeError::invalid(
                            "Code verification exceeded its time budget; no changes applied.",
                        ));
                    }
                    let count = 65536.min((range.length - offset) as usize);
                    digest.update(Memory::read(memory, address + offset, count)?);
                    offset += count as u64;
                }
                let hash = format!("{:X}", digest.finalize());
                if !hash.eq_ignore_ascii_case(expected) {
                    return Err(RuntimeError::invalid(format!(
                        "Loaded code bytes changed in {} at RVA 0x{:X}; no changes applied.",
                        range.module, range.rva
                    )));
                }
            }
        }
        quiescence(memory, &spans)
    })();
    if let Err(error) = verification {
        return Ok(result(memory.id(), "NotApplied", error.message));
    }
    Ok(commit(memory, &ranges, memory.id(), || {
        start.elapsed() < Duration::from_secs(10)
            && memory.alive()
            && !crate::transactions::cancelled()
    }))
}
fn contains(address: u64, spans: &[(u64, u64)]) -> bool {
    spans
        .iter()
        .any(|(start, end)| address >= *start && address <= *end)
}
#[cfg(windows)]
fn quiescence(memory: &crate::windows::ProcessMemory, spans: &[(u64, u64)]) -> Result<()> {
    if spans.is_empty() {
        return Ok(());
    }
    if memory.pointer_size() != 8 {
        return Err(RuntimeError::invalid(
            "Thread quiescence requires an x64 target; no changes applied.",
        ));
    }
    use crate::windows::Handle;
    use windows_sys::Win32::{
        Foundation::*,
        System::{Diagnostics::ToolHelp::*, Threading::*},
    };
    let snapshot = Handle(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0) });
    if snapshot.0 == INVALID_HANDLE_VALUE {
        return Err(crate::windows::error("Unable to enumerate target threads"));
    }
    let mut entry = THREADENTRY32 {
        dwSize: std::mem::size_of::<THREADENTRY32>() as u32,
        ..Default::default()
    };
    let mut more = unsafe { Thread32First(snapshot.0, &mut entry) };
    let mut ids = Vec::new();
    while more != 0 {
        if entry.th32OwnerProcessID == memory.process_id {
            ids.push(entry.th32ThreadID);
        }
        more = unsafe { Thread32Next(snapshot.0, &mut entry) };
    }
    if ids.is_empty() || ids.len() > 256 {
        return Err(RuntimeError::invalid(
            "The complete target thread set exceeds the inspection bound; no changes applied.",
        ));
    }
    let started = Instant::now();
    let mut total = 0;
    #[repr(C, align(16))]
    struct Context([u8; 1232]);
    #[repr(C)]
    #[derive(Default)]
    struct Basic {
        exit_status: isize,
        teb: usize,
        process: usize,
        thread: usize,
        affinity: usize,
        priority: i32,
        base_priority: i32,
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetThreadContext(thread: HANDLE, context: *mut std::ffi::c_void) -> i32;
    }
    #[link(name = "ntdll")]
    unsafe extern "system" {
        fn NtQueryInformationThread(
            thread: HANDLE,
            kind: u32,
            info: *mut Basic,
            size: u32,
            returned: *mut u32,
        ) -> i32;
    }
    for id in ids {
        if started.elapsed() > Duration::from_secs(2) {
            return Err(RuntimeError::invalid(
                "Thread inspection exceeded its two-second bound; no changes applied.",
            ));
        }
        let thread =
            Handle(unsafe { OpenThread(THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION, 0, id) });
        if thread.0.is_null() || unsafe { GetProcessIdOfThread(thread.0) } != memory.process_id {
            return Err(RuntimeError::invalid(
                "A target thread identity could not be inspected; no changes applied.",
            ));
        }
        let mut context = Context([0; 1232]);
        context.0[48..52].copy_from_slice(&0x0010_0001u32.to_le_bytes());
        if unsafe { GetThreadContext(thread.0, context.0.as_mut_ptr().cast()) } == 0 {
            return Err(RuntimeError::invalid(
                "A stopped thread context is unavailable; no changes applied.",
            ));
        }
        let sp = u64::from_le_bytes(context.0[152..160].try_into().unwrap());
        let ip = u64::from_le_bytes(context.0[248..256].try_into().unwrap());
        if contains(ip, spans) {
            return Err(RuntimeError::invalid(
                "A game value reader or writer is in progress; no changes applied. Activate again after it finishes.",
            ));
        }
        let mut basic = Basic::default();
        if unsafe {
            NtQueryInformationThread(
                thread.0,
                0,
                &mut basic,
                std::mem::size_of::<Basic>() as u32,
                std::ptr::null_mut(),
            )
        } != 0
            || basic.teb == 0
        {
            return Err(RuntimeError::invalid(
                "The thread stack bounds could not be established; no changes applied.",
            ));
        }
        let tib = Memory::read(memory, basic.teb as u64 + 8, 48)?;
        let word = |offset| u64::from_le_bytes(tib[offset..offset + 8].try_into().unwrap());
        if word(40) != basic.teb as u64 {
            return Err(RuntimeError::invalid(
                "The native thread information block is inconsistent; no changes applied.",
            ));
        }
        if word(24) >= 65536 {
            return Err(RuntimeError::invalid(
                "A thread has fiber state with potentially uninspected stacks; no changes applied.",
            ));
        }
        let (base, limit) = (word(0), word(8));
        if sp & 7 != 0
            || sp < limit
            || sp >= base
            || base - sp > 2 * 1024 * 1024
            || base > 0x0000_8000_0000_0000
        {
            return Err(RuntimeError::invalid(
                "A thread uses unsupported or oversized stack bounds; no changes applied.",
            ));
        }
        let size = (base - sp) as usize;
        total += size;
        if total > 16 * 1024 * 1024 {
            return Err(RuntimeError::invalid(
                "The total active stack inspection bound was exceeded; no changes applied.",
            ));
        }
        for offset in (0..size).step_by(65536) {
            if started.elapsed() > Duration::from_secs(2) {
                return Err(RuntimeError::invalid(
                    "Thread inspection exceeded its two-second bound; no changes applied.",
                ));
            }
            let bytes = Memory::read(memory, sp + offset as u64, 65536.min(size - offset))?;
            if bytes
                .chunks_exact(8)
                .any(|word| contains(u64::from_le_bytes(word.try_into().unwrap()), spans))
            {
                return Err(RuntimeError::invalid(
                    "A possible game value operation remains on a thread stack; no changes applied. Activate again after it finishes.",
                ));
            }
        }
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::{Cell, RefCell};
    struct Fake {
        bytes: RefCell<Vec<u8>>,
        writes: Cell<usize>,
        fail: usize,
        restore_fails: bool,
    }
    impl CompareMemory for Fake {
        fn read(&self, address: u64, count: usize) -> Result<Vec<u8>> {
            Ok(self.bytes.borrow()[address as usize..address as usize + count].to_vec())
        }
        fn validate_write(&self, _: u64, _: usize) -> Result<()> {
            Ok(())
        }
        fn write(&self, address: u64, bytes: &[u8]) -> Result<()> {
            let writes = self.writes.get() + 1;
            self.writes.set(writes);
            self.bytes.borrow_mut()[address as usize..address as usize + bytes.len()]
                .copy_from_slice(bytes);
            if writes == self.fail || (self.restore_fails && writes > self.fail) {
                if self.restore_fails && writes > self.fail {
                    self.bytes.borrow_mut()[address as usize] = 99;
                }
                Err(RuntimeError::invalid("Partial simulated write."))
            } else {
                Ok(())
            }
        }
    }
    #[test]
    fn comparison_preflights_all_ranges_and_rolls_back_attempted_partial_writes() {
        let ranges = vec![
            Range {
                address: 1,
                expected: vec![1],
                replacement: Some(vec![9]),
            },
            Range {
                address: 2,
                expected: vec![2],
                replacement: Some(vec![8]),
            },
        ];
        let memory = Fake {
            bytes: RefCell::new(vec![0, 1, 2]),
            writes: Cell::new(0),
            fail: 2,
            restore_fails: false,
        };
        let response = commit(&memory, &ranges, "identity", || true);
        assert_eq!(response["outcome"], "RolledBack");
        assert_eq!(*memory.bytes.borrow(), vec![0, 1, 2]);
        assert_eq!(memory.writes.get(), 4);
        memory.bytes.borrow_mut()[2] = 3;
        assert_eq!(
            commit(&memory, &ranges, "identity", || true)["outcome"],
            "NotApplied"
        );
        assert_eq!(memory.writes.get(), 4);
    }
    #[test]
    fn unverified_restoration_is_uncertain_and_conflicting_overlaps_are_rejected() {
        let ranges = vec![Range {
            address: 1,
            expected: vec![1],
            replacement: Some(vec![9]),
        }];
        let memory = Fake {
            bytes: RefCell::new(vec![0, 1]),
            writes: Cell::new(0),
            fail: 1,
            restore_fails: true,
        };
        assert_eq!(
            commit(&memory, &ranges, "identity", || true)["outcome"],
            "Uncertain"
        );
        let request = json!({"ranges":[{"address":1,"expected":"AQI=","replacement":"AwQ="},{"address":2,"expected":"Aw=="}]});
        assert!(parse(&request).is_err());
        assert!(contains(20, &[(10, 20)]));
        assert!(!contains(21, &[(10, 20)]));
    }
}
