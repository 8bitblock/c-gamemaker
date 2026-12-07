use crate::{Result, array, string};
use serde_json::{Value, json};
use std::{collections::HashSet, path::Path};

fn defaults(value: &mut Value, template: &Value) {
    if let (Some(value), Some(template)) = (value.as_object_mut(), template.as_object()) {
        for (key, default) in template {
            let field = value.entry(key.clone()).or_insert_with(|| default.clone());
            if field.is_object() && default.is_object() {
                defaults(field, default);
            }
        }
    }
}
/// Preserve explicitly invalid/null fields, while reading omitted fields as the original DTO defaults.
pub fn normalize_profile(profile: &mut Value) {
    defaults(
        profile,
        &json!({"archived":false,"displayName":"","executablePath":"","launchExecutablePath":"","launchArguments":"","workingDirectory":"","iconPath":"","expectedSha256":null,"sourceRoot":"","backend":"Auto","monoEndpoint":"127.0.0.1:10000","controls":[],"helpers":[],"adapters":[],"files":[],"automaticHelperId":null,"pointerCandidates":[]}),
    );
    let mut template = studio_planner::services::default_control();
    template.as_object_mut().unwrap().remove("id");
    if let Some(controls) = profile["controls"].as_array_mut() {
        for control in controls {
            defaults(control, &template);
            if let Some(parameters) = control["parameters"].as_array_mut() {
                for parameter in parameters {
                    defaults(
                        parameter,
                        &json!({"key":"amount","label":"Amount","kind":"Number","valueKind":"Int32","defaultValue":"0","minimum":"","maximum":"","step":"","useSlider":false,"choices":[]}),
                    );
                }
            }
        }
    }
    if let Some(pointers) = profile["pointerCandidates"].as_array_mut() {
        for recipe in pointers {
            defaults(recipe, &template["recipe"]);
        }
    }
    if let Some(files) = profile["files"].as_array_mut() {
        for file in files {
            defaults(
                file,
                &json!({"referenceAliases":[],"builderOnly":false,"includeInNextBuild":true}),
            );
        }
    }
    if let Some(helpers) = profile["helpers"].as_array_mut() {
        for helper in helpers {
            defaults(helper, &json!({"fields":[]}));
            if let Some(fields) = helper["fields"].as_array_mut() {
                for field in fields {
                    defaults(
                        field,
                        &json!({"valueKind":"Int32","recipe":template["recipe"],"managed":null,"minimum":"","maximum":""}),
                    );
                }
            }
        }
    }
}
pub fn normalize_document(document: &mut Value) {
    defaults(document, &json!({"schemaVersion":1,"profiles":[]}));
    if let Some(profiles) = document["profiles"].as_array_mut() {
        for profile in profiles {
            normalize_profile(profile);
        }
    }
}

pub fn identity(value: &Value, field: &str) -> Result<uuid::Uuid> {
    let id = uuid::Uuid::parse_str(string(value, field)?)
        .map_err(|_| format!("Invalid identity: {field}"))?;
    if id.is_nil() {
        return Err(format!("Missing identity: {field}"));
    }
    Ok(id)
}
pub fn hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|b| b.is_ascii_hexdigit())
}
fn enum_value(value: &Value, field: &str, choices: &[&str]) -> Result<()> {
    if !choices.contains(&string(value, field)?) {
        return Err(format!("Invalid {field}."));
    }
    Ok(())
}
pub fn recipe(value: &Value) -> Result<()> {
    enum_value(
        value,
        "kind",
        &[
            "Absolute",
            "ModuleOffset",
            "PointerChain",
            "Pattern",
            "PatternPointerChain",
        ],
    )?;
    let kind = string(value, "kind")?;
    let module = string(value, "module")?;
    let offsets = array(value, "pointerOffsets")?;
    let pattern = string(value, "pattern")?;
    if module.len() > 1024
        || module.chars().any(char::is_control)
        || (kind != "Absolute" && module.trim().is_empty())
        || offsets.len() > 32
        || pattern.len() > 16384
    {
        return Err("Invalid address recipe module, pattern, or pointer limits.".into());
    }
    if offsets
        .iter()
        .any(|v| v.as_i64().is_none() && v.as_str().and_then(|v| v.parse::<i64>().ok()).is_none())
    {
        return Err("Invalid pointer offset.".into());
    }
    let relative = value["patternRelative32"].as_bool().unwrap_or(false);
    if (kind == "PointerChain" && offsets.is_empty())
        || (kind == "PatternPointerChain" && offsets.is_empty() && !relative)
        || (relative && kind != "PatternPointerChain")
    {
        return Err("Pointer recipes need offsets or a supported relative address.".into());
    }
    if matches!(kind, "Pattern" | "PatternPointerChain") {
        let bytes = pattern.split_whitespace().collect::<Vec<_>>();
        if bytes.is_empty()
            || bytes.len() > 4096
            || bytes.iter().all(|v| matches!(*v, "?" | "??"))
            || bytes.iter().any(|v| {
                !matches!(*v, "?" | "??")
                    && (v.len() != 2 || !v.bytes().all(|b| b.is_ascii_hexdigit()))
            })
        {
            return Err("Invalid byte pattern.".into());
        }
    }
    Ok(())
}
pub fn document(document: &Value) -> Result<()> {
    if !matches!(document["schemaVersion"].as_u64(), Some(1..=3)) {
        return Err("Unsupported project library schema. The original file was preserved.".into());
    }
    let mut ids = HashSet::new();
    for p in array(document, "profiles")? {
        let id = identity(p, "id")?;
        if !ids.insert(id) {
            return Err("Duplicate project identity.".into());
        }
        profile(p, false)?;
    }
    Ok(())
}
pub fn required_schema(profile: &Value) -> u64 {
    if profile["files"].as_array().is_some_and(|v| !v.is_empty()) {
        3
    } else if profile["adapters"]
        .as_array()
        .is_some_and(|v| !v.is_empty())
        || profile["controls"].as_array().is_some_and(|v| {
            v.iter().any(|c| {
                !c["actionDefinition"].is_null()
                    || c["parameters"].as_array().is_some_and(|a| !a.is_empty())
                    || c["timeoutSeconds"].as_i64() != Some(30)
            })
        })
        || profile["helpers"].as_array().is_some_and(|v| {
            v.iter().any(|h| {
                h["fields"].as_array().is_some_and(|f| {
                    f.iter().any(|f| {
                        f["managed"]["fieldPath"]
                            .as_array()
                            .is_some_and(|p| p.iter().any(|s| s["kind"] != "Field"))
                    })
                })
            })
        })
    {
        2
    } else {
        1
    }
}
pub fn profile(profile: &Value, published: bool) -> Result<()> {
    profile_inner(profile, published, published)
}
pub fn published_snapshot(profile: &Value) -> Result<()> {
    profile_inner(profile, true, false)
}
fn profile_inner(profile: &Value, published: bool, validate_values: bool) -> Result<()> {
    identity(profile, "id")?;
    if string(profile, "displayName")?.trim().is_empty()
        || !Path::new(string(profile, "executablePath")?).is_absolute()
    {
        return Err("A project needs a name and an absolute game executable path.".into());
    }
    enum_value(profile, "backend", &["Auto", "Clr", "Mono"])?;
    let controls = array(profile, "controls")?;
    if published && (controls.is_empty() || !profile["expectedSha256"].as_str().is_some_and(hash)) {
        return Err(
            "Publish a trainer with at least one control and an accepted game build.".into(),
        );
    }
    let mut ids = HashSet::new();
    for control in controls {
        if !ids.insert(identity(control, "id")?) || string(control, "name")?.trim().is_empty() {
            return Err("Controls need distinct identities and names.".into());
        }
        enum_value(
            control,
            "kind",
            &[
                "Button",
                "Toggle",
                "Slider",
                "Watch",
                "Script",
                "ScriptToggle",
            ],
        )?;
        enum_value(
            control,
            "valueKind",
            &[
                "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
                "Float32", "Float64",
            ],
        )?;
        let script = string(control, "script")?;
        let off = string(control, "disableScript")?;
        if script.len() > 1_000_000 || off.len() > 1_000_000 {
            return Err("A script exceeds its size limit.".into());
        }
        let scripted = matches!(control["kind"].as_str(), Some("Script" | "ScriptToggle"));
        if scripted {
            if published
                && (script.trim().is_empty()
                    || (control["kind"] == "ScriptToggle" && off.trim().is_empty()))
            {
                return Err("Published script controls need nonempty scripts.".into());
            }
        } else {
            recipe(&control["recipe"])?;
            if published {
                if control["recipe"]["kind"] == "Absolute" {
                    return Err("Publish a persistent module, pointer, or pattern recipe instead of a session-only address.".into());
                }
                if !matches!(control["intervalMs"].as_i64(), Some(30..=60000)) {
                    return Err("Invalid control refresh interval.".into());
                }
                if control["kind"] == "Slider" {
                    let min = control["minimum"]
                        .as_f64()
                        .ok_or("Invalid slider minimum")?;
                    let max = control["maximum"]
                        .as_f64()
                        .ok_or("Invalid slider maximum")?;
                    let step = control["step"].as_f64().ok_or("Invalid slider step")?;
                    if !min.is_finite()
                        || !max.is_finite()
                        || !step.is_finite()
                        || min > max
                        || step <= 0.0
                    {
                        return Err("Invalid slider bounds or step.".into());
                    }
                }
                if validate_values && control["kind"] != "Watch" {
                    numeric_control(control)?;
                }
            }
        }
        if !matches!(control["timeoutSeconds"].as_i64(), Some(1..=3600)) {
            return Err("Invalid script timeout.".into());
        }
        if array(control, "parameters")?.len() > 32 {
            return Err("Too many script input parameters.".into());
        }
    }
    studio_planner::services::invoke(
        "authoring.profileValidate",
        &json!({"profile":profile,"published":published}),
    )?;
    let helpers = array(profile, "helpers")?;
    if helpers.len() > 64 {
        return Err("Use at most 64 helper definitions.".into());
    }
    let mut helper_ids = HashSet::new();
    for helper in helpers {
        studio_planner::plan(
            &json!({"schemaVersion":1,"operation":"validateRecipe","definition":helper}),
        )?;
        if !helper_ids.insert(identity(helper, "id")?)
            || string(helper, "className")?.trim().is_empty()
            || string(helper, "className")?.len() > 64
        {
            return Err("Invalid helper identity or class name.".into());
        }
        let fields = array(helper, "fields")?;
        if fields.len() > 32 {
            return Err("Too many helper fields.".into());
        }
        let mut ids = HashSet::new();
        for field in fields {
            if !ids.insert(identity(field, "id")?) {
                return Err("Duplicate helper field identity.".into());
            }
        }
    }
    if !profile["automaticHelperId"].is_null()
        && !helper_ids.contains(&identity(profile, "automaticHelperId")?)
    {
        return Err("The automatic helper identity is missing.".into());
    }
    let pointers = array(profile, "pointerCandidates")?;
    if pointers.len() > 100 {
        return Err("Too many pointer candidates.".into());
    }
    for pointer in pointers {
        recipe(pointer)?;
        if !matches!(
            pointer["kind"].as_str(),
            Some("ModuleOffset" | "PointerChain")
        ) || array(pointer, "pointerOffsets")?.len() > 4
        {
            return Err("Invalid saved pointer candidate.".into());
        }
    }
    crate::files::validate(array(profile, "files")?)?;
    let adapters = array(profile, "adapters")?;
    if adapters.len() > 16
        || adapters
            .iter()
            .filter(|a| a["launchEnabled"].as_bool() == Some(true))
            .count()
            > 1
    {
        return Err("Use at most 16 adapters and enable at most one for launching.".into());
    }
    let mut ids = HashSet::new();
    for adapter in adapters {
        if !ids.insert(identity(adapter, "id")?) {
            return Err("Duplicate adapter identity.".into());
        }
    }
    Ok(())
}
fn numeric_control(control: &Value) -> Result<()> {
    let raw = string(control, "value")?.trim();
    let kind = string(control, "valueKind")?;
    let parsed = match kind {
        "Int8" => raw
            .parse::<i8>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "UInt8" => raw
            .parse::<u8>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "Int16" => raw
            .parse::<i16>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "UInt16" => raw
            .parse::<u16>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "Int32" => raw
            .parse::<i32>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "UInt32" => raw
            .parse::<u32>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "Int64" => raw
            .parse::<i64>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "UInt64" => raw
            .parse::<u64>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "Float32" => raw
            .parse::<f32>()
            .map(|v| v as f64)
            .map_err(|e| e.to_string()),
        "Float64" => raw.parse::<f64>().map_err(|e| e.to_string()),
        _ => Err("Invalid value kind.".into()),
    }?;
    if control["kind"] != "Slider" {
        return Ok(());
    }
    let min = control["minimum"]
        .as_f64()
        .ok_or("Invalid slider minimum")?;
    let max = control["maximum"]
        .as_f64()
        .ok_or("Invalid slider maximum")?;
    let step = control["step"].as_f64().ok_or("Invalid slider step")?;
    if !parsed.is_finite()
        || !min.is_finite()
        || !max.is_finite()
        || !step.is_finite()
        || min > max
        || step <= 0.0
        || parsed < min
        || parsed > max
        || !(max - min).is_finite()
    {
        return Err("Slider values and bounds must be finite and ordered.".into());
    }
    if !kind.starts_with("Float") {
        let bits = kind
            .trim_start_matches("UInt")
            .trim_start_matches("Int")
            .parse::<u32>()
            .map_err(|e| e.to_string())?;
        let signed = kind.starts_with("Int");
        let upper = 2_f64.powi((bits - u32::from(signed)) as i32);
        let lower = if signed { -upper } else { 0.0 };
        if [min, max, step].iter().any(|v| v.fract() != 0.0) || min < lower || max >= upper {
            return Err(
                "Integer sliders require whole-number bounds within their value type.".into(),
            );
        }
    }
    let steps = (parsed - min) / step;
    if !steps.is_finite() || (steps - steps.round()).abs() > steps.abs().max(1.0) * 1e-9 {
        return Err("Slider default does not match its step.".into());
    }
    Ok(())
}
