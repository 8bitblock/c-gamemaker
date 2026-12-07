use crate::{Broker, Engine, Number, Result, RuntimeError, cancel, context_id, text};
use serde_json::{Map, Value, json};

pub fn execute(engine: &Engine, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let op = text(request, "op")?;
    match op {
        "runtime.check" => {
            check(&request["result"])?;
            return Ok(Value::Null);
        }
        "runtime.parse_target" => {
            return if request["json"] == "" {
                Ok(Value::Null)
            } else {
                serde_json::from_str(text(request, "json")?)
                    .map_err(|error| RuntimeError::argument(error.to_string()))
            };
        }
        "runtime.require_hook" => {
            require_hook(&request["target"])?;
            return Ok(request["target"].clone());
        }
        "value.equal" => return Ok(json!(equal_parts(&request["left"], &request["right"]))),
        "value.hash" => return Ok(json!(hash_parts(&request["value"])?)),
        "value.display" => {
            let parts = request["value"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("Value components are required."))?;
            let display = parts
                .iter()
                .map(|part| {
                    format!(
                        "{} = {}",
                        part["name"].as_str().unwrap_or(""),
                        part["display"]
                            .as_str()
                            .or_else(|| part["text"].as_str())
                            .unwrap_or("")
                    )
                })
                .collect::<Vec<_>>()
                .join(", ");
            return Ok(json!(format!(
                "{} {{ {display} }}",
                text(request, "typeName")?
            )));
        }
        "value.serialize" => {
            return serialize_parts(&request["value"], &request["shape"], text(request, "type")?);
        }
        _ => {}
    }
    let id = context_id(request)?;
    let config = engine.config(id)?;
    match op {
        "runtime.key" => key(&config, text(request, "identity")?, text(request, "field")?),
        "runtime.hook_member" => Ok(json!(hook(
            &config,
            text(request, "identity")?,
            text(request, "name")?,
            request["method"].as_bool().unwrap_or(false)
        )?)),
        "runtime.value" => value(
            engine,
            id,
            &request["value"],
            text(request, "type")?,
            broker,
        ),
        "runtime.read_value" => read_value(
            &config,
            &request["typeInfo"],
            &request["value"],
            text(request, "identity")?,
        ),
        "runtime.object_value" => object_value(
            engine,
            id,
            &request["target"],
            request["parameterType"].as_str(),
            broker,
        ),
        "runtime.call" => call(
            engine,
            id,
            text(request, "operation")?,
            request["member"].as_str().unwrap_or(""),
            request["target"].clone(),
            request["arguments"].as_array().cloned().unwrap_or_default(),
            "",
            0,
            64,
            broker,
        ),
        "runtime.read" => Ok(call(
            engine,
            id,
            "ReadField",
            text(request, "member")?,
            if request["isStatic"] == true {
                Value::Null
            } else {
                request["target"].clone()
            },
            vec![],
            "",
            0,
            64,
            broker,
        )?["value"]
            .clone()),
        "runtime.write" => {
            let static_field = request["isStatic"] == true;
            let rule = request["hook"].as_str().unwrap_or("");
            let target = if static_field && rule.is_empty() {
                Value::Null
            } else {
                request["target"].clone()
            };
            let argument = value(
                engine,
                id,
                &request["value"],
                text(request, "type")?,
                broker,
            )?;
            if !rule.is_empty() {
                require_hook(&target)?;
            }
            call(
                engine,
                id,
                if rule.is_empty() {
                    "WriteField"
                } else {
                    "SetAfterMethod"
                },
                text(request, "member")?,
                target,
                vec![argument],
                rule,
                0,
                64,
                broker,
            )
        }
        "runtime.invoke" => {
            let types = request["argumentTypes"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("Runtime parameter types are required."))?;
            let arguments = request["arguments"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("Runtime arguments are required."))?;
            if types.len() != arguments.len() {
                return Err(RuntimeError::argument(
                    "Generated runtime argument count differs from its signature.",
                ));
            }
            let mut values = Vec::with_capacity(arguments.len());
            for (argument, kind) in arguments.iter().zip(types) {
                values.push(value(
                    engine,
                    id,
                    argument,
                    kind.as_str().ok_or_else(|| {
                        RuntimeError::argument("A runtime argument type is missing.")
                    })?,
                    broker,
                )?);
            }
            call(
                engine,
                id,
                "InvokeMethod",
                text(request, "member")?,
                request["target"].clone(),
                values,
                "",
                0,
                64,
                broker,
            )
        }
        "runtime.after" => {
            require_hook(&request["target"])?;
            Ok(
                json!({"target":request["target"],"hook":hook(&config,text(request,"identity")?,text(request,"method")?,true)?}),
            )
        }
        "runtime.clear_after" => {
            require_hook(&request["target"])?;
            let member = hook(
                &config,
                text(request, "identity")?,
                text(request, "field")?,
                false,
            )?;
            let method = hook(
                &config,
                text(request, "identity")?,
                text(request, "method")?,
                true,
            )?;
            call(
                engine,
                id,
                "ClearAfterMethod",
                &member,
                request["target"].clone(),
                vec![],
                &method,
                0,
                64,
                broker,
            )
        }
        "runtime.page" | "runtime.at" => {
            let offset = request["offset"].as_i64().unwrap_or(0);
            let count = if op == "runtime.at" {
                1
            } else {
                request["count"].as_i64().unwrap_or(64)
            };
            let result = call(
                engine,
                id,
                "BrowseCollection",
                "",
                request["target"].clone(),
                vec![],
                "",
                offset,
                count,
                broker,
            )?;
            if op == "runtime.at" {
                let items = result["items"]
                    .as_array()
                    .ok_or_else(|| RuntimeError::invalid("Collection response has no items."))?;
                if items.len() != 1 {
                    return Err(RuntimeError::invalid(
                        "The collection index is outside its current count.",
                    ));
                }
                Ok(items[0].clone())
            } else {
                Ok(result["items"].clone())
            }
        }
        "runtime.set_at" => {
            let element = text(request, "element")?;
            let kind = element
                .split_once('|')
                .map(|(_, kind)| kind)
                .unwrap_or(element);
            let argument = value(engine, id, &request["value"], kind, broker)?;
            call(
                engine,
                id,
                "WriteCollectionItem",
                "",
                request["target"].clone(),
                vec![argument],
                "",
                request["index"].as_i64().unwrap_or(-1),
                64,
                broker,
            )
        }
        "runtime.by_key" => {
            let member = key(&config, text(request, "element")?, text(request, "field")?)?;
            let mut target = if request["target"].is_null() {
                json!({"handle":"","path":[]})
            } else {
                request["target"].clone()
            };
            let selector = json!({"memberId":"","index":null,"indexMemberId":"","keyMemberId":member["id"],"keyValue":value(engine,id,&request["value"],member["type"].as_str().unwrap_or(""),broker)?});
            target["path"]
                .as_array_mut()
                .ok_or_else(|| RuntimeError::argument("Runtime target path is missing."))?
                .push(selector);
            Ok(call(
                engine,
                id,
                "ResolveObject",
                "",
                target,
                vec![],
                "",
                0,
                64,
                broker,
            )?["value"]
                .clone())
        }
        _ => Err(RuntimeError::argument(format!(
            "Unknown runtime operation: {op}"
        ))),
    }
}
fn check(result: &Value) -> Result<()> {
    if result["success"] == true {
        Ok(())
    } else {
        Err(RuntimeError::invalid(
            result["message"]
                .as_str()
                .unwrap_or("The runtime operation failed."),
        ))
    }
}
fn require_hook(target: &Value) -> Result<()> {
    if target.is_null()
        || !target["handle"].as_str().unwrap_or("").is_empty()
        || target["path"].as_array().is_none_or(Vec::is_empty)
    {
        Err(RuntimeError::invalid(
            "Persistent overrides need a stable game path, not a temporary object handle.",
        ))
    } else {
        Ok(())
    }
}
fn key<'a>(config: &'a Value, mut identity: &'a str, field: &str) -> Result<Value> {
    for _ in 0..64 {
        if let Some(entry) = config["keys"][format!("{identity}|{field}")].as_array()
            && entry.len() == 2
        {
            return Ok(json!({"id":entry[0],"type":entry[1]}));
        }
        if let Some(parent) = config["parents"][identity].as_str() {
            identity = parent;
        } else {
            break;
        }
    }
    Err(RuntimeError::argument(
        "Choose an integral, enum, or string field from this element type.",
    ))
}
fn hook<'a>(config: &'a Value, mut identity: &'a str, name: &str, method: bool) -> Result<String> {
    let entries = &config[if method {
        "afterMethods"
    } else {
        "afterFields"
    }];
    for _ in 0..64 {
        if let Some(matches) = entries[format!("{identity}|{name}")].as_array() {
            return if matches.len() == 1 {
                matches[0].as_str().map(str::to_owned).ok_or_else(|| {
                    RuntimeError::argument("The runtime member identity is invalid.")
                })
            } else {
                Err(RuntimeError::argument(
                    "The selected member is ambiguous on this exact game type.",
                ))
            };
        }
        if let Some(parent) = config["parents"][identity].as_str() {
            identity = parent;
        } else {
            break;
        }
    }
    Err(RuntimeError::argument(if method {
        "Choose a parameterless instance method returning void on this game type."
    } else {
        "Choose a writable numeric, Boolean, or enum field on this game type."
    }))
}
#[allow(clippy::too_many_arguments)]
fn call(
    engine: &Engine,
    id: u64,
    operation: &str,
    member: &str,
    target: Value,
    arguments: Vec<Value>,
    hook: &str,
    offset: i64,
    count: i64,
    broker: &mut dyn Broker,
) -> Result<Value> {
    let config = engine.config(id)?;
    let request = json!({"bindingId":config["binding"],"operation":operation,"memberId":member,"hookMemberId":hook,"target":target,"arguments":arguments,"offset":offset,"count":count});
    validate_request(&request)?;
    cancel(broker)?;
    let result = broker.call(json!({"op":"runtime.member","apiContext":id,"request":request}))?;
    check(&result)?;
    Ok(result)
}
fn object_value(
    engine: &Engine,
    id: u64,
    target: &Value,
    parameter: Option<&str>,
    broker: &mut dyn Broker,
) -> Result<Value> {
    let mut result = if target.is_null() {
        empty_value("", true)
    } else if parameter.is_some()
        && !target["handle"].as_str().unwrap_or("").is_empty()
        && target["path"].as_array().is_none_or(Vec::is_empty)
    {
        let mut value = empty_value("", false);
        value["handle"] = target["handle"].clone();
        value
    } else {
        call(
            engine,
            id,
            "ResolveObject",
            "",
            target.clone(),
            vec![],
            "",
            0,
            64,
            broker,
        )?["value"]
            .clone()
    };
    if let Some(kind) = parameter {
        result["typeName"] = json!(kind);
    }
    Ok(result)
}
fn empty_value(kind: &str, is_null: bool) -> Value {
    json!({"typeName":kind,"text":"","handle":"","isNull":is_null,"components":{}})
}
fn value(
    engine: &Engine,
    id: u64,
    input: &Value,
    kind: &str,
    broker: &mut dyn Broker,
) -> Result<Value> {
    match input["kind"].as_str().unwrap_or("null") {
        "null" => Ok(empty_value(kind, true)),
        "object" => object_value(
            engine,
            input["context"].as_u64().unwrap_or(id),
            &input["target"],
            Some(kind),
            broker,
        ),
        "struct" => {
            let config = engine.config(id)?;
            let name = input["typeName"].as_str().unwrap_or("");
            let shape = config["shapes"][name].clone();
            if shape.is_object() {
                serialize_parts(&input["parts"], &shape, kind)
            } else {
                let components = match name {
                    "GameVector2" | "GameXnaVector2" => 2,
                    "GameVector3" => 3,
                    "GameVector4" | "GameQuaternion" => 4,
                    _ => {
                        return Err(RuntimeError::argument(
                            "Use a matching generated struct wrapper for this runtime value.",
                        ));
                    }
                };
                let names = if kind.starts_with("Microsoft.Xna.") {
                    ["X", "Y", "Z", "W"]
                } else {
                    ["x", "y", "z", "w"]
                };
                let properties = ["X", "Y", "Z", "W"];
                let shape: Map<String, Value> = properties[..components]
                    .iter()
                    .zip(names)
                    .map(|(property, name)| ((*property).into(), json!(name)))
                    .collect();
                serialize_parts(&input["parts"], &Value::Object(shape), kind)
            }
        }
        "scalar" => {
            let mut result = empty_value(kind, false);
            result["text"] = input["text"].clone();
            validate_value(&result)?;
            Ok(result)
        }
        _ => Err(RuntimeError::argument(
            "The managed argument shape is unsupported.",
        )),
    }
}
fn read_value(config: &Value, info: &Value, input: &Value, identity: &str) -> Result<Value> {
    if input["isNull"] == true {
        return Ok(json!({"kind":if info["isValueType"]==true{"default"}else{"null"}}));
    }
    if info["isCollection"] == true {
        let (module, item) = identity
            .split_once('|')
            .ok_or_else(|| RuntimeError::argument("A collection identity requires its module."))?;
        let element = if let Some(element) = item.strip_suffix("[]") {
            element
        } else {
            item.split_once('<')
                .and_then(|(_, inner)| inner.strip_suffix('>'))
                .ok_or_else(|| {
                    RuntimeError::argument("A collection identity has no element type.")
                })?
        };
        return Ok(
            json!({"kind":"collection","target":{"handle":input["handle"],"path":[]},"element":format!("{module}|{element}")}),
        );
    }
    if info["isGameObject"] == true {
        return Ok(json!({"kind":"proxy","target":{"handle":input["handle"],"path":[]}}));
    }
    let name = info["name"].as_str().unwrap_or("");
    let shape = &config["shapes"][name];
    if shape.is_object() {
        let parameters = info["parameters"].as_array().ok_or_else(|| {
            RuntimeError::invalid("The generated struct constructor metadata is missing.")
        })?;
        let mut values = Vec::new();
        for parameter in parameters {
            let property = parameter["name"].as_str().unwrap_or("");
            let key = shape[property].as_str().ok_or_else(|| {
                RuntimeError::invalid("Missing runtime struct component mapping.")
            })?;
            let part = input["components"][key]
                .as_str()
                .ok_or_else(|| RuntimeError::invalid("Missing runtime struct component."))?;
            values.push(json!(
                Number::parse(parameter["type"].as_str().unwrap_or(""), part)?.text()
            ));
        }
        return Ok(json!({"kind":"construct","values":values}));
    }
    if matches!(
        name,
        "GameVector2" | "GameXnaVector2" | "GameVector3" | "GameVector4" | "GameQuaternion"
    ) {
        let count = match name {
            "GameVector2" | "GameXnaVector2" => 2,
            "GameVector3" => 3,
            _ => 4,
        };
        let mut values = Vec::new();
        for key in ["x", "y", "z", "w"].iter().take(count) {
            let part = input["components"][*key]
                .as_str()
                .or_else(|| input["components"][key.to_uppercase()].as_str())
                .ok_or_else(|| RuntimeError::invalid("Missing runtime vector component."))?;
            values.push(json!(Number::parse("System.Single", part)?.text()));
        }
        return Ok(json!({"kind":"construct","values":values}));
    }
    if !input["handle"].as_str().unwrap_or("").is_empty()
        || input["components"]
            .as_object()
            .is_some_and(|parts| !parts.is_empty())
    {
        return Err(RuntimeError::invalid(
            "Use a matching generated object or struct wrapper for this runtime value.",
        ));
    }
    let kind = info["scalarType"].as_str().unwrap_or("");
    let source = input["text"].as_str().unwrap_or("");
    let result = if kind == "System.String" {
        source.to_owned()
    } else {
        Number::parse(kind, source)?.text()
    };
    Ok(json!({"kind":"scalar","text":result}))
}
fn serialize_parts(parts: &Value, shape: &Value, kind: &str) -> Result<Value> {
    let mut result = empty_value(kind, false);
    for property in parts
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Struct components are required."))?
    {
        let name = property["name"].as_str().unwrap_or("");
        let key = shape[name]
            .as_str()
            .ok_or_else(|| RuntimeError::argument("A generated struct component is not mapped."))?;
        result["components"][key] = property["text"].clone();
    }
    validate_value(&result)?;
    Ok(result)
}
fn equal_parts(left: &Value, right: &Value) -> bool {
    let (Some(left), Some(right)) = (left.as_array(), right.as_array()) else {
        return false;
    };
    left.len() == right.len()
        && left.iter().zip(right).all(|(left, right)| {
            left["name"] == right["name"] && canonical_part(left) == canonical_part(right)
        })
}
fn canonical_part(part: &Value) -> String {
    let text = part["text"].as_str().unwrap_or("");
    match part["type"].as_str().unwrap_or("") {
        "System.Single" | "System.Double" => {
            if text == "NaN" {
                "NaN".into()
            } else if let Ok(value) = text.parse::<f64>() {
                if value == 0.0 {
                    "0".into()
                } else {
                    value.to_string()
                }
            } else {
                text.into()
            }
        }
        "System.Boolean" => text.to_lowercase(),
        _ => text.into(),
    }
}
fn hash_parts(parts: &Value) -> Result<i32> {
    let mut hash = 2166136261u32;
    for part in parts
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Value components are required."))?
    {
        for byte in canonical_part(part).bytes() {
            hash = (hash ^ u32::from(byte)).wrapping_mul(16777619);
        }
        hash = (hash ^ 255).wrapping_mul(16777619);
    }
    Ok(hash as i32)
}
fn is_hash(value: &Value) -> bool {
    value
        .as_str()
        .is_some_and(|text| text.len() == 64 && text.bytes().all(|byte| byte.is_ascii_hexdigit()))
}
fn valid_text(value: &Value, maximum: usize) -> bool {
    value.as_str().is_some_and(|text| {
        !text.trim().is_empty()
            && text.encode_utf16().count() <= maximum
            && !text.chars().any(char::is_control)
    })
}
pub fn validate_value(value: &Value) -> Result<()> {
    let components = value["components"]
        .as_object()
        .ok_or_else(|| RuntimeError::argument("Invalid runtime argument or result value."))?;
    for (key, max) in [("typeName", 4096), ("text", 4096), ("handle", 96)] {
        if value[key]
            .as_str()
            .is_none_or(|text| text.encode_utf16().count() > max)
        {
            return Err(RuntimeError::argument(
                "Invalid runtime argument or result value.",
            ));
        }
    }
    if components.len() > 4
        || components.iter().any(|(key, value)| {
            !valid_text(&json!(key), 32)
                || value
                    .as_str()
                    .is_none_or(|text| text.encode_utf16().count() > 100)
        })
        || if value["isNull"] == true {
            value["text"] != "" || value["handle"] != "" || !components.is_empty()
        } else {
            value["handle"] != "" && (value["text"] != "" || !components.is_empty())
        }
    {
        return Err(RuntimeError::argument(
            "Invalid runtime argument or result value.",
        ));
    }
    Ok(())
}
pub fn validate_request(request: &Value) -> Result<()> {
    let operation = request["operation"].as_str().unwrap_or("");
    let member = request["memberId"].as_str().unwrap_or("");
    let hook = request["hookMemberId"].as_str().unwrap_or("");
    let arguments = request["arguments"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Invalid helper runtime request."))?;
    let offset = request["offset"].as_i64().unwrap_or(0);
    let count = request["count"].as_i64().unwrap_or(64);
    if !is_hash(&request["bindingId"])
        || !matches!(
            operation,
            "Describe"
                | "ReadField"
                | "WriteField"
                | "InvokeMethod"
                | "BrowseCollection"
                | "ReleaseHandles"
                | "ResolveObject"
                | "WriteCollectionItem"
                | "SetAfterMethod"
                | "ClearAfterMethod"
                | "RefreshAfterMethods"
                | "ClearAfterMethods"
        )
        || arguments.len() > 16
        || !(0..=1_000_000).contains(&offset)
        || !(1..=64).contains(&count)
    {
        return Err(RuntimeError::argument("Invalid helper runtime request."));
    }
    if matches!(
        operation,
        "ReadField" | "WriteField" | "InvokeMethod" | "SetAfterMethod" | "ClearAfterMethod"
    ) && !is_hash(&json!(member))
    {
        return Err(RuntimeError::argument("Choose an exact catalog member."));
    }
    let persistent = matches!(operation, "SetAfterMethod" | "ClearAfterMethod");
    if if persistent {
        !is_hash(&json!(hook))
    } else {
        !hook.is_empty()
    } {
        return Err(RuntimeError::argument(
            "Persistent field rules require an exact catalogued method.",
        ));
    }
    let target = &request["target"];
    if !target.is_null() {
        let path = target["path"].as_array().ok_or_else(|| {
            RuntimeError::argument("Use a runtime handle and a bounded field path.")
        })?;
        if target["handle"]
            .as_str()
            .is_none_or(|text| text.encode_utf16().count() > 96)
            || path.len() > 12
        {
            return Err(RuntimeError::argument(
                "Use a runtime handle and a bounded field path.",
            ));
        }
        for step in path {
            let fields = ["memberId", "indexMemberId", "keyMemberId"];
            let present = fields
                .iter()
                .filter(|name| !step[**name].as_str().unwrap_or("").is_empty())
                .count()
                + usize::from(!step["index"].is_null());
            if present != 1
                || step["index"].as_i64().is_some_and(|index| index < 0)
                || fields.iter().any(|name| {
                    !step[*name].as_str().unwrap_or("").is_empty() && !is_hash(&step[*name])
                })
                || (!step["keyMemberId"].as_str().unwrap_or("").is_empty())
                    == step["keyValue"].is_null()
            {
                return Err(RuntimeError::argument(
                    "Choose exactly one field, slot, dynamic index, or key selector per path step.",
                ));
            }
            if !step["keyValue"].is_null() {
                validate_value(&step["keyValue"])?;
            }
        }
    }
    for argument in arguments {
        validate_value(argument)?;
    }
    if persistent {
        require_hook(target)?;
        if arguments.len() != usize::from(operation == "SetAfterMethod")
            || target["path"].as_array().is_some_and(|path| {
                path.iter()
                    .any(|step| !step["keyValue"]["handle"].as_str().unwrap_or("").is_empty())
            })
        {
            return Err(RuntimeError::argument(
                "Persistent field rules need a stable field path and the expected value count.",
            ));
        }
    }
    if matches!(operation, "RefreshAfterMethods" | "ClearAfterMethods")
        && (!member.is_empty()
            || !hook.is_empty()
            || !target.is_null()
            || arguments.len() != usize::from(operation == "RefreshAfterMethods"))
    {
        return Err(RuntimeError::argument(
            "Persistent-rule lifetime requests only accept their expected arguments.",
        ));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn temporary_handles_cannot_install_persistent_rules() {
        assert!(require_hook(&json!({"handle":"lease","path":[]})).is_err());
        assert!(require_hook(&json!({"handle":"","path":[{"memberId":"field"}]})).is_ok());
    }
    #[test]
    fn float_zero_equality_has_matching_hash() {
        let left = json!([{"name":"X","type":"System.Single","text":"-0"}]);
        let right = json!([{"name":"X","type":"System.Single","text":"0"}]);
        assert!(equal_parts(&left, &right));
        assert_eq!(hash_parts(&left).unwrap(), hash_parts(&right).unwrap());
    }
    #[test]
    fn ambiguous_hook_is_not_selected() {
        let config = json!({"afterMethods":{"m|Player|Tick":["a","b"]},"parents":{}});
        assert!(
            hook(&config, "m|Player", "Tick", true)
                .unwrap_err()
                .message
                .contains("ambiguous")
        );
    }
    #[test]
    fn keyed_inheritance_is_bounded() {
        let config = json!({"keys":{"m|Base|Id":["hash","System.Int32"]},"parents":{"m|Player":"m|Base","m|Base":"m|Player"}});
        assert_eq!(key(&config, "m|Player", "Id").unwrap()["id"], "hash");
        assert!(key(&config, "m|Player", "Missing").is_err());
    }
}
