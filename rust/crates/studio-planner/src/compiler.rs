//! Process boundary for third-party Roslyn primitives. Application decisions live in Rust.
use crate::util::*;
use serde_json::{Value, json};
use std::{
    fs,
    io::Read,
    path::PathBuf,
    process::{Command, Stdio},
    sync::{Mutex, OnceLock},
    time::{Duration, Instant},
};

pub fn location() -> Result<PathBuf> {
    if let Some(path) = std::env::var_os("TRAINER_STUDIO_RUST_COMPILER") {
        let path = PathBuf::from(path);
        return path
            .is_file()
            .then_some(path)
            .ok_or("The configured CLR compiler primitive is missing".into());
    }
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    for dir in exe
        .parent()
        .into_iter()
        .chain(exe.parent().and_then(|p| p.parent()))
    {
        for name in [
            "TrainerStudio.CompilerBridge.exe",
            "compiler/TrainerStudio.CompilerBridge.exe",
            "compat/compiler/TrainerStudio.CompilerBridge.exe",
        ] {
            let path = dir.join(name);
            if path.is_file() {
                return Ok(path);
            }
        }
    }
    Err("The CLR compiler primitive is missing; set TRAINER_STUDIO_RUST_COMPILER to TrainerStudio.CompilerBridge.exe".into())
}

pub fn invoke(method: &str, parameters: &Value) -> Result<Value> {
    invoke_cancellable(method, parameters, &|| Ok(()))
}
pub fn invoke_cancellable(
    method: &str,
    parameters: &Value,
    check: &dyn Fn() -> Result<()>,
) -> Result<Value> {
    check()?;
    let root = std::env::temp_dir().join(format!(
        "trainer-studio-compiler-{}",
        uuid::Uuid::new_v4().simple()
    ));
    fs::create_dir(&root).map_err(|e| e.to_string())?;
    struct Stage(PathBuf);
    impl Drop for Stage {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }
    let _stage = Stage(root.clone());
    let input = root.join("request.json");
    let output = root.join("response.json");
    fs::write(
        &input,
        serde_json::to_vec(&json!({"method":method,"parameters":parameters}))
            .map_err(|e| e.to_string())?,
    )
    .map_err(|e| e.to_string())?;
    let mut command = Command::new(location()?);
    command
        .args(["--input"])
        .arg(&input)
        .arg("--output")
        .arg(&output)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x0800_0000);
    }
    let mut child = command
        .spawn()
        .map_err(|e| format!("Cannot start the CLR compiler primitive: {e}"))?;
    let stderr = child.stderr.take().unwrap();
    let reader = std::thread::spawn(move || {
        let mut text = String::new();
        let _ = stderr.take(64 * 1024).read_to_string(&mut text);
        text
    });
    let deadline = Instant::now() + Duration::from_secs(120);
    let status = loop {
        if let Err(error) = check() {
            let _ = child.kill();
            let _ = child.wait();
            return Err(error);
        }
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) if Instant::now() < deadline => std::thread::sleep(Duration::from_millis(10)),
            Ok(None) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err("The CLR compiler primitive timed out".into());
            }
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(error.to_string());
            }
        }
    };
    let stderr = reader.join().unwrap_or_default();
    if !status.success() {
        let error = serde_json::from_str::<Value>(&stderr).ok();
        return Err(error
            .as_ref()
            .map(|v| s(v, "error"))
            .filter(|s| !s.is_empty())
            .unwrap_or(stderr.trim())
            .to_owned());
    }
    let size = fs::metadata(&output).map_err(|e| e.to_string())?.len();
    if size > 64 * 1024 * 1024 {
        return Err("The compiler primitive response exceeds 64 MiB".into());
    }
    let result: Value = serde_json::from_slice(&fs::read(output).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    if !b(&result, "success") {
        return Err(s(&result, "error").into());
    }
    Ok(result["result"].clone())
}

pub fn syntax(code: &str) -> Result<Value> {
    if code.encode_utf16().count() > 1_000_000 {
        return Err("Scripts support at most 1,000,000 characters".into());
    }
    invoke("syntax", &json!({"code":code}))
}
pub fn frameworks() -> Result<Vec<String>> {
    type FrameworkCache = Mutex<Option<(PathBuf, Vec<String>)>>;
    static CACHE: OnceLock<FrameworkCache> = OnceLock::new();
    let location = location()?;
    let mut cache = CACHE
        .get_or_init(|| Mutex::new(None))
        .lock()
        .map_err(|e| e.to_string())?;
    if let Some((path, values)) = &*cache
        && path == &location
    {
        return Ok(values.clone());
    }
    let response = invoke("frameworks", &json!({}))?;
    let names = a(&response, "names")
        .iter()
        .filter_map(Value::as_str)
        .map(str::to_owned)
        .collect::<Vec<_>>();
    *cache = Some((location, names.clone()));
    Ok(names)
}
