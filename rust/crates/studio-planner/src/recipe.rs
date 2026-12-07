use crate::{ir::*, util::*};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::HashSet;

pub fn validate(definition: &Value) -> Result<()> {
    let name = s(definition, "className");
    valid_name(name)?;
    valid_guid(s(definition, "id"))?;
    if [
        "_api",
        "InspectAll",
        "Read",
        "Set",
        "CheckRecipe",
        "CheckValue",
        "LogGeneric",
        "System",
        "TrainerStudio",
        "Api",
        "Cancellation",
    ]
    .contains(&name)
    {
        return Err("Helper class conflicts with its generated API".into());
    }
    let upper = name.to_uppercase();
    if ["CON", "PRN", "AUX", "NUL"].contains(&upper.as_str())
        || (upper.len() == 4
            && (upper.starts_with("COM") || upper.starts_with("LPT"))
            && upper.as_bytes()[3].is_ascii_digit()
            && upper.as_bytes()[3] != b'0')
    {
        return Err("Helper class is a reserved Windows filename".into());
    }
    let fields = definition
        .get("fields")
        .and_then(Value::as_array)
        .ok_or("Helper fields must be an array")?;
    if fields.len() > 32 {
        return Err("A helper supports at most 32 named fields".into());
    }
    let mut ids = HashSet::new();
    let mut names = HashSet::new();
    let mut members: HashSet<String> = [
        "_api",
        "InspectAll",
        "Read",
        "Set",
        "CheckRecipe",
        "CheckValue",
        "LogGeneric",
        name,
    ]
    .into_iter()
    .map(str::to_string)
    .collect();
    for field in fields {
        valid_guid(s(field, "id"))?;
        if !ids.insert(s(field, "id")) {
            return Err("Helper values need distinct identities".into());
        }
        valid_name(s(field, "name"))?;
        if !names.insert(s(field, "name").to_lowercase()) {
            return Err("Helper values have repeated names".into());
        }
        for prefix in [
            "Read", "Set", "Add", "Toggle", "Freeze", "Recipe", "Resolve", "Validate", "ReadAt",
            "WriteAt", "Report", "Apply", "Request",
        ] {
            if !members.insert(format!("{prefix}{}", s(field, "name"))) {
                return Err("Helper field collides with a generated member".into());
            }
        }
        value_type(s(field, "valueKind"), false)?;
        if field.get("managed").is_some_and(|v| !v.is_null()) {
            let managed = &field["managed"];
            if s(field, "valueKind") != s(managed, "valueKind") {
                return Err("Helper and managed recipe numeric types differ".into());
            }
            validate_managed(managed, false)?;
            if b(managed, "isBoolean") {
                let low = s(field, "minimum");
                let high = s(field, "maximum");
                if !low.is_empty() {
                    boolean(low)?;
                }
                if !high.is_empty() {
                    boolean(high)?;
                }
                if !low.is_empty() && !high.is_empty() && boolean(low)? && !boolean(high)? {
                    return Err("Managed minimum exceeds maximum".into());
                }
                continue;
            }
        } else {
            validate_address(&field["recipe"])?;
        }
        let low = s(field, "minimum").trim();
        let high = s(field, "maximum").trim();
        let kind = s(field, "valueKind");
        if !low.is_empty() {
            numeric(kind, low)?;
        }
        if !high.is_empty() {
            numeric(kind, high)?;
        }
        if !low.is_empty() && !high.is_empty() && compare(kind, low, high)?.is_gt() {
            return Err("Configured minimum exceeds maximum".into());
        }
    }
    Ok(())
}
fn valid_name(name: &str) -> Result<()> {
    if name.is_empty()
        || name.len() > 64
        || !name.starts_with(|c: char| c.is_ascii_alphabetic() || c == '_')
        || !name.chars().all(|c| c.is_ascii_alphanumeric() || c == '_')
        || keyword(name)
        || [
            "var", "async", "await", "record", "required", "init", "partial", "where", "yield",
            "nameof", "dynamic", "global",
        ]
        .contains(&name)
    {
        Err(format!("Invalid C# helper identifier {name}"))
    } else {
        Ok(())
    }
}
fn valid_guid(guid: &str) -> Result<()> {
    let hex = guid.replace('-', "");
    if hex.len() != 32
        || !hex.chars().all(|c| c.is_ascii_hexdigit())
        || hex.chars().all(|c| c == '0')
    {
        Err("A nonempty GUID is required".into())
    } else {
        Ok(())
    }
}
pub fn validate_address(recipe: &Value) -> Result<()> {
    let kind = s(recipe, "kind");
    if ![
        "ModuleOffset",
        "PointerChain",
        "Pattern",
        "PatternPointerChain",
    ]
    .contains(&kind)
    {
        return Err(
            "A reusable helper requires a persistent module, pointer, or pattern recipe".into(),
        );
    }
    let module = s(recipe, "module");
    if module.trim().is_empty() || module.len() > 1024 || module.chars().any(char::is_control) {
        return Err("Recipe needs a valid module name".into());
    }
    let offsets = recipe
        .get("pointerOffsets")
        .and_then(Value::as_array)
        .ok_or("Pointer offsets must be an array")?;
    if offsets.len() > 32 || (kind == "PointerChain" && offsets.is_empty()) {
        return Err("Pointer recipe needs 1–32 offsets".into());
    }
    if kind == "ModuleOffset" && n(recipe, "offset") < 0 {
        return Err("Module offset must not be negative".into());
    }
    if b(recipe, "patternRelative32") && kind != "PatternPointerChain" {
        return Err("Relative addressing requires a pattern pointer recipe".into());
    }
    if kind == "PatternPointerChain" && offsets.is_empty() && !b(recipe, "patternRelative32") {
        return Err("Pattern pointer recipe needs offsets or relative addressing".into());
    }
    let pattern = s(recipe, "pattern");
    if pattern.len() > 16384 {
        return Err("Pattern is too long".into());
    }
    if ["Pattern", "PatternPointerChain"].contains(&kind) {
        let parts = pattern.split_whitespace().collect::<Vec<_>>();
        if parts.is_empty()
            || parts.len() > 4096
            || parts.iter().all(|p| ["?", "??"].contains(p))
            || parts.iter().any(|p| {
                !["?", "??"].contains(p)
                    && (p.len() != 2 || !p.chars().all(|c| c.is_ascii_hexdigit()))
            })
        {
            return Err("Use a valid byte pattern with a concrete byte".into());
        }
    }
    Ok(())
}
fn numeric(kind: &str, value: &str) -> Result<f64> {
    if value.len() > 100 {
        return Err("Numeric bound is too long".into());
    }
    macro_rules! parse {
        ($t:ty) => {
            value
                .parse::<$t>()
                .map(|n| n as f64)
                .map_err(|_| format!("Invalid {kind} value {value}"))
        };
    }
    let result = match kind {
        "Int8" => parse!(i8),
        "UInt8" => parse!(u8),
        "Int16" => parse!(i16),
        "UInt16" => parse!(u16),
        "Int32" => parse!(i32),
        "UInt32" => parse!(u32),
        "Int64" => parse!(i64),
        "UInt64" => parse!(u64),
        "Float32" => parse!(f32),
        "Float64" => parse!(f64),
        _ => Err("Unsupported numeric type".into()),
    }?;
    if !result.is_finite() {
        return Err("Use a finite numeric value".into());
    }
    Ok(result)
}
fn compare(kind: &str, left: &str, right: &str) -> Result<std::cmp::Ordering> {
    numeric(kind, left)?;
    numeric(kind, right)?;
    if kind.starts_with("Float") {
        Ok(numeric(kind, left)?
            .partial_cmp(&numeric(kind, right)?)
            .unwrap())
    } else {
        Ok(left
            .parse::<i128>()
            .map_err(|_| "Invalid integral value")?
            .cmp(
                &right
                    .parse::<i128>()
                    .map_err(|_| "Invalid integral value")?,
            ))
    }
}
fn boolean(value: &str) -> Result<bool> {
    match value.trim().to_ascii_lowercase().as_str() {
        "1" | "true" => Ok(true),
        "0" | "false" => Ok(false),
        _ => Err("Use true or false for a Boolean field".into()),
    }
}
pub fn validate_managed(recipe: &Value, allow_unbound: bool) -> Result<()> {
    fn name(v: &str) -> bool {
        !v.trim().is_empty() && v.encode_utf16().count() <= 1024 && !v.chars().any(char::is_control)
    }
    fn module(v: &str) -> bool {
        name(v) && v != "." && v != ".." && !v.contains(['/', '\\', ':'])
    }
    fn field(step: &Value) -> bool {
        module(s(step, "declaringModule"))
            && ["declaringType", "name", "fieldType"]
                .iter()
                .all(|k| name(s(step, k)))
            && step["elementType"].is_null()
            && step["elementModule"].is_null()
            && step["selector"].is_null()
    }
    if !module(s(recipe, "module"))
        || !["typeName", "staticField", "staticFieldType"]
            .iter()
            .all(|k| name(s(recipe, k)))
        || recipe.get("fieldPath").is_none_or(|v| !v.is_array())
        || a(recipe, "fieldPath").len() > 12
        || s(recipe, "enumTypeName").len() > 1024
        || s(recipe, "enumTypeName").chars().any(char::is_control)
        || b(recipe, "isBoolean")
            && (s(recipe, "valueKind") != "UInt8" || !s(recipe, "enumTypeName").is_empty())
    {
        return Err("Managed field recipe requires exact module, named fields/types and numeric or Boolean type".into());
    }
    value_type(s(recipe, "valueKind"), false)?;
    if b(recipe, "inspectObjectsOnly")
        && (!allow_unbound
            || !b(recipe, "isReadOnly")
            || a(recipe, "fieldPath").last().is_none_or(|s| {
                s["selector"].is_object()
                    || !matches!(crate::util::s(s, "kind"), "ArrayElement" | "ListElement")
            }))
    {
        return Err(
            "This collection path is for read-only object inspection. Choose a scalar field."
                .into(),
        );
    }
    let mut collections = 0;
    for step in a(recipe, "fieldPath") {
        if matches!(s(step, "kind"), "" | "Field") {
            if !field(step) {
                return Err(
                    "Managed field path has invalid declaring module, type, field or field type"
                        .into(),
                );
            }
            continue;
        }
        if !matches!(s(step, "kind"), "ArrayElement" | "ListElement") {
            return Err("Unknown managed field step".into());
        }
        collections += 1;
        if collections > 1
            || !name(s(step, "elementType"))
            || !step["elementModule"].is_null() && !module(s(step, "elementModule"))
            || ["name", "declaringModule", "declaringType", "fieldType"]
                .iter()
                .any(|k| !s(step, k).is_empty())
        {
            return Err("Use one collection selector with an exact element type".into());
        }
        let selector = &step["selector"];
        if selector.is_null() && allow_unbound {
            continue;
        }
        match s(selector, "kind") {
            "Index" => {
                if n(selector, "index") < 0
                    || !selector["key"].is_null()
                    || !selector["staticIndex"].is_null()
                {
                    return Err("Use a nonnegative collection index".into());
                }
            }
            "StaticFieldIndex" => {
                let si = &selector["staticIndex"];
                if n(selector, "index") != 0
                    || !selector["key"].is_null()
                    || !module(s(si, "module"))
                    || !name(s(si, "typeName"))
                    || !name(s(si, "field"))
                {
                    return Err(
                        "Current index selector requires one exact static Int32 field".into(),
                    );
                }
            }
            "Key" => {
                let k = &selector["key"];
                if n(selector, "index") != 0
                    || !selector["staticIndex"].is_null()
                    || !field(&k["field"])
                    || s(k, "value").len() > 256
                    || s(k, "enumTypeName").len() > 1024
                    || s(k, "enumTypeName").chars().any(char::is_control)
                    || s(&k["field"], "fieldType") == "System.Boolean"
                {
                    return Err("Invalid managed collection key".into());
                }
                if b(k, "isString") {
                    if s(&k["field"], "fieldType") != "System.String"
                        || !s(k, "enumTypeName").is_empty()
                    {
                        return Err("String keys require a string field".into());
                    }
                } else {
                    if s(k, "valueKind").starts_with("Float") {
                        return Err(
                            "Collection keys require integral, enum or string fields".into()
                        );
                    }
                    numeric(s(k, "valueKind"), s(k, "value"))?;
                }
            }
            _ => return Err("Choose a collection item before saving this recipe".into()),
        }
    }
    Ok(())
}
pub fn assembly(name: &str, definitions: &[Value], include_generic: bool) -> Result<Value> {
    let mut build = Builder::new(name);
    for def in definitions {
        validate(def)?;
        let parent = build.external("RustRecipeHelperRuntime", false);
        let class = build.class(s(def, "className"), parent.clone(), true);
        let api = build.external("ITrainerScriptApi", false);
        let ctor = build.method_ref(
            parent.clone(),
            ".ctor",
            json!("void"),
            vec![api.clone(), json!("string")],
            true,
            0,
        );
        build.method(
            class,
            ".ctor",
            json!("void"),
            vec![param("api", api.clone())],
            vec![
                arg(0),
                arg(1),
                text(&dotnet_json(def)),
                call(&ctor, vec![]),
                op("ret"),
            ],
            None,
        );
        if include_generic {
            let recipe = build.external("AddressRecipe", false);
            for action in ["Read", "Set"] {
                let mut parameters = vec![param("recipe", recipe.clone())];
                let mut args = vec![recipe.clone()];
                let mut body = vec![arg(0), arg(1)];
                if action == "Set" {
                    parameters.push(param("value", json!("!!0")));
                    args.push(json!("!!0"));
                    body.push(arg(2));
                }
                let method = build.method_ref(
                    parent.clone(),
                    &format!("{action}Recipe"),
                    json!("!!0"),
                    args,
                    true,
                    1,
                );
                body.extend([call(&method, vec![json!("!!0")]), op("ret")]);
                build.method(class, action, json!("!!0"), parameters, body, None);
                let gp = struct_parameter(&mut build);
                build.last_method(class)["genericParameters"] = json!([gp]);
            }
        }
        for (index, field) in a(def, "fields").iter().enumerate() {
            let managed = field.get("managed").is_some_and(|v| !v.is_null());
            let readonly = managed && b(&field["managed"], "isReadOnly");
            let boolean = managed && b(&field["managed"], "isBoolean");
            let value = sig(value_type(s(field, "valueKind"), boolean)?);
            for action in ["Read", "Set", "Add", "Toggle", "Freeze"] {
                if (readonly && action != "Read")
                    || (managed && action == "Freeze")
                    || (boolean && action == "Add")
                {
                    continue;
                }
                let mut parameters = Vec::new();
                if ["Set", "Add", "Freeze"].contains(&action) {
                    parameters.push(param(
                        if action == "Add" { "amount" } else { "value" },
                        value.clone(),
                    ));
                }
                if action == "Toggle" {
                    parameters.extend([
                        param("offValue", value.clone()),
                        param("onValue", value.clone()),
                    ]);
                }
                if action == "Freeze" {
                    let mut p = param("intervalMs", json!("i4"));
                    p["default"] = json!(100);
                    parameters.push(p);
                }
                let result = if action == "Freeze" {
                    build.external("System.Threading.Tasks.Task", false)
                } else {
                    value.clone()
                };
                let runtime_result = if action == "Freeze" {
                    result.clone()
                } else {
                    json!("!!0")
                };
                let mut runtime_params = vec![json!("i4")];
                for p in &parameters {
                    runtime_params.push(
                        if p["type"] == json!("i4") && s(p, "name") == "intervalMs" {
                            json!("i4")
                        } else {
                            json!("!!0")
                        },
                    );
                }
                let target = build.method_ref(
                    parent.clone(),
                    &format!("{action}Field"),
                    runtime_result,
                    runtime_params,
                    true,
                    1,
                );
                let mut body = vec![arg(0), int(index as i64)];
                body.extend((1..=parameters.len()).map(arg));
                body.extend([call(&target, vec![value.clone()]), op("ret")]);
                build.method(
                    class,
                    &format!("{action}{}", s(field, "name")),
                    result,
                    parameters,
                    body,
                    None,
                );
            }
        }
    }
    Ok(build.root)
}
pub fn managed_definitions(catalog: &Value) -> Result<Vec<Value>> {
    if a(catalog, "candidates").is_empty() {
        return Err("No reachable numeric or Boolean fields were found".into());
    }
    let mut groups: Vec<(String, Vec<Value>)> = Vec::new();
    for c in a(catalog, "candidates") {
        let key = format!(
            "{}|{}",
            s(&c["recipe"], "module"),
            s(&c["recipe"], "typeName")
        );
        if let Some((_, values)) = groups.iter_mut().find(|(name, _)| name == &key) {
            values.push(c.clone());
        } else {
            groups.push((key, vec![c.clone()]));
        }
    }
    let mut result = Vec::new();
    let mut names = HashSet::new();
    for (identity, values) in groups {
        for (index, chunk) in values.chunks(32).enumerate() {
            let stem = identifier_recipe(
                &format!(
                    "{}Helper",
                    s(&chunk[0]["recipe"], "typeName")
                        .rsplit('.')
                        .next()
                        .unwrap_or("")
                ),
                "GameHelper",
            );
            let stem = &stem[..stem.len().min(48)];
            let stem = format!("{stem}_{}", index + 1);
            let mut name = stem.clone();
            let mut suffix = 2;
            while !names.insert(name.clone()) {
                name = format!("{stem}_{suffix}");
                suffix += 1;
            }
            let hash = Sha256::digest(
                format!("{identity}|{name}|{}", dotnet_json(&json!(chunk))).as_bytes(),
            );
            let hex = format!("{:x}", hash);
            let id = format!(
                "{}-{}-{}-{}-{}",
                &hex[..8],
                &hex[8..12],
                &hex[12..16],
                &hex[16..20],
                &hex[20..32]
            );
            let mut def = json!({"id":id,"className":name,"fields":[]});
            for candidate in chunk {
                let stem = identifier_recipe(s(candidate, "name"), "Value");
                let mut field = json!({"id":candidate["id"],"name":stem,"valueKind":candidate["valueKind"],"managed":candidate["recipe"],"recipe":{"kind":"Absolute","pointerOffsets":[]},"minimum":"","maximum":""});
                for suffix in 1..=1000 {
                    field["name"] = json!(if suffix == 1 {
                        stem.clone()
                    } else {
                        format!("{}{}", &stem[..stem.len().min(56)], suffix)
                    });
                    let mut test = def.clone();
                    test["fields"].as_array_mut().unwrap().push(field.clone());
                    if validate(&test).is_ok() {
                        def = test;
                        break;
                    }
                    if suffix == 1000 {
                        return Err("Cannot disambiguate managed helper field".into());
                    }
                }
            }
            result.push(def);
        }
    }
    Ok(result)
}
pub fn managed_definition(candidates: &[Value], class_name: &str) -> Result<Value> {
    let name = identifier_recipe(class_name, "ManagedGameHelper");
    let hash = Sha256::digest(format!("{name}|{}", dotnet_json(&json!(candidates))).as_bytes());
    let hex = format!("{:x}", hash);
    let id = format!(
        "{}-{}-{}-{}-{}",
        &hex[..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..32]
    );
    let mut def = json!({"id":id,"className":name,"fields":[]});
    validate(&def)?;
    if candidates.len() > 32 {
        return Err("Choose up to 32 values for one script helper. The full game DLL may contain multiple groups.".into());
    }
    for candidate in candidates {
        validate_managed(&candidate["recipe"], false)?;
        let stem = identifier_recipe(s(candidate, "name"), "Value");
        let mut field = json!({"id":candidate["id"],"name":stem,"valueKind":candidate["valueKind"],"managed":candidate["recipe"],"recipe":{"kind":"Absolute","pointerOffsets":[]},"minimum":"","maximum":""});
        for suffix in 1..=1000 {
            field["name"] = json!(if suffix == 1 {
                stem.clone()
            } else {
                format!("{}{}", &stem[..stem.len().min(56)], suffix)
            });
            let mut test = def.clone();
            test["fields"].as_array_mut().unwrap().push(field.clone());
            if validate(&test).is_ok() {
                def = test;
                break;
            }
            if suffix == 1000 {
                return Err("Cannot disambiguate managed helper field".into());
            }
        }
    }
    Ok(def)
}
pub fn invocation(request: &Value) -> Result<String> {
    let definition = &request["definition"];
    validate(definition)?;
    let action = s(request, "action");
    let prefix = format!(
        "Cancellation.ThrowIfCancellationRequested();\nvar trainer = new {}(Api);\n",
        s(definition, "className")
    );
    if action == "InspectAll" {
        return Ok(prefix + "trainer.InspectAll();\n");
    }
    if !["Read", "Set", "Add", "Toggle", "Freeze"].contains(&action) {
        return Err("Unknown helper action".into());
    }
    let field = a(definition, "fields")
        .iter()
        .find(|f| f["id"] == request["fieldId"])
        .ok_or("Choose a helper value for this action")?;
    let managed = !field["managed"].is_null();
    let is_bool = managed && b(&field["managed"], "isBoolean");
    if managed && action != "Read" && b(&field["managed"], "isReadOnly") {
        return Err("[InvalidOperation] This managed value is read-only".into());
    }
    if managed && (action == "Freeze" || is_bool && action == "Add") {
        return Err("This action is unavailable for the selected managed field".into());
    }
    let kind = s(field, "valueKind");
    let value = s(request, "value");
    let alternate = s(request, "alternateValue");
    let literal = |value: &str| -> Result<String> {
        if is_bool {
            return Ok(boolean(value)?.to_string());
        }
        numeric(kind, value)?;
        let ty = value_type(kind, false)?;
        Ok(match kind {
            "Int8" | "UInt8" | "Int16" | "UInt16" => format!("({ty})({})", value.trim()),
            "UInt32" => format!("{}U", value.trim()),
            "Int64" => format!("{}L", value.trim()),
            "UInt64" => format!("{}UL", value.trim()),
            "Float32" => format!("{}F", value.trim()),
            "Float64" => format!("{}D", value.trim()),
            _ => value.trim().into(),
        })
    };
    if managed && ["Set", "Toggle"].contains(&action) {
        for v in if action == "Toggle" {
            vec![value, alternate]
        } else {
            vec![value]
        } {
            if !s(field, "minimum").is_empty()
                && (if is_bool {
                    !boolean(v)? & boolean(s(field, "minimum"))?
                } else {
                    compare(kind, v, s(field, "minimum"))?.is_lt()
                })
                || !s(field, "maximum").is_empty()
                    && (if is_bool {
                        boolean(v)? & !boolean(s(field, "maximum"))?
                    } else {
                        compare(kind, v, s(field, "maximum"))?.is_gt()
                    })
            {
                return Err(
                    "[ArgumentOutOfRange] Managed value is outside its configured bounds".into(),
                );
            }
        }
    }
    let name = s(field, "name");
    let call = match action {
        "Read" => format!("trainer.Read{name}();"),
        "Set" | "Add" => format!("trainer.{action}{name}({});", literal(value)?),
        "Toggle" => {
            if if is_bool {
                boolean(value)? == boolean(alternate)?
            } else {
                compare(kind, value, alternate)?.is_eq()
            } {
                return Err("Choose two different toggle values".into());
            }
            format!(
                "trainer.Toggle{name}({}, {});",
                literal(value)?,
                literal(alternate)?
            )
        }
        _ => {
            let interval = n(request, "intervalMs");
            if !(30..=60000).contains(&interval) {
                return Err(
                    "[ArgumentOutOfRange] Use an interval between 30 and 60000 milliseconds".into(),
                );
            }
            format!(
                "// Runs until Stop or the script deadline (30 seconds by default).\nawait trainer.Freeze{name}({}, {interval});",
                literal(value)?
            )
        }
    };
    Ok(format!("{prefix}{call}\n"))
}
