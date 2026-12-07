//! Disposable native transaction ownership. Cancellation revokes preflight via
//! an event; it never kills a target transaction in the middle of restoration.
use crate::{
    Result, RuntimeError, asset_io as io,
    memory::Memory,
    windows::{self, Handle, ProcessMemory},
};
use serde_json::{Value, json};
use std::os::windows::process::CommandExt;
use std::{
    io::{BufRead, Read, Write},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        OnceLock,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::{Foundation::*, System::Threading::*};
static CANCELLATION: OnceLock<Option<Handle>> = OnceLock::new();
fn event_name(id: &str) -> Result<Vec<u16>> {
    if uuid::Uuid::parse_str(id).is_err() {
        return Err(RuntimeError::argument(
            "Invalid native transaction cancellation identity.",
        ));
    }
    Ok(format!("Local\\TrainerStudio.NativeTransaction.{id}")
        .encode_utf16()
        .chain(Some(0))
        .collect())
}
pub fn cancelled() -> bool {
    CANCELLATION
        .get()
        .and_then(Option::as_ref)
        .is_some_and(|event| unsafe { WaitForSingleObject(event.0, 0) } == WAIT_OBJECT_0)
}
pub fn check_cancelled() -> Result<()> {
    if cancelled() {
        Err(RuntimeError::new(
            "cancelled",
            "The native transaction was cancelled before commit.",
        ))
    } else {
        Ok(())
    }
}
pub fn execute(
    memory: &ProcessMemory,
    method: &str,
    request: &Value,
    cancel: &AtomicBool,
) -> Result<Value> {
    let writes = method == "memory.compareWrite"
        || method == "managed.field" && request["operation"].as_str().unwrap_or("Read") != "Read";
    crate::memory::check_cancel(cancel)?;
    if method == "memory.compareWrite" {
        crate::compare_write::validate(request)?;
    }
    memory.with_transaction(writes,||{
        let executable=std::env::var_os("TRAINER_STUDIO_RUNTIME_WORKER").map(PathBuf::from).unwrap_or_else(||std::env::current_exe().unwrap_or_default().parent().unwrap_or(Path::new(".")).join("trainer-studio-runtime-worker.exe"));if !executable.is_file(){return Err(RuntimeError::invalid(format!("The native transaction worker is missing: {}. Restore the complete Rust runtime package.",executable.display())));}
        let cancel_id=uuid::Uuid::new_v4().to_string();let event=Handle(unsafe{CreateEventW(std::ptr::null(),1,0,event_name(&cancel_id)?.as_ptr())});if event.0.is_null(){return Err(windows::error("Cannot create transaction cancellation event"));}
        let mut child=Command::new(executable).arg("--transaction").stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).creation_flags(0x08000000).spawn().map_err(io::error)?;let job=match crate::scripts::process_job(&child){Ok(job)=>job,Err(error)=>{let _=child.kill();let _=child.wait();return Err(error);}};let mut input=child.stdin.take().unwrap();let output=child.stdout.take().unwrap();let error=child.stderr.take().unwrap();let(tx,rx)=mpsc::channel();std::thread::spawn(move||{let mut bytes=Vec::new();let result=output.take(32*1024*1024+1).read_to_end(&mut bytes).map_err(io::error).and_then(|_|{if bytes.len()>32*1024*1024{return Err(RuntimeError::invalid("The native transaction response exceeded its limit."));}serde_json::from_slice::<Value>(&bytes).map_err(io::error)});let _=tx.send(result);});std::thread::spawn(move||{let mut buffer=[0u8;4096];let mut input=error;while input.read(&mut buffer).is_ok_and(|count|count>0){}});
        let payload=json!({"method":method,"parameters":request,"target":memory.target(),"sessionId":memory.id(),"canWrite":memory.can_write,"cancelId":cancel_id,"semanticArchitecture":if memory.pointer_size()==4{"x86"}else{"x64"}});let mut sent=false;let mut acknowledged=false;
        let result=(||{sent=true;serde_json::to_writer(&mut input,&payload).map_err(io::error)?;input.write_all(b"\n").and_then(|()|input.flush()).map_err(io::error)?;drop(input);let deadline=Instant::now()+Duration::from_secs(40);let mut revoked:Option<(Instant,RuntimeError)>=None;loop{
            if revoked.is_none(){let error=if cancel.load(Ordering::Acquire){Some(RuntimeError::new("cancelled","The native transaction was cancelled."))}else if !memory.alive(){Some(RuntimeError::invalid("The transaction target exited or detached."))}else if Instant::now()>=deadline{Some(RuntimeError::new("timeout","The native transaction exceeded its startup or execution deadline."))}else{None};if let Some(error)=error{unsafe{SetEvent(event.0);}revoked=Some((Instant::now(),error));}}
            if revoked.as_ref().is_some_and(|(when,_)|when.elapsed()>Duration::from_secs(14)){return Err(revoked.take().unwrap().1);}
            match rx.recv_timeout(Duration::from_millis(20)){Ok(reply)=>{let reply=reply?;if reply["ok"].as_bool().is_none(){return Err(RuntimeError::invalid("The native transaction response omitted its completion status."));}acknowledged=true;if reply["ok"]==true{return Ok(reply["result"].clone());}let error=serde_json::from_value(reply["error"].clone()).unwrap_or_else(|_|RuntimeError::invalid("The native transaction worker failed without a valid error."));return Err(error);},Err(mpsc::RecvTimeoutError::Timeout)=>{},Err(_)=>return Err(RuntimeError::invalid("The native transaction worker disconnected. No retry was made."))}
        }})();drop(job);let _=child.kill();let _=child.wait();result.map_err(|error|if method=="memory.compareWrite"&&sent&&!acknowledged{RuntimeError::new("compare_uncertain",format!("The compare-write completion was not received. Target state may be uncertain; inspect it before repeating the operation. No write was retried. {}",error.message))}else{error})
    })
}
pub fn main() -> Result<()> {
    if !std::env::args().any(|arg| arg == "--transaction") {
        return Err(RuntimeError::argument(
            "The native runtime worker requires an owned transaction request.",
        ));
    }
    let mut input = Vec::new();
    std::io::stdin()
        .lock()
        .take(32 * 1024 * 1024 + 1)
        .read_until(b'\n', &mut input)
        .map_err(io::error)?;
    if input.len() > 32 * 1024 * 1024 {
        return Err(RuntimeError::argument(
            "Native transaction request exceeds its limit.",
        ));
    }
    let result = (|| {
        let request: Value = serde_json::from_slice(&input).map_err(io::error)?;
        if let Some(id) = request["cancelId"].as_str() {
            let handle = Handle(unsafe { OpenEventW(0x0010_0000, 0, event_name(id)?.as_ptr()) });
            if handle.0.is_null() {
                return Err(windows::error(
                    "The native transaction cancellation owner is unavailable",
                ));
            }
            let _ = CANCELLATION.set(Some(handle));
        }
        check_cancelled()?;
        let memory = windows::ProcessMemory::transaction_target(
            &request["target"],
            io::text(&request, "sessionId"),
            request["canWrite"] == true,
        )?;
        let method = io::text(&request, "method");
        if method == "memory.compareWrite" {
            crate::compare_write::validate(&request["parameters"])?;
            check_cancelled()?;
            let _stopped = crate::stopped::Stopped::new(memory.process_id)?;
            check_cancelled()?;
            return crate::compare_write::execute(&memory, &request["parameters"]);
        }
        let mut clr = crate::managed::Clr::start(io::text(&request, "semanticArchitecture"))?;
        check_cancelled()?;
        let _stopped = crate::stopped::Stopped::new(memory.process_id)?;
        check_cancelled()?;
        memory.check(None)?;
        match method {
            "managed.field" | "managed.read" => {
                crate::managed::execute(&memory, &mut clr, &request["parameters"])
            }
            "managed.collection" => {
                crate::managed::browse(&memory, &mut clr, &request["parameters"])
            }
            _ => Err(RuntimeError::argument(
                "Unknown native transaction operation.",
            )),
        }
    })();
    let response = match result {
        Ok(result) => json!({"ok":true,"result":result}),
        Err(error) => json!({"ok":false,"error":error}),
    };
    serde_json::to_writer(std::io::stdout().lock(), &response).map_err(io::error)?;
    Ok(())
}
