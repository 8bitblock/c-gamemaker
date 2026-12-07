use crate::{
    Number, NumberKind, Result, RuntimeError,
    memory::{self, Memory, check_cancel},
};
use serde_json::{Value, json};
use std::{
    cmp::Ordering as Comparison,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::JoinHandle,
    time::Instant,
};

pub type EventSink = Arc<dyn Fn(&str, Value) + Send + Sync>;
#[derive(Clone)]
struct Candidate {
    address: u64,
    bytes: Vec<u8>,
}
struct State {
    id: Option<String>,
    session: Option<String>,
    kind: NumberKind,
    items: Vec<Candidate>,
    running: bool,
    truncated: bool,
}
impl Default for State {
    fn default() -> Self {
        Self {
            id: None,
            session: None,
            kind: NumberKind::I32,
            items: Vec::new(),
            running: false,
            truncated: false,
        }
    }
}
struct Job {
    cancel: Arc<AtomicBool>,
    thread: JoinHandle<()>,
}
pub struct Scanner {
    state: Arc<Mutex<State>>,
    job: Mutex<Option<Job>>,
    sink: EventSink,
}
impl Scanner {
    pub fn new(sink: EventSink) -> Self {
        Self {
            state: Arc::new(Mutex::new(State::default())),
            job: Mutex::new(None),
            sink,
        }
    }
    pub fn start(&self, memory: Arc<dyn Memory>, request: Value) -> Result<Value> {
        let kind = NumberKind::parse(request["valueKind"].as_str().unwrap_or("Int32"))?;
        let comparison = request["comparison"].as_str().unwrap_or("Exact");
        if !matches!(comparison, "Exact" | "Unknown" | "GreaterThan" | "LessThan") {
            return Err(RuntimeError::argument(
                "A previous scan is required for this comparison.",
            ));
        }
        let target = if comparison == "Unknown" {
            vec![0; memory::size(kind)]
        } else {
            memory::encode(request["value"].as_str().unwrap_or("0"), kind)?
        };
        let maximum = request["maximumResults"].as_u64().unwrap_or(2_000_000);
        let start = request["startAddress"].as_u64().unwrap_or(0);
        let end = request["endAddress"].as_u64().unwrap_or(0);
        if !(1..=5_000_000).contains(&maximum) || end != 0 && end <= start {
            return Err(RuntimeError::argument(
                "Choose 1–5,000,000 results and an increasing scan address range.",
            ));
        }
        let mut job = self
            .job
            .lock()
            .map_err(|_| RuntimeError::invalid("The scanner was interrupted."))?;
        stop(&mut job);
        let id = uuid::Uuid::new_v4().to_string();
        let cancel = Arc::new(AtomicBool::new(false));
        let state = self.state.clone();
        let sink = self.sink.clone();
        let worker_cancel = cancel.clone();
        let worker_id = id.clone();
        *state
            .lock()
            .map_err(|_| RuntimeError::invalid("The scanner was interrupted."))? = State {
            id: Some(id.clone()),
            session: Some(memory.id().into()),
            kind,
            items: Vec::new(),
            running: true,
            truncated: false,
        };
        let thread = std::thread::spawn(move || {
            let mut pending = Vec::new();
            let mut scanned = 0;
            let mut total = 0;
            let mut limited = false;
            let mut update = Instant::now();
            let result = (|| -> Result<()> {
                let size = memory::size(kind);
                let aligned = request["aligned"].as_bool().unwrap_or(true);
                let step = if aligned { size } else { 1 };
                for region in memory.regions(
                    start,
                    end,
                    request["writableOnly"].as_bool().unwrap_or(true),
                    false,
                )? {
                    let mut cursor = region.address;
                    let end = region.address + region.size;
                    while cursor < end {
                        check_cancel(&worker_cancel)?;
                        let mut main = (end - cursor).min(65_536) as usize;
                        let count = (end - cursor).min((main + size - 1) as u64) as usize;
                        let block = match memory.read(cursor, count) {
                            Ok(bytes) => bytes,
                            Err(_) => {
                                main = (end - cursor).min(4096) as usize;
                                match memory.read(cursor, main) {
                                    Ok(bytes) => bytes,
                                    Err(_) => {
                                        cursor += main as u64;
                                        scanned += main as u64;
                                        continue;
                                    }
                                }
                            }
                        };
                        if block.len() < size {
                            cursor += main as u64;
                            scanned += main as u64;
                            continue;
                        }
                        let first = if aligned {
                            ((size as u64 - cursor % (size as u64)) % size as u64) as usize
                        } else {
                            0
                        };
                        for index in
                            (first..main.min(block.len().saturating_sub(size) + 1)).step_by(step)
                        {
                            if index & 4095 == 0 {
                                check_cancel(&worker_cancel)?;
                            }
                            let bytes = &block[index..index + size];
                            if matches(
                                bytes,
                                bytes,
                                &target,
                                kind,
                                request["comparison"].as_str().unwrap_or("Exact"),
                            )? {
                                pending.push(Candidate {
                                    address: cursor + index as u64,
                                    bytes: bytes.to_vec(),
                                });
                                total += 1;
                                if total >= maximum {
                                    limited = true;
                                    break;
                                }
                            }
                        }
                        cursor += main as u64;
                        scanned += main as u64;
                        if update.elapsed().as_millis() >= 200 {
                            publish(
                                &state,
                                &sink,
                                &worker_id,
                                &mut pending,
                                scanned,
                                false,
                                "running",
                                None,
                            );
                            update = Instant::now();
                        }
                        if limited {
                            break;
                        }
                    }
                    if limited {
                        break;
                    }
                }
                Ok(())
            })();
            let (status, error) = match result {
                Ok(()) => ("completed", None),
                Err(error) if error.kind == "cancelled" => ("cancelled", None),
                Err(error) => ("failed", Some(error.message)),
            };
            publish(
                &state,
                &sink,
                &worker_id,
                &mut pending,
                scanned,
                limited,
                status,
                error,
            );
        });
        *job = Some(Job { cancel, thread });
        Ok(json!({"scanId":id}))
    }
    pub fn refine(&self, memory: Arc<dyn Memory>, request: Value) -> Result<Value> {
        let comparison = request["comparison"].as_str().unwrap_or("Exact");
        if !matches!(
            comparison,
            "Exact"
                | "Unknown"
                | "GreaterThan"
                | "LessThan"
                | "Changed"
                | "Unchanged"
                | "Increased"
                | "Decreased"
        ) {
            return Err(RuntimeError::argument(
                "The scan comparison is unsupported.",
            ));
        }
        let mut job = self
            .job
            .lock()
            .map_err(|_| RuntimeError::invalid("The scanner was interrupted."))?;
        stop(&mut job);
        let mut state = self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The scanner was interrupted."))?;
        if state.id.is_none() || state.session.as_deref() != Some(memory.id()) {
            return Err(RuntimeError::invalid(
                "Run an initial scan for this process first.",
            ));
        }
        let kind = state.kind;
        let target = if matches!(comparison, "Exact" | "GreaterThan" | "LessThan") {
            memory::encode(request["value"].as_str().unwrap_or("0"), kind)?
        } else {
            vec![0; memory::size(kind)]
        };
        let previous = std::mem::take(&mut state.items);
        let truncated = state.truncated;
        let id = uuid::Uuid::new_v4().to_string();
        state.id = Some(id.clone());
        state.running = true;
        drop(state);
        let state = self.state.clone();
        let sink = self.sink.clone();
        let cancel = Arc::new(AtomicBool::new(false));
        let worker_cancel = cancel.clone();
        let worker_id = id.clone();
        let thread = std::thread::spawn(move || {
            let mut pending = Vec::new();
            let mut scanned = 0;
            let mut update = Instant::now();
            let result = (|| -> Result<()> {
                let size = memory::size(kind);
                let mut page_address = u64::MAX;
                let mut page = Vec::new();
                for candidate in previous {
                    check_cancel(&worker_cancel)?;
                    let base = candidate.address & !4095;
                    if base != page_address {
                        page_address = base;
                        page = memory.read(base, 4096).unwrap_or_default();
                    }
                    let offset = (candidate.address - base) as usize;
                    let bytes = if offset + size <= page.len() {
                        page[offset..offset + size].to_vec()
                    } else {
                        match memory.read(candidate.address, size) {
                            Ok(bytes) => bytes,
                            Err(_) => continue,
                        }
                    };
                    scanned += size as u64;
                    if matches(
                        &bytes,
                        &candidate.bytes,
                        &target,
                        kind,
                        request["comparison"].as_str().unwrap_or("Exact"),
                    )? {
                        pending.push(Candidate {
                            address: candidate.address,
                            bytes,
                        });
                    }
                    if update.elapsed().as_millis() >= 200 {
                        publish(
                            &state,
                            &sink,
                            &worker_id,
                            &mut pending,
                            scanned,
                            truncated,
                            "running",
                            None,
                        );
                        update = Instant::now();
                    }
                }
                Ok(())
            })();
            let (status, error) = match result {
                Ok(()) => ("completed", None),
                Err(error) if error.kind == "cancelled" => ("cancelled", None),
                Err(error) => ("failed", Some(error.message)),
            };
            publish(
                &state,
                &sink,
                &worker_id,
                &mut pending,
                scanned,
                truncated,
                status,
                error,
            );
        });
        *job = Some(Job { cancel, thread });
        Ok(json!({"scanId":id}))
    }
    pub fn results(&self, request: &Value) -> Result<Value> {
        let offset = request["offset"].as_u64().unwrap_or(0) as usize;
        let count = request["count"].as_u64().unwrap_or(100) as usize;
        if request["offset"].as_i64().is_some_and(|value| value < 0) || !(1..=1000).contains(&count)
        {
            return Err(RuntimeError::argument(
                "Request 1–1000 results at a nonnegative offset.",
            ));
        }
        let state = self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The scanner was interrupted."))?;
        let items = state
            .items
            .iter()
            .skip(offset)
            .take(count)
            .map(|item| memory::memory_value(item.address, &item.bytes, state.kind))
            .collect::<Result<Vec<_>>>()?;
        Ok(
            json!({"scanId":state.id,"total":state.items.len(),"items":items,"running":state.running,"truncated":state.truncated}),
        )
    }
    pub fn cancel(&self) {
        if let Ok(mut job) = self.job.lock() {
            stop(&mut job);
        }
    }
    pub fn reset(&self) {
        self.cancel();
        if let Ok(mut state) = self.state.lock() {
            *state = State::default();
        }
    }
}
impl Drop for Scanner {
    fn drop(&mut self) {
        self.cancel();
    }
}
fn stop(job: &mut Option<Job>) {
    if let Some(active) = job.take() {
        active.cancel.store(true, Ordering::Release);
        let _ = active.thread.join();
    }
}
#[allow(clippy::too_many_arguments)]
fn publish(
    state: &Mutex<State>,
    sink: &EventSink,
    id: &str,
    pending: &mut Vec<Candidate>,
    scanned: u64,
    limited: bool,
    status: &str,
    error: Option<String>,
) {
    let count = if let Ok(mut state) = state.lock() {
        if state.id.as_deref() != Some(id) {
            return;
        }
        state.running = status == "running";
        state.truncated = limited;
        state.items.append(pending);
        state.items.len()
    } else {
        return;
    };
    sink(
        "scan.progress",
        json!({"scanId":id,"state":status,"bytesScanned":scanned,"resultCount":count,"truncated":limited,"error":error}),
    );
}
pub(crate) fn matches(
    current: &[u8],
    previous: &[u8],
    target: &[u8],
    kind: NumberKind,
    comparison: &str,
) -> Result<bool> {
    if comparison == "Unknown" {
        return Ok(true);
    }
    if comparison == "Changed" {
        return Ok(current != previous);
    }
    if comparison == "Unchanged" {
        return Ok(current == previous);
    }
    let right = if matches!(comparison, "Increased" | "Decreased") {
        previous
    } else {
        target
    };
    let left = memory::decode(current, kind)?;
    let right = memory::decode(right, kind)?;
    let order = match (left, right) {
        (Number::Float(left, _), Number::Float(right, _)) => {
            match (left.is_nan(), right.is_nan()) {
                (true, true) => Comparison::Equal,
                (true, false) => Comparison::Less,
                (false, true) => Comparison::Greater,
                _ => left.partial_cmp(&right).unwrap(),
            }
        }
        _ => left
            .compare(right)
            .ok_or_else(|| RuntimeError::argument("Numeric scan types differ."))?,
    };
    Ok(match comparison {
        "Increased" | "GreaterThan" => order == Comparison::Greater,
        "Decreased" | "LessThan" => order == Comparison::Less,
        _ => order == Comparison::Equal,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::memory::tests::BufferMemory;
    #[test]
    fn scan_refine_keeps_original_session_and_ieee_bits() {
        let memory = Arc::new(BufferMemory::new(
            [
                100i32.to_le_bytes(),
                100i32.to_le_bytes(),
                200i32.to_le_bytes(),
            ]
            .concat(),
        ));
        let scanner = Scanner::new(Arc::new(|_, _| {}));
        scanner.start(memory.clone(),json!({"value":"100","startAddress":memory.base,"endAddress":memory.base+12,"maximumResults":20})).unwrap();
        while scanner.results(&Value::Null).unwrap()["running"] == true {
            std::thread::yield_now();
        }
        assert_eq!(scanner.results(&Value::Null).unwrap()["total"], 2);
        memory.write(memory.base, &101i32.to_le_bytes()).unwrap();
        scanner
            .refine(memory.clone(), json!({"comparison":"Changed"}))
            .unwrap();
        while scanner.results(&Value::Null).unwrap()["running"] == true {
            std::thread::yield_now();
        }
        assert_eq!(scanner.results(&Value::Null).unwrap()["total"], 1);
        assert_eq!(
            scanner.results(&Value::Null).unwrap()["items"][0]["value"],
            "101"
        );
        assert!(
            matches(
                &(-0f32).to_le_bytes(),
                &0f32.to_le_bytes(),
                &0f32.to_le_bytes(),
                NumberKind::F32,
                "Changed"
            )
            .unwrap()
        );
        assert!(
            matches(
                &f32::NAN.to_le_bytes(),
                &0f32.to_le_bytes(),
                &0f32.to_le_bytes(),
                NumberKind::F32,
                "LessThan"
            )
            .unwrap()
        );
    }
}
