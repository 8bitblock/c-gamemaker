//! Resolve eligible generated runtime fields through the external, stopped CLR
//! reader. This never loads game assemblies into the trainer process.
use crate::{Result, RuntimeError, asset_io as io};
use serde_json::{Value, json};
struct Fields<'a> {
    members: &'a [Value],
}
impl<'a> Fields<'a> {
    fn require(&self, id: &str) -> Result<&'a Value> {
        let matches = self
            .members
            .iter()
            .filter(|member| member["kind"] == "Field" && io::text(member, "id") == id)
            .collect::<Vec<_>>();
        if matches.len() != 1 {
            return Err(RuntimeError::argument(
                "The generated helper field is not declared by its verified binding catalog.",
            ));
        }
        Ok(matches[0])
    }
    fn scalar(&self, field: &Value) -> Option<(&'static str, bool, String)> {
        let kind = io::text(field, "valueType");
        if let Some(primitive) = primitive(kind) {
            return Some((primitive, kind == "System.Boolean", String::new()));
        }
        let storage = self
            .members
            .iter()
            .filter(|candidate| {
                candidate["kind"] == "Field"
                    && candidate["isStatic"] == false
                    && candidate["name"] == "value__"
                    && candidate["module"] == field["module"]
                    && candidate["declaringType"] == kind
            })
            .collect::<Vec<_>>();
        if storage.len() == 1 {
            let value = io::text(storage[0], "valueType");
            if !matches!(value, "System.Boolean" | "System.Single" | "System.Double") {
                return primitive(value).map(|primitive| (primitive, false, kind.into()));
            }
        }
        None
    }
}
fn primitive(kind: &str) -> Option<&'static str> {
    Some(match kind {
        "System.Boolean" | "System.Byte" => "UInt8",
        "System.SByte" => "Int8",
        "System.Int16" => "Int16",
        "System.UInt16" => "UInt16",
        "System.Int32" => "Int32",
        "System.UInt32" => "UInt32",
        "System.Int64" => "Int64",
        "System.UInt64" => "UInt64",
        "System.Single" => "Float32",
        "System.Double" => "Float64",
        _ => return None,
    })
}
fn root(field: &Value) -> Value {
    json!({"module":field["module"],"typeName":field["declaringType"],"staticField":field["name"],"staticFieldType":field["valueType"],"fieldPath":[]})
}
fn step(field: &Value) -> Value {
    json!({"kind":"Field","declaringModule":field["module"],"declaringType":field["declaringType"],"name":field["name"],"fieldType":field["valueType"]})
}
fn scalar_value(value: &Value, kind: &str) -> Result<String> {
    if value["isNull"] == true
        || !io::text(value, "handle").is_empty()
        || value["components"]
            .as_object()
            .is_some_and(|items| !items.is_empty())
        || !io::text(value, "typeName").is_empty() && io::text(value, "typeName") != kind
    {
        return Err(RuntimeError::argument(
            "The generated helper value does not match the field's exact scalar type.",
        ));
    }
    Ok(io::text(value, "text").into())
}
fn collection(kind: &str) -> Result<(&'static str, String)> {
    if let Some(element) = kind.strip_suffix("[]") {
        return Ok(("ArrayElement", element.into()));
    }
    for prefix in [
        "System.Collections.Generic.List`1<",
        "System.Collections.Generic.List<",
    ] {
        if let Some(element) = kind
            .strip_prefix(prefix)
            .and_then(|text| text.strip_suffix('>'))
        {
            return Ok(("ListElement", element.into()));
        }
    }
    Err(RuntimeError::new(
        "unsupported",
        "This collection path is not a one-dimensional array or a BCL List<T>. No game DLL was loaded and no value was written.",
    ))
}
pub fn translate(catalog: &Value, request: &Value) -> Result<Option<(Value, String)>> {
    if !matches!(
        catalog["runtime"].as_str(),
        Some("ClrFramework" | "Barotrauma")
    ) || !matches!(
        request["operation"].as_str(),
        Some("ReadField" | "WriteField")
    ) {
        return Ok(None);
    }
    crate::runtime::validate_request(request)?;
    let fields = Fields {
        members: catalog["members"]
            .as_array()
            .ok_or_else(|| RuntimeError::argument("A runtime member catalog is required."))?,
    };
    let field = fields.require(io::text(request, "memberId"))?;
    let write = request["operation"] == "WriteField";
    let args = request["arguments"]
        .as_array()
        .map(Vec::as_slice)
        .unwrap_or(&[]);
    if args.len() != usize::from(write) {
        return Err(RuntimeError::argument(
            "Reading a field takes no arguments; writing a field needs exactly one value.",
        ));
    }
    if write && field["isReadOnly"] == true {
        return Err(RuntimeError::invalid("The generated field is read-only."));
    }
    let target = &request["target"];
    let path = target["path"].as_array().map(Vec::as_slice).unwrap_or(&[]);
    let handle = !io::text(target, "handle").is_empty();
    let targeted = handle || !path.is_empty();
    if field["isStatic"] == true && targeted {
        return Err(RuntimeError::argument(
            "A static field does not accept an object target.",
        ));
    }
    if field["isStatic"] != true && !targeted {
        return Err(RuntimeError::argument(
            "An instance field requires a game object target.",
        ));
    }
    let Some((kind, boolean, enumeration)) = fields.scalar(field) else {
        return Ok(None);
    };
    if handle {
        return Ok(None);
    }
    let mut recipe = if field["isStatic"] == true {
        root(field)
    } else {
        let first = fields.require(io::text(&path[0], "memberId"))?;
        if first["isStatic"] != true {
            return Err(RuntimeError::new(
                "unsupported",
                "A generated field path must start with a named static field.",
            ));
        }
        let mut recipe = root(first);
        let mut current = io::text(first, "valueType").to_owned();
        let mut steps = Vec::new();
        for part in &path[1..] {
            if !io::text(part, "memberId").is_empty() {
                let field = fields.require(io::text(part, "memberId"))?;
                if field["isStatic"] == true {
                    return Err(RuntimeError::argument(
                        "Only the first target path field may be static.",
                    ));
                }
                steps.push(step(field));
                current = io::text(field, "valueType").into();
                continue;
            }
            let (kind, element) = collection(&current)?;
            let selector = if !part["index"].is_null() {
                json!({"kind":"Index","index":part["index"]})
            } else if !io::text(part, "indexMemberId").is_empty() {
                let index = fields.require(io::text(part, "indexMemberId"))?;
                if index["isStatic"] != true || index["valueType"] != "System.Int32" {
                    return Err(RuntimeError::argument(
                        "The current collection index must be an exact static Int32 field.",
                    ));
                }
                json!({"kind":"StaticFieldIndex","staticIndex":{"module":index["module"],"typeName":index["declaringType"],"field":index["name"]}})
            } else {
                let key = fields.require(io::text(part, "keyMemberId"))?;
                if key["isStatic"] == true {
                    return Err(RuntimeError::argument(
                        "A collection key must be an instance field.",
                    ));
                }
                let string = key["valueType"] == "System.String";
                let Some((keykind, _, keyenum)) = (if string {
                    Some(("Int32", false, String::new()))
                } else {
                    fields.scalar(key)
                }) else {
                    return Ok(None);
                };
                let key = json!({"field":step(key),"isString":string,"valueKind":keykind,"enumTypeName":keyenum,"value":scalar_value(&part["keyValue"],io::text(key,"valueType"))?});
                crate::recipes::validate_key(&key)?;
                json!({"kind":"Key","key":key})
            };
            steps.push(json!({"kind":kind,"elementType":element,"selector":selector}));
            current = element;
        }
        steps.push(step(field));
        recipe["fieldPath"] = json!(steps);
        recipe
    };
    recipe["valueKind"] = json!(kind);
    recipe["isBoolean"] = json!(boolean);
    recipe["enumTypeName"] = json!(enumeration);
    recipe["isReadOnly"] = json!(field["isReadOnly"] == true);
    crate::recipes::validate_managed(&recipe, false)?;
    let result = json!({"recipe":recipe,"operation":if write{"Set"}else{"Read"},"value":if write{scalar_value(&args[0],io::text(field,"valueType"))?}else{String::new()}});
    Ok(Some((result, io::text(field, "valueType").into())))
}
pub fn preconditions(
    catalog: &Value,
    request: &Value,
    executable: &std::path::Path,
) -> Result<Vec<Value>> {
    if catalog["runtime"] != "ClrFramework"
        || request["operation"] != "WriteField"
        || !executable
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case("Terraria.exe"))
    {
        return Ok(Vec::new());
    }
    let fields = catalog["members"].as_array().unwrap();
    let find = |owner: &str, name: &str, kind: &str, static_field: bool| -> Result<&Value> {
        let matches = fields
            .iter()
            .filter(|field| {
                io::text(field, "module").eq_ignore_ascii_case("Terraria.exe")
                    && field["kind"] == "Field"
                    && field["declaringType"] == owner
                    && field["name"] == name
                    && field["valueType"] == kind
                    && field["isStatic"] == static_field
            })
            .collect::<Vec<_>>();
        if matches.len() != 1 {
            return Err(RuntimeError::invalid(
                "The generated helper is missing Terraria's exact world/player context fields. Regenerate the helper.",
            ));
        }
        Ok(matches[0])
    };
    let menu = find("Terraria.Main", "gameMenu", "System.Boolean", true)?;
    let network = find("Terraria.Main", "netMode", "System.Int32", true)?;
    let players = find("Terraria.Main", "player", "Terraria.Player[]", true)?;
    let index = find("Terraria.Main", "myPlayer", "System.Int32", true)?;
    let active = find("Terraria.Player", "active", "System.Boolean", false)?;
    let mut result = Vec::new();
    for (field, target, expected, message) in [
        (
            menu,
            Value::Null,
            "false",
            "Terraria writes require a loaded single-player world.",
        ),
        (
            network,
            Value::Null,
            "0",
            "Terraria writes require a loaded single-player world.",
        ),
        (
            active,
            json!({"handle":"","path":[{"memberId":players["id"]},{"indexMemberId":index["id"]}]}),
            "true",
            "Terraria's local player is not active.",
        ),
    ] {
        let request = json!({"bindingId":catalog["bindingId"],"operation":"ReadField","memberId":field["id"],"target":target,"arguments":[],"offset":0,"count":64});
        let recipe = translate(catalog, &request)?
            .ok_or_else(|| {
                RuntimeError::invalid(
                    "The protected world condition cannot be resolved externally.",
                )
            })?
            .0["recipe"]
            .clone();
        result.push(json!({"recipe":recipe,"expected":expected,"message":message}));
    }
    Ok(result)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn stable_collections_translate_but_handles_remain_on_game_thread() {
        let members = vec![
            json!({"id":"A".repeat(64),"module":"Game.dll","kind":"Field","declaringType":"Game","name":"Players","valueType":"Player[]","isStatic":true}),
            json!({"id":"B".repeat(64),"module":"Game.dll","kind":"Field","declaringType":"Player","name":"Money","valueType":"System.Int32","isStatic":false}),
        ];
        let catalog = json!({"runtime":"Barotrauma","members":members});
        let mut request = json!({"bindingId":"C".repeat(64),"operation":"ReadField","memberId":"B".repeat(64),"arguments":[],"target":{"handle":"","path":[{"memberId":"A".repeat(64)},{"index":2}]},"offset":0,"count":64});
        let (recipe, kind) = translate(&catalog, &request).unwrap().unwrap();
        assert_eq!(kind, "System.Int32");
        assert_eq!(recipe["recipe"]["fieldPath"][0]["selector"]["index"], 2);
        assert_eq!(recipe["recipe"]["fieldPath"][1]["name"], "Money");
        request["target"] = json!({"handle":"temporary","path":[]});
        assert!(translate(&catalog, &request).unwrap().is_none());
    }
}
