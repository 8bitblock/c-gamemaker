use crate::{Number, Result, RuntimeError};
use serde_json::{Map, Value, json};
use std::collections::HashSet;
fn text(v: &str, max: usize) -> bool {
    !v.trim().is_empty() && v.encode_utf16().count() <= max && !v.chars().any(char::is_control)
}
fn hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|v| v.is_ascii_hexdigit())
}
pub fn safe_relative(path: &str) -> bool {
    !path.trim().is_empty()
        && path.len() <= 240
        && !path.starts_with('/')
        && !path.contains(['\\', ':'])
        && path.split('/').all(|s| {
            !s.is_empty()
                && s != "."
                && s != ".."
                && !s.contains(['<', '>', '"', '|', '?', '*'])
                && !s.chars().any(char::is_control)
        })
}
fn key(value: &str) -> bool {
    text(value, 64)
        && value
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || ['_', '-', '.'].contains(&c))
}
pub fn normalize(argument: &Value, value: &str) -> Result<String> {
    if value.len() > 4096 {
        return Err("Adapter argument is too long".into());
    }
    match s(argument, "kind") {
        "Integer" | "Number" => {
            let kind = if s(argument, "numericType").is_empty() {
                if s(argument, "kind") == "Integer" {
                    if value.trim().starts_with('-') {
                        "Int64"
                    } else {
                        "UInt64"
                    }
                } else {
                    "Float64"
                }
            } else {
                s(argument, "numericType")
            };
            let parsed = Number::parse(kind, value)?;
            for (k, ordering) in [
                ("minimum", std::cmp::Ordering::Less),
                ("maximum", std::cmp::Ordering::Greater),
            ] {
                if !s(argument, k).is_empty() {
                    let exceeded = if s(argument, "kind") == "Integer" {
                        let limit = s(argument, k)
                            .parse::<i128>()
                            .map_err(|_| "Invalid adapter integral bound")?;
                        let v = parsed
                            .text()
                            .parse::<i128>()
                            .map_err(|_| "Invalid integral value")?;
                        v.cmp(&limit) == ordering
                    } else {
                        parsed.compare(Number::parse(kind, s(argument, k))?) == Some(ordering)
                    };
                    if exceeded {
                        return Err("Adapter value is outside its bounds".into());
                    }
                }
            }
            Ok(parsed.text())
        }
        "Boolean" => match value.to_ascii_lowercase().as_str() {
            "true" | "1" => Ok("true".into()),
            "false" | "0" => Ok("false".into()),
            _ => Err("Use true or false".into()),
        },
        "Choice" => {
            if a(argument, "choices").iter().any(|v| string(v) == value) {
                Ok(value.into())
            } else {
                Err("Choose a declared value".into())
            }
        }
        "Text" => Ok(value.into()),
        _ => Err("Unknown adapter argument kind".into()),
    }
}
pub fn validate(adapter: &Value) -> Result<()> {
    if uuid::Uuid::parse_str(s(adapter, "id")).is_err()
        || !text(s(adapter, "name"), 100)
        || !["CoreClr", "Native", "UnityIl2Cpp"].contains(&s(adapter, "runtime"))
    {
        return Err("Adapter identity or runtime invalid".into());
    }
    for (list, max) in [
        ("sources", 64),
        ("commands", 128),
        ("assets", 128),
        ("requiredModules", 32),
    ] {
        if adapter.get(list).is_none_or(|v| !v.is_array()) || a(adapter, list).len() > max {
            return Err("Adapter file or command list exceeds limits".into());
        }
    }
    let mut names = HashSet::new();
    let mut bytes = 0;
    for source in a(adapter, "sources") {
        let name = s(source, "name");
        let content = s(source, "content");
        bytes += content.encode_utf16().count();
        if !safe_relative(name)
            || !names.insert(name.to_ascii_lowercase())
            || content.encode_utf16().count() > 1_000_000
            || bytes > 4_000_000
        {
            return Err("Adapter sources require distinct relative paths and bounded text".into());
        }
    }
    for list in ["assets", "requiredModules"] {
        let mut names = HashSet::new();
        for asset in a(adapter, list) {
            if !safe_relative(s(asset, "relativePath"))
                || !names.insert(s(asset, "relativePath").to_ascii_lowercase())
                || !hash(s(asset, "sha256"))
            {
                return Err(
                    "Adapter assets/modules need distinct relative paths and hashes".into(),
                );
            }
        }
        if list == "assets"
            && !s(adapter, "entryPoint").is_empty()
            && !names.contains(&s(adapter, "entryPoint").to_ascii_lowercase())
        {
            return Err("Adapter entry point must be a built asset".into());
        }
    }
    for k in ["builtSourceSha256", "expectedTargetSha256"] {
        if !s(adapter, k).is_empty() && !hash(s(adapter, k)) {
            return Err("Invalid adapter fingerprint".into());
        }
    }
    let mut commands = HashSet::new();
    for command in a(adapter, "commands") {
        if !key(s(command, "id"))
            || !commands.insert(s(command, "id").to_ascii_lowercase())
            || !text(s(command, "name"), 100)
            || s(command, "description").len() > 2000
        {
            return Err("Invalid adapter command".into());
        }
        for list in ["arguments", "results"] {
            let definitions = command
                .get(list)
                .and_then(Value::as_array)
                .ok_or("Adapter command arguments/results missing")?;
            if definitions.len() > 32 {
                return Err("Adapter commands support 32 arguments/results".into());
            }
            let mut keys = HashSet::new();
            for d in definitions {
                if !key(s(d, "key"))
                    || !keys.insert(s(d, "key"))
                    || !text(s(d, "label"), 100)
                    || a(d, "choices").len() > 256
                    || ["minimum", "maximum"].iter().any(|k| s(d, k).len() > 100)
                {
                    return Err("Invalid adapter argument definition".into());
                }
                let numeric = ["Integer", "Number"].contains(&s(d, "kind"));
                if !s(d, "numericType").is_empty()
                    && (crate::NumberKind::parse(s(d, "numericType")).is_err()
                        || !numeric
                        || (s(d, "kind") == "Integer") == s(d, "numericType").starts_with("Float"))
                    || list == "results" && numeric && s(d, "numericType").is_empty()
                {
                    return Err("Adapter numeric types must match argument kind; results require exact types".into());
                }
                if !numeric && (!s(d, "minimum").is_empty() || !s(d, "maximum").is_empty()) {
                    return Err("Only numeric adapter arguments accept bounds".into());
                }
                let mut choices = HashSet::new();
                for c in a(d, "choices") {
                    if !text(string(c), 256) || !choices.insert(string(c)) {
                        return Err("Adapter choices must be distinct nonempty values".into());
                    }
                }
                if s(d, "kind") == "Choice" && choices.is_empty() {
                    return Err("Choice arguments require choices".into());
                }
                for k in ["minimum", "maximum", "defaultValue"] {
                    if !s(d, k).is_empty() {
                        normalize(d, s(d, k))?;
                    }
                }
            }
        }
    }
    Ok(())
}
pub fn arguments(adapter: &Value, request: &Value) -> Result<Value> {
    validate(adapter)?;
    if adapter["id"] != request["adapterId"] {
        return Err("Adapter identity does not match".into());
    }
    let supplied = request["arguments"]
        .as_object()
        .cloned()
        .unwrap_or_default();
    if supplied.len() > 32
        || supplied
            .iter()
            .any(|(k, v)| !key(k) || v.as_str().is_none_or(|s| s.len() > 4096))
    {
        return Err("Invalid adapter arguments".into());
    }
    if s(request, "commandId") == "$describe" {
        if !supplied.is_empty() {
            return Err("Describe does not accept arguments".into());
        }
        return Ok(json!({}));
    }
    if s(request, "commandId") == "$browse" {
        if supplied
            .keys()
            .any(|k| !["collection", "offset", "count"].contains(&k.as_str()))
            || !key(s(&Value::Object(supplied.clone()), "collection"))
        {
            return Err("Browse requires a collection name".into());
        }
        let offset = supplied
            .get("offset")
            .map(|v| string(v).parse::<i64>())
            .transpose()
            .map_err(|_| "Invalid offset")?
            .unwrap_or(0);
        let count = supplied
            .get("count")
            .map(|v| string(v).parse::<i64>())
            .transpose()
            .map_err(|_| "Invalid count")?
            .unwrap_or(25);
        if !(0..=100000).contains(&offset) || !(1..=100).contains(&count) {
            return Err("Browse accepts offset up to 100000 and 1–100 entities".into());
        }
        return Ok(
            json!({"collection":supplied["collection"],"offset":offset.to_string(),"count":count.to_string()}),
        );
    }
    let command = a(adapter, "commands")
        .iter()
        .find(|c| c["id"] == request["commandId"])
        .ok_or("Adapter does not declare that command")?;
    if supplied
        .keys()
        .any(|k| !a(command, "arguments").iter().any(|a| s(a, "key") == k))
    {
        return Err("Unknown adapter argument".into());
    }
    let mut output = Map::new();
    for arg in a(command, "arguments") {
        output.insert(
            s(arg, "key").into(),
            json!(normalize(
                arg,
                supplied
                    .get(s(arg, "key"))
                    .map(string)
                    .unwrap_or(s(arg, "defaultValue"))
            )?),
        );
    }
    Ok(Value::Object(output))
}

fn s<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or("")
}
fn a<'a>(value: &'a Value, key: &str) -> &'a [Value] {
    value[key].as_array().map(Vec::as_slice).unwrap_or(&[])
}
fn string(value: &Value) -> &str {
    value.as_str().unwrap_or("")
}
pub fn result(adapter: &Value, command: &str, result: &Value) -> Result<()> {
    if result["success"].as_bool().is_none()
        || result["message"]
            .as_str()
            .is_none_or(|text| text.encode_utf16().count() > 16_000)
        || result["values"].as_object().is_none_or(|values| {
            values.len() > 128
                || values.iter().any(|(key, value)| {
                    key.encode_utf16().count() > 128
                        || value
                            .as_str()
                            .is_none_or(|text| text.encode_utf16().count() > 4096)
                })
        })
        || a(result, "entities").len() > 100
        || a(result, "commands").len() > 128
        || a(result, "collections").len() > 128
        || a(result, "entities").iter().any(|entity| {
            entity["id"]
                .as_str()
                .is_none_or(|text| text.encode_utf16().count() > 256)
                || entity["name"]
                    .as_str()
                    .is_none_or(|text| text.encode_utf16().count() > 256)
                || entity["values"].as_object().is_none_or(|values| {
                    values.len() > 64
                        || values.values().any(|value| {
                            value
                                .as_str()
                                .is_none_or(|text| text.encode_utf16().count() > 4096)
                        })
                })
        })
    {
        return Err(RuntimeError::invalid(
            "The adapter returned an invalid or oversized result.",
        ));
    }
    if result["success"] == true
        && let Some(definition) = a(adapter, "commands")
            .iter()
            .find(|definition| definition["id"] == command)
    {
        for field in a(definition, "results") {
            let key = s(field, "key");
            let value = result["values"][key].as_str().ok_or_else(|| {
                RuntimeError::invalid(format!("Adapter result is missing declared field '{key}'."))
            })?;
            normalize(field, value).map_err(|_| {
                RuntimeError::invalid(format!(
                    "Adapter result '{key}' does not match its declared type or bounds."
                ))
            })?;
        }
    }
    Ok(())
}
