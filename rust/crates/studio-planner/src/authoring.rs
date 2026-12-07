use crate::{adapters, inputs, recipe, util::*};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
pub fn hash(text: &str) -> String {
    format!("{:X}", Sha256::digest(text.as_bytes()))
}
fn valid_hash(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_hexdigit())
}
pub fn validate_control(control: &Value) -> Result<()> {
    let deadline = control
        .get("timeoutSeconds")
        .and_then(Value::as_i64)
        .unwrap_or(30);
    if !(1..=3600).contains(&deadline) {
        return Err("Script deadline must be between 1 and 3600 seconds".into());
    }
    let parameters = control
        .get("parameters")
        .and_then(Value::as_array)
        .ok_or("Control inputs are missing")?;
    if !parameters.is_empty() && !["Script", "ScriptToggle"].contains(&s(control, "kind")) {
        return Err("Inputs belong to script actions or toggles".into());
    }
    inputs::validate(parameters)?;
    validate_visual(&control["actionDefinition"])?;
    validate_manifest(&control["updateCompatibility"])
}
pub fn validate_profile_authoring(profile: &Value) -> Result<()> {
    let controls = profile
        .get("controls")
        .and_then(Value::as_array)
        .ok_or("Project controls are required")?;
    let adapters = profile
        .get("adapters")
        .and_then(Value::as_array)
        .ok_or("Project adapters are required")?;
    if adapters.len() > 16 || adapters.iter().filter(|a| b(a, "launchEnabled")).count() > 1 {
        return Err("Use up to 16 adapters and enable at most one for launching".into());
    }
    let mut ids = HashSet::new();
    for adapter in adapters {
        if !ids.insert(s(adapter, "id")) {
            return Err("Adapters require distinct identities".into());
        }
        adapters::validate(adapter)?;
    }
    for control in controls {
        validate_control(control)?;
    }
    Ok(())
}
pub fn validate_field(field: &Value) -> Result<()> {
    let id = s(field, "id");
    if uuid::Uuid::parse_str(id).is_err()
        || id.chars().filter(|c| *c != '-').all(|c| c == '0')
        || s(field, "name").trim().is_empty()
        || s(field, "name").encode_utf16().count() > 64
        || s(field, "name").chars().any(char::is_control)
    {
        return Err("A helper field is malformed".into());
    }
    let mut field = field.clone();
    field["name"] = json!("Value");
    recipe::validate(
        &json!({"id":"00000000-0000-0000-0000-000000000001","className":"CompatibilityHelper","fields":[field]}),
    )
}
pub fn validate_manifest(manifest: &Value) -> Result<()> {
    if manifest.is_null() {
        return Ok(());
    }
    if !valid_hash(s(manifest, "fieldsSha256"))
        || !s(manifest, "scriptSha256").is_empty() && !valid_hash(s(manifest, "scriptSha256"))
        || !manifest["parametersSha256"].is_null() && !valid_hash(s(manifest, "parametersSha256"))
        || a(manifest, "fields").is_empty()
        || a(manifest, "fields").len() > 32
    {
        return Err("Update compatibility manifest has invalid hashes or fields".into());
    }
    let mut ids = HashSet::new();
    for f in a(manifest, "fields") {
        validate_field(f)?;
        if !ids.insert(s(f, "id")) {
            return Err("Compatibility fields need distinct identities".into());
        }
    }
    Ok(())
}
pub fn update_field(f: &Value) -> bool {
    if !f["managed"].is_null() {
        return validate_field(f).is_ok();
    }
    let r = &f["recipe"];
    if !["Pattern", "PatternPointerChain"].contains(&s(r, "kind"))
        || s(r, "module").contains(['/', '\\', ':'])
        || [".", "..", ""].contains(&s(r, "module"))
        || n(r, "offset") != 0
        || recipe::validate_address(r).is_err()
    {
        return false;
    }
    if s(r, "kind") == "Pattern"
        && (b(r, "patternRelative32") || !a(r, "pointerOffsets").is_empty())
    {
        return false;
    }
    let parts: Vec<_> = s(r, "pattern").split_whitespace().collect();
    let width = if s(r, "kind") == "Pattern" {
        match s(f, "valueKind") {
            "Int8" | "UInt8" => 1,
            "Int16" | "UInt16" => 2,
            "Int32" | "UInt32" | "Float32" => 4,
            _ => 8,
        }
    } else if b(r, "patternRelative32") {
        4
    } else {
        8
    };
    let offset = n(r, "patternOffset");
    parts.iter().filter(|p| !["?", "??"].contains(p)).count() >= 16
        && offset >= 0
        && (offset as usize) + width <= parts.len()
        && parts[offset as usize..offset as usize + width]
            .iter()
            .all(|p| ["?", "??"].contains(p))
}
pub fn can_revalidate(control: &Value) -> bool {
    let manifest = &control["updateCompatibility"];
    if manifest.is_null()
        || validate_manifest(manifest).is_err()
        || validate_control(control).is_err()
    {
        return false;
    }
    if manifest["parametersSha256"].is_null() {
        if !a(control, "parameters").is_empty() {
            return false;
        }
    } else if !s(manifest, "parametersSha256")
        .eq_ignore_ascii_case(&hash(&dotnet_json(&control["parameters"])))
    {
        return false;
    }
    if !s(manifest, "fieldsSha256").eq_ignore_ascii_case(&hash(&dotnet_json(&manifest["fields"])))
        || !a(manifest, "fields").iter().all(update_field)
    {
        return false;
    }
    if ["Script", "ScriptToggle"].contains(&s(control, "kind")) {
        if s(control, "script").trim().is_empty()
            || s(control, "script").encode_utf16().count() > 1_000_000
            || s(control, "kind") == "ScriptToggle"
                && (s(control, "disableScript").trim().is_empty()
                    || s(control, "disableScript").encode_utf16().count() > 1_000_000)
        {
            return false;
        }
        let code = if s(control, "kind") == "ScriptToggle" {
            dotnet_json(&json!([s(control, "script"), s(control, "disableScript")]))
        } else {
            s(control, "script").into()
        };
        s(manifest, "scriptSha256").eq_ignore_ascii_case(&hash(&code))
    } else {
        if !s(manifest, "scriptSha256").is_empty() || a(manifest, "fields").len() != 1 {
            return false;
        }
        let f = &a(manifest, "fields")[0];
        let mut first = f["recipe"].clone();
        let mut second = control["recipe"].clone();
        for r in [&mut first, &mut second] {
            r["address"] = json!(0);
            r["sessionId"] = Value::Null;
        }
        f["managed"].is_null() && f["valueKind"] == control["valueKind"] && first == second
    }
}
pub fn compatibility(control: &Value, fields: Vec<Value>) -> Value {
    if fields.is_empty() || fields.len() > 32 || fields.iter().any(|f| !update_field(f)) {
        return Value::Null;
    }
    let code = if s(control, "kind") == "ScriptToggle" {
        dotnet_json(&json!([s(control, "script"), s(control, "disableScript")]))
    } else {
        s(control, "script").into()
    };
    let mut manifest = json!({"scriptSha256":hash(&code),"fieldsSha256":hash(&dotnet_json(&json!(fields))),"fields":fields});
    if !a(control, "parameters").is_empty() {
        manifest["parametersSha256"] = json!(hash(&dotnet_json(&control["parameters"])));
    }
    let mut control = control.clone();
    control["updateCompatibility"] = manifest.clone();
    if can_revalidate(&control) {
        manifest
    } else {
        Value::Null
    }
}
pub fn validate_visual(definition: &Value) -> Result<()> {
    if definition.is_null() {
        return Ok(());
    }
    if n(definition, "schemaVersion") != 1
        || a(definition, "fields").len() > 32
        || ["onSteps", "offSteps", "fields"]
            .iter()
            .any(|k| definition.get(k).is_none_or(|v| !v.is_array()))
        || ["generatedScriptSha256", "generatedDisableScriptSha256"]
            .iter()
            .any(|k| !s(definition, k).is_empty() && !valid_hash(s(definition, k)))
    {
        return Err("Visual action definition is malformed or unsupported".into());
    }
    let mut fields = HashSet::new();
    for f in a(definition, "fields") {
        validate_field(f)?;
        if !fields.insert(s(f, "id")) {
            return Err("Visual action fields need distinct identities".into());
        }
    }
    fn operand(v: &Value) -> bool {
        ["Literal", "Parameter", "Variable"].contains(&s(v, "kind"))
            && s(v, "value").encode_utf16().count() <= 4096
            && !s(v, "value")
                .chars()
                .any(|c| c.is_control() && !['\r', '\n', '\t'].contains(&c))
    }
    fn visit(
        items: &[Value],
        depth: usize,
        count: &mut usize,
        seen: &mut HashSet<String>,
        fields: &HashSet<&str>,
    ) -> Result<()> {
        if depth > 8 && !items.is_empty() {
            return Err("Visual actions support eight nested levels".into());
        }
        for step in items {
            *count += 1;
            if *count > 256
                || !uuid::Uuid::parse_str(s(step, "id")).is_ok_and(|id| !id.is_nil())
                || !seen.insert(s(step, "id").into())
                || ![
                    "Read",
                    "Set",
                    "Add",
                    "Toggle",
                    "If",
                    "Delay",
                    "Repeat",
                    "Log",
                    "ReportState",
                    "AdapterCommand",
                ]
                .contains(&s(step, "kind"))
                || !["Number", "Boolean", "Text"].contains(&s(step, "valueType"))
                || !inputs::numeric_kind(s(step, "valueKind"))
                || ![
                    "Equal",
                    "NotEqual",
                    "Less",
                    "LessOrEqual",
                    "Greater",
                    "GreaterOrEqual",
                ]
                .contains(&s(step, "comparison"))
                || !operand(&step["value"])
                || !operand(&step["alternateValue"])
            {
                return Err("A visual action step is malformed".into());
            }
            for (k, max) in [
                ("resultName", 64),
                ("key", 128),
                ("label", 160),
                ("subject", 200),
                ("commandId", 128),
                ("adapterResultKey", 128),
            ] {
                if s(step, k).encode_utf16().count() > max
                    || s(step, k)
                        .chars()
                        .any(|c| c.is_control() && !['\r', '\n', '\t'].contains(&c))
                {
                    return Err("Visual action text exceeds its limit".into());
                }
            }
            let args = step
                .get("arguments")
                .and_then(Value::as_object)
                .ok_or("Action arguments missing")?;
            if args.len() > 32 || args.iter().any(|(k, v)| k.len() > 128 || !operand(v)) {
                return Err("Action arguments are invalid".into());
            }
            if ["Read", "Set", "Add", "Toggle"].contains(&s(step, "kind"))
                && !fields.contains(s(step, "fieldId"))
            {
                return Err("Choose a saved helper value for each field action".into());
            }
            if !["If", "Repeat"].contains(&s(step, "kind")) && !a(step, "steps").is_empty()
                || s(step, "kind") != "If" && !a(step, "elseSteps").is_empty()
            {
                return Err(
                    "Only If and Repeat steps can have children; only If supports Else".into(),
                );
            }
            visit(a(step, "steps"), depth + 1, count, seen, fields)?;
            visit(a(step, "elseSteps"), depth + 1, count, seen, fields)?;
        }
        Ok(())
    }
    let mut seen = HashSet::new();
    let mut count = 0;
    visit(a(definition, "onSteps"), 1, &mut count, &mut seen, &fields)?;
    visit(a(definition, "offSteps"), 1, &mut count, &mut seen, &fields)
}
