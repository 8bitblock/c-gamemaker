//! Owned-target debugger integration probe; invokes the actual Rust session and raw semantic engine.
#[cfg(windows)]
fn main() {
    if let Err(error) = run() {
        eprintln!("{error}");
        std::process::exit(1);
    }
}
#[cfg(not(windows))]
fn main() {
    eprintln!("This probe requires Windows.");
    std::process::exit(1);
}
#[cfg(windows)]
fn run() -> Result<(), String> {
    use serde_json::{Value, json};
    use std::{
        path::{Path, PathBuf},
        process::{Command, Stdio},
        time::{Duration, Instant},
    };
    use studio_discovery::{DebuggerSession, semantic::SemanticProcess};
    let args = std::env::args().skip(1).collect::<Vec<_>>();
    if args.len() != 3 {
        return Err("Usage: debugger_probe FIXTURE_EXE SEMANTIC_BRIDGE_EXE FIXTURE_SOURCE".into());
    }
    let fixture = std::fs::canonicalize(&args[0]).map_err(|e| e.to_string())?;
    let fixture = PathBuf::from(fixture.to_string_lossy().trim_start_matches(r"\\?\"));
    let source = std::fs::canonicalize(&args[2]).map_err(|e| e.to_string())?;
    let source = PathBuf::from(source.to_string_lossy().trim_start_matches(r"\\?\"));
    let root =
        std::env::temp_dir().join(format!("trainer-rust-debug-probe-{}", uuid::Uuid::new_v4()));
    std::fs::create_dir(&root).map_err(|e| e.to_string())?;
    struct Owned(std::process::Child, PathBuf);
    impl Drop for Owned {
        fn drop(&mut self) {
            let _ = self.0.kill();
            let _ = self.0.wait();
            let _ = std::fs::remove_dir_all(&self.1);
        }
    }
    let mut command = Command::new(&fixture);
    command
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    use std::os::windows::process::CommandExt;
    command.creation_flags(0x08000000);
    let owned = Owned(command.spawn().map_err(|e| e.to_string())?, root.clone());
    let pid = owned.0.id();
    let mut bridge = SemanticProcess::start(Path::new(&args[1]))?;
    let mut session = DebuggerSession::default();
    let id = uuid::Uuid::new_v4().to_string();
    let profile = json!({"id":id,"executablePath":fixture,"backend":"Clr","sourceRoot":source.parent(),"launchArguments":"","workingDirectory":""});
    let source_text = std::fs::read_to_string(&source).map_err(|e| e.to_string())?;
    let line = source_text
        .lines()
        .position(|l| l.contains("BREAKPOINT_TEST"))
        .ok_or("Missing owned breakpoint marker")?
        + 1;
    let mut invoke = |method: &str, parameters: Value| -> Result<Value, String> {
        match method {
            "semantic.events" => Ok(json!(bridge.take_events())),
            "semantic.debug.selectArchitecture" => {
                if parameters["architecture"]
                    != bridge.invoke("semantic.process.info", json!({}))?["architecture"]
                {
                    return Err(
                        "Probe requires a semantic bridge matching the fixture architecture".into(),
                    );
                }
                Ok(Value::Null)
            }
            "inspection.prepareDebug" => Ok(Value::Null),
            "process.list" => Ok(json!([
                studio_runtime::windows::process_identity(pid).map_err(|e| e.to_string())?
            ])),
            "process.identity" => studio_runtime::windows::process_identity(
                parameters["processId"].as_u64().ok_or("Missing PID")? as u32,
            )
            .map_err(|e| e.to_string()),
            "process.modules" => studio_runtime::windows::process_modules(
                parameters["processId"].as_u64().ok_or("Missing PID")? as u32,
            )
            .map_err(|e| e.to_string()),
            _ => bridge.invoke(method, parameters),
        }
    };
    let mut checks = Vec::new();
    let outcome = (|| -> Result<Value, String> {
        std::thread::sleep(Duration::from_millis(200));
        session.dispatch(
            "maker.debug.setBreakpoint",
            &json!({"projectId":id,"path":source,"line":line}),
            &profile,
            &root,
            &mut invoke,
        )?;
        checks.push("saved checksum-verified source breakpoint");
        session.dispatch(
            "maker.debug.attach",
            &json!({"projectId":id,"processId":pid}),
            &profile,
            &root,
            &mut invoke,
        )?;
        checks.push("attached exact owned process");
        let identity = studio_runtime::windows::process_identity(pid).map_err(|e| e.to_string())?;
        let lease = root.join("leases").join(format!(
            "{pid}-{}.worker.lock",
            identity["startTimeUtcTicks"]
        ));
        use std::os::windows::fs::OpenOptionsExt;
        if std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&lease)
            .is_ok()
        {
            return Err("Debugger did not retain the shared target ownership lease".into());
        }
        checks.push("competing target ownership refused");
        let until = Instant::now() + Duration::from_secs(15);
        let mut state;
        loop {
            state = session.dispatch(
                "maker.debug.status",
                &json!({"projectId":id}),
                &profile,
                &root,
                &mut invoke,
            )?["state"]
                .clone();
            if state["status"] == "Stopped" {
                break;
            }
            if Instant::now() > until {
                return Err(format!(
                    "Owned fixture did not hit source breakpoint: {state}; {}",
                    session.dispatch(
                        "maker.debug.breakpoints",
                        &json!({"projectId":id}),
                        &profile,
                        &root,
                        &mut invoke
                    )?
                ));
            }
            std::thread::sleep(Duration::from_millis(100));
        }
        let generation = state["generation"]
            .as_u64()
            .ok_or("No stopped generation")?;
        let thread = state["threadId"].as_u64().ok_or("No breakpoint thread")?;
        checks.push("source breakpoint stopped owned fixture");
        let frames = session.dispatch(
            "maker.debug.stack",
            &json!({"projectId":id,"generation":generation,"threadId":thread}),
            &profile,
            &root,
            &mut invoke,
        )?;
        let frame = frames
            .as_array()
            .and_then(|f| {
                f.iter()
                    .find(|f| f["method"].as_str().is_some_and(|m| m.contains("Tick")))
            })
            .ok_or_else(|| format!("Tick frame absent: {frames}"))?;
        if frame["sourceVerified"] != true {
            return Err(format!("Fixture source checksum was not verified: {frame}"));
        }
        checks.push("stack and source checksum verified");
        let frame_id = frame["id"].clone();
        let locals = session.dispatch(
            "maker.debug.locals",
            &json!({"projectId":id,"generation":generation,"frameId":frame_id}),
            &profile,
            &root,
            &mut invoke,
        )?;
        if !locals.as_array().is_some_and(|list| {
            list.iter()
                .any(|l| l["name"] == "marker" && l["value"] == "424242")
        }) {
            return Err(format!("Expected owned local marker: {locals}"));
        }
        checks.push("named local 424242 read");
        for (expression, expected) in [
            ("player.Health", "123"),
            ("player.Items[122]", "555"),
            ("player.Details.Score", "42"),
        ] {
            let value=session.dispatch("maker.debug.evaluate",&json!({"projectId":id,"generation":generation,"frameId":frame_id,"expression":expression}),&profile,&root,&mut invoke)?;
            if value["available"] != true || value["value"] != expected {
                return Err(format!("Watch {expression} expected {expected}: {value}"));
            }
        }
        checks.push("instance fields, array indexing and nested struct read");
        let array=session.dispatch("maker.debug.evaluate",&json!({"projectId":id,"generation":generation,"frameId":frame_id,"expression":"player.Items"}),&profile,&root,&mut invoke)?;
        let page=session.dispatch("maker.debug.children",&json!({"projectId":id,"generation":generation,"reference":array["reference"],"start":100}),&profile,&root,&mut invoke)?;
        if page.as_array().is_none_or(|a| {
            a.len() != 23
                || a.last()
                    .is_none_or(|v| v["name"] != "[122]" || v["value"] != "555")
        }) {
            return Err(format!("Array paging mismatch: {page}"));
        }
        checks.push("child paging retained real array index 122");
        if session.dispatch("maker.debug.evaluate",&json!({"projectId":id,"generation":generation,"frameId":frame_id,"expression":"player.ToString()"}),&profile,&root,&mut invoke).is_ok(){return Err("Unsafe watch call accepted".into());}
        checks.push("watch method calls rejected");
        session.dispatch(
            "maker.debug.step",
            &json!({"projectId":id,"generation":generation,"threadId":thread,"kind":"over"}),
            &profile,
            &root,
            &mut invoke,
        )?;
        if session
            .dispatch(
                "maker.debug.locals",
                &json!({"projectId":id,"generation":generation,"frameId":frame_id}),
                &profile,
                &root,
                &mut invoke,
            )
            .is_ok()
        {
            return Err("Stale frame accepted after step".into());
        }
        checks.push("step invalidated old frame generation");
        Ok(json!({"success":true,"checks":checks,"processId":pid,"backend":state["backend"]}))
    })();
    let cleanup = session.shutdown(&mut invoke);
    let mut result = outcome?;
    cleanup?;
    studio_runtime::windows::process_identity(pid)
        .map_err(|e| format!("Detach killed target: {e}"))?;
    let identity = studio_runtime::windows::process_identity(pid).map_err(|e| e.to_string())?;
    let lease = root.join("leases").join(format!(
        "{pid}-{}.worker.lock",
        identity["startTimeUtcTicks"]
    ));
    use std::os::windows::fs::OpenOptionsExt;
    let released = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(0)
        .open(lease)
        .map_err(|e| format!("Detach retained ownership lease: {e}"))?;
    drop(released);
    result["checks"]
        .as_array_mut()
        .ok_or("No checks")?
        .push(json!("detach preserved owned process and released lease"));
    drop(bridge);
    drop(owned);
    println!("{result}");
    Ok(())
}
