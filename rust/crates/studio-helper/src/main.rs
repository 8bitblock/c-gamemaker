use serde_json::json;
use std::{
    env, fs,
    io::Write,
    path::{Path, PathBuf},
};

fn main() {
    if let Err(error) = run() {
        eprintln!("{}", json!({"success":false,"error":error}));
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let mut args = env::args().skip(1);
    let mut plan = None;
    let mut output = None;
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--plan" => {
                if plan.is_some() {
                    return Err("Duplicate --plan".into());
                }
                plan = Some(PathBuf::from(args.next().ok_or("--plan needs a path")?));
            }
            "--output" => {
                if output.is_some() {
                    return Err("Duplicate --output".into());
                }
                output = Some(PathBuf::from(args.next().ok_or("--output needs a path")?));
            }
            "--help" | "-h" => {
                println!(
                    "trainer-studio-helper --plan PLAN.json --output HELPER.dll\nEmits a managed DLL, portable PDB and truthful mapped source using Rust."
                );
                return Ok(());
            }
            _ => return Err(format!("Unknown argument {arg}")),
        }
    }
    let plan_path = plan.ok_or("Supply --plan PLAN.json")?;
    let output = output.ok_or("Supply --output HELPER.dll")?;
    if output
        .extension()
        .and_then(|e| e.to_str())
        .is_none_or(|e| !e.eq_ignore_ascii_case("dll"))
    {
        return Err("--output must be a .dll file".into());
    }
    let length = fs::metadata(&plan_path)
        .map_err(|e| format!("Cannot read plan: {e}"))?
        .len();
    if length > 256 * 1024 * 1024 {
        return Err("Plan exceeds 256 MiB".into());
    }
    let input = fs::read(&plan_path).map_err(|e| e.to_string())?;
    let plan: studio_helper::model::Plan =
        serde_json::from_slice(&input).map_err(|e| format!("Invalid helper plan: {e}"))?;
    let output = if output.is_absolute() {
        output
    } else {
        env::current_dir().map_err(|e| e.to_string())?.join(output)
    };
    let pdb = output.with_extension("pdb");
    let pdb_name = pdb
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or("Invalid output name")?;
    let artifact = studio_helper::compile(&plan, pdb_name)?;
    let directory = output.parent().ok_or("Output has no parent directory")?;
    let source = directory.join(&artifact.source_name);
    for path in [&output, &pdb, &source] {
        if path == &plan_path {
            return Err("Output would replace the input plan".into());
        }
    }
    fs::create_dir_all(directory).map_err(|e| e.to_string())?;
    // Check every immutable output first, before creating any companion.
    for (path, bytes) in [
        (&output, artifact.dll.as_slice()),
        (&pdb, artifact.pdb.as_slice()),
        (&source, artifact.source.as_bytes()),
    ] {
        if path.exists() && fs::read(path).map_err(|e| e.to_string())? != bytes {
            return Err(format!(
                "Refusing to replace different existing artifact {}",
                path.display()
            ));
        }
    }
    write_new(&source, artifact.source.as_bytes())?;
    write_new(&pdb, &artifact.pdb)?;
    write_new(&output, &artifact.dll)?;
    println!(
        "{}",
        json!({"success":true,"generator":"rust-ecma335-v1","dllPath":output,"pdbPath":pdb,"sourcePath":source,"sha256":artifact.sha256,"typeCount":artifact.type_count,"methodCount":artifact.method_count})
    );
    Ok(())
}
fn write_new(path: &Path, bytes: &[u8]) -> Result<(), String> {
    match fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(path)
    {
        Ok(mut file) => {
            file.write_all(bytes)
                .and_then(|()| file.sync_all())
                .map_err(|e| format!("Cannot write {}: {e}", path.display()))?;
            Ok(())
        }
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
            if fs::read(path).map_err(|e| e.to_string())? == bytes {
                Ok(())
            } else {
                Err(format!("Artifact changed while writing {}", path.display()))
            }
        }
        Err(error) => Err(format!("Cannot create {}: {error}", path.display())),
    }
}
