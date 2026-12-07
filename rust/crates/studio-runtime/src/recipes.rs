use crate::{
    Broker, Engine, Number, NumberKind, Result, RuntimeError, cancel, context_id, text, unsigned,
    validate_recipe,
};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

pub fn managed_recipe(recipe: &Value, slot: i64) -> Result<Value> {
    if !recipe.is_object() {
        return Err(RuntimeError::invalid(
            "The generated managed recipe is missing.",
        ));
    }
    let mut result = recipe.clone();
    if slot >= 0
        && let Some(path) = result["fieldPath"].as_array_mut()
    {
        for step in path {
            if step["kind"] == "ArrayElement" && step["selector"]["kind"] == "StaticFieldIndex" {
                step["selector"] =
                    json!({"kind":"Index","index":slot,"key":null,"staticIndex":null});
                break;
            }
        }
    }
    Ok(result)
}
fn valid_name(value: &Value) -> bool {
    value.as_str().is_some_and(|name| {
        !name.trim().is_empty()
            && name.encode_utf16().count() <= 1024
            && !name.chars().any(char::is_control)
    })
}
fn valid_module(value: &Value) -> bool {
    valid_name(value)
        && value
            .as_str()
            .is_some_and(|name| !matches!(name, "." | "..") && !name.contains(['/', '\\', ':']))
}
fn is_field(step: &Value) -> bool {
    step.get("kind").is_none() || step["kind"] == "Field"
}
pub fn validate_managed(recipe: &Value, allow_unbound: bool) -> Result<()> {
    let path = recipe["fieldPath"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("A managed field path is required."))?;
    let value_kind = recipe["valueKind"].as_str().unwrap_or("Int32");
    if !valid_module(&recipe["module"])
        || !valid_name(&recipe["typeName"])
        || !valid_name(&recipe["staticField"])
        || !valid_name(&recipe["staticFieldType"])
        || path.len() > 12
        || NumberKind::parse(value_kind).is_err()
        || recipe["enumTypeName"].as_str().is_none_or(|name| {
            name.encode_utf16().count() > 1024 || name.chars().any(char::is_control)
        })
        || recipe["isBoolean"] == true && (value_kind != "UInt8" || recipe["enumTypeName"] != "")
    {
        return Err(RuntimeError::argument(
            "The managed field recipe needs a module, exact named fields/types, and a supported numeric or boolean type.",
        ));
    }
    if recipe["inspectObjectsOnly"] == true
        && (!allow_unbound
            || recipe["isReadOnly"] != true
            || path
                .last()
                .is_none_or(|step| is_field(step) || !step["selector"].is_null()))
    {
        return Err(RuntimeError::argument(
            "This collection path is for read-only object inspection. Choose a scalar field to bind a value.",
        ));
    }
    let mut collections = 0;
    for step in path {
        if is_field(step) {
            if !valid_module(&step["declaringModule"])
                || !valid_name(&step["declaringType"])
                || !valid_name(&step["name"])
                || !valid_name(&step["fieldType"])
                || !step["elementType"].is_null()
                || !step["elementModule"].is_null()
                || !step["selector"].is_null()
            {
                return Err(RuntimeError::argument(
                    "A managed field path step has an invalid declaring module, type, field, or declared field type.",
                ));
            }
        } else {
            collections += 1;
            if !matches!(step["kind"].as_str(), Some("ArrayElement" | "ListElement"))
                || collections > 1
                || !valid_name(&step["elementType"])
                || !step["elementModule"].is_null() && !valid_module(&step["elementModule"])
                || ["name", "declaringModule", "declaringType", "fieldType"]
                    .iter()
                    .any(|name| !step[*name].as_str().unwrap_or("").is_empty())
            {
                return Err(RuntimeError::argument(
                    "Use one collection selector with an exact element type per managed recipe.",
                ));
            }
            if !(allow_unbound && step["selector"].is_null()) {
                validate_selector(&step["selector"])?;
            }
        }
    }
    Ok(())
}
fn validate_selector(selector: &Value) -> Result<()> {
    match selector["kind"].as_str().unwrap_or("Index") {
        "Index"
            if selector.is_object()
                && selector["index"].as_i64().unwrap_or(0) >= 0
                && selector["key"].is_null()
                && selector["staticIndex"].is_null() =>
        {
            Ok(())
        }
        "Key"
            if selector["index"].as_i64().unwrap_or(0) == 0
                && selector["staticIndex"].is_null() =>
        {
            validate_key(&selector["key"])
        }
        "StaticFieldIndex"
            if selector["index"].as_i64().unwrap_or(0) == 0 && selector["key"].is_null() =>
        {
            let index = &selector["staticIndex"];
            if valid_module(&index["module"])
                && valid_name(&index["typeName"])
                && valid_name(&index["field"])
            {
                Ok(())
            } else {
                Err(RuntimeError::argument(
                    "A current index selector needs one exact static Int32 field.",
                ))
            }
        }
        _ => Err(RuntimeError::argument(
            "Choose a valid collection item selector before saving this recipe.",
        )),
    }
}
pub(crate) fn validate_key(key: &Value) -> Result<()> {
    let field = &key["field"];
    let kind = key["valueKind"].as_str().unwrap_or("Int32");
    if !key.is_object()
        || !is_field(field)
        || !valid_module(&field["declaringModule"])
        || !valid_name(&field["declaringType"])
        || !valid_name(&field["name"])
        || !valid_name(&field["fieldType"])
        || NumberKind::parse(kind).is_err()
        || key["value"]
            .as_str()
            .is_none_or(|value| value.encode_utf16().count() > 256)
        || key["enumTypeName"].as_str().is_none_or(|name| {
            name.encode_utf16().count() > 1024 || name.chars().any(char::is_control)
        })
        || key["isString"] != true && matches!(kind, "Float32" | "Float64")
        || key["isString"] == true
            && (field["fieldType"] != "System.String" || key["enumTypeName"] != "")
        || key["isString"] != true && field["fieldType"] == "System.Boolean"
    {
        return Err(RuntimeError::argument(
            "Collection keys must be integral, enum, or string fields of at most 256 characters.",
        ));
    }
    if key["isString"] != true {
        Number::parse(kind, key["value"].as_str().unwrap_or(""))?;
    }
    Ok(())
}
fn bind(template: &Value, selector: &Value) -> Result<Value> {
    validate_managed(template, true)?;
    validate_selector(selector)?;
    let mut result = template.clone();
    let path = result["fieldPath"]
        .as_array_mut()
        .ok_or_else(|| RuntimeError::argument("The collection path is missing."))?;
    let mut indices = path
        .iter()
        .enumerate()
        .filter(|(_, step)| !is_field(step))
        .map(|(index, _)| index);
    let index = indices
        .next()
        .ok_or_else(|| RuntimeError::argument("Choose a collection field to bind."))?;
    if indices.next().is_some() {
        return Err(RuntimeError::argument(
            "Choose one collection field to bind.",
        ));
    }
    path[index]["selector"] = selector.clone();
    validate_managed(&result, false)?;
    Ok(result)
}
fn managed_request(
    recipe: Value,
    operation: &str,
    value: &str,
    alternate: &str,
    minimum: &str,
    maximum: &str,
) -> Result<Value> {
    validate_managed(&recipe, false)?;
    if recipe["isReadOnly"] == true && operation != "Read" {
        return Err(RuntimeError::invalid("This managed value is read-only."));
    }
    if recipe["isBoolean"] == true && operation == "Add" {
        return Err(RuntimeError::argument("Boolean fields do not support Add."));
    }
    let kind = if recipe["isBoolean"] == true {
        "Boolean"
    } else {
        recipe["valueKind"].as_str().unwrap_or("Int32")
    };
    for text in [minimum, maximum] {
        if text.len() > 100 {
            return Err(RuntimeError::argument(
                "Managed numeric bounds are invalid.",
            ));
        }
        if !text.is_empty() {
            Number::parse(kind, text)?;
        }
    }
    if !minimum.is_empty()
        && !maximum.is_empty()
        && Number::parse(kind, minimum)?.compare(Number::parse(kind, maximum)?)
            == Some(std::cmp::Ordering::Greater)
    {
        return Err(RuntimeError::argument(
            "The managed minimum exceeds the maximum.",
        ));
    }
    let mut canonical = value.to_owned();
    let mut other = alternate.to_owned();
    if operation != "Read" {
        canonical = Number::parse(kind, value)?.text();
    }
    if operation == "Toggle" {
        other = Number::parse(kind, alternate)?.text();
    }
    Ok(
        json!({"recipe":recipe,"operation":operation,"value":canonical,"alternateValue":other,"minimum":minimum,"maximum":maximum,"sessionId":null}),
    )
}
pub fn direct(request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let mut recipe = managed_recipe(&request["recipe"], request["slot"].as_i64().unwrap_or(-1))?;
    let op = text(request, "op")?;
    if op == "direct.collection" {
        if request["action"] == "page" {
            validate_managed(&recipe, true)?;
            let offset = request["offset"].as_i64().unwrap_or(0);
            let count = request["count"].as_i64().unwrap_or(64);
            if offset < 0 || !(1..=64).contains(&count) {
                return Err(RuntimeError::argument(
                    "Choose a nonnegative offset and between 1 and 64 items.",
                ));
            }
            cancel(broker)?;
            return broker.call(json!({"op":"managed.collection","request":{"recipe":recipe,"offset":offset,"count":count}}));
        }
        recipe = bind(&recipe, &request["selector"])?;
        if request["action"] == "bind" {
            return Ok(recipe);
        }
    }
    let write = op == "direct.write" || request["action"] == "write";
    let command = managed_request(
        recipe,
        if write { "Set" } else { "Read" },
        request["value"].as_str().unwrap_or(""),
        "",
        "",
        "",
    )?;
    cancel(broker)?;
    let result = broker.call(json!({"op":"managed","request":command}))?;
    if write {
        Ok(Value::Null)
    } else {
        Ok(json!(
            Number::parse(
                text(request, "type")?,
                result["value"]
                    .as_str()
                    .ok_or_else(|| RuntimeError::invalid("Managed read returned no value."))?
            )?
            .text()
        ))
    }
}
pub fn execute(engine: &Engine, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let op = text(request, "op")?;
    if op.starts_with("recipe.generic.") {
        return generic(request, broker);
    }
    let config = engine.config(context_id(request)?)?;
    let definition = &config["definition"];
    let fields = definition["fields"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Missing helper recipe definition."))?;
    if op == "recipe.inspect" {
        if fields.is_empty() {
            broker.call(json!({"op":"log","value":"Helper ready. Add named values in Helper builder, or use Read<T>(recipe) and Set<T>(recipe, value) with a verified persistent recipe."}))?;
        }
        for (index, field) in fields.iter().enumerate() {
            let kind = if field["managed"]["isBoolean"] == true {
                NumberKind::Bool
            } else {
                NumberKind::parse(field["valueKind"].as_str().unwrap_or("Int32"))?
            };
            let item = json!({"op":"recipe.read","context":request["context"],"index":index,"type":kind.clr_name()});
            if let Err(error) = execute(engine, &item, broker) {
                if error.kind == "cancelled" || field["managed"].is_null() {
                    return Err(error);
                }
                broker.call(json!({"op":"log","value":format!("{} unavailable: {}",field["name"].as_str().unwrap_or("Value"),error.message)}))?;
            }
        }
        return Ok(Value::Null);
    }
    let index = request["index"]
        .as_u64()
        .ok_or_else(|| RuntimeError::argument("A helper field index is required."))?
        as usize;
    let field = fields.get(index).ok_or_else(|| {
        RuntimeError::new(
            "range",
            "The helper field index is outside this definition.",
        )
    })?;
    let kind = NumberKind::parse(text(request, "type")?)?;
    if !field["managed"].is_null() {
        if op == "recipe.freeze" {
            return Err(RuntimeError::new(
                "unsupported",
                "Managed fields do not use repeated whole-game pauses for Freeze.",
            ));
        }
        let operation = match op {
            "recipe.read" => "Read",
            "recipe.set" => "Set",
            "recipe.add" => "Add",
            "recipe.toggle" => "Toggle",
            _ => {
                return Err(RuntimeError::argument(
                    "Unsupported managed helper operation.",
                ));
            }
        };
        let mut command = managed_request(
            field["managed"].clone(),
            operation,
            request["value"].as_str().unwrap_or(""),
            request["alternate"].as_str().unwrap_or(""),
            field["minimum"].as_str().unwrap_or(""),
            field["maximum"].as_str().unwrap_or(""),
        )?;
        // Keep the public recipe callback's CLR Boolean text convention.
        if kind == NumberKind::Bool {
            for key in ["value", "alternateValue"] {
                if command[key] == "true" {
                    command[key] = json!("True");
                } else if command[key] == "false" {
                    command[key] = json!("False");
                }
            }
        }
        cancel(broker)?;
        let result = broker.call(json!({"op":"managed","request":command}))?;
        cancel(broker)?;
        let value = Number::with_kind(
            kind,
            result["value"].as_str().ok_or_else(|| {
                RuntimeError::invalid("Managed field operation returned no value.")
            })?,
        )?;
        report(definition, field, &value.text(), broker)?;
        return Ok(json!(value.text()));
    }
    if kind == NumberKind::Bool {
        return Err(RuntimeError::new(
            "unsupported",
            "Helpers support integer and floating-point value types.",
        ));
    }
    let value = if op != "recipe.read" {
        Some(Number::with_kind(
            kind,
            request["value"].as_str().unwrap_or(""),
        )?)
    } else {
        None
    };
    if matches!(op, "recipe.set" | "recipe.toggle" | "recipe.freeze") {
        value.unwrap().validate_range(field)?;
    }
    let alternate = if op == "recipe.toggle" {
        Some(
            Number::with_kind(kind, request["alternate"].as_str().unwrap_or(""))?
                .validate_range(field)?,
        )
    } else {
        None
    };
    if value.is_some() && value == alternate {
        return Err(RuntimeError::argument(
            "Choose two different toggle values.",
        ));
    }
    let interval = request["intervalMs"].as_i64().unwrap_or(100);
    if op == "recipe.freeze" && !(30..=60000).contains(&interval) {
        return Err(RuntimeError::new(
            "range",
            "Use an interval between 30 and 60000 milliseconds.",
        ));
    }
    let recipe = validate_recipe(&field["recipe"])?;
    let mut report_value = true;
    loop {
        cancel(broker)?;
        let address = unsigned(&broker.call(json!({"op":"resolve","recipe":recipe}))?)?;
        let before = read_at(kind, address, field, broker)?;
        let after = match op {
            "recipe.read" => before,
            "recipe.set" | "recipe.freeze" => value.unwrap(),
            "recipe.add" => before.checked_add(value.unwrap())?.validate_range(field)?,
            "recipe.toggle" => {
                if Some(before) == value {
                    alternate.unwrap()
                } else if Some(before) == alternate {
                    value.unwrap()
                } else {
                    return Err(RuntimeError::invalid(format!(
                        "{} is neither configured toggle value. Inspect it before changing it.",
                        field["name"].as_str().unwrap_or("Value")
                    )));
                }
            }
            _ => {
                return Err(RuntimeError::argument(
                    "Unsupported helper recipe operation.",
                ));
            }
        };
        if op != "recipe.read" {
            after.validate_range(field)?;
            cancel(broker)?;
            broker.call(json!({"op":"write","address":address.to_string(),"type":kind.clr_name(),"value":after.text()}))?;
            let actual = read_at(kind, address, field, broker)?;
            if actual != after {
                return Err(RuntimeError::invalid(format!(
                    "{} read-back did not match the requested value. Inspect before retrying; the game may have changed it.",
                    field["name"].as_str().unwrap_or("Value")
                )));
            }
        }
        if report_value {
            report(definition, field, &after.text(), broker)?;
        }
        if op != "recipe.freeze" {
            return Ok(json!(after.text()));
        }
        report_value = false;
        broker.call(json!({"op":"delay","milliseconds":interval}))?;
    }
}
fn read_at(
    kind: NumberKind,
    address: u64,
    field: &Value,
    broker: &mut dyn Broker,
) -> Result<Number> {
    cancel(broker)?;
    let value =
        broker.call(json!({"op":"read","address":address.to_string(),"type":kind.clr_name()}))?;
    Number::with_kind(
        kind,
        value
            .as_str()
            .ok_or_else(|| RuntimeError::invalid("Numeric read returned no value."))?,
    )?
    .validate_range(field)
}
fn report(definition: &Value, field: &Value, value: &str, broker: &mut dyn Broker) -> Result<()> {
    let identity = format!(
        "{}.{}",
        definition["id"]
            .as_str()
            .unwrap_or("")
            .replace('-', "")
            .to_lowercase(),
        field["id"]
            .as_str()
            .unwrap_or("")
            .replace('-', "")
            .to_lowercase()
    );
    let digest = Sha256::digest(identity.as_bytes());
    let hash: String = digest.iter().map(|byte| format!("{byte:02x}")).collect();
    let name = field["name"].as_str().unwrap_or("Value");
    broker.call(json!({"op":"report","key":format!("helper.{}",&hash[..56]),"label":name,"value":value,"subject":definition["className"]}))?;
    broker.call(json!({"op":"log","value":format!("{name}: {value}")}))?;
    Ok(())
}
fn generic(request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let kind = NumberKind::parse(text(request, "type")?)?;
    if kind == NumberKind::Bool {
        return Err(RuntimeError::new(
            "unsupported",
            "Helpers support integer and floating-point value types.",
        ));
    }
    let write = request["op"] == "recipe.generic.set";
    let value = if write {
        Some(Number::with_kind(kind, text(request, "value")?)?)
    } else {
        None
    };
    let recipe = validate_recipe(&request["recipe"])?;
    cancel(broker)?;
    let address = unsigned(&broker.call(json!({"op":"resolve","recipe":recipe}))?)?;
    let before = read_at(kind, address, &Value::Null, broker)?;
    let actual = if let Some(value) = value {
        cancel(broker)?;
        broker.call(json!({"op":"write","address":address.to_string(),"type":kind.clr_name(),"value":value.text()}))?;
        let actual = read_at(kind, address, &Value::Null, broker)?;
        if actual != value {
            return Err(RuntimeError::invalid(
                "Read-back did not match the requested value. Inspect before retrying; the game may have changed it.",
            ));
        }
        actual
    } else {
        before
    };
    broker.call(json!({"op":"log","value":format!("Value at 0x{address:X}: {}",actual.text())}))?;
    Ok(json!(actual.text()))
}

#[cfg(test)]
mod tests {
    use super::*;
    struct Fake {
        value: i32,
        writes: usize,
        reject_readback: bool,
        calls: Vec<Value>,
    }
    impl Broker for Fake {
        fn call(&mut self, request: Value) -> Result<Value> {
            self.calls.push(request.clone());
            match request["op"].as_str().unwrap() {
                "cancel" | "log" | "report" => Ok(Value::Null),
                "resolve" => Ok(json!(4096)),
                "read" => Ok(json!(self.value.to_string())),
                "write" => {
                    self.writes += 1;
                    if !self.reject_readback {
                        self.value = request["value"].as_str().unwrap().parse().unwrap();
                    }
                    Ok(Value::Null)
                }
                _ => panic!("unexpected callback {request}"),
            }
        }
    }
    fn context(engine: &Engine, broker: &mut dyn Broker) -> u64 {
        engine.dispatch(json!({"op":"context.create","config":{"definition":{"id":"11111111-1111-1111-1111-111111111111","className":"Fixture","fields":[{"id":"22222222-2222-2222-2222-222222222222","name":"Money","minimum":"0","maximum":"1000","recipe":{"kind":"ModuleOffset","module":"fixture.exe","offset":8,"pointerOffsets":[]}}]}}}),broker).unwrap().as_u64().unwrap()
    }
    #[test]
    fn verifies_write_once_without_retry_when_game_disagrees() {
        let engine = Engine::default();
        let mut fake = Fake {
            value: 100,
            writes: 0,
            reject_readback: true,
            calls: vec![],
        };
        let context = context(&engine, &mut fake);
        let error=engine.dispatch(json!({"op":"recipe.set","context":context,"index":0,"type":"System.Int32","value":"731"}),&mut fake).unwrap_err();
        assert!(error.message.contains("read-back"));
        assert_eq!(fake.writes, 1);
        assert_eq!(fake.value, 100);
    }
    #[test]
    fn bounds_refuse_before_resolving_or_writing() {
        let engine = Engine::default();
        let mut fake = Fake {
            value: 100,
            writes: 0,
            reject_readback: false,
            calls: vec![],
        };
        let context = context(&engine, &mut fake);
        assert!(engine.dispatch(json!({"op":"recipe.set","context":context,"index":0,"type":"System.Int32","value":"1001"}),&mut fake).is_err());
        assert!(fake.calls.is_empty());
        assert_eq!(fake.writes, 0);
    }
    #[test]
    fn checked_add_reports_observed_result() {
        let engine = Engine::default();
        let mut fake = Fake {
            value: 100,
            writes: 0,
            reject_readback: false,
            calls: vec![],
        };
        let context = context(&engine, &mut fake);
        let result=engine.dispatch(json!({"op":"recipe.add","context":context,"index":0,"type":"System.Int32","value":"631"}),&mut fake).unwrap();
        assert_eq!(result, "731");
        assert_eq!(fake.value, 731);
        assert!(
            fake.calls
                .iter()
                .any(|call| call["op"] == "report" && call["value"] == "731")
        );
    }
}
