use crate::{
    Result, RuntimeError,
    memory::{self, Memory, Module, Region},
    scanner::EventSink,
};
use serde_json::{Value, json};
use std::{
    collections::{HashSet, VecDeque},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::JoinHandle,
    time::{Duration, Instant},
};
struct Job {
    cancel: Arc<AtomicBool>,
    thread: JoinHandle<()>,
}
pub struct PointerSearcher {
    state: Arc<Mutex<Value>>,
    job: Mutex<Option<Job>>,
    sink: EventSink,
}
fn empty() -> Value {
    json!({"searchId":null,"sessionId":null,"targetAddress":0,"state":"idle","running":false,"bytesScanned":0,"indexedPointers":0,"total":0,"truncated":false,"unreadableBytes":0,"candidates":[],"error":null})
}
impl PointerSearcher {
    pub fn new(sink: EventSink) -> Self {
        Self {
            state: Arc::new(Mutex::new(empty())),
            job: Mutex::new(None),
            sink,
        }
    }
    pub fn start(&self, memory: Arc<dyn Memory>, request: Value, rescan: bool) -> Result<Value> {
        let target = crate::unsigned(&request["targetAddress"])?;
        if request["sessionId"].as_str() != Some(memory.id())
            || target == 0
            || memory.read(target, 1).is_err()
        {
            return Err(RuntimeError::invalid(
                "This address belongs to a different session or is unreadable. Select a value from the current scan.",
            ));
        }
        let seconds = request["timeoutSeconds"]
            .as_u64()
            .unwrap_or(if rescan { 10 } else { 20 });
        if !(1..=60).contains(&seconds) {
            return Err(RuntimeError::argument(
                "Search duration must be between 1 and 60 seconds.",
            ));
        }
        if rescan {
            let recipes = request["recipes"]
                .as_array()
                .filter(|recipes| (1..=500).contains(&recipes.len()))
                .ok_or_else(|| {
                    RuntimeError::argument("Supply between 1 and 500 saved candidates to rescan.")
                })?;
            for recipe in recipes {
                validate_candidate(recipe)?;
            }
        } else {
            for (key, default, min, max) in [
                ("maximumDepth", 3, 1, 4),
                ("maximumOffset", 2048, 0, 4096),
                ("maximumBytes", 128 * 1024 * 1024, 4096, 512 * 1024 * 1024),
                ("maximumResults", 100, 1, 500),
            ] {
                let value = request.get(key).and_then(Value::as_u64).unwrap_or(default);
                if !(min..=max).contains(&value)
                    || request[key].as_i64().is_some_and(|value| value < 0)
                {
                    return Err(RuntimeError::argument(format!(
                        "{key} must be between {min} and {max}."
                    )));
                }
            }
            let start = request["startAddress"].as_u64().unwrap_or(0);
            let end = request["endAddress"].as_u64().unwrap_or(0);
            if end != 0 && end <= start {
                return Err(RuntimeError::argument(
                    "The end address must follow the start address.",
                ));
            }
        }
        let mut job = self
            .job
            .lock()
            .map_err(|_| RuntimeError::invalid("The pointer search was interrupted."))?;
        stop(&mut job);
        let id = uuid::Uuid::new_v4().to_string();
        let mut snapshot = empty();
        snapshot["searchId"] = json!(id);
        snapshot["sessionId"] = json!(memory.id());
        snapshot["targetAddress"] = json!(target);
        snapshot["state"] = json!(if rescan { "rescan" } else { "indexing" });
        snapshot["running"] = json!(true);
        *self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The pointer search was interrupted."))? = snapshot;
        let state = self.state.clone();
        let sink = self.sink.clone();
        let worker_id = id.clone();
        let cancel = Arc::new(AtomicBool::new(false));
        let worker_cancel = cancel.clone();
        let session = memory.id().to_owned();
        let thread = std::thread::spawn(move || {
            let mut search = Search {
                memory: memory.as_ref(),
                request: &request,
                cancel: &worker_cancel,
                deadline: Instant::now() + Duration::from_secs(seconds),
                target,
                found: Vec::new(),
                scanned: 0,
                indexed: 0,
                unreadable: 0,
                truncated: false,
            };
            let result = if rescan {
                search.rescan()
            } else {
                search.run(&state, &sink, &worker_id)
            };
            let (status, error) = match result {
                Ok(()) => ("completed", None),
                Err(error) if error.kind == "cancelled" => ("cancelled", None),
                Err(error) if error.kind == "limit" => {
                    search.truncated = true;
                    ("completed", Some(error.message))
                }
                Err(error) => ("failed", Some(error.message)),
            };
            search.publish(&state, &sink, &worker_id, status, error);
        });
        *job = Some(Job { cancel, thread });
        Ok(json!({"searchId":id,"sessionId":session}))
    }
    pub fn results(&self, request: &Value) -> Result<Value> {
        let offset = request["offset"].as_u64().unwrap_or(0) as usize;
        let count = request["count"].as_u64().unwrap_or(100) as usize;
        if request["offset"].as_i64().is_some_and(|value| value < 0) || !(1..=500).contains(&count)
        {
            return Err(RuntimeError::argument(
                "Use a nonnegative offset and a result count between 1 and 500.",
            ));
        }
        let mut state = self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The pointer search was interrupted."))?
            .clone();
        if !request["searchId"].is_null() && request["searchId"] != state["searchId"] {
            return Err(RuntimeError::invalid(
                "This pointer search has been replaced. Refresh its status.",
            ));
        }
        state["candidates"] = json!(
            state["candidates"]
                .as_array()
                .unwrap()
                .iter()
                .skip(offset)
                .take(count)
                .cloned()
                .collect::<Vec<_>>()
        );
        Ok(state)
    }
    pub fn cancel(&self, request: &Value) -> bool {
        let Ok(mut job) = self.job.lock() else {
            return false;
        };
        let running = if let Ok(state) = self.state.lock() {
            if !request["searchId"].is_null() && request["searchId"] != state["searchId"]
                || !request["sessionId"].is_null() && request["sessionId"] != state["sessionId"]
            {
                return false;
            }
            state["running"] == true
        } else {
            false
        };
        stop(&mut job);
        running
    }
    pub fn reset(&self) {
        self.cancel(&Value::Null);
        if let Ok(mut state) = self.state.lock() {
            *state = empty();
        }
    }
}
impl Drop for PointerSearcher {
    fn drop(&mut self) {
        self.reset();
    }
}
fn stop(job: &mut Option<Job>) {
    if let Some(job) = job.take() {
        job.cancel.store(true, Ordering::Release);
        let _ = job.thread.join();
    }
}
struct Search<'a> {
    memory: &'a dyn Memory,
    request: &'a Value,
    cancel: &'a AtomicBool,
    deadline: Instant,
    target: u64,
    found: Vec<Value>,
    scanned: u64,
    indexed: usize,
    unreadable: u64,
    truncated: bool,
}
impl Search<'_> {
    fn check(&self) -> Result<()> {
        memory::check_cancel(self.cancel)?;
        if Instant::now() >= self.deadline {
            return Err(RuntimeError::new(
                "limit",
                "Time limit reached; search is incomplete.",
            ));
        }
        Ok(())
    }
    fn publish(
        &self,
        state: &Mutex<Value>,
        sink: &EventSink,
        id: &str,
        status: &str,
        error: Option<String>,
    ) {
        let event = if let Ok(mut state) = state.lock() {
            if state["searchId"] != id {
                return;
            }
            state["state"] = json!(status);
            state["running"] = json!(matches!(status, "indexing" | "searching" | "rescan"));
            state["bytesScanned"] = json!(self.scanned);
            state["indexedPointers"] = json!(self.indexed);
            state["total"] = json!(self.found.len());
            state["truncated"] = json!(self.truncated);
            state["unreadableBytes"] = json!(self.unreadable);
            state["candidates"] = json!(self.found);
            state["error"] = json!(error);
            let mut event = state.clone();
            event["candidates"] = json!([]);
            event
        } else {
            return;
        };
        sink("pointer.progress", event)
    }
    fn resolves(&self, modules: &[Module], recipe: &Value) -> bool {
        let name = recipe["module"].as_str().unwrap_or("");
        let Ok(module) = memory::find_module(modules, name) else {
            return false;
        };
        let offset = recipe["offset"].as_i64().unwrap_or(-1);
        offset >= 0
            && (offset as u64) < u64::from(module.size)
            && memory::resolve(self.memory, recipe, self.cancel)
                .is_ok_and(|address| address == self.target)
    }
    fn rescan(&mut self) -> Result<()> {
        let modules = self.memory.modules()?;
        let mut identities = HashSet::new();
        for recipe in self.request["recipes"].as_array().unwrap() {
            self.check()?;
            let mut recipe = recipe.clone();
            recipe["sessionId"] = Value::Null;
            if identities.insert(identity(&recipe)) && self.resolves(&modules, &recipe) {
                self.found.push(candidate(recipe, self.target));
            }
        }
        Ok(())
    }
    fn run(&mut self, state: &Mutex<Value>, sink: &EventSink, id: &str) -> Result<()> {
        let depth = self.request["maximumDepth"].as_u64().unwrap_or(3) as usize;
        let offset = self.request["maximumOffset"].as_u64().unwrap_or(2048);
        let budget = self.request["maximumBytes"]
            .as_u64()
            .unwrap_or(128 * 1024 * 1024);
        let maximum = self.request["maximumResults"].as_u64().unwrap_or(100) as usize;
        let mut modules = self.memory.modules()?;
        modules.sort_by_key(|module| module.address);
        let mut regions = self.memory.regions(
            self.request["startAddress"].as_u64().unwrap_or(0),
            self.request["endAddress"].as_u64().unwrap_or(0),
            false,
            false,
        )?;
        if regions.len() > 100_000 {
            regions.truncate(100_000);
            self.truncated = true;
        }
        if let Some(module) = owner(&modules, self.target) {
            let recipe = recipe(&modules, module, self.target, vec![]);
            if self.resolves(&modules, &recipe) {
                self.found.push(candidate(recipe, self.target));
            }
        }
        if self.found.len() >= maximum {
            self.truncated = true;
            return Ok(());
        }
        let mut reachable = vec![(self.target.saturating_sub(offset), self.target + 1)];
        if depth > 1 {
            reachable.extend(regions.iter().map(|region| {
                (
                    region.address.saturating_sub(offset),
                    region.address + region.size,
                )
            }));
        }
        reachable.sort_unstable();
        let mut ranges: Vec<(u64, u64)> = Vec::new();
        for range in reachable {
            if let Some(last) = ranges.last_mut()
                && range.0 <= last.1
            {
                last.1 = last.1.max(range.1);
            } else {
                ranges.push(range);
            }
        }
        let mut primary = Vec::new();
        let mut other = Vec::new();
        for region in regions {
            self.check()?;
            let mut cursor = region.address;
            let end = region.address + region.size;
            for module in &modules {
                let module_end = module.address + u64::from(module.size);
                if module_end <= cursor || module.address >= end {
                    continue;
                }
                if cursor < module.address {
                    other.push(Region {
                        address: cursor,
                        size: module.address - cursor,
                        writable: region.writable,
                    });
                }
                let start = cursor.max(module.address);
                let stop = end.min(module_end);
                primary.push(Region {
                    address: start,
                    size: stop - start,
                    writable: region.writable,
                });
                cursor = stop;
            }
            if cursor < end {
                other.push(Region {
                    address: cursor,
                    size: end - cursor,
                    writable: region.writable,
                });
            }
        }
        primary.extend(other);
        let mut index: Vec<(u64, u64)> = Vec::new();
        let size = self.memory.pointer_size();
        let max_address = if size == 4 {
            0x1_0000_0000
        } else {
            0x0000_8000_0000_0000
        };
        let mut update = Instant::now();
        for region in primary {
            let mut cursor = region.address;
            let end = region.address + region.size;
            while cursor < end {
                self.check()?;
                if self.scanned >= budget {
                    self.truncated = true;
                    break;
                }
                let mut count = (65_536 - cursor % size as u64)
                    .min(end - cursor)
                    .min(budget - self.scanned) as usize;
                let bytes = match self.memory.read(cursor, count) {
                    Ok(bytes) => bytes,
                    Err(_) => {
                        count = count.min((4096 - cursor % 4096) as usize);
                        match self.memory.read(cursor, count) {
                            Ok(bytes) => bytes,
                            Err(_) => {
                                self.scanned += count as u64;
                                self.unreadable += count as u64;
                                cursor += count as u64;
                                continue;
                            }
                        }
                    }
                };
                let first = ((size as u64 - cursor % size as u64) % size as u64) as usize;
                for position in (first..bytes.len().saturating_sub(size - 1)).step_by(size) {
                    if position & 4095 == 0 {
                        self.check()?;
                    }
                    let value = if size == 4 {
                        u64::from(u32::from_le_bytes(
                            bytes[position..position + 4].try_into().unwrap(),
                        ))
                    } else {
                        u64::from_le_bytes(bytes[position..position + 8].try_into().unwrap())
                    };
                    let range = ranges.partition_point(|range| range.0 <= value);
                    if value >= 0x10000
                        && value < max_address
                        && range > 0
                        && value < ranges[range - 1].1
                    {
                        index.push((value, cursor + position as u64));
                        if index.len() == 2_000_000 {
                            self.truncated = true;
                            break;
                        }
                    }
                }
                self.scanned += count as u64;
                cursor += count as u64;
                self.indexed = index.len();
                if update.elapsed().as_millis() >= 200 {
                    self.publish(state, sink, id, "indexing", None);
                    update = Instant::now();
                }
                if index.len() == 2_000_000 {
                    break;
                }
            }
            if self.scanned >= budget || index.len() == 2_000_000 {
                self.truncated = true;
                break;
            }
        }
        // Chunked sort/merge keeps cancellation bounded without panicking inside a comparator.
        for chunk in index.chunks_mut(8192) {
            self.check()?;
            chunk.sort_unstable();
        }
        let mut width = 8192;
        while width < index.len() {
            self.check()?;
            let mut merged = Vec::with_capacity(index.len());
            for chunk in index.chunks(width * 2) {
                self.check()?;
                let (a, b) = chunk.split_at(width.min(chunk.len()));
                let (mut left, mut right) = (0, 0);
                while left < a.len() && right < b.len() {
                    if merged.len() & 8191 == 0 {
                        self.check()?;
                    }
                    if a[left] <= b[right] {
                        merged.push(a[left]);
                        left += 1;
                    } else {
                        merged.push(b[right]);
                        right += 1;
                    }
                }
                merged.extend_from_slice(&a[left..]);
                merged.extend_from_slice(&b[right..]);
            }
            index = merged;
            width *= 2;
        }
        let mut pending = VecDeque::from([(self.target, Vec::<i64>::new(), vec![self.target])]);
        let mut enqueued = 1;
        let mut identities: HashSet<_> = self
            .found
            .iter()
            .map(|item| identity(&item["recipe"]))
            .collect();
        while let Some((target, offsets, visited)) = pending.pop_front() {
            self.check()?;
            let first = index.partition_point(|entry| entry.0 < target.saturating_sub(offset));
            for &(value, location) in &index[first..] {
                self.check()?;
                if value > target {
                    break;
                }
                if visited.contains(&location) {
                    continue;
                }
                let mut next = vec![(target - value) as i64];
                next.extend(&offsets);
                if let Some(module) = owner(&modules, location) {
                    let recipe = recipe(&modules, module, location, next);
                    if identities.insert(identity(&recipe)) && self.resolves(&modules, &recipe) {
                        self.found.push(candidate(recipe, self.target));
                    }
                    if self.found.len() >= maximum {
                        self.truncated = true;
                        break;
                    }
                } else if next.len() < depth {
                    if enqueued >= 50_000 {
                        self.truncated = true;
                        continue;
                    }
                    let mut path = visited.clone();
                    path.push(location);
                    pending.push_back((location, next, path));
                    enqueued += 1;
                }
            }
            if self.found.len() >= maximum {
                break;
            }
            if update.elapsed().as_millis() >= 200 {
                self.publish(state, sink, id, "searching", None);
                update = Instant::now();
            }
        }
        Ok(())
    }
}
fn owner(modules: &[Module], address: u64) -> Option<&Module> {
    modules.iter().find(|module| {
        address >= module.address && address - module.address < u64::from(module.size)
    })
}
fn recipe(modules: &[Module], module: &Module, address: u64, offsets: Vec<i64>) -> Value {
    let name = if modules
        .iter()
        .filter(|item| item.name.eq_ignore_ascii_case(&module.name))
        .count()
        == 1
    {
        &module.name
    } else {
        &module.path
    };
    json!({"kind":if offsets.is_empty(){"ModuleOffset"}else{"PointerChain"},"module":name,"offset":address-module.address,"pointerOffsets":offsets,"address":0,"sessionId":null,"pattern":"","patternOffset":0,"patternRelative32":false})
}
fn identity(recipe: &Value) -> String {
    format!(
        "{}|{}|{}|{}",
        recipe["kind"],
        recipe["module"].as_str().unwrap_or("").to_lowercase(),
        recipe["offset"],
        recipe["pointerOffsets"]
    )
}
fn candidate(recipe: Value, target: u64) -> Value {
    let offsets = recipe["pointerOffsets"].as_array().unwrap();
    let suffix = if offsets.is_empty() {
        " (module value)".into()
    } else {
        offsets
            .iter()
            .map(|offset| format!(" -> [pointer]+0x{:X}", offset.as_u64().unwrap_or(0)))
            .collect::<String>()
    };
    json!({"description":format!("{}+0x{:X}{suffix}",recipe["module"].as_str().unwrap_or(""),recipe["offset"].as_u64().unwrap_or(0)),"recipe":recipe,"resolvedAddress":target,"dereferences":offsets.len()})
}
fn validate_candidate(recipe: &Value) -> Result<()> {
    if !matches!(
        recipe["kind"].as_str(),
        Some("ModuleOffset" | "PointerChain")
    ) || recipe["module"]
        .as_str()
        .is_none_or(|name| name.trim().is_empty() || name.encode_utf16().count() > 4096)
        || recipe["offset"].as_i64().is_none_or(|offset| offset < 0)
        || recipe["pointerOffsets"].as_array().is_none_or(|offsets| {
            offsets.len() > 4
                || recipe["kind"] == "PointerChain" && offsets.is_empty()
                || offsets.iter().any(|offset| {
                    offset
                        .as_i64()
                        .is_none_or(|offset| !(0..=4096).contains(&offset))
                })
        })
    {
        return Err(RuntimeError::argument(
            "Rescan accepts module-rooted candidates with up to four nonnegative pointer offsets of at most 4096 bytes.",
        ));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::memory::tests::BufferMemory;
    #[test]
    fn reverse_pointer_search_verifies_live_candidate_and_stale_cancel() {
        let memory = Arc::new(BufferMemory::new(vec![0; 4096]));
        memory
            .write(memory.base + 8, &(memory.base + 128).to_le_bytes())
            .unwrap();
        let search = PointerSearcher::new(Arc::new(|_, _| {}));
        let started=search.start(memory.clone(),json!({"sessionId":memory.id(),"targetAddress":memory.base+132,"maximumDepth":2,"maximumOffset":16,"maximumBytes":4096,"startAddress":memory.base,"endAddress":memory.base+4096}),false).unwrap();
        while search.results(&Value::Null).unwrap()["running"] == true {
            std::thread::yield_now();
        }
        let results = search.results(&Value::Null).unwrap();
        assert!(
            results["candidates"]
                .as_array()
                .unwrap()
                .iter()
                .any(|item| item["recipe"]["pointerOffsets"] == json!([4]))
        );
        assert!(!search.cancel(&json!({"searchId":"stale","sessionId":memory.id()})));
        assert_eq!(
            search.results(&Value::Null).unwrap()["searchId"],
            started["searchId"]
        );
    }
}
