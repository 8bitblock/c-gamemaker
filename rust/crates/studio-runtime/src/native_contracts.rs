use crate::{Result, RuntimeError};
use serde_json::Value;
pub const GLACIER: [&str; 2] = [
    "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF",
    "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52",
];
pub const APEX: &str = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
fn text<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or("")
}
fn bounded(value: &str, maximum: usize) -> bool {
    value.encode_utf16().count() <= maximum && !value.chars().any(char::is_control)
}
fn hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
}
pub fn validate(family: &str, request: &Value, qualified: bool) -> Result<()> {
    let module = text(request, "expectedModule");
    let sha = text(request, "expectedSha256");
    let operation = text(request, "operation");
    match family {
        "glacier" => {
            if !matches!(
                operation,
                "Describe"
                    | "ListEntities"
                    | "GetEntity"
                    | "SetProperty"
                    | "SetTransform"
                    | "SetPosition"
                    | "SignalInput"
                    | "SignalOutput"
            ) {
                return Err(RuntimeError::argument("Unknown Glacier operation."));
            }
            if module != "HITMAN3.exe" || !hash(sha) {
                return Err(RuntimeError::argument(
                    "The HITMAN helper requires its exact executable name and SHA-256 build identity.",
                ));
            }
            if !bounded(text(request, "filter"), 256)
                || !(0..=100_000).contains(&request["offset"].as_i64().unwrap_or(0))
                || !(1..=200).contains(&request["count"].as_i64().unwrap_or(100))
            {
                return Err(RuntimeError::argument(
                    "Use an entity filter of up to 256 characters and a page of 1–200 entities.",
                ));
            }
            if !matches!(operation, "Describe" | "ListEntities") {
                selector(&request["entity"])?;
            }
            if matches!(operation, "SetProperty" | "SignalInput" | "SignalOutput") {
                let property = text(request, "property");
                if property.trim().is_empty() || !bounded(property, 256) {
                    return Err(RuntimeError::argument(
                        "Choose a property or pin name of 1–256 characters.",
                    ));
                }
                if property.starts_with('~')
                    && (property.len() != 9
                        || !property.as_bytes()[1..]
                            .iter()
                            .all(|byte| byte.is_ascii_hexdigit()))
                {
                    return Err(RuntimeError::argument(
                        "An unnamed property uses ~ followed by eight hexadecimal digits.",
                    ));
                }
            }
            if operation == "SetProperty"
                && (request.get("value").is_none()
                    || serde_json::to_string(&request["value"])
                        .map_err(|error| RuntimeError::argument(error.to_string()))?
                        .encode_utf16()
                        .count()
                        > 65536)
            {
                return Err(RuntimeError::argument(
                    "A property write needs a bounded JSON value.",
                ));
            }
            if matches!(operation, "SignalInput" | "SignalOutput") && !request["value"].is_null() {
                return Err(RuntimeError::argument(
                    "Qualified pin calls do not accept a payload. Choose a pin listed in InputPins or OutputPins.",
                ));
            }
            if operation == "SetTransform" {
                transform(&request["transform"])?;
            }
            if operation == "SetPosition" {
                vector(&request["position"], ["x", "y", "z"])?;
            }
            if qualified
                && !GLACIER
                    .iter()
                    .any(|expected| sha.eq_ignore_ascii_case(expected))
            {
                return Err(RuntimeError::new(
                    "unsupported",
                    "Trainer Studio's native HITMAN runtime requires an exactly qualified executable. A new build must be qualified before using native layouts.",
                ));
            }
        }
        "apex" => {
            if !matches!(operation, "Describe" | "SetHealth" | "RestoreHealth") {
                return Err(RuntimeError::argument("Unknown Apex operation."));
            }
            if module != "theHunterCotW_F.exe" || !hash(sha) {
                return Err(RuntimeError::argument(
                    "The theHunter helper requires its exact executable name and SHA-256 build identity.",
                ));
            }
            if operation == "SetHealth"
                && request["health"]
                    .as_i64()
                    .is_none_or(|health| !(1..=32767).contains(&health))
            {
                return Err(RuntimeError::argument(
                    "HealTo requires positive health; damage, death and revival are unsupported.",
                ));
            }
            if operation != "SetHealth" && !request["health"].is_null() {
                return Err(RuntimeError::argument(
                    "Only HealTo accepts a requested health value.",
                ));
            }
            if qualified && !sha.eq_ignore_ascii_case(APEX) {
                return Err(RuntimeError::new(
                    "unsupported",
                    "The native Apex provider requires the exactly qualified theHunter executable.",
                ));
            }
        }
        "enfusion" => {
            if !matches!(operation, "Describe" | "GetPlayer") {
                return Err(RuntimeError::argument("Unknown Enfusion operation."));
            }
            if !module.eq_ignore_ascii_case("ArmaReforgerSteam.exe")
                || studio_discovery::enfusion_build(sha)
                    .map_err(RuntimeError::invalid)?
                    .is_none()
            {
                return Err(RuntimeError::new(
                    "unsupported",
                    "The Enfusion provider requires the statically qualified ArmaReforgerSteam.exe 1.8.0.13 or 1.9.0.37. Other builds require separate qualification.",
                ));
            }
        }
        _ => return Err(RuntimeError::argument("Unknown native engine family.")),
    }
    Ok(())
}
pub fn mutation(family: &str, operation: &str) -> bool {
    match family {
        "glacier" => matches!(
            operation,
            "SetProperty" | "SetTransform" | "SetPosition" | "SignalInput" | "SignalOutput"
        ),
        "apex" => matches!(operation, "SetHealth" | "RestoreHealth"),
        _ => false,
    }
}
pub fn selector(selector: &Value) -> Result<()> {
    let kind = text(selector, "kind");
    if matches!(kind, "Player" | "Camera") {
        return Ok(());
    }
    if kind != "Entity" {
        return Err(RuntimeError::argument("Unknown HITMAN entity selector."));
    }
    let id = |key| {
        let value = text(selector, key);
        value.len() == 16 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
    };
    let source = text(selector, "source");
    if source == "native" {
        if !id("id") || !id("sceneGeneration") {
            return Err(RuntimeError::argument(
                "A native entity needs its logical 16-digit ID and the scene generation returned by the current runtime.",
            ));
        }
        return Ok(());
    }
    if !id("id")
        || !matches!(source, "game" | "editor")
        || source == "game" && (!id("tblu") || !text(selector, "tblu").starts_with("00"))
    {
        return Err(RuntimeError::argument(
            "An entity needs its 16-digit ID and game blueprint ID, or an editor source selector.",
        ));
    }
    Ok(())
}
fn vector(value: &Value, keys: [&str; 3]) -> Result<()> {
    if keys.iter().any(|key| {
        value[*key]
            .as_f64()
            .is_none_or(|number| !number.is_finite() || !(number as f32).is_finite())
    }) {
        return Err(RuntimeError::argument(
            "A vector needs finite components within the engine's single-precision range.",
        ));
    }
    Ok(())
}
pub fn transform(value: &Value) -> Result<()> {
    vector(&value["position"], ["x", "y", "z"])?;
    vector(&value["rotation"], ["yaw", "pitch", "roll"])?;
    vector(&value["scale"], ["x", "y", "z"])
}
pub fn enfusion_player(value: &Value) -> Result<()> {
    if value["playerId"]
        .as_i64()
        .is_none_or(|id| i32::try_from(id).is_err())
        || value["name"]
            .as_str()
            .is_none_or(|text| text.encode_utf16().count() > 4096)
        || vector(&value["origin"], ["x", "y", "z"]).is_err()
    {
        return Err(RuntimeError::new(
            "data",
            "The Enfusion runtime returned an invalid controlled-player sample.",
        ));
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn unknown_native_builds_and_unstable_selectors_cannot_initialize() {
        let mut request = json!({"operation":"Describe","expectedModule":"HITMAN3.exe","expectedSha256":"A".repeat(64)});
        assert!(validate("glacier", &request, false).is_ok());
        assert!(validate("glacier", &request, true).is_err());
        request["expectedSha256"] = json!(GLACIER[0]);
        assert!(validate("glacier", &request, true).is_ok());
        assert!(selector(&json!({"kind":"Entity","source":"native","id":"0123456789abcdef","sceneGeneration":""})).is_err());
        assert!(
            enfusion_player(&json!({"playerId":1,"name":"x","origin":{"x":1e300,"y":0,"z":0}}))
                .is_err()
        );
    }
}
