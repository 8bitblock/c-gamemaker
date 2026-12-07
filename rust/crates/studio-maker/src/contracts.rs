use serde_json::{Value, json};

pub fn text(value: &Value, key: &str) -> String {
    match &value[key] {
        Value::String(text) => text.clone(),
        Value::Null => String::new(),
        other => other.to_string(),
    }
}

pub fn array(value: &Value) -> Vec<Value> {
    value.as_array().cloned().unwrap_or_default()
}

pub fn fresh_control() -> Value {
    json!({
        "id": uuid::Uuid::new_v4().to_string(), "name": "New action", "kind": "Script",
        "valueKind": "Int32", "recipe": {"kind":"Absolute","address":0,"module":"","offset":0,"pointerOffsets":[]},
        "value": "100", "minimum": 0, "maximum": 100, "step": 1, "intervalMs": 100,
        "hotkey": "", "script": "var amount = Inputs.Number<int>(\"amount\", 100, label: \"Amount\");\nLog($\"Amount: {amount}\");",
        "disableScript": "", "timeoutSeconds": 30, "parameters": [], "scriptDefinesInputs": true
    })
}

pub fn profile_save(profile: &Value) -> Value {
    let mut request = json!({"projectId": profile["id"]});
    for key in [
        "displayName",
        "executablePath",
        "launchExecutablePath",
        "launchArguments",
        "workingDirectory",
        "iconPath",
        "sourceRoot",
        "backend",
        "monoEndpoint",
    ] {
        request[key] = profile[key].clone();
    }
    request
}

pub fn scoped(project_id: &str, extra: Value) -> Value {
    let mut params = extra;
    if !params.is_object() {
        params = json!({});
    }
    params["projectId"] = json!(project_id);
    params
}

pub fn memory_params(project_id: &str, session: &Value, extra: Value) -> Result<Value, String> {
    if text(session, "projectId") != project_id
        || session["memory"]["attached"] != true
        || !session["memory"]["sessionId"].is_string()
    {
        return Err("Attach this project's game before using memory tools.".into());
    }
    let mut params = scoped(project_id, extra);
    params["sessionId"] = session["memory"]["sessionId"].clone();
    Ok(params)
}

pub fn debug_params(project_id: &str, state: &Value, extra: Value) -> Value {
    let mut params = scoped(project_id, extra);
    if state["state"]["generation"].is_number() {
        params["generation"] = state["state"]["generation"].clone();
    }
    params
}

pub fn search_matches(profile: &Value, query: &str, show_archived: bool) -> bool {
    (show_archived || profile["archived"] != true)
        && format!(
            "{} {}",
            text(profile, "displayName"),
            text(profile, "executablePath")
        )
        .to_lowercase()
        .contains(&query.to_lowercase())
}

/// Roslyn positions are UTF-16 offsets; egui uses Unicode scalar positions.
pub fn char_to_utf16(source: &str, position: usize) -> usize {
    source.chars().take(position).map(char::len_utf16).sum()
}

pub fn utf16_to_byte(source: &str, position: usize) -> Option<usize> {
    let mut units = 0;
    for (byte, ch) in source.char_indices() {
        if units == position {
            return Some(byte);
        }
        units += ch.len_utf16();
        if units > position {
            return None;
        }
    }
    (units == position).then_some(source.len())
}

pub fn apply_completion(source: &mut String, start: usize, length: usize, insertion: &str) -> bool {
    let (Some(from), Some(to)) = (
        utf16_to_byte(source, start),
        utf16_to_byte(source, start.saturating_add(length)),
    ) else {
        return false;
    };
    source.replace_range(from..to, insertion);
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn project_save_preserves_launch_and_debug_settings() {
        let profile = json!({"id":"project","displayName":"Game","executablePath":"game.exe","launchExecutablePath":"launcher.exe","launchArguments":"--solo","workingDirectory":"C:/Game","iconPath":"icon.png","sourceRoot":"C:/src","backend":"Mono","monoEndpoint":"127.0.0.1:12000","unknownFutureProperty":true});
        let saved = profile_save(&profile);
        assert_eq!(saved["projectId"], "project");
        assert_eq!(saved["launchArguments"], "--solo");
        assert_eq!(saved["backend"], "Mono");
        assert!(saved.get("unknownFutureProperty").is_none());
    }

    #[test]
    fn memory_request_requires_current_project_and_session() {
        let status = json!({"projectId":"one","memory":{"attached":true,"sessionId":"session-a"}});
        assert!(memory_params("two", &status, json!({})).is_err());
        let request = memory_params(
            "one",
            &status,
            json!({"address":"0xFFFFFFFFFFFFFFF0","value":"9223372036854775807"}),
        )
        .unwrap();
        assert_eq!(request["sessionId"], "session-a");
        assert_eq!(request["address"], "0xFFFFFFFFFFFFFFF0");
        assert_eq!(request["value"], "9223372036854775807");
        assert!(
            memory_params(
                "one",
                &json!({"projectId":"one","memory":{"attached":false}}),
                json!({})
            )
            .is_err()
        );
    }

    #[test]
    fn completion_respects_utf16_surrogate_pairs() {
        let mut code = String::from("// 🦀\ngame.He");
        assert_eq!(char_to_utf16(&code, 6), 7);
        assert!(apply_completion(&mut code, 11, 2, "Heal"));
        assert_eq!(code, "// 🦀\ngame.Heal");
        assert!(!apply_completion(&mut code, 4, 0, "broken"));
    }

    #[test]
    fn project_search_and_archive_filter_compose() {
        let p = json!({"displayName":"Terraria","executablePath":"C:/Games/Terraria.exe","archived":true});
        assert!(!search_matches(&p, "terr", false));
        assert!(search_matches(&p, "GAMES", true));
        assert!(!search_matches(&p, "Bloons", true));
    }

    #[test]
    fn controls_have_distinct_ids_and_real_input_declarations() {
        let first = fresh_control();
        assert_ne!(first["id"], fresh_control()["id"]);
        assert_eq!(first["kind"], "Script");
        assert_eq!(first["scriptDefinesInputs"], true);
        assert!(text(&first, "script").contains("Inputs.Number<int>"));
    }
}
