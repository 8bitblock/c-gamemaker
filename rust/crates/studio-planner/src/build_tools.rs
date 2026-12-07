use crate::util::*;
use std::{
    collections::HashMap,
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
static OPERATIONS: OnceLock<Mutex<HashMap<String, Arc<AtomicBool>>>> = OnceLock::new();
fn operations() -> &'static Mutex<HashMap<String, Arc<AtomicBool>>> {
    OPERATIONS.get_or_init(|| Mutex::new(HashMap::new()))
}
pub struct Operation {
    key: String,
    cancel: Arc<AtomicBool>,
}
impl Operation {
    pub fn new(key: String) -> Result<Self> {
        let cancel = Arc::new(AtomicBool::new(false));
        let mut all = operations().lock().map_err(|e| e.to_string())?;
        if all.contains_key(&key) {
            return Err("An authoring build is already running for this project".into());
        }
        all.insert(key.clone(), cancel.clone());
        Ok(Self { key, cancel })
    }
    pub fn check(&self) -> Result<()> {
        if self.cancel.load(Ordering::SeqCst) {
            Err(
                "Authoring operation was cancelled; earlier completed actions remain applied"
                    .into(),
            )
        } else {
            Ok(())
        }
    }
}
impl Drop for Operation {
    fn drop(&mut self) {
        if let Ok(mut operations) = operations().lock() {
            operations.remove(&self.key);
        }
    }
}
pub fn cancel(key: &str) -> Result<()> {
    let operations = operations().lock().map_err(|e| e.to_string())?;
    for (name, flag) in operations.iter() {
        if key.is_empty() || name == key {
            flag.store(true, Ordering::SeqCst);
        }
    }
    Ok(())
}
pub fn hash_file(path: &Path) -> Result<String> {
    use sha2::{Digest, Sha256};
    let mut file = fs::File::open(path).map_err(|e| format!("{}: {e}", path.display()))?;
    let mut hash = Sha256::new();
    let mut buffer = [0; 64 * 1024];
    loop {
        let len = file.read(&mut buffer).map_err(|e| e.to_string())?;
        if len == 0 {
            break;
        }
        hash.update(&buffer[..len]);
    }
    Ok(format!("{:X}", hash.finalize()))
}
#[cfg(windows)]
pub fn fingerprint(path: &Path) -> Result<String> {
    studio_runtime::build_fingerprint(path).map_err(|e| e.to_string())
}
#[cfg(not(windows))]
pub fn fingerprint(_: &Path) -> Result<String> {
    Err("Game build fingerprints require Windows".into())
}
pub fn new_file(path: &Path, bytes: &[u8]) -> Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let mut file = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(path)
        .map_err(|e| e.to_string())?;
    file.write_all(bytes).map_err(|e| e.to_string())?;
    file.sync_all().map_err(|e| e.to_string())
}
pub fn owned_path(root: &Path, relative: &str) -> Result<PathBuf> {
    if !crate::adapters::safe_relative(relative) {
        return Err("Asset path must stay inside its folder".into());
    }
    let path = root.join(relative);
    let mut current = path.clone();
    while current != root {
        if let Ok(metadata) = fs::symlink_metadata(&current) {
            if metadata.file_type().is_symlink() {
                return Err("Asset paths cannot traverse links".into());
            }
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                if metadata.file_attributes() & 0x400 != 0 {
                    return Err("Asset paths cannot traverse reparse points".into());
                }
            }
        }
        current = current
            .parent()
            .ok_or("Asset path escaped its folder")?
            .to_owned();
    }
    Ok(path)
}
pub struct OwnedDirectory(pub PathBuf);
impl Drop for OwnedDirectory {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}
pub fn run(
    executable: &str,
    args: &[String],
    directory: &Path,
    operation: &Operation,
) -> Result<Vec<String>> {
    operation.check()?;
    let mut command = Command::new(executable);
    command
        .args(args)
        .current_dir(directory)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x0800_0000);
    }
    let mut child = command
        .spawn()
        .map_err(|e| format!("Build tool '{executable}' is unavailable: {e}"))?;
    #[cfg(windows)]
    let _job = match Job::attach(&child) {
        Ok(job) => job,
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            return Err(error);
        }
    };
    let read = |stream: Box<dyn Read + Send>| {
        std::thread::spawn(move || {
            let mut bytes = vec![];
            let mut stream = stream;
            let mut buffer = [0; 8192];
            while let Ok(n) = stream.read(&mut buffer) {
                if n == 0 {
                    break;
                }
                if bytes.len() < 4 * 1024 * 1024 {
                    let available = (4 * 1024 * 1024 - bytes.len()).min(n);
                    bytes.extend_from_slice(&buffer[..available]);
                }
            }
            String::from_utf8_lossy(&bytes)
                .lines()
                .map(str::to_owned)
                .collect::<Vec<_>>()
        })
    };
    let out = read(Box::new(child.stdout.take().unwrap()));
    let err = read(Box::new(child.stderr.take().unwrap()));
    let deadline = Instant::now() + Duration::from_secs(20 * 60);
    let result = loop {
        if let Err(error) = operation.check() {
            let _ = child.kill();
            let _ = child.wait();
            break Err(error);
        }
        if Instant::now() > deadline {
            let _ = child.kill();
            let _ = child.wait();
            break Err("Build tool exceeded its 20 minute deadline".into());
        }
        match child.try_wait() {
            Ok(Some(status)) => break Ok(status),
            Ok(None) => std::thread::sleep(Duration::from_millis(25)),
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                break Err(error.to_string());
            }
        }
    };
    #[cfg(windows)]
    drop(_job);
    let mut lines = out.join().unwrap_or_default();
    lines.extend(err.join().unwrap_or_default());
    if !result?.success() {
        return Err(format!("{executable} failed:\n{}", lines.join("\n")));
    }
    Ok(lines)
}
#[cfg(windows)]
struct Job(windows_sys::Win32::Foundation::HANDLE);
#[cfg(windows)]
impl Job {
    fn attach(child: &std::process::Child) -> Result<Self> {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::System::JobObjects::*;
        unsafe {
            let handle = CreateJobObjectW(std::ptr::null(), std::ptr::null());
            if handle.is_null() {
                return Err(std::io::Error::last_os_error().to_string());
            }
            let job = Self(handle);
            let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                &limits as *const _ as _,
                std::mem::size_of_val(&limits) as u32,
            ) == 0
                || AssignProcessToJobObject(handle, child.as_raw_handle()) == 0
            {
                return Err(std::io::Error::last_os_error().to_string());
            }
            Ok(job)
        }
    }
}
#[cfg(windows)]
impl Drop for Job {
    fn drop(&mut self) {
        unsafe {
            windows_sys::Win32::Foundation::CloseHandle(self.0);
        }
    }
}
