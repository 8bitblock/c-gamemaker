//! Native application services shared by both hosts and desktop tooling.
use crate::{
    adapter_build, adapters, assets, authoring, compiler, composer, declarations, inputs, recipe,
    source, unity, util::*,
};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    sync::{Mutex, OnceLock},
};

pub fn default_control() -> Value {
    json!({"id":uuid::Uuid::new_v4().to_string(),"name":"New control","kind":"Button","valueKind":"Int32","recipe":{"kind":"Absolute","address":0,"module":"","offset":0,"pointerOffsets":[],"pattern":"","patternOffset":0,"patternRelative32":false,"sessionId":null},"value":"100","minimum":0,"maximum":100,"step":1,"intervalMs":100,"hotkey":"","script":"Log(\"Hello from Trainer Studio\");","disableScript":"","timeoutSeconds":30,"parameters":[],"scriptDefinesInputs":false,"updateCompatibility":null})
}
pub fn normalize_control(control: &Value) -> Result<Value> {
    let mut result = default_control();
    let object = control.as_object().ok_or("Control must be an object")?;
    for (key, value) in object {
        result[key] = value.clone();
    }
    let mut recipe = default_control()["recipe"].clone();
    if let Some(fields) = result["recipe"].as_object() {
        for (key, value) in fields {
            recipe[key] = value.clone();
        }
        result["recipe"] = recipe;
    }
    if let Some(parameters) = result["parameters"].as_array_mut() {
        for input in parameters {
            *input = inputs::defaults(input)?;
        }
    }
    if matches!(s(&result, "kind"), "Script" | "ScriptToggle") {
        let generated = &result["actionDefinition"];
        let regenerated = !generated.is_null()
            && !b(generated, "customCode")
            && s(generated, "generatedScriptSha256") == authoring::hash(s(&result, "script"))
            && s(generated, "generatedDisableScriptSha256")
                == authoring::hash(s(&result, "disableScript"));
        let preview = declarations::preview(
            s(&result, "script"),
            (s(&result, "kind") == "ScriptToggle").then(|| s(&result, "disableScript")),
            a(&result, "parameters"),
            !regenerated && b(&result, "scriptDefinesInputs"),
        )?;
        result["parameters"] = preview["parameters"].clone();
        result["scriptDefinesInputs"] = preview["scriptDefinesInputs"].clone();
    }
    authoring::validate_control(&result)?;
    Ok(result)
}
pub fn prepare_run(request: &Value) -> Result<Value> {
    let code = s(request, "code");
    let parameters = declarations::for_run(code, a(request, "parameters"))?;
    let values = inputs::resolve(&parameters, &request["inputs"])?;
    let assets = request
        .get("assets")
        .cloned()
        .unwrap_or_else(|| json!({"files":[],"strict":false}));
    let prepared = assets::prepare(code, &assets)?;
    let mut result = request.clone();
    if !result.is_object() {
        return Err("Script request must be an object".into());
    }
    for (key, value) in prepared.as_object().unwrap() {
        result[key] = value.clone();
    }
    result["parameters"] = json!(parameters);
    result["inputs"] = values;
    Ok(result)
}
pub fn recipe_control(request: &Value) -> Result<Value> {
    let definition = request
        .get("definition")
        .or_else(|| request.get("helper"))
        .ok_or("Helper definition is missing")?;
    let mut invocation = request.clone();
    invocation["definition"] = definition.clone();
    if s(&invocation, "action").is_empty() {
        invocation["action"] = json!("InspectAll");
    }
    if invocation.get("intervalMs").is_none() {
        invocation["intervalMs"] = json!(100);
    }
    let assembly = recipe::assembly(
        s(definition, "className"),
        std::slice::from_ref(definition),
        true,
    )?;
    let source = source::render(&assembly)?;
    let code = format!(
        "// Generated helper source is included below for portable Launcher controls.\n{}\n{}",
        recipe::invocation(&invocation)?,
        source
    );
    if code.encode_utf16().count() > 1_000_000 {
        return Err("The generated script exceeds the script size limit".into());
    }
    let action = s(&invocation, "action");
    let selected = a(definition, "fields")
        .iter()
        .filter(|f| action == "InspectAll" || f["id"] == request["fieldId"])
        .cloned()
        .collect::<Vec<_>>();
    let mut control = default_control();
    control["name"] = json!(if !s(request, "name").is_empty() {
        s(request, "name").into()
    } else if action == "InspectAll" {
        format!("{} · Inspect all", s(definition, "className"))
    } else {
        format!(
            "{action} {}",
            selected.first().map(|f| s(f, "name")).unwrap_or("")
        )
    });
    control["kind"] = json!("Script");
    control["script"] = json!(code);
    control["updateCompatibility"] = authoring::compatibility(&control, selected);
    Ok(control)
}
pub fn invoke(method: &str, request: &Value) -> Result<Value> {
    match method {
        "maker.authoring.cancel"
        | "maker.adapter.cancel"
        | "maker.adapter.starter"
        | "maker.adapter.save"
        | "maker.adapter.build"
        | "maker.adapter.export"
        | "maker.adapter.buildSample" => adapter_build::invoke(method, request),
        "maker.adapter.launchSample"
        | "maker.adapter.stopSample"
        | "maker.adapter.testSample"
        | "maker.adapter.runSampleCommand"
        | "maker.adapter.inspect" => adapter_build::sample_invoke(method, request),
        "maker.authoring.unity.inspect"
        | "maker.authoring.unity.prepare"
        | "maker.authoring.unity.restore" => unity::invoke(method, request),
        "maker.authoring.context" => Ok(
            json!({"helpers":a(&request["profile"],"helpers"),"adapters":a(&request["profile"],"adapters"),"templates":composer::load_templates(std::path::Path::new(s(request,"root")))?,"builtInTemplates":composer::TEMPLATES}),
        ),
        "authoring.generate" => composer::generate(request),
        "maker.authoring.generate" | "maker.authoring.saveTemplate" => {
            let mut p = request["parameters"].clone();
            p["original"] = a(&request["profile"], "controls")
                .iter()
                .find(|c| c["id"] == p["controlId"])
                .cloned()
                .unwrap_or(Value::Null);
            let control = composer::generate(&p)?;
            if method.ends_with("saveTemplate") {
                composer::save_template(std::path::Path::new(s(request, "root")), &control)
            } else {
                Ok(control)
            }
        }
        "maker.authoring.bindTemplate" => {
            let p = &request["parameters"];
            let templates = composer::load_templates(std::path::Path::new(s(request, "root")))?;
            let template = templates
                .iter()
                .find(|t| t["id"] == p["templateId"])
                .ok_or("This template no longer exists")?;
            Ok(
                json!({"name":template["name"],"definition":composer::bind(template,&request["profile"],&p["fields"],&p["adapters"])?,"parameters":template["parameters"],"timeoutSeconds":template["timeoutSeconds"]}),
            )
        }
        "maker.authoring.helper.control" => recipe_control(&request["parameters"]),
        "maker.authoring.helper.save" => {
            let mut profile = request["profile"].clone();
            let definition = &request["parameters"]["helper"];
            recipe::validate(definition)?;
            let helpers = profile["helpers"]
                .as_array_mut()
                .ok_or("Project helper list is missing")?;
            if let Some(existing) = helpers.iter_mut().find(|h| h["id"] == definition["id"]) {
                *existing = definition.clone();
            } else {
                if helpers.len() >= 64 {
                    return Err("A project supports up to 64 helper definitions".into());
                }
                helpers.push(definition.clone());
            }
            Ok(json!({"profile":profile,"helper":definition,"_updatedProfile":profile}))
        }
        "maker.authoring.debugSettings" => {
            let p = &request["parameters"];
            if !matches!(s(p, "backend"), "Auto" | "Clr" | "Mono") {
                return Err("Choose a supported debugger backend".into());
            }
            if !s(p, "sourceRoot").is_empty() && !std::path::Path::new(s(p, "sourceRoot")).is_dir()
            {
                return Err("Choose an existing source folder".into());
            }
            let endpoint = s(p, "monoEndpoint");
            let (host, port) = endpoint
                .rsplit_once(':')
                .ok_or("Use a debugger endpoint such as 127.0.0.1:10000")?;
            if host.trim().is_empty()
                || host.contains(char::is_whitespace)
                || port.parse::<u16>().ok().filter(|p| *p > 0).is_none()
            {
                return Err("Invalid debugger endpoint".into());
            }
            let mut profile = request["profile"].clone();
            for key in ["sourceRoot", "backend", "monoEndpoint"] {
                profile[key] = p[key].clone();
            }
            let mut result = profile.clone();
            result["_updatedProfile"] = profile;
            Ok(result)
        }
        "authoring.profileValidate" | "authoring.validateProfile" => {
            authoring::validate_profile_authoring(&request["profile"])?;
            Ok(json!({"valid":true}))
        }
        "authoring.validateControl" => {
            authoring::validate_control(&request["control"])?;
            Ok(json!({"valid":true}))
        }
        "authoring.canRevalidate" => Ok(json!(authoring::can_revalidate(&request["control"]))),
        "authoring.compatibleControls" => Ok(json!(
            a(&request["profile"], "controls")
                .iter()
                .filter(|c| authoring::can_revalidate(c))
                .map(|c| c["id"].clone())
                .collect::<Vec<_>>()
        )),
        "authoring.resolveInputs" => inputs::resolve(a(request, "parameters"), &request["inputs"]),
        "authoring.normalizeControl" => normalize_control(&request["control"]),
        "authoring.refreshCompatibility" => {
            let mut control = request["control"].clone();
            control["updateCompatibility"] =
                authoring::compatibility(&control, a(request, "fields").to_vec());
            Ok(control)
        }
        "authoring.recipeControl" => recipe_control(request),
        "authoring.recipeExample" => {
            let invocation = recipe::invocation(
                &json!({"definition":request["definition"],"action":"InspectAll","intervalMs":100}),
            )?;
            Ok(json!(if s(request, "reference").is_empty() {
                invocation
            } else {
                format!(
                    "#r {}\n{}",
                    serde_json::to_string(s(request, "reference")).unwrap(),
                    invocation
                )
            }))
        }
        "adapter.validate" => {
            adapters::validate(&request["adapter"])?;
            Ok(json!({"valid":true}))
        }
        "adapter.arguments" => adapters::arguments(&request["adapter"], &request["request"]),
        "script.prepare" => prepare_run(request),
        "script.dependencies" => Ok(json!(assets::dependencies(&request["profile"])?)),
        "script.compile" => {
            let prepared = assets::prepare(s(request, "code"), &request["assets"])?;
            compiler::invoke("compile", &prepared)
        }
        "maker.inputs.preview" => {
            let p = request
                .get("parameters")
                .filter(|p| p.is_object())
                .unwrap_or(request);
            declarations::preview(
                s(p, "code"),
                p.get("disableCode").and_then(Value::as_str),
                a(p, "parameters"),
                b(p, "scriptDefinesInputs"),
            )
        }
        "maker.complete" => complete(request),
        "maker.complete.description" => {
            let p = request
                .get("parameters")
                .filter(|p| p.is_object())
                .unwrap_or(request);
            let cache = completion_cache().lock().map_err(|e| e.to_string())?;
            Ok(cache
                .iter()
                .find_map(|batch| batch.get(s(p, "detailId")))
                .cloned()
                .map(Value::String)
                .unwrap_or(Value::Null))
        }
        _ => Err(format!("Unknown native planner service '{method}'")),
    }
}
type DetailCache = Mutex<VecDeque<HashMap<String, String>>>;
fn completion_cache() -> &'static DetailCache {
    static CACHE: OnceLock<DetailCache> = OnceLock::new();
    CACHE.get_or_init(|| Mutex::new(VecDeque::new()))
}
fn complete(request: &Value) -> Result<Value> {
    let p = request
        .get("parameters")
        .filter(|p| p.is_object())
        .unwrap_or(request);
    let code = s(p, "code");
    let chars = code.encode_utf16().collect::<Vec<_>>();
    let position = p
        .get("position")
        .and_then(Value::as_u64)
        .unwrap_or(u64::MAX) as usize;
    if position > chars.len() || chars.len() > 1_000_000 {
        return Ok(Value::Null);
    }
    let assets = if request.get("assets").is_some() {
        request["assets"].clone()
    } else {
        json!({"files":a(&request["profile"],"files"),"strict":false})
    };
    let mut prepared = assets::prepare(code, &assets)?;
    prepared["position"] = json!(position);
    prepared["limit"] = json!(20000);
    let raw = compiler::invoke("complete", &prepared)?;
    if [
        "SingleLineCommentTrivia",
        "MultiLineCommentTrivia",
        "SingleLineDocumentationCommentTrivia",
        "MultiLineDocumentationCommentTrivia",
        "DocumentationCommentExteriorTrivia",
        "DisabledTextTrivia",
    ]
    .contains(&s(&raw, "trivia"))
        || [
            "StringLiteralToken",
            "CharacterLiteralToken",
            "InterpolatedStringTextToken",
            "Utf8StringLiteralToken",
            "SingleLineRawStringLiteralToken",
            "MultiLineRawStringLiteralToken",
        ]
        .contains(&s(&raw, "token"))
    {
        return Ok(Value::Null);
    }
    let identifier =
        |u: u16| u == b'_' as u16 || char::from_u32(u as u32).is_some_and(|c| c.is_alphanumeric());
    let mut start = position;
    let mut end = position;
    while start > 0 && identifier(chars[start - 1]) {
        start -= 1;
    }
    if start > 0 && chars[start - 1] == b'@' as u16 {
        start -= 1;
    }
    while end < chars.len() && identifier(chars[end]) {
        end += 1;
    }
    let prefix = String::from_utf16_lossy(&chars[start..position])
        .trim_start_matches('@')
        .to_lowercase();
    let mut candidates = a(&raw, "items")
        .iter()
        .filter(|i| {
            s(i, "filterText").to_lowercase().starts_with(&prefix)
                && n(i, "start") == start as i64
                && n(i, "length") == (end - start) as i64
                && !s(i, "insertionText").is_empty()
        })
        .collect::<Vec<_>>();
    candidates.sort_by_key(|i| {
        (
            ![
                "Api",
                "Read",
                "Write",
                "ReadBytes",
                "CompareWrite",
                "Resolve",
                "Log",
                "AssetPath",
                "ReportState",
                "Draw",
                "Delay",
                "Cancellation",
                "Inputs",
            ]
            .contains(&s(i, "text")),
            s(i, "sortText").to_lowercase(),
        )
    });
    let mut seen = HashSet::new();
    candidates.retain(|i| seen.insert(s(i, "text")));
    let incomplete = candidates.len() > 250 || n(&raw, "total") > 20000;
    let batch = uuid::Uuid::new_v4().simple().to_string();
    let mut details = HashMap::new();
    let items=candidates.into_iter().take(250).enumerate().map(|(index,i)|{let id=format!("{batch}:{index}");let description=s(i,"description").replace("CompilerGlobals.","");details.insert(id.clone(),description);json!({"text":s(i,"text"),"displayText":s(i,"displayText"),"description":"","insertionText":s(i,"insertionText"),"detailId":id})}).collect::<Vec<_>>();
    if items.is_empty() {
        return Ok(Value::Null);
    }
    let mut cache = completion_cache().lock().map_err(|e| e.to_string())?;
    cache.push_back(details);
    while cache.len() > 4 {
        cache.pop_front();
    }
    Ok(json!({"start":start,"length":end-start,"items":items,"isIncomplete":incomplete}))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn nested_recipe_defaults_match_wire_deserialization() {
        let control=normalize_control(&json!({"name":"Set","kind":"Button","recipe":{"kind":"ModuleOffset","module":"Game.exe","offset":64,"pointerOffsets":[]}})).unwrap();
        assert_eq!(control["recipe"]["pattern"], "");
        assert_eq!(control["recipe"]["address"], 0);
        assert_eq!(control["recipe"]["module"], "Game.exe");
        assert_eq!(control["recipe"]["sessionId"], Value::Null);
    }
    #[test]
    fn compatibility_manifest_rejects_stale_scripts() {
        let mut control = default_control();
        control["kind"] = json!("Script");
        control["script"] = json!("Log(1);");
        let fields = vec![
            json!({"id":"00000000-0000-0000-0000-000000000011","name":"Money","valueKind":"Int32","minimum":"","maximum":"","recipe":{"kind":"Pattern","module":"Game.exe","offset":0,"pattern":"01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10 ?? ?? ?? ??","patternOffset":16,"patternRelative32":false,"pointerOffsets":[]},"managed":null}),
        ];
        control["updateCompatibility"] = authoring::compatibility(&control, fields);
        assert!(!control["updateCompatibility"].is_null());
        assert!(authoring::can_revalidate(&control));
        control["script"] = json!("Log(2);");
        assert!(!authoring::can_revalidate(&control));
    }
}
