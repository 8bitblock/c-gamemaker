use crate::{
    Result,
    host::Host,
    platform::{NativePlatform, Output},
};
use serde_json::{Value, json};
use std::{
    io::{BufRead, Write},
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};

/// JSON-lines host used by all three native desktop surfaces. Requests are never retried.
pub fn run(root: PathBuf, runtime: PathBuf) -> Result<()> {
    let stdout = Arc::new(Mutex::new(std::io::stdout()));
    let output: Output = Arc::new(move |value| {
        let result = (|| -> std::io::Result<()> {
            let mut writer = stdout
                .lock()
                .map_err(|_| std::io::Error::other("Output lock failed"))?;
            serde_json::to_writer(&mut *writer, &value)?;
            writer.write_all(b"\n")?;
            writer.flush()
        })();
        if result.is_err() { /* Input EOF also starts shutdown; no recursive logging on the wire. */
        }
    });
    let platform = NativePlatform::new(root.clone(), runtime.clone(), output.clone());
    let host = Arc::new(Host::new(root, runtime, platform.clone())?);
    platform.connect(&host)?;
    let active = Arc::new(AtomicUsize::new(0));
    let input = std::io::stdin();
    let mut reader = input.lock();
    loop {
        let mut bytes = Vec::new();
        loop {
            let buffer = reader.fill_buf().map_err(|e| e.to_string())?;
            if buffer.is_empty() {
                break;
            }
            let count = buffer
                .iter()
                .position(|b| *b == b'\n')
                .map_or(buffer.len(), |n| n + 1);
            if bytes.len() + count > 16 * 1024 * 1024 {
                host.shutdown();
                platform.shutdown();
                return Err("The native service request exceeds 16 MiB.".into());
            }
            let newline = buffer[count - 1] == b'\n';
            bytes.extend_from_slice(&buffer[..count]);
            reader.consume(count);
            if newline {
                break;
            }
        }
        if bytes.is_empty() {
            break;
        }
        let request: Value = match serde_json::from_slice(&bytes) {
            Ok(v) => v,
            Err(e) => {
                eprintln!("Invalid service request: {e}");
                continue;
            }
        };
        let Some(id) = request["id"].as_u64().filter(|v| *v > 0) else {
            eprintln!("A request needs a positive numeric ID");
            continue;
        };
        let Some(method) = request["method"]
            .as_str()
            .filter(|m| !m.is_empty() && m.len() <= 128)
            .map(str::to_owned)
        else {
            output(json!({"id":id,"error":"Invalid service method"}));
            continue;
        };
        let parameters = request["parameters"].clone();
        let immediate = method.ends_with(".cancel")
            || method.ends_with("Cancel")
            || matches!(
                method.as_str(),
                "maker.stop" | "launcher.stopScript" | "maker.detach" | "launcher.detach"
            );
        if !immediate && active.load(Ordering::Acquire) >= 32 {
            output(
                json!({"id":id,"error":"Too many active service requests; wait for an operation to finish."}),
            );
            continue;
        }
        active.fetch_add(1, Ordering::AcqRel);
        let work = active.clone();
        let h = host.clone();
        let send = output.clone();
        std::thread::spawn(move || {
            struct Complete(Arc<AtomicUsize>);
            impl Drop for Complete {
                fn drop(&mut self) {
                    self.0.fetch_sub(1, Ordering::AcqRel);
                }
            }
            let _complete = Complete(work);
            let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                h.dispatch(&method, &parameters)
            }));
            let wire = match result {
                Ok(Ok(result)) => json!({"id":id,"result":result}),
                Ok(Err(error)) => json!({"id":id,"error":error}),
                Err(_) => {
                    json!({"id":id,"error":"The native operation failed unexpectedly; reconnect before continuing."})
                }
            };
            send(wire);
        });
    }
    host.shutdown();
    platform.shutdown();
    let deadline = Instant::now() + Duration::from_secs(15);
    while active.load(Ordering::Acquire) > 0 && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(10));
    }
    Ok(())
}
