use crate::{
    Result,
    glacier::Glacier,
    protocol::{Identity, Requests},
    qualified::{APEX_HASH, Apex, Enfusion},
};
use serde_json::{Value, json};
use std::{
    ffi::c_void,
    fs::OpenOptions,
    io::{Read, Write},
    sync::{Arc, Mutex, OnceLock},
    time::Duration,
};
use studio_target_common::{Cancellation, json as strict, pipe, windows as os};
use windows_sys::Win32::System::Threading::GetCurrentProcessId;
enum Provider {
    Apex(Arc<Apex>),
    Enfusion(Arc<Enfusion>),
    Glacier(Arc<Glacier>),
}
impl Provider {
    fn execute(&self, request: Value, cancellation: Arc<Cancellation>) -> Result<Value> {
        match self {
            Self::Apex(provider) => provider.execute(request, cancellation),
            Self::Enfusion(provider) => provider.execute(request, cancellation),
            Self::Glacier(provider) => provider.execute(request, cancellation),
        }
    }
}
struct State {
    identity: Identity,
    provider: Provider,
    requests: Mutex<Requests>,
}
static START: Mutex<bool> = Mutex::new(false);
static ACTIVE: OnceLock<Arc<State>> = OnceLock::new();
fn log(path: &str, message: &str) {
    if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(path) {
        let _ = writeln!(file, "{} {message}", studio_target_common::now_ticks());
    }
}
fn start(pointer: *mut c_void) -> Result<()> {
    let path = os::argument_path(pointer)?;
    let file = std::fs::File::open(&path).map_err(|e| e.to_string())?;
    let mut bytes = Vec::new();
    file.take(65537)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    let config = Identity::parse(&strict::parse(&bytes, 65536)?)?;
    let mut attempted = START
        .lock()
        .map_err(|_| "Native initialization lock failed")?;
    if let Some(state) = ACTIVE.get() {
        return if state.identity == config {
            Ok(())
        } else {
            Err("The native runtime is already bound to a different configuration; restart the target.".into())
        };
    }
    if *attempted {
        return Err(
            "Native runtime initialization already failed; restart the target before retrying."
                .into(),
        );
    }
    if config.process_id != unsafe { GetCurrentProcessId() }
        || config.started != os::process_ticks()?
    {
        return Err("The native configuration targets a different process incarnation.".into());
    }
    let executable = os::executable()?;
    if !os::full_path(&config.executable)?
        .to_string_lossy()
        .eq_ignore_ascii_case(&executable.to_string_lossy())
        || !os::hash(&executable)?.eq_ignore_ascii_case(&config.hash)
    {
        return Err(
            "The selected executable identity changed before native initialization.".into(),
        );
    }
    os::full_path(&config.log)?;
    os::pin(Start as *const () as usize)?;
    *attempted = true;
    let result: Result<()> = (|| {
        let name = executable
            .file_name()
            .and_then(|s| s.to_str())
            .ok_or("Invalid executable filename")?;
        let provider = if name.eq_ignore_ascii_case("theHunterCotW_F.exe")
            && config.hash == APEX_HASH
        {
            Provider::Apex(Apex::initialize()?)
        } else if name.eq_ignore_ascii_case("ArmaReforgerSteam.exe") {
            Provider::Enfusion(Enfusion::initialize(&config.hash)?)
        } else if name.eq_ignore_ascii_case("HITMAN3.exe")
            && crate::glacier::qualified(&config.hash)
        {
            Provider::Glacier(Glacier::initialize(
                &config.hash,
                &uuid::Uuid::new_v4().simple().to_string(),
            )?)
        } else {
            return Err("This executable build has no qualified native engine provider. Unknown builds cannot reuse old offsets.".into());
        };
        let state = Arc::new(State {
            identity: config.clone(),
            provider,
            requests: Mutex::new(Requests::default()),
        });
        let handler = state.clone();
        let log_path = config.log.clone();
        pipe::start(pipe::ServerOptions {
            name: format!(
                "\\\\.\\pipe\\TrainerStudio.NativeGame.v1.{}.{}",
                config.process_id, config.started
            ),
            read_timeout: Duration::from_secs(5),
            maximum_response: 4 * 1024 * 1024,
            handler: Arc::new(move |line, cancellation| {
                let wire = strict::parse(line, 65536);
                let id = wire
                    .as_ref()
                    .ok()
                    .and_then(|wire| wire["requestId"].as_str())
                    .unwrap_or("")
                    .to_owned();
                let result = (|| {
                    let wire = wire?;
                    let request = {
                        let mut accepted = handler
                            .requests
                            .lock()
                            .map_err(|_| "Native request identity lock failed")?;
                        let (_, request, deadline) = accepted.accept(&wire, &handler.identity)?;
                        cancellation.set_deadline(deadline);
                        request.clone()
                    };
                    cancellation.check()?;
                    handler.provider.execute(request, cancellation.clone())
                })();
                let response = match result {
                    Ok(result) => {
                        json!({"protocolVersion":1,"requestId":id,"result":result,"error":null})
                    }
                    Err(error) => {
                        let error = cancellation.error(error);
                        let error = error.chars().take(16000).collect::<String>();
                        json!({"protocolVersion":1,"requestId":id,"result":null,"error":error})
                    }
                };
                strict::serialize(&response, 4 * 1024 * 1024)
            }),
            log: Arc::new(move |message| log(&log_path, message)),
        })?;
        ACTIVE
            .set(state)
            .map_err(|_| "Native runtime initialization raced")?;
        Ok(())
    })();
    if let Err(error) = &result {
        log(&config.log, error);
    }
    result
}
/// The host injects the DLL, then calls this export on a dedicated thread with an owned UTF-16 path.
#[unsafe(no_mangle)]
pub extern "system" fn Start(configuration: *mut c_void) -> u32 {
    match std::panic::catch_unwind(|| start(configuration)) {
        Ok(Ok(())) => 0,
        _ => 1114,
    }
}
