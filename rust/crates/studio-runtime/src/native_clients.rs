use crate::{Result, RuntimeError, native_contracts as contracts, windows::ProcessMemory};
use serde_json::{Value, json};
use std::{
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
    time::Duration,
};
pub fn execute(
    memory: &ProcessMemory,
    family: &str,
    request: &Value,
    root: &Path,
    cancel: &AtomicBool,
) -> Result<Value> {
    contracts::validate(family, request, true)?;
    memory.check(request["sessionId"].as_str())?;
    let mutation = contracts::mutation(family, request["operation"].as_str().unwrap_or(""));
    if mutation && (!memory.can_write || memory.paused()) {
        return Err(RuntimeError::invalid(
            "Native game changes are unavailable while writes are paused or the target is read-only.",
        ));
    }
    let module = request["expectedModule"].as_str().unwrap();
    let sha = request["expectedSha256"].as_str().unwrap();
    let token = crate::runtime_attach::native(memory, module, sha, root, cancel)?;
    let id = uuid::Uuid::new_v4().to_string();
    let wire = json!({"protocolVersion":1,"requestId":id,"processId":memory.process_id,"processStartTimeUtcTicks":memory.started,"deadlineUtcTicks":crate::windows::utc_ticks()+80_000_000,"token":token,"request":request});
    let aborted = AtomicBool::new(false);
    let complete = AtomicBool::new(false);
    let response = std::thread::scope(|scope| {
        scope.spawn(|| {
            while !complete.load(Ordering::Acquire) {
                if cancel.load(Ordering::Acquire) || !memory.alive() || mutation && memory.paused()
                {
                    aborted.store(true, Ordering::Release);
                    return;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        });
        let result = crate::pipe::exchange(
            &format!(
                "TrainerStudio.NativeGame.v1.{}.{}",
                memory.process_id, memory.started
            ),
            memory.process_id,
            memory.started,
            &wire,
            4 * 1024 * 1024,
            &aborted,
        );
        complete.store(true, Ordering::Release);
        result
    });
    let confirmed = (|| {
        let reply = response?;
        if reply["protocolVersion"] != 1 || reply["requestId"] != id {
            return Err(RuntimeError::invalid(
                "The native runtime reply does not match this operation.",
            ));
        }
        if let Some(error) = reply["error"].as_str().filter(|error| !error.is_empty()) {
            return Err(RuntimeError::invalid(error));
        }
        let result = &reply["result"];
        if !result.is_object() {
            return Err(RuntimeError::invalid(
                "The native runtime reply contains no result object.",
            ));
        }
        if mutation {
            let pin = family == "glacier"
                && matches!(
                    request["operation"].as_str(),
                    Some("SignalInput" | "SignalOutput")
                );
            if result["ready"] != true
                || result["confirmed"].as_bool().is_none()
                || !(result["confirmed"] == true || pin && result["dispatchCompleted"] == true)
            {
                return Err(RuntimeError::invalid(result["message"].as_str().filter(|message|!message.trim().is_empty()).unwrap_or("The native runtime lacks explicit ready and completion flags for the change.")));
            }
        }
        if family == "enfusion" && !result["player"].is_null() {
            contracts::enfusion_player(&result["player"])?;
        }
        memory.check(None)?;
        Ok(result.clone())
    })();
    confirmed.map_err(|error|if mutation{RuntimeError::invalid(format!("The native game change was not confirmed. It may have started; inspect the game before retrying. No mutation was replayed. {}",error.message))}else{error})
}
