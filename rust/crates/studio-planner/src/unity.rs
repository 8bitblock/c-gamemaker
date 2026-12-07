//! Reversible Mono debugger setup, including a Rust-emitted legacy-CLR bootstrap.
use crate::{build_tools, util::*};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{Read, Seek, SeekFrom},
    path::Path,
};
const HASH: &str = "D423E73E4A92CB168565AC53031F04082DAA17133057E53C24343D580C260B25";
const MANIFEST: &str = ".trainerstudio-unity-preparation.json";
const OWNED: &[&str] = &[
    "winhttp.dll",
    "doorstop_config.ini",
    "TrainerStudio.UnityBootstrap.dll",
    "TrainerStudio.Doorstop.LICENSE",
    "TrainerStudio.Doorstop.NOTICE.txt",
];
fn full(path: &str) -> Result<String> {
    let path = Path::new(path).canonicalize().map_err(|e| e.to_string())?;
    let path = path.to_string_lossy();
    Ok(path.strip_prefix("\\\\?\\").unwrap_or(&path).to_owned())
}
fn pe(path: &Path) -> Result<(u16, bool, bool)> {
    let mut file = fs::File::open(path).map_err(|e| e.to_string())?;
    let mut dos = [0; 64];
    file.read_exact(&mut dos).map_err(|e| e.to_string())?;
    if &dos[..2] != b"MZ" {
        return Err("Not a PE image".into());
    }
    let offset = u32::from_le_bytes(dos[60..64].try_into().unwrap());
    file.seek(SeekFrom::Start(offset as u64))
        .map_err(|e| e.to_string())?;
    let mut header = [0; 264];
    file.read_exact(&mut header).map_err(|e| e.to_string())?;
    if &header[..4] != b"PE\0\0" {
        return Err("Invalid PE signature".into());
    }
    let machine = u16::from_le_bytes(header[4..6].try_into().unwrap());
    let dll = u16::from_le_bytes(header[22..24].try_into().unwrap()) & 0x2000 != 0;
    let magic = u16::from_le_bytes(header[24..26].try_into().unwrap());
    let directory = if magic == 0x20b {
        24 + 112
    } else if magic == 0x10b {
        24 + 96
    } else {
        return Err("Unsupported PE optional header".into());
    };
    let managed = u32::from_le_bytes(
        header[directory + 14 * 8..directory + 14 * 8 + 4]
            .try_into()
            .unwrap(),
    ) != 0;
    Ok((machine, dll, managed))
}
fn mono(directory: &Path, data: &Path, machine: u16) -> Option<String> {
    if !data.is_dir() {
        return None;
    }
    [
        directory.join("MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"),
        data.join("MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"),
        data.join("Mono/EmbedRuntime/mono.dll"),
        data.join("Mono/mono.dll"),
        directory.join("Mono/EmbedRuntime/mono.dll"),
    ]
    .into_iter()
    .find(|path| pe(path).is_ok_and(|(target, dll, managed)| target == machine && dll && !managed))
    .map(|p| p.to_string_lossy().into_owned())
}
pub fn inspect(executable: &str) -> Result<Value> {
    let executable = full(executable)?;
    let exe = Path::new(&executable);
    let directory = exe.parent().ok_or("Executable folder missing")?;
    let player = directory.join("UnityPlayer.dll");
    let data = directory.join(format!(
        "{}_Data",
        exe.file_stem().unwrap_or_default().to_string_lossy()
    ));
    let version = version(if player.is_file() { &player } else { exe })?;
    let (machine, _, _) = pe(exe)?;
    let architecture = match machine {
        0x8664 => "x64",
        0x14c => "x86",
        _ => "unsupported",
    };
    let mono = mono(directory, &data, machine);
    let prepared = directory.join(MANIFEST).exists();
    let conflict = OWNED.iter().any(|name| directory.join(name).exists());
    let il2cpp = directory.join("GameAssembly.dll").is_file();
    let message = if prepared {
        "Trainer Studio preparation is recorded; restore it before changing versions."
    } else if il2cpp {
        "IL2CPP game code requires a native debugger; Mono preparation is not applicable."
    } else if mono.is_none() {
        "A supported Unity Mono runtime layout was not found."
    } else if architecture == "unsupported" {
        "Only Windows x86 and x64 Unity Mono players are supported."
    } else if version.trim().is_empty() {
        "Unity player version could not be identified."
    } else if conflict {
        "An existing proxy, Doorstop configuration or bootstrap conflicts with preparation. Keep the existing mod loader intact."
    } else {
        "Preparation is available for this detected version. Successful Mono debugging must still be verified with this game and runtime build."
    };
    Ok(
        json!({"executablePath":executable,"unityVersion":version,"architecture":architecture,"monoRuntimePath":mono,"isPrepared":prepared,"canPrepare":!prepared&&!il2cpp&&mono.is_some()&&architecture!="unsupported"&&!version.trim().is_empty()&&!conflict,"message":message}),
    )
}
fn bootstrap() -> Result<Vec<u8>> {
    let plan=serde_json::from_value(json!({"schemaVersion":1,"assemblyName":"TrainerStudio.UnityBootstrap","coreLibrary":"mscorlib","metadataVersion":"v2.0.50727","types":[{"id":"Entry","namespace":"Doorstop","name":"Entrypoint","abstract":true,"sealed":true,"methods":[{"id":"Start","name":"Start","static":true,"returnType":"void","body":[{"op":"ret"}]}]}]})).map_err(|e|e.to_string())?;
    Ok(studio_helper::compile(&plan, "TrainerStudio.UnityBootstrap.pdb")?.dll)
}
pub fn prepare(request: &Value, root: &Path) -> Result<Value> {
    let info = inspect(s(request, "executablePath"))?;
    if !b(&info, "canPrepare") {
        return Err(s(&info, "message").into());
    }
    if !s(request, "expectedUnityVersion").is_empty()
        && s(request, "expectedUnityVersion") != s(&info, "unityVersion")
    {
        return Err("Unity version changed; inspect the installation before preparing it".into());
    }
    let port = request.get("port").and_then(Value::as_i64).unwrap_or(10000);
    if !(1024..=65535).contains(&port) {
        return Err("Choose a debugger port between 1024 and 65535".into());
    }
    not_running(s(&info, "executablePath"))?;
    let package = if s(request, "packageZipPath").is_empty() {
        let folder = root.join("Components");
        fs::create_dir_all(&folder).map_err(|e| e.to_string())?;
        let path = folder.join("doorstop_win_release_4.6.0.zip");
        if !path.is_file() || build_tools::hash_file(&path)? != HASH {
            let bytes = download()?;
            if format!("{:X}", Sha256::digest(&bytes)) != HASH {
                return Err("The official Doorstop package failed its pinned SHA-256 check".into());
            }
            let temp = folder.join(format!("doorstop-{}.zip", uuid::Uuid::new_v4().simple()));
            build_tools::new_file(&temp, &bytes)?;
            if path.exists() {
                fs::remove_file(&path).map_err(|e| e.to_string())?;
            }
            fs::rename(temp, &path).map_err(|e| e.to_string())?;
        }
        path
    } else {
        Path::new(s(request, "packageZipPath")).to_path_buf()
    };
    if fs::metadata(&package).map_err(|e| e.to_string())?.len() > 64 * 1024 * 1024
        || build_tools::hash_file(&package)? != HASH
    {
        return Err("Select the unmodified official Doorstop 4.6.0 Windows release ZIP".into());
    }
    let mut archive = zip::ZipArchive::new(fs::File::open(&package).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    let mut read = |name: &str| -> Result<Vec<u8>> {
        let mut entry = archive.by_name(name).map_err(|e| e.to_string())?;
        if entry.size() > 32 * 1024 * 1024 {
            return Err("Doorstop archive entry exceeds its size limit".into());
        }
        let mut bytes = vec![];
        entry.read_to_end(&mut bytes).map_err(|e| e.to_string())?;
        Ok(bytes)
    };
    let config = format!(
        "[General]\nenabled=true\ntarget_assembly=TrainerStudio.UnityBootstrap.dll\nredirect_output_log=false\nignore_disable_switch=false\n\n[UnityMono]\ndll_search_path_override=\ndebug_enabled=true\ndebug_address=127.0.0.1:{port}\ndebug_suspend={}\n\n[Il2Cpp]\ncoreclr_path=\ncorlib_dir=\n",
        b(request, "waitForDebugger")
    );
    let notice=b"Unity Doorstop 4.6.0 is a separate, replaceable LGPL-2.1 component.\nCopyright and full license: TrainerStudio.Doorstop.LICENSE\nCorresponding source: https://github.com/NeighTools/UnityDoorstop/tree/v4.6.0\nSource archive: https://github.com/NeighTools/UnityDoorstop/archive/refs/tags/v4.6.0.zip\nNo Doorstop source is linked into Trainer Studio. This installation can be restored from Trainer Studio. Keep the license with redistributed components.\n";
    let files = vec![
        (
            "winhttp.dll",
            read(&format!("{}/winhttp.dll", s(&info, "architecture")))?,
        ),
        ("doorstop_config.ini", config.into_bytes()),
        ("TrainerStudio.UnityBootstrap.dll", bootstrap()?),
        ("TrainerStudio.Doorstop.LICENSE", read("LICENSE")?),
        ("TrainerStudio.Doorstop.NOTICE.txt", notice.to_vec()),
    ];
    let directory = Path::new(s(&info, "executablePath")).parent().unwrap();
    let manifest = json!({"executablePath":info["executablePath"],"unityVersion":info["unityVersion"],"monoRuntimeSha256":build_tools::hash_file(Path::new(s(&info,"monoRuntimePath")))?,"doorstopVersion":"4.6.0","files":files.iter().map(|(name,bytes)|json!({"name":name,"sha256":format!("{:X}",Sha256::digest(bytes))})).collect::<Vec<_>>()});
    not_running(s(&info, "executablePath"))?;
    build_tools::new_file(
        &directory.join(MANIFEST),
        &serde_json::to_vec(&manifest).map_err(|e| e.to_string())?,
    )?;
    let mut written = vec![];
    for (name, bytes) in files {
        let path = build_tools::owned_path(directory, name)?;
        if let Err(error) = build_tools::new_file(&path, &bytes) {
            for path in written {
                let path: std::path::PathBuf = path;
                let name = path.file_name().unwrap().to_string_lossy();
                if a(&manifest, "files").iter().any(|f| {
                    s(f, "name") == name
                        && build_tools::hash_file(&path).is_ok_and(|h| h == s(f, "sha256"))
                }) {
                    let _ = fs::remove_file(path);
                }
            }
            if !OWNED.iter().any(|name| directory.join(name).exists()) {
                let _ = fs::remove_file(directory.join(MANIFEST));
            }
            return Err(error);
        }
        written.push(path);
    }
    Ok(
        json!({"success":true,"message":format!("Prepared Unity {} {} with Doorstop 4.6.0. Launch and attach to 127.0.0.1:{port}; runtime compatibility remains game-specific.",s(&info,"unityVersion"),s(&info,"architecture"))}),
    )
}
pub fn restore(executable: &str) -> Result<Value> {
    let executable = full(executable)?;
    not_running(&executable)?;
    let root = Path::new(&executable).parent().unwrap();
    let path = root.join(MANIFEST);
    if !path.exists() {
        return Ok(
            json!({"success":false,"message":"No Trainer Studio Unity preparation is recorded"}),
        );
    }
    if fs::metadata(&path).map_err(|e| e.to_string())?.len() > 64 * 1024 {
        return Err("Preparation manifest exceeds its size limit".into());
    }
    let manifest: Value = serde_json::from_slice(&fs::read(&path).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    if !s(&manifest, "executablePath").eq_ignore_ascii_case(&executable) {
        return Err("The preparation record belongs to a different executable".into());
    }
    let files = a(&manifest, "files");
    if files.len() != OWNED.len()
        || OWNED
            .iter()
            .any(|name| files.iter().filter(|f| s(f, "name") == *name).count() != 1)
    {
        return Err("The preparation record contains unexpected filenames".into());
    }
    for file in files {
        let path = build_tools::owned_path(root, s(file, "name"))?;
        if path.exists() && !build_tools::hash_file(&path)?.eq_ignore_ascii_case(s(file, "sha256"))
        {
            return Err(format!(
                "'{}' changed after preparation; preserve edits before restoring. No files were removed",
                s(file, "name")
            ));
        }
    }
    for file in files {
        let path = root.join(s(file, "name"));
        if path.exists() {
            fs::remove_file(path).map_err(|e| e.to_string())?;
        }
    }
    fs::remove_file(path).map_err(|e| e.to_string())?;
    Ok(
        json!({"success":true,"message":"Removed unchanged Trainer Studio preparation files. Original game files were never replaced."}),
    )
}
pub fn invoke(method: &str, request: &Value) -> Result<Value> {
    let profile = &request["profile"];
    let executable = s(profile, "executablePath");
    if method.ends_with("inspect") {
        return inspect(executable);
    }
    if method.ends_with("restore") {
        return restore(executable);
    }
    let mut input = request["parameters"].clone();
    input["executablePath"] = json!(executable);
    let port = input.get("port").and_then(Value::as_i64).unwrap_or(10000);
    if !(1025..=65535).contains(&port) {
        return Err("Choose a port between 1025 and 65535".into());
    }
    let result = prepare(&input, Path::new(s(request, "root")))?;
    let mut profile = profile.clone();
    profile["backend"] = json!("Mono");
    profile["monoEndpoint"] = json!(format!("127.0.0.1:{port}"));
    let mut result = result;
    result["_updatedProfile"] = profile;
    Ok(result)
}
#[cfg(windows)]
fn not_running(executable: &str) -> Result<()> {
    use windows_sys::Win32::{Foundation::*, System::Diagnostics::ToolHelp::*};
    let name = Path::new(executable)
        .file_stem()
        .unwrap_or_default()
        .to_string_lossy();
    unsafe {
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snapshot == INVALID_HANDLE_VALUE {
            return Err(std::io::Error::last_os_error().to_string());
        }
        struct Handle(HANDLE);
        impl Drop for Handle {
            fn drop(&mut self) {
                unsafe {
                    CloseHandle(self.0);
                }
            }
        }
        let _handle = Handle(snapshot);
        let mut entry = PROCESSENTRY32W {
            dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };
        let mut more = Process32FirstW(snapshot, &mut entry);
        while more != 0 {
            let process = String::from_utf16_lossy(
                &entry.szExeFile[..entry
                    .szExeFile
                    .iter()
                    .position(|c| *c == 0)
                    .unwrap_or(entry.szExeFile.len())],
            );
            if Path::new(&process)
                .file_stem()
                .unwrap_or_default()
                .to_string_lossy()
                .eq_ignore_ascii_case(&name)
            {
                let identity = studio_runtime::windows::process_identity(entry.th32ProcessID)
                    .map_err(|_| "Close the target game before changing its Mono preparation")?;
                if s(&identity, "executablePath").eq_ignore_ascii_case(executable) {
                    return Err("Close the target game before changing its Mono preparation".into());
                }
            }
            more = Process32NextW(snapshot, &mut entry);
        }
    }
    Ok(())
}
#[cfg(not(windows))]
fn not_running(_: &str) -> Result<()> {
    Err("Unity preparation requires Windows".into())
}
#[cfg(windows)]
fn version(path: &Path) -> Result<String> {
    use windows_sys::Win32::Storage::FileSystem::*;
    let path: Vec<u16> = path
        .to_string_lossy()
        .encode_utf16()
        .chain(Some(0))
        .collect();
    unsafe {
        let size = GetFileVersionInfoSizeW(path.as_ptr(), std::ptr::null_mut());
        if size == 0 {
            return Ok(String::new());
        }
        if size > 1024 * 1024 {
            return Err("PE version resource is too large".into());
        }
        let mut buffer = vec![0u8; size as usize];
        if GetFileVersionInfoW(path.as_ptr(), 0, size, buffer.as_mut_ptr().cast()) == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        let translation: Vec<u16> = "\\VarFileInfo\\Translation"
            .encode_utf16()
            .chain(Some(0))
            .collect();
        let mut ptr = std::ptr::null_mut();
        let mut len = 0;
        if VerQueryValueW(
            buffer.as_ptr().cast(),
            translation.as_ptr(),
            &mut ptr,
            &mut len,
        ) != 0
            && len >= 4
        {
            let words = std::slice::from_raw_parts(ptr.cast::<u16>(), len as usize / 2);
            for pair in words.chunks_exact(2) {
                let key: Vec<u16> = format!(
                    "\\StringFileInfo\\{:04x}{:04x}\\FileVersion",
                    pair[0], pair[1]
                )
                .encode_utf16()
                .chain(Some(0))
                .collect();
                let mut value = std::ptr::null_mut();
                let mut length = 0;
                if VerQueryValueW(
                    buffer.as_ptr().cast(),
                    key.as_ptr(),
                    &mut value,
                    &mut length,
                ) != 0
                    && length > 0
                {
                    let text = std::slice::from_raw_parts(value.cast::<u16>(), length as usize);
                    return Ok(String::from_utf16_lossy(
                        &text[..text.iter().position(|c| *c == 0).unwrap_or(text.len())],
                    ));
                }
            }
        }
        Ok(String::new())
    }
}
#[cfg(not(windows))]
fn version(_: &Path) -> Result<String> {
    Err("Unity version inspection requires Windows".into())
}
#[cfg(windows)]
fn download() -> Result<Vec<u8>> {
    use windows_sys::Win32::Networking::WinHttp::*;
    type Handle = *mut std::ffi::c_void;
    struct Internet(Handle);
    impl Drop for Internet {
        fn drop(&mut self) {
            unsafe {
                WinHttpCloseHandle(self.0);
            }
        }
    }
    let wide = |s: &str| s.encode_utf16().chain(Some(0)).collect::<Vec<_>>();
    unsafe {
        let agent = wide("TrainerStudioRust/1.0");
        let session = Internet(WinHttpOpen(
            agent.as_ptr(),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            std::ptr::null(),
            std::ptr::null(),
            0,
        ));
        if session.0.is_null() {
            return Err(std::io::Error::last_os_error().to_string());
        }
        WinHttpSetTimeouts(session.0, 60000, 60000, 60000, 60000);
        let host = wide("github.com");
        let connection = Internet(WinHttpConnect(session.0, host.as_ptr(), 443, 0));
        if connection.0.is_null() {
            return Err(std::io::Error::last_os_error().to_string());
        }
        let verb = wide("GET");
        let path = wide(
            "/NeighTools/UnityDoorstop/releases/download/v4.6.0/doorstop_win_release_4.6.0.zip",
        );
        let request = Internet(WinHttpOpenRequest(
            connection.0,
            verb.as_ptr(),
            path.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
            WINHTTP_FLAG_SECURE,
        ));
        if request.0.is_null()
            || WinHttpSendRequest(request.0, std::ptr::null(), 0, std::ptr::null(), 0, 0, 0) == 0
            || WinHttpReceiveResponse(request.0, std::ptr::null_mut()) == 0
        {
            return Err(std::io::Error::last_os_error().to_string());
        }
        let mut status = 0u32;
        let mut length = 4u32;
        if WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            std::ptr::null(),
            (&mut status as *mut u32).cast(),
            &mut length,
            std::ptr::null_mut(),
        ) == 0
            || status != 200
        {
            return Err(format!("Doorstop download returned HTTP {status}"));
        }
        let mut output = vec![];
        loop {
            let mut buffer = [0u8; 64 * 1024];
            let mut received = 0;
            if WinHttpReadData(
                request.0,
                buffer.as_mut_ptr().cast(),
                buffer.len() as u32,
                &mut received,
            ) == 0
            {
                return Err(std::io::Error::last_os_error().to_string());
            }
            if received == 0 {
                break;
            }
            if output.len() + received as usize > 64 * 1024 * 1024 {
                return Err("Doorstop download exceeds 64 MiB".into());
            }
            output.extend_from_slice(&buffer[..received as usize]);
        }
        Ok(output)
    }
}
#[cfg(not(windows))]
fn download() -> Result<Vec<u8>> {
    Err("Unity preparation requires Windows".into())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bootstrap_is_emitted_for_legacy_mono() {
        let bytes = bootstrap().unwrap();
        assert!(bytes.windows(10).any(|w| w == b"v2.0.50727"));
        assert!(bytes.windows(8).any(|w| w == b"mscorlib"));
        assert!(!bytes.windows(14).any(|w| w == b"System.Runtime"));
    }
    #[test]
    #[cfg(windows)]
    fn restore_refuses_changed_files_before_removing_anything() {
        let root = std::env::temp_dir().join(format!(
            "studio-unity-restore-{}",
            uuid::Uuid::new_v4().simple()
        ));
        fs::create_dir(&root).unwrap();
        let _guard = build_tools::OwnedDirectory(root.clone());
        let exe = root.join(format!("{}.exe", uuid::Uuid::new_v4().simple()));
        fs::write(&exe, b"owned fixture").unwrap();
        let mut files = vec![];
        for name in OWNED {
            fs::write(root.join(name), name.as_bytes()).unwrap();
            files.push(
                json!({"name":name,"sha256":build_tools::hash_file(&root.join(name)).unwrap()}),
            );
        }
        fs::write(
            root.join(MANIFEST),
            serde_json::to_vec(
                &json!({"executablePath":full(&exe.to_string_lossy()).unwrap(),"files":files}),
            )
            .unwrap(),
        )
        .unwrap();
        fs::write(root.join("doorstop_config.ini"), b"user edit").unwrap();
        assert!(
            restore(&exe.to_string_lossy())
                .unwrap_err()
                .contains("No files were removed")
        );
        assert!(OWNED.iter().all(|name| root.join(name).is_file()));
        fs::write(root.join("doorstop_config.ini"), b"doorstop_config.ini").unwrap();
        assert_eq!(restore(&exe.to_string_lossy()).unwrap()["success"], true);
        assert!(exe.is_file());
        assert!(OWNED.iter().all(|name| !root.join(name).exists()));
    }
}
