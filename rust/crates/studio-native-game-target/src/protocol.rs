use crate::Result;
use serde_json::Value;
use std::collections::HashMap;
use studio_target_common::{constant_time_equal, now_ticks, valid_guid, valid_hash};
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Identity {
    pub process_id: u32,
    pub started: i64,
    pub executable: String,
    pub hash: String,
    pub token: String,
    pub log: String,
}
impl Identity {
    pub fn parse(value: &Value) -> Result<Self> {
        if value["protocolVersion"] != 1 {
            return Err("Unsupported native runtime configuration protocol.".into());
        }
        let text = |key: &str| {
            value[key]
                .as_str()
                .filter(|s| !s.is_empty() && !s.contains('\0') && s.len() <= 32767)
                .map(str::to_owned)
                .ok_or_else(|| format!("Invalid native configuration {key}."))
        };
        let result = Self {
            process_id: u32::try_from(value["processId"].as_u64().ok_or("Missing processId")?)
                .map_err(|_| "Invalid process ID")?,
            started: value["processStartTimeUtcTicks"]
                .as_i64()
                .ok_or("Missing process start identity")?,
            executable: text("executablePath")?,
            hash: text("executableSha256")?.to_ascii_uppercase(),
            token: text("runtimeToken")?,
            log: text("logPath")?,
        };
        if result.process_id == 0
            || result.started <= 0
            || !valid_hash(&result.hash)
            || !valid_hash(&result.token)
        {
            return Err(
                "The native runtime configuration has an invalid identity or authorization token."
                    .into(),
            );
        }
        Ok(result)
    }
}
#[derive(Default)]
pub struct Requests {
    accepted: HashMap<String, i64>,
}
impl Requests {
    pub fn accept<'a>(
        &mut self,
        wire: &'a Value,
        identity: &Identity,
    ) -> Result<(&'a str, &'a Value, i64)> {
        let id = wire["requestId"]
            .as_str()
            .ok_or("Missing native request ID")?;
        if !valid_guid(id) {
            return Err("The native request ID must be a nonempty UUID.".into());
        }
        if wire["protocolVersion"] != 1
            || wire["processId"].as_u64() != Some(u64::from(identity.process_id))
            || wire["processStartTimeUtcTicks"].as_i64() != Some(identity.started)
        {
            return Err("The native request belongs to a different process session.".into());
        }
        if !wire["token"]
            .as_str()
            .is_some_and(|token| constant_time_equal(token, &identity.token))
        {
            return Err("The native request token does not authorize this process session.".into());
        }
        let now = now_ticks();
        let deadline = wire["deadlineUtcTicks"]
            .as_i64()
            .ok_or("Missing request deadline")?;
        if deadline <= now || deadline.saturating_sub(now) > 150_000_000 {
            return Err(
                "The native request deadline has expired or exceeds fifteen seconds.".into(),
            );
        }
        let request = wire
            .get("request")
            .filter(|value| value.is_object())
            .ok_or("The native operation request must be an object")?;
        self.accepted.retain(|_, expiry| *expiry > now);
        let key = id.to_ascii_lowercase();
        if self.accepted.contains_key(&key) {
            return Err(
                "The native request ID was already accepted. No mutation was replayed.".into(),
            );
        }
        if self.accepted.len() >= 4096 {
            return Err("Too many native request identities are still active.".into());
        }
        self.accepted.insert(key, deadline);
        Ok((id, request, deadline))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn authorization_deadline_and_replay_are_enforced() {
        let identity = Identity {
            process_id: 7,
            started: 99,
            executable: "fixture.exe".into(),
            hash: "a".repeat(64),
            token: "b".repeat(64),
            log: "fixture.log".into(),
        };
        let mut requests = Requests::default();
        let mut wire = json!({"protocolVersion":1,"requestId":uuid::Uuid::new_v4().to_string(),"processId":7,"processStartTimeUtcTicks":99,"token":identity.token,"deadlineUtcTicks":now_ticks()+100_000_000,"request":{"operation":"Describe"}});
        assert!(requests.accept(&wire, &identity).is_ok());
        assert!(
            requests
                .accept(&wire, &identity)
                .unwrap_err()
                .contains("replayed")
        );
        wire["requestId"] = json!(uuid::Uuid::new_v4().to_string());
        wire["processStartTimeUtcTicks"] = json!(100);
        assert!(requests.accept(&wire, &identity).is_err());
        wire["processStartTimeUtcTicks"] = json!(99);
        wire["token"] = json!("c".repeat(64));
        assert!(requests.accept(&wire, &identity).is_err());
        wire["token"] = json!(identity.token);
        wire["deadlineUtcTicks"] = json!(now_ticks() + 160_000_000);
        assert!(requests.accept(&wire, &identity).is_err());
    }
}
