use serde_json::json;
use std::{fs, path::PathBuf};

fn main() {
    if let Err(error) = run() {
        eprintln!("{error}");
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let mut input = None;
    let mut output = None;
    let mut root = None;
    let mut runtime = None;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--input" => input = args.next().map(PathBuf::from),
            "--output" => output = args.next().map(PathBuf::from),
            "--data-root" => root = args.next().map(PathBuf::from),
            "--runtime" => runtime = args.next().map(PathBuf::from),
            _ => return Err(format!("Unknown native service argument: {arg}")),
        }
    }
    if input.is_none() {
        let root = root
            .or_else(|| std::env::var_os("TRAINER_STUDIO_DATA_ROOT").map(PathBuf::from))
            .unwrap_or_else(|| {
                std::env::var_os("LOCALAPPDATA")
                    .map(PathBuf::from)
                    .unwrap_or_else(std::env::temp_dir)
                    .join("TrainerStudioRust")
            });
        let runtime = runtime
            .or_else(|| std::env::var_os("TRAINER_STUDIO_RUNTIME").map(PathBuf::from))
            .unwrap_or(
                std::env::current_exe()
                    .map_err(|e| e.to_string())?
                    .parent()
                    .ok_or("Missing native runtime directory")?
                    .to_path_buf(),
            );
        // Resolve CLI precedence once before any worker threads start. Child services and
        // in-process provider staging must use the same selected runtime and library.
        unsafe {
            std::env::set_var("TRAINER_STUDIO_RUNTIME", &runtime);
            std::env::set_var("TRAINER_STUDIO_DATA_ROOT", &root);
        }
        if std::env::var_os("TRAINER_STUDIO_RUST_COMPILER").is_none() {
            unsafe {
                std::env::set_var(
                    "TRAINER_STUDIO_RUST_COMPILER",
                    runtime.join("compiler/TrainerStudio.CompilerBridge.exe"),
                );
            }
        }
        if std::env::var_os("TRAINER_STUDIO_RUST_RUNTIME_DLL").is_none() {
            unsafe {
                std::env::set_var(
                    "TRAINER_STUDIO_RUST_RUNTIME_DLL",
                    runtime.join("studio_runtime.dll"),
                );
            }
        }
        return studio_services::server::run(root, runtime);
    }
    let input = input.ok_or("Specify --input request.json")?;
    let output = output.ok_or("Specify --output response.json")?;
    let bytes = studio_services::io::read_bounded(&input, 256 * 1024 * 1024)?;
    let request = serde_json::from_slice(&bytes).map_err(|e| format!("Invalid request: {e}"))?;
    let response = match studio_services::dispatch(&request) {
        Ok(result) => json!({"success":true,"result":result,"backend":"rust-native"}),
        Err(error) => json!({"success":false,"error":error,"backend":"rust-native"}),
    };
    fs::write(
        output,
        serde_json::to_vec(&response).map_err(|e| e.to_string())?,
    )
    .map_err(|e| e.to_string())?;
    Ok(())
}
