use std::io::{Read, Write};
fn main() {
    let result = run();
    if let Err(error) = result {
        eprintln!("{}", serde_json::json!({"success":false,"error":error}));
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let mut input = None;
    let mut output = None;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--input" => input = Some(args.next().ok_or("--input needs a file")?),
            "--output" => output = Some(args.next().ok_or("--output needs a file")?),
            _ => return Err(format!("Unknown argument: {arg}")),
        }
    }
    let bytes = if let Some(path) = input {
        std::fs::read(path).map_err(|e| e.to_string())?
    } else {
        let mut bytes = Vec::new();
        std::io::stdin()
            .take(8 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|e| e.to_string())?;
        bytes
    };
    if bytes.len() > 8 * 1024 * 1024 {
        return Err("Discovery request exceeds 8 MiB".into());
    }
    let request =
        serde_json::from_slice(&bytes).map_err(|e| format!("Invalid discovery JSON: {e}"))?;
    let result = studio_discovery::dispatch(&request)?;
    let bytes = serde_json::to_vec(&serde_json::json!({"success":true,"result":result}))
        .map_err(|e| e.to_string())?;
    if let Some(path) = output {
        std::fs::write(path, bytes).map_err(|e| e.to_string())?;
    } else {
        std::io::stdout()
            .write_all(&bytes)
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}
