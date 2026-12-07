use serde_json::{Value, json};
use std::{
    collections::HashMap,
    io::{BufRead, BufReader, Read, Write},
    path::Path,
    process::{Child, Command, Stdio},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver, SyncSender},
    },
    thread,
    time::{Duration, Instant},
};

#[derive(Clone, Debug)]
pub struct RpcEvent {
    pub name: String,
    pub data: Value,
}

enum Incoming {
    Message(Value),
    Diagnostic(String),
    Disconnected(String),
}
struct Pending {
    started: Instant,
    timeout: Duration,
}

/// A single host session. No request is automatically retried, including after timeout.
pub struct Bridge {
    child: Option<Child>,
    outgoing: Option<SyncSender<String>>,
    inbox: Receiver<Incoming>,
    pending: HashMap<u64, Pending>,
    replies: HashMap<u64, Result<Value, String>>,
    events: Vec<RpcEvent>,
    error: Option<String>,
    failed_at: Option<Instant>,
    cancel_writes: Arc<AtomicBool>,
    next_id: u64,
}

pub fn encode_request(id: u64, method: &str, parameters: &Value) -> String {
    let json = json!({"id": id, "method": method, "parameters": parameters}).to_string();
    // Host Console.In can use an OEM code page. Escape UTF-16, including surrogate pairs.
    let mut output = String::with_capacity(json.len() + 1);
    for unit in json.encode_utf16() {
        if unit <= 127 {
            output.push(unit as u8 as char);
        } else {
            use std::fmt::Write;
            let _ = write!(output, "\\u{unit:04x}");
        }
    }
    output.push('\n');
    output
}

impl Bridge {
    pub fn spawn(executable: &Path, data_root: &Path) -> Result<Self, String> {
        let mut command = Command::new(executable);
        command
            .current_dir(executable.parent().unwrap_or(Path::new(".")))
            .env("TRAINER_STUDIO_DATA_ROOT", data_root)
            .env(
                "TRAINER_STUDIO_RUNTIME",
                executable.parent().unwrap_or(Path::new(".")),
            )
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        if std::env::var("TRAINER_STUDIO_PORTABLE").as_deref() != Ok("1") {
            command
                .env_remove("TRAINER_STUDIO_PORTABLE")
                .env_remove("TRAINER_STUDIO_STATE_ROOT");
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000);
        }
        let mut child = command
            .spawn()
            .map_err(|error| format!("Cannot start {}: {error}", executable.display()))?;
        let mut stdin = child.stdin.take().ok_or("Host stdin is unavailable")?;
        let stdout = child.stdout.take().ok_or("Host stdout is unavailable")?;
        let stderr = child.stderr.take().ok_or("Host stderr is unavailable")?;
        let (tx, inbox) = mpsc::sync_channel(1024);
        let err_tx = tx.clone();
        let writer_tx = tx.clone();
        let (outgoing, writes) = mpsc::sync_channel::<String>(64);
        let cancel_writes = Arc::new(AtomicBool::new(false));
        let writer_cancel = cancel_writes.clone();
        thread::spawn(move || {
            while let Ok(wire) = writes.recv() {
                if writer_cancel.load(Ordering::Acquire) {
                    break;
                }
                if let Err(error) = stdin.write_all(wire.as_bytes()).and_then(|_| stdin.flush()) {
                    let _ = writer_tx.send(Incoming::Disconnected(format!(
                        "Runtime write failed: {error}"
                    )));
                    break;
                }
            }
        });
        thread::spawn(move || {
            let mut reader = BufReader::new(stdout);
            loop {
                let mut line = Vec::new();
                const LIMIT: usize = 64 * 1024 * 1024;
                match (&mut reader)
                    .take((LIMIT + 1) as u64)
                    .read_until(b'\n', &mut line)
                {
                    Ok(0) => {
                        let _ = tx.send(Incoming::Disconnected(
                            "The runtime connection ended. Reconnect to start a new session."
                                .into(),
                        ));
                        break;
                    }
                    Ok(_) => {
                        if line.len() > LIMIT {
                            let _ = tx.send(Incoming::Disconnected(
                                "The runtime reply exceeds the size limit.".into(),
                            ));
                            break;
                        }
                        match serde_json::from_slice::<Value>(&line) {
                            Ok(value) if valid_message(&value) => {
                                if tx.send(Incoming::Message(value)).is_err() {
                                    break;
                                }
                            }
                            _ => {
                                let _ = tx.send(Incoming::Disconnected(
                                    "The runtime returned a malformed protocol message.".into(),
                                ));
                                break;
                            }
                        }
                    }
                    Err(error) => {
                        let _ = tx.send(Incoming::Disconnected(format!(
                            "Runtime read failed: {error}"
                        )));
                        break;
                    }
                }
            }
        });
        thread::spawn(move || {
            for line in BufReader::new(stderr).lines().map_while(Result::ok) {
                if err_tx
                    .send(Incoming::Diagnostic(line.chars().take(4096).collect()))
                    .is_err()
                {
                    break;
                }
            }
        });
        Ok(Self {
            child: Some(child),
            outgoing: Some(outgoing),
            inbox,
            pending: HashMap::new(),
            replies: HashMap::new(),
            events: vec![],
            error: None,
            failed_at: None,
            cancel_writes,
            next_id: 0,
        })
    }
    pub fn disconnected(error: impl Into<String>) -> Self {
        let (_, inbox) = mpsc::channel();
        Self {
            child: None,
            outgoing: None,
            inbox,
            pending: HashMap::new(),
            replies: HashMap::new(),
            events: vec![],
            error: Some(error.into()),
            failed_at: None,
            cancel_writes: Arc::new(AtomicBool::new(true)),
            next_id: 0,
        }
    }
    pub fn request(&mut self, method: &str, parameters: Value) -> u64 {
        let seconds = if method.contains("helper")
            || method.contains("build")
            || method.contains("recovery")
            || method.contains("authoring")
        {
            1800
        } else if method.contains("activate") || method == "maker.run" {
            3660
        } else {
            90
        };
        self.request_with_timeout(method, parameters, Duration::from_secs(seconds))
    }
    pub fn request_with_timeout(
        &mut self,
        method: &str,
        parameters: Value,
        timeout: Duration,
    ) -> u64 {
        self.next_id += 1;
        let id = self.next_id;
        if let Some(error) = &self.error {
            self.replies.insert(id, Err(error.clone()));
            return id;
        }
        self.pending.insert(
            id,
            Pending {
                started: Instant::now(),
                timeout,
            },
        );
        // Runtime discovery selects only the native host, which owns these canonical routes.
        let wire = encode_request(id, method, &parameters);
        let result = self
            .outgoing
            .as_ref()
            .ok_or_else(|| "Runtime stdin is closed".to_string())
            .and_then(|sender| sender.try_send(wire).map_err(|error| error.to_string()));
        if let Err(error) = result {
            self.fail(format!("Runtime write failed: {error}"));
        }
        id
    }
    pub fn poll(&mut self) {
        self.events.clear();
        for _ in 0..512 {
            let Ok(incoming) = self.inbox.try_recv() else {
                break;
            };
            match incoming {
                Incoming::Message(value) if self.error.is_none() => {
                    if let Some(name) = value["event"].as_str() {
                        self.events.push(RpcEvent {
                            name: name.into(),
                            data: value["data"].clone(),
                        });
                    } else if let Some(id) = value["id"].as_u64()
                        && self.pending.remove(&id).is_some()
                    {
                        let result = if let Some(error) = value["error"].as_str() {
                            Err(error.to_owned())
                        } else {
                            Ok(value["result"].clone())
                        };
                        self.replies.insert(id, result);
                    }
                }
                Incoming::Diagnostic(message) => self.events.push(RpcEvent {
                    name: "diagnostic".into(),
                    data: json!(message),
                }),
                Incoming::Disconnected(message) => self.fail(message),
                _ => {}
            }
        }
        if self
            .pending
            .values()
            .any(|pending| pending.started.elapsed() >= pending.timeout)
        {
            self.fail("The operation timed out. Its outcome is unknown; the session was closed. Reconnect before trying again.".into());
        }
        if let Some(child) = self.child.as_mut()
            && let Ok(Some(status)) = child.try_wait()
            && self.error.is_none()
        {
            self.fail(format!("The runtime exited ({status})."));
        }
        if self
            .failed_at
            .is_some_and(|time| time.elapsed() > Duration::from_secs(20))
            && let Some(mut child) = self.child.take()
        {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
    fn fail(&mut self, message: String) {
        if self.error.is_some() {
            return;
        }
        self.error = Some(message.clone());
        self.failed_at = Some(Instant::now());
        self.cancel_writes.store(true, Ordering::Release);
        self.outgoing.take();
        for (id, _) in self.pending.drain() {
            self.replies.insert(id, Err(message.clone()));
        }
        self.events.push(RpcEvent {
            name: "disconnected".into(),
            data: json!(message),
        });
    }
    pub fn take_reply(&mut self, id: u64) -> Option<Result<Value, String>> {
        self.replies.remove(&id)
    }
    pub fn events(&self) -> &[RpcEvent] {
        &self.events
    }
    pub fn is_connected(&self) -> bool {
        self.error.is_none() && self.outgoing.is_some()
    }
    pub fn error(&self) -> Option<&str> {
        self.error.as_deref()
    }
    pub fn pending_count(&self) -> usize {
        self.pending.len()
    }
    pub fn invoke(
        &mut self,
        method: &str,
        parameters: Value,
        timeout: Duration,
    ) -> Result<Value, String> {
        let id = self.request_with_timeout(method, parameters, timeout);
        loop {
            self.poll();
            if let Some(result) = self.take_reply(id) {
                return result;
            }
            thread::sleep(Duration::from_millis(10));
        }
    }
    pub fn shutdown(&mut self) {
        self.cancel_writes.store(true, Ordering::Release);
        self.outgoing.take();
        if let Some(mut child) = self.child.take() {
            let deadline = Instant::now() + Duration::from_secs(20);
            while Instant::now() < deadline {
                for _ in 0..512 {
                    if self.inbox.try_recv().is_err() {
                        break;
                    }
                }
                if matches!(child.try_wait(), Ok(Some(_))) {
                    return;
                }
                thread::sleep(Duration::from_millis(25));
            }
            let _ = child.kill();
            let _ = child.wait();
        }
    }
}
impl Drop for Bridge {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn valid_message(value: &Value) -> bool {
    if !value.is_object() {
        return false;
    }
    if value["event"].is_string() {
        return value.get("data").is_some();
    }
    value["id"].as_u64().is_some()
        && (value
            .get("error")
            .is_none_or(|error| error.is_null() || error.is_string()))
        && (value["error"].is_string() || value.get("result").is_some())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn protocol_preserves_unicode_and_full_integers() {
        let value = json!({"name":"こんにちは 🦀", "ticks":"638990000000000001", "address":18446744073709551615u64});
        let wire = encode_request(1, "maker.createProject", &value);
        assert!(wire.is_ascii());
        assert!(wire.contains("\\ud83e\\udd80"));
        let decoded: Value = serde_json::from_str(&wire).unwrap();
        assert_eq!(decoded["parameters"], value);
    }
    #[test]
    fn rejects_protocol_messages_that_would_orphan_requests() {
        for invalid in [
            json!([]),
            json!({"id":1}),
            json!({"id":1,"error":42}),
            json!({"event":"status"}),
        ] {
            assert!(!valid_message(&invalid));
        }
        assert!(valid_message(&json!({"id":1,"result":null})));
        assert!(valid_message(&json!({"id":1,"error":"Failure"})));
    }
    #[test]
    fn disconnected_requests_fail_without_replay() {
        let mut bridge = Bridge::disconnected("closed");
        let id = bridge.request("launcher.activate", json!({}));
        assert_eq!(bridge.take_reply(id), Some(Err("closed".into())));
        assert_eq!(bridge.pending_count(), 0);
    }
}
