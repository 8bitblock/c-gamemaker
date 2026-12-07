#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
use serde_json::json;
use std::{
    path::PathBuf,
    process::{Command, Stdio},
};
fn main() {
    if let Err(message) = run() {
        let message = format!("Trainer Launcher could not open this build.\n\n{message}");
        if std::env::args().any(|a| a == "--verify-bundle") {
            eprintln!("{message}");
        } else {
            #[cfg(windows)]
            {
                let text = message.encode_utf16().chain(Some(0)).collect::<Vec<_>>();
                let title = "Trainer Launcher\0".encode_utf16().collect::<Vec<_>>();
                unsafe {
                    windows_sys::Win32::UI::WindowsAndMessaging::MessageBoxW(
                        std::ptr::null_mut(),
                        text.as_ptr(),
                        title.as_ptr(),
                        0x10,
                    );
                }
            }
        }
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let root = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("TrainerStudioRust/portable");
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let build =
        studio_services::portable::extract(&json!({"path":exe,"cacheRoot":root.join("cache")}))?;
    if std::env::args().any(|a| a == "--verify-bundle") {
        println!("{build}");
        return Ok(());
    }
    let state = root
        .join("state")
        .join(studio_services::string(&build, "bundleId")?);
    std::fs::create_dir_all(&state).map_err(|e| e.to_string())?;
    let runtime = studio_services::string(&build, "runtimeDirectory")?;
    let mut command = Command::new(studio_services::string(&build, "executablePath")?);
    command
        .arg("--trainer")
        .arg("--runtime")
        .arg(runtime)
        .arg("--data-root")
        .arg(studio_services::string(&build, "dataDirectory")?)
        .current_dir(runtime)
        .env("TRAINER_STUDIO_PORTABLE", "1")
        .env(
            "TRAINER_STUDIO_BUNDLE_ID",
            studio_services::string(&build, "bundleId")?,
        )
        .env(
            "TRAINER_STUDIO_BUILD_ID",
            studio_services::string(&build, "buildId")?,
        )
        .env("TRAINER_STUDIO_STATE_ROOT", state)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x08000000);
    }
    command
        .spawn()
        .map_err(|e| format!("Cannot start the native trainer: {e}"))?;
    Ok(())
}
