use crate::Result;
use serde_json::{Value, json};
use std::{
    collections::VecDeque,
    io::{BufRead, BufReader, Write},
    path::Path,
    process::{Child, ChildStdin, Command, Stdio},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};
/// Persistent direct-library bridge. All policy and result validation remain in Rust.
pub struct SemanticProcess {
    child: Child,
    input: ChildStdin,
    replies: Receiver<Result<Value>>,
    sequence: u64,
    events: VecDeque<Value>,
}
impl SemanticProcess {
    pub fn start(path: &Path) -> Result<Self> {
        let mut command = Command::new(path);
        command
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000);
        }
        for variable in [
            "DOTNET_STARTUP_HOOKS",
            "DOTNET_ADDITIONAL_DEPS",
            "DOTNET_SHARED_STORE",
            "CORECLR_ENABLE_PROFILING",
            "COR_ENABLE_PROFILING",
        ] {
            command.env_remove(variable);
        }
        command.env("DOTNET_GCHeapHardLimit", "0x100000000");
        let mut child = command
            .spawn()
            .map_err(|e| format!("The semantic library bridge could not start: {e}"))?;
        let input = child.stdin.take().ok_or("Missing semantic stdin")?;
        let stdout = child.stdout.take().ok_or("Missing semantic stdout")?;
        let stderr = child.stderr.take().ok_or("Missing semantic stderr")?;
        let (tx, replies) = mpsc::channel();
        std::thread::spawn(move || {
            let mut reader = BufReader::new(stdout);
            loop {
                let mut bytes = Vec::new();
                let result = (|| -> Result<bool> {
                    loop {
                        let buffer = reader.fill_buf().map_err(|e| e.to_string())?;
                        if buffer.is_empty() {
                            if bytes.is_empty() {
                                return Ok(false);
                            }
                            break;
                        }
                        let count = buffer
                            .iter()
                            .position(|b| *b == b'\n')
                            .map_or(buffer.len(), |n| n + 1);
                        if bytes.len() + count > 64 * 1024 * 1024 {
                            return Err("The semantic engine response exceeded 64 MiB.".into());
                        }
                        let newline = buffer[count - 1] == b'\n';
                        bytes.extend_from_slice(&buffer[..count]);
                        reader.consume(count);
                        if newline {
                            break;
                        }
                    }
                    let value = serde_json::from_slice(&bytes)
                        .map_err(|e| format!("Invalid semantic engine JSON: {e}"))?;
                    if tx.send(Ok(value)).is_err() {
                        return Ok(false);
                    }
                    Ok(true)
                })();
                match result {
                    Ok(true) => {}
                    Ok(false) => break,
                    Err(e) => {
                        let _ = tx.send(Err(e));
                        break;
                    }
                }
            }
        });
        std::thread::spawn(move || {
            use std::io::Read;
            let mut stderr = stderr;
            let mut buffer = [0u8; 8192];
            while stderr.read(&mut buffer).is_ok_and(|n| n > 0) {}
        });
        Ok(Self {
            child,
            input,
            replies,
            sequence: 0,
            events: VecDeque::new(),
        })
    }
    pub fn from_environment() -> Result<Self> {
        let path = match std::env::var_os("TRAINER_STUDIO_SEMANTIC_BRIDGE") {
            Some(path) => path.into(),
            None => std::env::current_exe()
                .map_err(|e| e.to_string())?
                .parent()
                .ok_or("The discovery executable has no parent")?
                .join("TrainerStudio.SemanticBridge.exe"),
        };
        Self::start(&path)
    }
    pub fn invoke(&mut self, method: &str, parameters: Value) -> Result<Value> {
        self.invoke_timeout(
            method,
            parameters,
            Duration::from_secs(if method.starts_with("semantic.il2cpp.generate.") {
                600
            } else if method.starts_with("semantic.il2cpp") {
                180
            } else {
                30
            }),
        )
    }
    pub fn invoke_timeout(
        &mut self,
        method: &str,
        parameters: Value,
        timeout: Duration,
    ) -> Result<Value> {
        self.sequence += 1;
        let id = self.sequence;
        let bytes = serde_json::to_vec(&json!({"id":id,"method":method,"parameters":parameters}))
            .map_err(|e| e.to_string())?;
        if bytes.len() > 1024 * 1024 * 1024 {
            return Err("The semantic engine request exceeds its transport bound.".into());
        }
        self.input.write_all(&bytes).map_err(|e| e.to_string())?;
        self.input.write_all(b"\n").map_err(|e| e.to_string())?;
        self.input.flush().map_err(|e| e.to_string())?;
        let deadline = Instant::now() + timeout;
        loop {
            let Some(remaining) = deadline.checked_duration_since(Instant::now()) else {
                let _ = self.child.kill();
                return Err(
                    "The semantic library operation exceeded its deadline and was stopped.".into(),
                );
            };
            let message = match self.replies.recv_timeout(remaining) {
                Ok(message) => message?,
                Err(e) => {
                    let _ = self.child.kill();
                    return Err(format!(
                        "The semantic library bridge stopped or exceeded its deadline: {e}"
                    ));
                }
            };
            if message.get("event").is_some() {
                if self.events.len() >= 1024 {
                    self.events.pop_front();
                }
                self.events.push_back(message);
                continue;
            }
            if message["id"].as_u64() != Some(id) {
                let _ = self.child.kill();
                return Err(
                    "The semantic bridge returned a stale or mismatched request identity.".into(),
                );
            }
            if let Some(error) = message["error"].as_str() {
                return Err(error.into());
            }
            return message
                .get("result")
                .cloned()
                .ok_or_else(|| "The semantic bridge returned no result.".into());
        }
    }
    pub fn take_events(&mut self) -> Vec<Value> {
        while let Ok(message) = self.replies.try_recv() {
            match message {
                Ok(message) if message.get("event").is_some() => {
                    if self.events.len() >= 1024 {
                        self.events.pop_front();
                    }
                    self.events.push_back(message);
                }
                Ok(_) => {
                    let _ = self.child.kill();
                    self.events.push_back(json!({"event":"semantic.error","data":{"message":"Unexpected semantic reply outside an active request."}}));
                    break;
                }
                Err(error) => {
                    self.events
                        .push_back(json!({"event":"semantic.error","data":{"message":error}}));
                    break;
                }
            }
        }
        self.events.drain(..).collect()
    }
    pub fn cancel(&mut self) {
        let _ = self.child.kill();
    }
}
impl Drop for SemanticProcess {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}
