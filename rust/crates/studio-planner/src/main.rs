use serde_json::json;
use std::{env, fs, path::PathBuf};
fn main() {
    if let Err(error) = run() {
        eprintln!("{}", json!({"success":false,"error":error}));
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let mut input = None;
    let mut output = None;
    let mut args = env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--input" => input = Some(PathBuf::from(args.next().ok_or("--input needs a path")?)),
            "--output" => output = Some(PathBuf::from(args.next().ok_or("--output needs a path")?)),
            "--help" => {
                println!("trainer-studio-planner --input REQUEST.json --output RESPONSE.json");
                return Ok(());
            }
            _ => return Err(format!("Unknown argument {arg}")),
        }
    }
    let input = input.ok_or("Supply --input")?;
    let output = output.ok_or("Supply --output")?;
    let size = fs::metadata(&input).map_err(|e| e.to_string())?.len();
    if size > 256 * 1024 * 1024 {
        return Err("Planner input exceeds 256 MiB".into());
    }
    let request = serde_json::from_slice(&fs::read(&input).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    let result = studio_planner::plan(&request)?;
    let bytes =
        serde_json::to_vec(&json!({"success":true,"result":result})).map_err(|e| e.to_string())?;
    use std::io::Write;
    let mut file = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&output)
        .map_err(|e| format!("Cannot create planner response: {e}"))?;
    file.write_all(&bytes).map_err(|e| e.to_string())?;
    println!("{}", json!({"success":true,"output":output}));
    Ok(())
}
