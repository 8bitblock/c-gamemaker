//! End-to-end helper validation through the same Rust bridge as the native Maker.
//! Generates only in an empty isolated library and writes only to an owned fixture.

use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{BufRead, BufReader, Write},
    path::{Path, PathBuf},
    process::{Child, ChildStdin, Command, Stdio},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};
use studio_core::{Bridge, RpcEvent, RuntimePaths};

const RPC_TIMEOUT: Duration = Duration::from_secs(60);
const GENERATION_TIMEOUT: Duration = Duration::from_secs(180);

pub fn run(runtime: &RuntimePaths, data_root: &Path, fixture_path: &Path) -> Result<Value, String> {
    require_empty_root(data_root)?;
    let fixture_path = canonical(fixture_path)?;
    require(
        fixture_path
            .file_name()
            .and_then(|name| name.to_str())
            .is_some_and(|name| name.eq_ignore_ascii_case("TrainerStudio.MemoryFixture.exe")),
        "--helper-fixture must be the owned TrainerStudio.MemoryFixture.exe test target",
    )?;
    for extension in ["dll", "runtimeconfig.json", "deps.json"] {
        require(
            fixture_path.with_extension(extension).is_file(),
            &format!(
                "Fixture companion .{extension} is missing; use the complete Release output folder"
            ),
        )?;
    }
    fs::create_dir_all(data_root).map_err(|error| error.to_string())?;
    let root = canonical(data_root)?;
    let started = Instant::now();
    let mut session = Session {
        bridge: Bridge::spawn(&runtime.maker, &root)?,
        events: Vec::new(),
        fixture: None,
    };
    let mut checks = Vec::new();
    let library = session.call("maker.library", json!({}), RPC_TIMEOUT)?;
    require(
        library["profiles"].as_array().is_some_and(Vec::is_empty),
        "Helper smoke library is not empty",
    )?;
    let project = session.call(
        "maker.createProject",
        json!({"displayName":"Rust helper smoke — こんにちは", "executablePath":fixture_path}),
        RPC_TIMEOUT,
    )?;
    let project_id = string(&project, "id")?;
    checks.push("New isolated project through the Rust Maker bridge");

    let generation_started = Instant::now();
    let generated = session.generate(&project_id, None)?;
    let first_generation_ms = generation_started.elapsed().as_millis();
    validate_generation(&generated, &project_id, false)?;
    let helper = &generated["helper"];
    let artifact_id = string(helper, "artifactId")?;
    let starter_id = string(&generated["starter"], "id")?;
    let starter = string(&generated["starter"], "script")?;
    require(
        starter.contains(&format!("#r \"trainer-helper:{artifact_id}\"")),
        "Starter does not reference the emitted helper artifact",
    )?;
    require(
        generated["profile"]["controls"]
            .as_array()
            .is_some_and(|items| {
                items
                    .iter()
                    .any(|item| item["id"] == starter_id && item["script"] == starter)
            }),
        "Generated starter was not committed to the project",
    )?;
    checks.push("Rust-emitted CLR helper generation and committed starter reference");

    let artifact_files = verify_artifacts(helper, &generated["profile"], &root)?;
    checks.push("Nonempty DLL, PDB, source and member index with independent SHA-256 verification");
    let current = session.call(
        "maker.helper.current",
        json!({"projectId":project_id}),
        RPC_TIMEOUT,
    )?;
    require(
        current["artifactId"] == artifact_id && current["starterId"] == starter_id,
        "Verified current helper differs from the committed artifact",
    )?;
    checks.push("Current helper cache and registered artifact identity");

    let members = session.call("maker.helper.members", json!({"projectId":project_id,"artifactId":artifact_id,"query":"Money","kind":"Field","available":true,"limit":100}), RPC_TIMEOUT)?;
    let member = members["items"]
        .as_array()
        .and_then(|items| {
            items
                .iter()
                .find(|item| item["member"] == "Money" && item["available"] == true)
        })
        .ok_or("Generated helper exposes no available Money field")?;
    let signature = string(member, "helperSignature")?;
    let accessor = money_accessor(&signature)?;
    checks.push("Typed Money field discovered from the generated member index");

    for code in [
        &starter,
        &format!("{starter}\nint helperSmokeProbe = {accessor};\nLog(helperSmokeProbe);"),
    ] {
        let compiled = session.call(
            "maker.compile",
            json!({"projectId":project_id,"code":code}),
            RPC_TIMEOUT,
        )?;
        require(
            compiled["success"] == true,
            &format!("Generated helper script did not compile: {compiled}"),
        )?;
    }
    checks.push("Generated starter and discovered typed accessor compile successfully");
    let parent = accessor
        .rsplit_once('.')
        .ok_or("Helper accessor has no declaring type")?
        .0;
    let completion_code = format!("{starter}\n{parent}.");
    let completion = session.call("maker.complete", json!({"projectId":project_id,"code":completion_code,"position":completion_code.encode_utf16().count()}), RPC_TIMEOUT)?;
    require(
        completion["items"]
            .as_array()
            .is_some_and(|items| items.iter().any(|item| item["text"] == "Money")),
        "Generated helper completion does not offer Money",
    )?;
    checks.push("Roslyn completion offers the generated Money accessor");

    let reuse_started = Instant::now();
    let reused = session.generate(&project_id, Some(&starter_id))?;
    let reuse_ms = reuse_started.elapsed().as_millis();
    validate_generation(&reused, &project_id, true)?;
    require(
        reused["helper"]["artifactId"] == artifact_id
            && reused["starter"]["id"] == starter_id
            && reused["starter"]["script"] == starter,
        "Regeneration changed the immutable artifact or protected starter",
    )?;
    checks.push("Unchanged inputs reuse the same artifact and protected starter");

    session.fixture = Some(Fixture::spawn(&fixture_path)?);
    let pid = session
        .fixture
        .as_ref()
        .ok_or("Fixture did not start")?
        .child
        .id();
    let original = session
        .fixture
        .as_mut()
        .ok_or("Fixture did not start")?
        .money()?;
    require(
        original == 100,
        "Owned fixture did not start with its expected Money value of 100",
    )?;
    let processes = session.call("maker.processes", json!({}), RPC_TIMEOUT)?;
    let process = processes
        .as_array()
        .and_then(|items| {
            items
                .iter()
                .find(|item| item["processId"].as_u64() == Some(u64::from(pid)))
        })
        .ok_or("Owned fixture is absent from the process catalog")?;
    let ticks = process["startTimeUtcTicks"]
        .as_str()
        .map(str::to_owned)
        .or_else(|| {
            process["startTimeUtcTicks"]
                .as_u64()
                .map(|value| value.to_string())
        })
        .ok_or("Fixture process start-time identity is absent")?;
    let attached = session.call(
        "maker.attach",
        json!({"projectId":project_id,"processId":pid,"startTimeUtcTicks":ticks}),
        RPC_TIMEOUT,
    )?;
    require(
        attached["memory"]["attached"] == true,
        "Maker did not attach to the owned fixture",
    )?;
    checks.push("Attachment uses the owned fixture's exact PID and start time");

    let marker = format!("rust-helper-{}", uuid::Uuid::new_v4());
    let exercise = session
        .run_script(
            &project_id,
            &format!("{starter}\nusing (var rustProvenance = game.GetType().Assembly.GetManifestResourceStream(\"TrainerStudio.RustHelper.json\") ?? throw new System.Exception(\"Rust emitter provenance resource missing\"))\n{{\n    using (var rustProvenanceReader = new System.IO.StreamReader(rustProvenance))\n    {{\n        if (!rustProvenanceReader.ReadToEnd().Contains(\"rust-cil\")) throw new System.Exception(\"Wrong helper emitter provenance\");\n    }}\n}}\n{accessor} = 731;\nLog(\"{marker}:\" + {accessor});"),
            &format!("{marker}:731"),
        )
        .and_then(|()| {
            let actual = session
                .fixture
                .as_mut()
                .ok_or("Fixture was lost")?
                .money()?;
            require(
                actual == 731,
                &format!("Independent fixture readback was {actual}, expected 731"),
            )
        });
    // Restore even if the write run or its independent readback failed.
    let _ = session.call("maker.stop", json!({}), Duration::from_secs(10));
    let restore_marker = format!("{marker}:restored:{original}");
    let restore = session
        .run_script(
            &project_id,
            &format!(
                "{starter}\n{accessor} = {original};\nLog(\"{marker}:restored:\" + {accessor});"
            ),
            &restore_marker,
        )
        .and_then(|()| {
            let actual = session
                .fixture
                .as_mut()
                .ok_or("Fixture was lost")?
                .money()?;
            require(
                actual == original,
                &format!("Fixture restoration readback was {actual}, expected {original}"),
            )
        });
    if let Err(error) = exercise {
        return Err(format!(
            "Helper runtime exercise failed: {error}; restoration: {}",
            restore.err().unwrap_or_else(|| "verified".into())
        ));
    }
    restore?;
    checks.push("Generated helper writes and reads Money=731; fixture independently confirms it");
    checks.push("Loaded helper contains the Rust emitter provenance resource");
    checks.push("Original Money=100 restored and independently verified");
    let detached = session.call("maker.detach", json!({}), RPC_TIMEOUT)?;
    require(
        detached["memory"]["attached"] != true,
        "Maker remained attached after helper smoke",
    )?;
    if let Some(fixture) = session.fixture.as_mut() {
        fixture.stop()?;
    }
    checks.push("Detached host and exited owned fixture");
    Ok(
        json!({"success":true,"kind":"rust-helper-smoke","elapsedMs":started.elapsed().as_millis(),"firstGenerationMs":first_generation_ms,"emitterDurationMs":helper["emitterDurationMs"],"emitterMode":"in-process-rust","reuseMs":reuse_ms,"generator":helper["generator"],"generatorVersion":helper["generatorVersion"],"checks":checks,"projectId":project_id,"artifactId":artifact_id,"helperRuntime":helper["runtime"],"dllPath":helper["dllPath"],"starterId":starter_id,"memberSignature":signature,"accessor":accessor,"fixturePid":pid,"dataRoot":root,"artifactFiles":artifact_files,"events":session.events.iter().map(|event| json!({"event":event.name,"data":event.data})).collect::<Vec<_>>() }),
    )
}

fn validate_generation(result: &Value, project: &str, reused: bool) -> Result<(), String> {
    require(
        result["cancelled"] == false,
        "Helper generation was cancelled or returned an invalid result",
    )?;
    require(
        result["projectId"] == project
            && result["helper"]["projectId"] == project
            && result["profile"]["id"] == project,
        "Helper result has a different project identity",
    )?;
    require(
        result["reused"] == reused,
        "Helper generation reuse state was unexpected",
    )?;
    require(
        result["helper"]["generator"] == "rust-cil"
            && result["helper"]["generatorVersion"] == "rust-cil-1"
            && result["helper"]["emitterDurationMs"].as_u64().is_some(),
        "Helper must be emitted by the Rust CIL generator; legacy C# results are rejected",
    )?;
    require(
        result["helper"]["runtime"] == "Clr" && result["helper"]["bindingId"].as_str() == Some(""),
        "Fixture helper must use direct CLR fields without an installed game component",
    )
}

fn verify_artifacts(helper: &Value, profile: &Value, root: &Path) -> Result<Vec<Value>, String> {
    let artifact_id = string(helper, "artifactId")?;
    require(
        artifact_id.len() == 64 && artifact_id.bytes().all(|byte| byte.is_ascii_hexdigit()),
        "Helper artifact ID is not a SHA-256 hash",
    )?;
    let dll = owned_file(Path::new(&string(helper, "dllPath")?), root)?;
    require(
        file_hash(&dll)?.eq_ignore_ascii_case(&artifact_id),
        "Generated DLL hash differs from artifactId",
    )?;
    let _ = owned_file(Path::new(&string(helper, "pdbPath")?), root)?;
    let directory = canonical(Path::new(&string(helper, "directory")?))?;
    require(
        directory.starts_with(root),
        "Generated helper directory escaped the isolated library",
    )?;
    let outputs = helper["outputs"]
        .as_array()
        .filter(|items| !items.is_empty())
        .ok_or("Helper has no recorded output fingerprints")?;
    for output in outputs {
        let path = owned_file(&directory.join(string(output, "path")?), root)?;
        require(
            file_hash(&path)?.eq_ignore_ascii_case(&string(output, "sha256")?),
            "Generated cache output hash differs from its manifest",
        )?;
    }
    let files = profile["files"]
        .as_array()
        .ok_or("Project has no registered helper files")?;
    let mut verified = Vec::new();
    let mut has_dll = false;
    let mut has_source = false;
    let mut has_pdb = false;
    let mut has_members = false;
    let mut has_listing = false;
    let mut has_documentation = false;
    for file in files {
        let relative = string(file, "relativePath")?;
        let stored = owned_file(Path::new(&string(file, "storedPath")?), root)?;
        let bytes = fs::metadata(&stored)
            .map_err(|error| error.to_string())?
            .len();
        require(
            file["size"].as_u64() == Some(bytes),
            "Registered helper file length differs from metadata",
        )?;
        let hash = file_hash(&stored)?;
        require(
            hash.eq_ignore_ascii_case(&string(file, "sha256")?),
            "Registered helper file hash differs from metadata",
        )?;
        has_dll |= stored == dll;
        has_source |= relative.ends_with(".cs");
        has_listing |= relative.ends_with(".il");
        if relative.ends_with(".xml") {
            let documentation = fs::read_to_string(&stored).map_err(|error| error.to_string())?;
            has_documentation |=
                documentation.contains("<summary>") && documentation.contains(".Money\"");
        }
        has_pdb |= relative.ends_with(".pdb");
        has_members |= relative.replace('\\', "/") == format!("helpers/{artifact_id}/members.json");
        verified
            .push(json!({"relativePath":relative,"storedPath":stored,"bytes":bytes,"sha256":hash}));
    }
    require(
        has_dll && has_source && has_pdb && has_members && has_listing && has_documentation,
        "Project must register the generated DLL, C# reference source, emitted IL listing, symbols, member index and Money XML documentation",
    )?;
    Ok(verified)
}

struct Session {
    bridge: Bridge,
    events: Vec<RpcEvent>,
    fixture: Option<Fixture>,
}
impl Session {
    fn poll(&mut self) {
        self.bridge.poll();
        for event in self.bridge.events() {
            if event.name == "maker.helper.progress"
                || event.name == "script.log"
                || event.name == "script.state"
                || event.name == "diagnostic"
            {
                eprintln!("{}", json!({"event":event.name,"data":event.data}));
                self.events.push(event.clone());
            }
        }
    }
    fn call(
        &mut self,
        method: &str,
        parameters: Value,
        timeout: Duration,
    ) -> Result<Value, String> {
        eprintln!("{}", json!({"request":method}));
        let id = self
            .bridge
            .request_with_timeout(method, parameters, timeout);
        loop {
            self.poll();
            if let Some(reply) = self.bridge.take_reply(id) {
                return reply.map_err(|error| format!("{method}: {error}"));
            }
            std::thread::sleep(Duration::from_millis(15));
        }
    }
    fn generate(&mut self, project: &str, starter: Option<&str>) -> Result<Value, String> {
        let operation = uuid::Uuid::new_v4().to_string();
        let request = self.bridge.request_with_timeout(
            "maker.helper",
            json!({"projectId":project,"operationId":operation,"protectedControlId":starter}),
            GENERATION_TIMEOUT + Duration::from_secs(30),
        );
        let deadline = Instant::now() + GENERATION_TIMEOUT;
        let value = loop {
            self.poll();
            if let Some(reply) = self.bridge.take_reply(request) {
                break reply?;
            }
            if Instant::now() >= deadline {
                let cancellation = self.call(
                    "maker.helper.cancel",
                    json!({"projectId":project,"operationId":operation}),
                    Duration::from_secs(15),
                );
                eprintln!("{}", json!({"helperCancellation":cancellation}));
                return Err("Helper generation exceeded 180 seconds; cancellation requested and owned session will be closed".into());
            }
            std::thread::sleep(Duration::from_millis(15));
        };
        require(
            value["operationId"] == operation,
            "Helper reply has the wrong operation identity",
        )?;
        Ok(value)
    }
    fn run_script(&mut self, project: &str, code: &str, marker: &str) -> Result<(), String> {
        let first_event = self.events.len();
        let reply = self.call(
            "maker.run",
            json!({"projectId":project,"code":code,"timeoutSeconds":30}),
            Duration::from_secs(45),
        )?;
        require(
            reply["success"] == true,
            &format!("Helper script was not started: {reply}"),
        )?;
        let deadline = Instant::now() + Duration::from_secs(40);
        loop {
            let events = &self.events[first_event..];
            let marked = events.iter().find(|event| {
                event.name == "script.log" && event.data["message"].as_str() == Some(marker)
            });
            let terminal = events.iter().rev().find(|event| {
                event.name == "script.state"
                    && event.data["running"] == false
                    && event.data["state"] != "idle"
            });
            if let Some(terminal) = terminal {
                require(
                    terminal.data["state"] == "completed" && terminal.data["error"].is_null(),
                    &format!("Helper script failed: {}", terminal.data),
                )?;
                let marked = marked
                    .ok_or("Completed helper script did not emit its unique readback marker")?;
                require(
                    marked.data["runId"].is_string()
                        && marked.data["runId"] == terminal.data["runId"],
                    "Script marker and completion belong to different runs",
                )?;
                return Ok(());
            }
            require(
                Instant::now() < deadline,
                "Timed out waiting for helper script completion",
            )?;
            self.poll();
            std::thread::sleep(Duration::from_millis(15));
        }
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        // Best-effort session cleanup on all failures; Fixture::drop owns only our child.
        let _ = self
            .bridge
            .invoke("maker.stop", json!({}), Duration::from_secs(5));
        let _ = self
            .bridge
            .invoke("maker.detach", json!({}), Duration::from_secs(5));
        if let Some(fixture) = self.fixture.as_mut() {
            let _ = fixture.stop();
        }
    }
}

struct Fixture {
    child: Child,
    input: Option<ChildStdin>,
    output: Receiver<String>,
}
impl Fixture {
    fn spawn(executable: &Path) -> Result<Self, String> {
        let mut command = Command::new(executable);
        command
            .current_dir(
                executable
                    .parent()
                    .ok_or("Fixture has no parent directory")?,
            )
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000);
        }
        let mut child = command
            .spawn()
            .map_err(|error| format!("Cannot start owned fixture: {error}"))?;
        let input = child.stdin.take();
        let stdout = child.stdout.take().ok_or("Fixture stdout is unavailable")?;
        let (sender, output) = mpsc::channel();
        std::thread::spawn(move || {
            for line in BufReader::new(stdout).lines().map_while(Result::ok) {
                if sender.send(line).is_err() {
                    break;
                }
            }
        });
        let fixture = Self {
            child,
            input,
            output,
        };
        let startup = fixture.read()?;
        let startup: Value = serde_json::from_str(&startup)
            .map_err(|error| format!("Invalid fixture startup: {error}"))?;
        require(
            startup["processId"].as_u64() == Some(u64::from(fixture.child.id())),
            "Fixture startup has the wrong PID",
        )?;
        Ok(fixture)
    }
    fn read(&self) -> Result<String, String> {
        self.output
            .recv_timeout(Duration::from_secs(10))
            .map_err(|error| format!("Fixture response failed: {error}"))
    }
    fn money(&mut self) -> Result<i32, String> {
        let input = self.input.as_mut().ok_or("Fixture stdin is closed")?;
        writeln!(input, "managed-money")
            .and_then(|()| input.flush())
            .map_err(|error| error.to_string())?;
        self.read()?
            .trim()
            .parse()
            .map_err(|error| format!("Invalid fixture Money: {error}"))
    }
    fn stop(&mut self) -> Result<(), String> {
        if let Some(mut input) = self.input.take() {
            let _ = writeln!(input, "exit");
            let _ = input.flush();
        }
        let deadline = Instant::now() + Duration::from_secs(2);
        loop {
            if let Some(status) = self.child.try_wait().map_err(|error| error.to_string())? {
                return require(
                    status.success(),
                    &format!("Owned fixture exited unsuccessfully: {status}"),
                );
            }
            if Instant::now() >= deadline {
                self.child.kill().map_err(|error| error.to_string())?;
                self.child.wait().map_err(|error| error.to_string())?;
                return Err("Owned fixture required forced cleanup after exit timeout".into());
            }
            std::thread::sleep(Duration::from_millis(20));
        }
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = self.stop();
    }
}

fn require_empty_root(path: &Path) -> Result<(), String> {
    if path.exists() {
        let mut entries = fs::read_dir(path)
            .map_err(|error| format!("Cannot inspect helper smoke data root: {error}"))?;
        require(
            entries.next().is_none(),
            "Helper smoke requires a new or completely empty --data-root; existing files were preserved",
        )?;
    }
    Ok(())
}
fn money_accessor(signature: &str) -> Result<String, String> {
    let mut words = signature.split_whitespace();
    require(
        words.next() == Some("int"),
        "Discovered Money field is not an int",
    )?;
    let accessor = words
        .next()
        .ok_or("Money helper signature has no accessor")?;
    require(
        accessor.starts_with("game.")
            && accessor.ends_with(".Money")
            && accessor.split('.').all(|part| {
                !part.is_empty()
                    && part.chars().enumerate().all(|(index, ch)| {
                        ch == '_' || ch.is_ascii_alphabetic() || (index > 0 && ch.is_ascii_digit())
                    })
            })
            && signature.contains("get;")
            && signature.contains("set;"),
        "Money helper signature is not a readable/writable generated accessor",
    )?;
    Ok(accessor.into())
}
fn owned_file(path: &Path, root: &Path) -> Result<PathBuf, String> {
    let path = canonical(path)?;
    require(
        path.starts_with(root) && path.is_file(),
        "Generated artifact is not a file inside the isolated library",
    )?;
    require(
        fs::metadata(&path)
            .map_err(|error| error.to_string())?
            .len()
            > 0,
        "Generated artifact is empty",
    )?;
    Ok(path)
}
fn canonical(path: &Path) -> Result<PathBuf, String> {
    let path = fs::canonicalize(path).map_err(|error| format!("{}: {error}", path.display()))?;
    // .NET workers expect ordinary Windows paths, not the extended-path prefix.
    Ok(PathBuf::from(
        path.to_string_lossy().trim_start_matches("\\\\?\\"),
    ))
}
fn file_hash(path: &Path) -> Result<String, String> {
    let bytes = fs::read(path).map_err(|error| format!("{}: {error}", path.display()))?;
    Ok(format!("{:x}", Sha256::digest(bytes)))
}
fn string(value: &Value, key: &str) -> Result<String, String> {
    value[key]
        .as_str()
        .filter(|value| !value.is_empty())
        .map(str::to_owned)
        .ok_or_else(|| format!("Helper result has no {key}"))
}
fn require(condition: bool, error: &str) -> Result<(), String> {
    if condition { Ok(()) } else { Err(error.into()) }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn accessor_requires_a_writable_typed_member() {
        assert_eq!(
            money_accessor("int game.Statics.ManagedFixtureState.Money { get; set; }").unwrap(),
            "game.Statics.ManagedFixtureState.Money"
        );
        for invalid in [
            "int game.Statics.Money { get; }",
            "string game.Statics.Money { get; set; }",
            "int game.Statics.Money;DoWork() { get; set; }",
        ] {
            assert!(money_accessor(invalid).is_err());
        }
    }
    #[test]
    fn existing_partial_library_is_rejected() {
        let root = std::env::temp_dir().join(format!("rust-helper-smoke-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        assert!(require_empty_root(&root).is_ok());
        let sentinel = root.join("do-not-touch.txt");
        fs::write(&sentinel, "preserved").unwrap();
        assert!(require_empty_root(&root).is_err());
        assert_eq!(fs::read_to_string(&sentinel).unwrap(), "preserved");
        fs::remove_file(sentinel).unwrap();
        fs::remove_dir(root).unwrap();
    }
}
