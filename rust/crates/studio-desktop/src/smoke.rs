//! Real, isolated integration smoke. All target writes are to a child of this
//! executable running --fixture; no installed game is selected or launched.

use serde_json::{Value, json};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Write};
use std::path::Path;
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::mpsc::{self, Receiver};
use std::time::{Duration, Instant};
use studio_core::{Bridge, RuntimePaths, label};
use studio_trainer::activation_request;

const TIMEOUT: Duration = Duration::from_secs(90);

pub fn run(runtime: &RuntimePaths, data_root: &Path) -> Result<Value, String> {
    if data_root.join("profiles.json").exists() {
        return Err("Smoke validation requires a new --data-root directory; the existing library was preserved.".into());
    }
    let started = Instant::now();
    let executable = std::env::current_exe().map_err(|error| error.to_string())?;
    let executable = executable
        .to_string_lossy()
        .trim_start_matches("\\\\?\\")
        .to_owned();
    let mut fixture = Fixture::spawn(Path::new(&executable))?;
    let mut maker = Bridge::spawn(&runtime.maker, data_root)?;
    let mut launcher = Bridge::spawn(&runtime.launcher, data_root)?;
    let mut checks = Vec::new();

    let library = invoke(&mut maker, "maker.library", json!({}))?;
    require(
        library["profiles"].as_array().is_some_and(Vec::is_empty),
        "Smoke library must be empty",
    )?;
    let name = "Rust smoke — こんにちは 🦀";
    let project = invoke(
        &mut maker,
        "maker.createProject",
        json!({"displayName":name,"executablePath":executable}),
    )?;
    require(
        project["displayName"].as_str() == Some(name),
        "Unicode project name did not round-trip",
    )?;
    let project_id = required_string(&project, "id")?;
    checks.push("Unicode project creation and isolated library");

    let processes = invoke(&mut maker, "maker.processes", json!({}))?;
    let process = processes
        .as_array()
        .and_then(|items| {
            items
                .iter()
                .find(|item| item["processId"].as_u64() == Some(u64::from(fixture.pid)))
        })
        .ok_or("Owned fixture was absent from the real process catalog")?;
    let ticks = process["startTimeUtcTicks"]
        .as_str()
        .map(str::to_owned)
        .or_else(|| {
            process["startTimeUtcTicks"]
                .as_u64()
                .map(|value| value.to_string())
        })
        .ok_or("Fixture process start-time identity was missing")?;
    let attached = invoke(
        &mut maker,
        "maker.attach",
        json!({"projectId":project_id,"processId":fixture.pid,"startTimeUtcTicks":ticks}),
    )?;
    require(
        attached["memory"]["attached"].as_bool() == Some(true),
        "Maker did not attach to owned fixture",
    )?;
    let session_id = required_string(&attached["memory"], "sessionId")?;
    let memory_parameters = json!({"projectId":project_id,"sessionId":session_id,"address":format!("0x{:X}",fixture.address),"valueKind":"Int32"});
    let read = invoke(&mut maker, "maker.memory.read", memory_parameters.clone())?;
    require(
        read["value"].as_str() == Some("1234"),
        "Maker memory read returned the wrong fixture value",
    )?;
    let mut write = memory_parameters.clone();
    // Maker numeric edits are strings on the established JSON boundary.
    write["value"] = json!("2345");
    invoke(&mut maker, "maker.memory.write", write)?;
    fixture.expect_value(2345)?;
    fixture.command("set 1234")?;
    checks.push("Exact PID/start-time attachment and real memory read/write");

    let mut scan = memory_parameters.clone();
    scan["startAddress"] = json!(format!("0x{:X}", fixture.address));
    scan["endAddress"] = json!(format!("0x{:X}", fixture.address + 4));
    scan["value"] = json!("1234");
    scan["comparison"] = json!("Exact");
    scan["maximumResults"] = json!(100);
    invoke(&mut maker, "maker.memory.scan", scan)?;
    let results = wait_for(
        &mut maker,
        "maker.memory.results",
        memory_parameters.clone(),
        |value| value["running"].as_bool() == Some(false),
    )?;
    require(
        results["items"].as_array().is_some_and(|items| {
            items.iter().any(|item| {
                parse_address(&item["address"]) == Some(fixture.address)
                    && item["value"].as_str() == Some("1234")
            })
        }),
        "Bounded memory scan did not find the owned fixture cell",
    )?;
    checks.push("Bounded scanner search and result address");

    let modules = invoke(
        &mut maker,
        "maker.memory.modules",
        memory_parameters.clone(),
    )?;
    let module = modules["items"].as_array().and_then(|items| items.iter().find(|item| {
        parse_address(&item["address"]).zip(item["size"].as_u64()).is_some_and(|(base, size)| fixture.address >= base && fixture.address + 4 <= base + size)
    })).ok_or("Fixture cell is not inside a loaded module; publishable memory recipes cannot be tested")?;
    let base = parse_address(&module["address"]).ok_or("Module base address was invalid")?;
    let offset = i64::try_from(fixture.address - base).map_err(|error| error.to_string())?;
    let module_name = required_string(module, "name")?;
    let recipe =
        json!({"kind":"ModuleOffset","module":module_name,"offset":offset,"pointerOffsets":[]});
    let module_literal = serde_json::to_string(&module_name).map_err(|error| error.to_string())?;
    let resolve = format!(
        "var address = Resolve(new AddressRecipe {{ Kind = AddressKind.ModuleOffset, Module = {module_literal}, Offset = {offset}L }});\n"
    );
    let script_code = format!(
        "var amount = Inputs.Number<int>(\"amount\", 4321, label: \"Amount\");\n{resolve}Write<int>(address, amount);\nLog(\"Rust bridge: こんにちは 🦀 / \" + Read<int>(address));\nReportState(\"fixture\", \"Fixture value\", Read<int>(address).ToString());"
    );
    let compilation = invoke(
        &mut maker,
        "maker.compile",
        json!({"projectId":project_id,"code":script_code}),
    )?;
    require(
        compilation["success"].as_bool() == Some(true),
        &format!("Declared-input script did not compile: {compilation}"),
    )?;
    let preview = invoke(
        &mut maker,
        "maker.inputs.preview",
        json!({"code":script_code}),
    )?;
    require(
        preview["parameters"].as_array().is_some_and(|inputs| {
            inputs.len() == 1 && inputs[0]["key"] == "amount" && inputs[0]["defaultValue"] == "4321"
        }),
        "Script-declared input preview did not match",
    )?;
    checks.push("C# compilation and declared numeric input preview");

    let mut controls = vec![
        control("Script", "Declared input / Unicode log", &recipe, "0"),
        control("ScriptToggle", "Script toggle", &recipe, "0"),
        control("Button", "Set value", &recipe, "3456"),
        control("Slider", "Adjust value", &recipe, "25"),
        control("Toggle", "Freeze value", &recipe, "777"),
        control("Watch", "Watch value", &recipe, "0"),
        control("Script", "Cancelable script", &recipe, "0"),
    ];
    controls[0]["script"] = json!(script_code);
    controls[0]["parameters"] = preview["parameters"].clone();
    controls[0]["scriptDefinesInputs"] = json!(true);
    controls[1]["script"] = json!(format!(
        "{resolve}Write<int>(address, 901); Log(\"toggle on\");"
    ));
    controls[1]["disableScript"] = json!(format!(
        "{resolve}Write<int>(address, 902); Log(\"toggle off\");"
    ));
    controls[6]["script"] = json!("Log(\"cancelable script started\"); await Delay(30000);");
    let mut saved_project = Value::Null;
    for control in &controls {
        saved_project = invoke(
            &mut maker,
            "maker.saveControl",
            json!({"projectId":project_id,"control":control}),
        )?;
    }
    require(
        saved_project["controls"]
            .as_array()
            .is_some_and(|items| items.len() == controls.len()),
        "Saved project control count differs",
    )?;
    invoke(&mut maker, "maker.publish", json!({"projectId":project_id}))?;
    invoke(&mut maker, "maker.detach", json!({}))?;
    checks.push("Save seven controls and publish an accepted fixture build");

    let trainers = invoke(&mut launcher, "launcher.library", json!({}))?;
    require(
        trainers["trainers"]
            .as_array()
            .is_some_and(|items| items.iter().any(|item| item["id"] == project_id)),
        "Published fixture is absent from Trainer library",
    )?;
    let detail = invoke(&mut launcher, "launcher.open", json!({"id":project_id}))?;
    require(
        detail["buildMatches"].as_bool() == Some(true),
        "Published fixture fingerprint did not match",
    )?;
    // Use the persisted controls, including host-normalized input declarations.
    controls = detail["controls"]
        .as_array()
        .cloned()
        .ok_or("Published controls were absent")?;
    let attached = invoke(
        &mut launcher,
        "launcher.attach",
        json!({"id":project_id,"processId":fixture.pid,"startTimeUtcTicks":ticks}),
    )?;
    require(
        attached["memory"]["attached"].as_bool() == Some(true),
        "Trainer did not attach to owned fixture",
    )?;
    checks.push("Published library discovery and exact fixture attachment");

    let declared = find_control(&controls, "Declared input / Unicode log")?;
    let selected_inputs = HashMap::from([("amount".to_owned(), "4567".to_owned())]);
    activate(
        &mut launcher,
        &project_id,
        declared,
        false,
        selected_inputs,
        None,
    )?;
    let completed = wait_script(&mut launcher, &label(declared, "id"), "completed")?;
    fixture.expect_value(4567)?;
    require(
        completed["scriptLogs"].as_array().is_some_and(|logs| {
            logs.iter()
                .any(|log| log["message"].as_str() == Some("Rust bridge: こんにちは 🦀 / 4567"))
        }),
        "Unicode script output did not round-trip",
    )?;
    require(
        completed["scriptObservations"]
            .as_array()
            .is_some_and(|observations| {
                observations
                    .iter()
                    .any(|item| item["key"] == "fixture" && item["value"] == "4567")
            }),
        "Script observation was absent",
    )?;
    checks.push(
        "Shared UI activation payload: Script inputs, Unicode logs, observations, memory readback",
    );

    let toggle = find_control(&controls, "Script toggle")?;
    activate(
        &mut launcher,
        &project_id,
        toggle,
        false,
        HashMap::new(),
        None,
    )?;
    let enabled = wait_script(&mut launcher, &label(toggle, "id"), "completed")?;
    fixture.expect_value(901)?;
    require(
        control_state(&enabled, toggle)["enabled"].as_bool() == Some(true),
        "Script toggle On did not become confirmed enabled",
    )?;
    activate(
        &mut launcher,
        &project_id,
        toggle,
        true,
        HashMap::new(),
        None,
    )?;
    let disabled = wait_script(&mut launcher, &label(toggle, "id"), "completed")?;
    fixture.expect_value(902)?;
    require(
        control_state(&disabled, toggle)["enabled"].as_bool() == Some(false),
        "Script toggle Off did not become confirmed disabled",
    )?;
    checks.push("Shared UI activation payload: ScriptToggle On and Off");

    let button = find_control(&controls, "Set value")?;
    activate(
        &mut launcher,
        &project_id,
        button,
        false,
        HashMap::new(),
        None,
    )?;
    fixture.expect_value(3456)?;
    let slider = find_control(&controls, "Adjust value")?;
    activate(
        &mut launcher,
        &project_id,
        slider,
        false,
        HashMap::new(),
        Some("42"),
    )?;
    fixture.expect_value(42)?;
    checks.push("Shared UI activation payload: Button and Slider write/readback");

    let freeze = find_control(&controls, "Freeze value")?;
    activate(
        &mut launcher,
        &project_id,
        freeze,
        false,
        HashMap::new(),
        None,
    )?;
    fixture.wait_value(777)?;
    fixture.command("set 888")?;
    fixture.wait_value(777)?;
    activate(
        &mut launcher,
        &project_id,
        freeze,
        true,
        HashMap::new(),
        None,
    )?;
    fixture.command("set 888")?;
    std::thread::sleep(Duration::from_millis(160));
    fixture.expect_value(888)?;
    checks.push("Shared UI activation payload: Toggle repeating write and disable drain");

    let watch = find_control(&controls, "Watch value")?;
    activate(
        &mut launcher,
        &project_id,
        watch,
        false,
        HashMap::new(),
        None,
    )?;
    let watched = wait_for(&mut launcher, "launcher.status", json!({}), |status| {
        control_state(status, watch)["value"] == "888"
    })?;
    require(
        control_state(&watched, watch)["enabled"].as_bool() == Some(true),
        "Watch was not enabled",
    )?;
    fixture.command("set 889")?;
    wait_for(&mut launcher, "launcher.status", json!({}), |status| {
        control_state(status, watch)["value"] == "889"
    })?;
    activate(
        &mut launcher,
        &project_id,
        watch,
        true,
        HashMap::new(),
        None,
    )?;
    fixture.expect_value(889)?;
    checks.push("Shared UI activation payload: Watch changes and disable without writes");

    let cancelable = find_control(&controls, "Cancelable script")?;
    activate(
        &mut launcher,
        &project_id,
        cancelable,
        false,
        HashMap::new(),
        None,
    )?;
    wait_for(&mut launcher, "launcher.status", json!({}), |status| {
        status["script"]["running"].as_bool() == Some(true)
    })?;
    invoke(&mut launcher, "launcher.stopScript", json!({}))?;
    wait_script(&mut launcher, &label(cancelable, "id"), "stopped")?;
    checks.push("Stop script cancellation");

    let window = invoke(&mut launcher, "launcher.gameWindow", json!({}))?;
    require(
        window["processId"].as_u64() == Some(u64::from(fixture.pid)),
        "Game-window snapshot lost fixture process identity",
    )?;
    require(
        window["available"].as_bool() == Some(false),
        "Hidden fixture unexpectedly supplied a visible game window",
    )?;
    invoke(&mut launcher, "launcher.detach", json!({}))?;
    let detached = invoke(&mut launcher, "launcher.status", json!({}))?;
    require(
        detached["memory"]["attached"].as_bool() != Some(true),
        "Trainer remained attached after detach",
    )?;
    let (method, parameters) = activation_request(&project_id, button, false, HashMap::new(), None);
    require(
        launcher.invoke(method, parameters, TIMEOUT).is_err(),
        "Detached trainer unexpectedly accepted an activation",
    )?;
    checks.push("Game-window identity, detach, and rejection after detach");

    launcher.shutdown();
    maker.shutdown();
    fixture.shutdown();
    checks.push("Owned fixture and host shutdown");
    Ok(
        json!({"success":true,"checks":checks,"controlCount":controls.len(),"projectId":project_id,"fixturePid":fixture.pid,"fixtureAddress":format!("0x{:X}",fixture.address),"runtime":runtime.root,"dataRoot":data_root,"elapsedMilliseconds":started.elapsed().as_millis()}),
    )
}

fn invoke(bridge: &mut Bridge, method: &str, parameters: Value) -> Result<Value, String> {
    let result = bridge
        .invoke(method, parameters, TIMEOUT)
        .map_err(|error| format!("{method}: {error}"))?;
    if result["success"].as_bool() == Some(false) {
        return Err(format!("{method} reported failure: {result}"));
    }
    Ok(result)
}

fn require(condition: bool, message: &str) -> Result<(), String> {
    if condition {
        Ok(())
    } else {
        Err(message.to_owned())
    }
}

fn required_string(value: &Value, key: &str) -> Result<String, String> {
    value[key]
        .as_str()
        .filter(|value| !value.is_empty())
        .map(str::to_owned)
        .ok_or_else(|| format!("Required result property '{key}' was missing"))
}

fn parse_address(value: &Value) -> Option<u64> {
    value.as_u64().or_else(|| {
        value.as_str().and_then(|text| {
            if let Some(hex) = text.strip_prefix("0x").or_else(|| text.strip_prefix("0X")) {
                u64::from_str_radix(hex, 16).ok()
            } else {
                text.parse().ok()
            }
        })
    })
}

fn control(kind: &str, name: &str, recipe: &Value, value: &str) -> Value {
    json!({"id":uuid::Uuid::new_v4().to_string(),"name":name,"kind":kind,"valueKind":"Int32","recipe":recipe,"value":value,"minimum":0,"maximum":100,"step":1,"intervalMs":50,"hotkey":"","script":"Log(\"Fixture\");","disableScript":"","timeoutSeconds":60,"parameters":[],"scriptDefinesInputs":false})
}

fn find_control<'a>(controls: &'a [Value], name: &str) -> Result<&'a Value, String> {
    controls
        .iter()
        .find(|item| item["name"].as_str() == Some(name))
        .ok_or_else(|| format!("Published fixture control missing: {name}"))
}

fn control_state<'a>(status: &'a Value, control: &Value) -> &'a Value {
    static NULL: Value = Value::Null;
    status["controls"]
        .as_array()
        .and_then(|items| items.iter().find(|item| item["controlId"] == control["id"]))
        .unwrap_or(&NULL)
}

fn activate(
    bridge: &mut Bridge,
    trainer_id: &str,
    control: &Value,
    enabled: bool,
    inputs: HashMap<String, String>,
    slider_value: Option<&str>,
) -> Result<Value, String> {
    let (method, parameters) =
        activation_request(trainer_id, control, enabled, inputs, slider_value);
    invoke(bridge, method, parameters)
}

fn wait_for(
    bridge: &mut Bridge,
    method: &str,
    parameters: Value,
    predicate: impl Fn(&Value) -> bool,
) -> Result<Value, String> {
    let deadline = Instant::now() + Duration::from_secs(15);
    loop {
        let value = invoke(bridge, method, parameters.clone())?;
        if predicate(&value) {
            return Ok(value);
        }
        if Instant::now() >= deadline {
            return Err(format!("Timed out awaiting {method}: {value}"));
        }
        std::thread::sleep(Duration::from_millis(30));
    }
}

fn wait_script(bridge: &mut Bridge, control_id: &str, expected: &str) -> Result<Value, String> {
    let value = wait_for(bridge, "launcher.status", json!({}), |status| {
        status["scriptRun"]["controlId"].as_str() == Some(control_id)
            && status["script"]["running"].as_bool() == Some(false)
    })?;
    require(
        value["script"]["state"].as_str() == Some(expected),
        &format!("Expected script '{expected}', got {}", value["script"]),
    )?;
    Ok(value)
}

struct Fixture {
    child: Child,
    input: Option<ChildStdin>,
    output: Receiver<Result<Value, String>>,
    pid: u32,
    address: u64,
    stopped: bool,
}

impl Fixture {
    fn spawn(executable: &Path) -> Result<Self, String> {
        let mut command = Command::new(executable);
        command
            .arg("--fixture")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000);
        }
        let mut child = command.spawn().map_err(|error| error.to_string())?;
        let input = child.stdin.take();
        let output = child.stdout.take().ok_or("Fixture stdout missing")?;
        let (sender, receiver) = mpsc::channel();
        std::thread::spawn(move || {
            for line in BufReader::new(output).lines() {
                let parsed = line.map_err(|error| error.to_string()).and_then(|line| {
                    serde_json::from_str(&line).map_err(|error| error.to_string())
                });
                if sender.send(parsed).is_err() {
                    break;
                }
            }
        });
        let mut fixture = Self {
            pid: child.id(),
            child,
            input,
            output: receiver,
            address: 0,
            stopped: false,
        };
        let hello = fixture.receive()?;
        require(
            hello["pid"].as_u64() == Some(u64::from(fixture.pid)),
            "Fixture greeting PID did not match owned child",
        )?;
        require(
            hello["value"].as_i64() == Some(1234),
            "Fixture initial value was wrong",
        )?;
        fixture.address = parse_address(&hello["address"])
            .filter(|address| *address > 0)
            .ok_or("Fixture greeting address was missing")?;
        Ok(fixture)
    }

    fn receive(&mut self) -> Result<Value, String> {
        self.output
            .recv_timeout(Duration::from_secs(10))
            .map_err(|error| format!("Fixture response: {error}"))?
    }

    fn command(&mut self, command: &str) -> Result<Value, String> {
        let input = self.input.as_mut().ok_or("Fixture input is closed")?;
        writeln!(input, "{command}")
            .and_then(|_| input.flush())
            .map_err(|error| error.to_string())?;
        self.receive()
    }

    fn expect_value(&mut self, expected: i32) -> Result<(), String> {
        let value = self.command("read")?;
        require(
            value["value"].as_i64() == Some(i64::from(expected)),
            &format!("Fixture expected {expected}, read {value}"),
        )
    }

    fn wait_value(&mut self, expected: i32) -> Result<(), String> {
        let deadline = Instant::now() + Duration::from_secs(5);
        loop {
            let value = self.command("read")?;
            if value["value"].as_i64() == Some(i64::from(expected)) {
                return Ok(());
            }
            if Instant::now() >= deadline {
                return Err(format!("Fixture never reached {expected}: {value}"));
            }
            std::thread::sleep(Duration::from_millis(20));
        }
    }

    fn shutdown(&mut self) {
        if self.stopped {
            return;
        }
        self.stopped = true;
        if let Some(mut input) = self.input.take() {
            let _ = writeln!(input, "exit");
            let _ = input.flush();
        }
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if matches!(self.child.try_wait(), Ok(Some(_))) {
                return;
            }
            std::thread::sleep(Duration::from_millis(15));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        self.shutdown();
    }
}
