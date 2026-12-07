//! Explicit, isolated smoke test. Builds and launches only the bundled cooperative SDK fixture.
use serde_json::{Value, json};
use std::path::PathBuf;
use studio_planner::services;
fn main() {
    match run() {
        Ok(value) => println!("{}", serde_json::to_string_pretty(&value).unwrap()),
        Err(error) => {
            eprintln!("{}", json!({"success":false,"error":error}));
            std::process::exit(1);
        }
    }
}
fn run() -> Result<Value, String> {
    let root = std::env::temp_dir().join(format!(
        "trainer-studio-adapter-smoke-{}",
        uuid::Uuid::new_v4().simple()
    ));
    std::fs::create_dir(&root).map_err(|e| e.to_string())?;
    let runtime = std::env::args()
        .nth(1)
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../../artifacts/rust-runtime")
        });
    let project = uuid::Uuid::new_v4().to_string();
    let mut checks = vec![];
    struct Cleanup {
        root: PathBuf,
        project: String,
    }
    impl Drop for Cleanup {
        fn drop(&mut self) {
            let _ = services::invoke(
                "maker.adapter.stopSample",
                &json!({"parameters":{"projectId":self.project}}),
            );
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }
    let _cleanup = Cleanup {
        root: root.clone(),
        project: project.clone(),
    };
    let adapter = services::invoke(
        "maker.adapter.starter",
        &json!({"parameters":{"runtime":"CoreClr"}}),
    )?;
    let request = |parameters: Value| json!({"parameters":parameters,"profile":{"id":project},"root":root,"runtime":runtime});
    services::invoke(
        "maker.adapter.buildSample",
        &request(json!({"projectId":project,"adapter":adapter,"directory":root})),
    )?;
    checks.push("Built bundled cooperative .NET sample with Rust orchestration");
    let launch = services::invoke(
        "maker.adapter.launchSample",
        &request(json!({"projectId":project,"adapter":adapter})),
    )?;
    if launch["success"] != true {
        return Err("Sample launch did not succeed".into());
    }
    checks.push("Built fingerprint-bound adapter and launched owned process through native startup hook environment");
    let arguments = json!({"projectId":project,"adapterId":adapter["id"],"sampleSessionId":launch["sampleSessionId"]});
    let result = services::invoke("maker.adapter.testSample", &request(arguments.clone()))?;
    for (key, expected) in [
        ("money", "105"),
        ("entityCount", "2"),
        ("x", "1"),
        ("y", "2"),
        ("z", "3"),
    ] {
        if result["values"][key] != expected {
            return Err(format!(
                "Readback {key}: expected {expected}, got {}",
                result["values"][key]
            ));
        }
    }
    checks.push("Owned sample add/spawn/teleport/browse returned exact readbacks");
    let mut wrong = arguments.clone();
    wrong["sampleSessionId"] = json!(uuid::Uuid::new_v4().to_string());
    if services::invoke("maker.adapter.testSample", &request(wrong)).is_ok() {
        return Err("A stale sample session was accepted".into());
    }
    checks.push("Stale sample identity rejected before mutations");
    services::invoke("maker.adapter.stopSample", &request(arguments.clone()))?;
    if services::invoke("maker.adapter.testSample", &request(arguments)).is_ok() {
        return Err("A stopped sample accepted a command".into());
    }
    checks.push("Owned sample stopped and rejected later commands");
    let completion = services::invoke(
        "maker.complete",
        &json!({"parameters":{"code":"Inputs.","position":7},"profile":{"files":[]}}),
    )?;
    let item = completion["items"]
        .as_array()
        .ok_or("No completions")?
        .iter()
        .find(|item| item["text"] == "Slider")
        .ok_or("No Slider completion")?;
    let description = services::invoke(
        "maker.complete.description",
        &json!({"parameters":{"detailId":item["detailId"]}}),
    )?;
    if description
        .as_str()
        .is_none_or(|text| !text.contains("Slider"))
    {
        return Err("Completion description missing its original signature".into());
    }
    checks.push("Completion detail retained against original analysis batch");
    Ok(json!({"success":true,"checks":checks,"values":result["values"]}))
}
