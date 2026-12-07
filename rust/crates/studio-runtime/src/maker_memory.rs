//! Maker's public memory wire format. Addresses remain strings at the UI boundary
//! so JavaScript/JSON consumers cannot round 64-bit values.
#![cfg(windows)]
use crate::{
    NumberKind, Result, RuntimeError, Session,
    memory::{self, Memory, Module},
    windows::ProcessMemory,
};
use serde_json::{Value, json};

pub(crate) fn dispatch(
    session: &Session,
    memory: &ProcessMemory,
    method: &str,
    request: &Value,
    profile: &Value,
) -> Result<Value> {
    if request["sessionId"].as_str() != Some(memory.id()) {
        return Err(RuntimeError::invalid(
            "The attachment changed. Refresh this tool before continuing.",
        ));
    }
    let call = |name: &str, mut parameters: Value| {
        parameters["sessionId"] = json!(memory.id());
        session.dispatch(name, parameters)
    };
    let value_kind = request["valueKind"].as_str().unwrap_or("Int32");
    let numeric_kind = || {
        let kind = NumberKind::parse(value_kind)?;
        if kind == NumberKind::Bool {
            return Err(RuntimeError::argument("Choose a numeric value type."));
        }
        Ok(kind)
    };
    let selected = || parse_address(&request["address"]);
    let mut result = match method {
        "maker.memory.modules" => {
            let mut result = call("memory.modules", json!({}))?;
            hex_items(&mut result, "items", "address")?;
            result
        }
        "maker.memory.scan" => {
            numeric_kind()?;
            let mut start = parse_address(&request["startAddress"])?;
            let mut end = parse_address(&request["endAddress"])?;
            if end != 0 && end <= start {
                return Err(RuntimeError::argument(
                    "The end address must follow the start address.",
                ));
            }
            let maximum = request
                .get("maximumResults")
                .and_then(Value::as_i64)
                .unwrap_or(2_000_000);
            if !(1..=5_000_000).contains(&maximum) {
                return Err(RuntimeError::argument(
                    "Result limit must be between 1 and 5,000,000.",
                ));
            }
            if let Some(path) = request["modulePath"]
                .as_str()
                .filter(|path| !path.is_empty())
            {
                let modules = memory.modules()?;
                let module = modules
                    .iter()
                    .find(|module| module.path.eq_ignore_ascii_case(path))
                    .ok_or_else(|| {
                        RuntimeError::invalid(
                            "The selected module is no longer loaded. Refresh modules.",
                        )
                    })?;
                let module_end = module
                    .address
                    .checked_add(u64::from(module.size))
                    .ok_or_else(|| RuntimeError::argument("The module address overflows."))?;
                start = start.max(module.address);
                end = if end == 0 {
                    module_end
                } else {
                    end.min(module_end)
                };
                if end <= start {
                    return Err(RuntimeError::argument(
                        "The address range does not overlap the selected module.",
                    ));
                }
            }
            call(
                "memory.scan",
                json!({"valueKind":value_kind,"comparison":request["comparison"].as_str().unwrap_or("Exact"),"value":request["value"].as_str().unwrap_or("0"),"startAddress":start,"endAddress":end,"maximumResults":maximum,"aligned":request["aligned"].as_bool().unwrap_or(true),"writableOnly":request["writableOnly"].as_bool().unwrap_or(true)}),
            )?
        }
        "maker.memory.refine" => call(
            "memory.refine",
            json!({"comparison":request["comparison"].as_str().unwrap_or("Exact"),"value":request["value"].as_str().unwrap_or("0")}),
        )?,
        "maker.memory.cancel" => call("memory.cancel", json!({}))?,
        "maker.memory.results" => {
            let mut result = call(
                "memory.results",
                json!({"offset":request["offset"].as_i64().unwrap_or(0).max(0),"count":100}),
            )?;
            hex_items(&mut result, "items", "address")?;
            result["sessionId"] = json!(memory.id());
            result
        }
        "maker.memory.read" => {
            let mut result = call(
                "memory.read",
                json!({"address":selected()?,"valueKind":value_kind}),
            )?;
            hex_field(&mut result, "address")?;
            result["sessionId"] = json!(memory.id());
            result
        }
        "maker.memory.write" => call(
            "memory.write",
            json!({"address":selected()?,"valueKind":value_kind,"value":request["value"].as_str().unwrap_or("0")}),
        )?,
        "maker.memory.resolve" => {
            if request["recipe"].is_null() {
                return Err(RuntimeError::argument("Choose an address recipe."));
            }
            let mut result = call("memory.resolve", json!({"recipe":request["recipe"]}))?;
            hex_field(&mut result, "address")?;
            result
        }
        "maker.memory.moduleRecipe" => {
            let address = selected()?;
            let recipe = module_recipe(&memory.modules()?, address, numeric_kind()?)?;
            let resolved = call("memory.resolve", json!({"recipe":recipe}))?;
            if resolved["address"] != address || resolved["sessionId"] != memory.id() {
                return Err(RuntimeError::invalid(
                    "The module moved. Check the address again.",
                ));
            }
            let sample = call(
                "memory.read",
                json!({"address":address,"valueKind":value_kind}),
            )?;
            json!({"recipe":recipe,"value":sample["value"],"sessionId":memory.id()})
        }
        "maker.memory.pointerSearch" => {
            let budget = request
                .get("budgetMiB")
                .and_then(Value::as_i64)
                .unwrap_or(128);
            if !(1..=512).contains(&budget) {
                return Err(RuntimeError::argument(
                    "Pointer search budget must be 1–512 MiB.",
                ));
            }
            call(
                "memory.pointerSearch",
                json!({"targetAddress":selected()?,"maximumDepth":request["maximumDepth"].as_i64().unwrap_or(3),"maximumOffset":request["maximumOffset"].as_i64().unwrap_or(2048),"maximumBytes":budget*1024*1024,"maximumResults":100,"timeoutSeconds":20,"startAddress":parse_address(&request["startAddress"])?,"endAddress":parse_address(&request["endAddress"])?}),
            )?
        }
        "maker.memory.pointerRescan" => {
            if profile["pointerCandidates"]
                .as_array()
                .is_none_or(Vec::is_empty)
            {
                return Err(RuntimeError::invalid(
                    "Save pointer candidates before rescanning after a restart.",
                ));
            }
            call(
                "memory.pointerRescan",
                json!({"targetAddress":selected()?,"recipes":profile["pointerCandidates"]}),
            )?
        }
        "maker.memory.pointerResults" => {
            let mut result = call(
                "memory.pointerResults",
                json!({"searchId":request["searchId"],"offset":request["offset"].as_i64().unwrap_or(0).max(0),"count":100}),
            )?;
            if !result["sessionId"].is_null() && result["sessionId"] != memory.id() {
                return Err(RuntimeError::invalid(
                    "These pointer results belong to an earlier attachment.",
                ));
            }
            hex_field(&mut result, "targetAddress")?;
            if let Some(items) = result["candidates"].as_array_mut() {
                for item in items {
                    item["address"] = json!(hex(crate::unsigned(&item["resolvedAddress"])?));
                    item.as_object_mut().unwrap().remove("resolvedAddress");
                }
            }
            result
        }
        "maker.memory.pointerCancel" => call(
            "memory.pointerCancel",
            json!({"searchId":request["searchId"]}),
        )?,
        "maker.memory.savePointers" => {
            let result = call(
                "memory.pointerResults",
                json!({"searchId":request["searchId"],"count":100}),
            )?;
            if result["running"] == true
                || result["sessionId"] != memory.id()
                || result["searchId"] != request["searchId"]
                || result["candidates"].as_array().is_none_or(Vec::is_empty)
            {
                return Err(RuntimeError::invalid(
                    "Complete a pointer search before saving its candidates.",
                ));
            }
            if request["address"]
                .as_str()
                .is_some_and(|text| !text.trim().is_empty())
                && selected()? != crate::unsigned(&result["targetAddress"])?
            {
                return Err(RuntimeError::invalid(
                    "The target changed. Search again before saving these candidates.",
                ));
            }
            let recipes = result["candidates"]
                .as_array()
                .unwrap()
                .iter()
                .take(100)
                .map(|candidate| candidate["recipe"].clone())
                .collect::<Vec<_>>();
            let mut updated = profile.clone();
            updated["pointerCandidates"] = json!(recipes);
            json!({"success":true,"message":format!("Saved {} pointer candidates. Restart, find the new address, and rescan saved paths.",recipes.len()),"_updatedProfile":updated})
        }
        "maker.memory.promote" => {
            numeric_kind()?;
            let address = selected()?;
            let mut recipe = if request["recipe"].is_null() {
                json!({"kind":"Absolute","address":address,"module":"","offset":0,"pointerOffsets":[],"pattern":"","patternOffset":0,"patternRelative32":false,"sessionId":memory.id()})
            } else {
                request["recipe"].clone()
            };
            let value = if request["capturePattern"] == true {
                let captured = call(
                    "memory.createSignature",
                    json!({"recipe":recipe,"valueKind":value_kind,"expectedAddress":address}),
                )?;
                if captured["sessionId"] != memory.id() {
                    return Err(RuntimeError::invalid(
                        "The attachment changed during pattern capture.",
                    ));
                }
                if captured["recipe"].is_null() || captured["value"].is_null() {
                    return Err(RuntimeError::invalid(
                        captured["message"]
                            .as_str()
                            .unwrap_or("No reusable signature could be captured."),
                    ));
                }
                recipe = captured["recipe"].clone();
                captured["value"].clone()
            } else {
                let resolved = call("memory.resolve", json!({"recipe":recipe}))?;
                if resolved["address"] != address || resolved["sessionId"] != memory.id() {
                    return Err(RuntimeError::invalid(
                        "This recipe no longer reaches the selected value. Search again.",
                    ));
                }
                call(
                    "memory.read",
                    json!({"address":address,"valueKind":value_kind}),
                )?["value"]
                    .clone()
            };
            json!({"id":uuid::Uuid::new_v4().to_string(),"name":format!("Value {}",profile["controls"].as_array().map_or(0,Vec::len)+1),"kind":"Button","valueKind":value_kind,"recipe":recipe,"value":value,"minimum":0,"maximum":100,"step":1,"intervalMs":100,"hotkey":"","script":"Log(\"Hello from Trainer Studio\");","disableScript":"","timeoutSeconds":30,"parameters":[],"scriptDefinesInputs":false,"updateCompatibility":null})
        }
        _ => {
            return Err(RuntimeError::argument(format!(
                "Unknown Maker memory action: {method}"
            )));
        }
    };
    memory.check(Some(memory.id()))?;
    if method == "maker.memory.resolve" {
        result["sessionId"] = json!(memory.id());
    }
    Ok(result)
}
pub(crate) fn parse_address(value: &Value) -> Result<u64> {
    if value.is_null() {
        return Ok(0);
    }
    if let Some(value) = value.as_u64() {
        return Ok(value);
    }
    let text = value
        .as_str()
        .ok_or_else(|| RuntimeError::argument("Enter a hexadecimal or decimal address."))?
        .trim();
    if text.is_empty() {
        return Ok(0);
    }
    let parsed = if text.starts_with("0x") || text.starts_with("0X") {
        u64::from_str_radix(&text[2..], 16)
    } else {
        if !text.bytes().all(|b| b.is_ascii_digit()) {
            return Err(RuntimeError::argument(
                "Enter a hexadecimal or decimal address.",
            ));
        }
        text.parse()
    };
    parsed.map_err(|_| {
        RuntimeError::argument("Enter a hexadecimal or decimal address that fits in 64 bits.")
    })
}
fn hex(address: u64) -> String {
    format!("0x{address:X}")
}
fn hex_field(item: &mut Value, key: &str) -> Result<()> {
    item[key] = json!(hex(crate::unsigned(&item[key])?));
    Ok(())
}
fn hex_items(result: &mut Value, key: &str, field: &str) -> Result<()> {
    if let Some(items) = result[key].as_array_mut() {
        for item in items {
            hex_field(item, field)?;
        }
    }
    Ok(())
}
fn module_recipe(modules: &[Module], address: u64, kind: NumberKind) -> Result<Value> {
    let matches = modules
        .iter()
        .filter(|module| {
            address >= module.address && address - module.address < u64::from(module.size)
        })
        .collect::<Vec<_>>();
    if matches.len() != 1
        || memory::size(kind) as u64 > u64::from(matches[0].size) - (address - matches[0].address)
    {
        return Err(RuntimeError::argument(
            "The value must fit inside one loaded module. For a heap address, find a pointer path in Memory scanner.",
        ));
    }
    let module = matches[0];
    let name = if modules
        .iter()
        .filter(|item| item.name.eq_ignore_ascii_case(&module.name))
        .count()
        == 1
    {
        &module.name
    } else {
        &module.path
    };
    Ok(
        json!({"kind":"ModuleOffset","address":0,"module":name,"offset":address-module.address,"pointerOffsets":[],"pattern":"","patternOffset":0,"patternRelative32":false,"sessionId":null}),
    )
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn maker_addresses_do_not_round_and_module_spans_remain_bounded() {
        assert_eq!(
            parse_address(&json!("0xFFFFFFFFFFFFFFFE")).unwrap(),
            u64::MAX - 1
        );
        assert!(parse_address(&json!("18446744073709551616")).is_err());
        assert!(parse_address(&json!("-1")).is_err());
        let modules = vec![
            Module {
                name: "a.dll".into(),
                path: "C:/a/a.dll".into(),
                address: 0x1000,
                size: 16,
            },
            Module {
                name: "a.dll".into(),
                path: "C:/b/a.dll".into(),
                address: 0x2000,
                size: 16,
            },
        ];
        assert_eq!(
            module_recipe(&modules, 0x1008, NumberKind::I64).unwrap()["module"],
            "C:/a/a.dll"
        );
        assert!(module_recipe(&modules, 0x1009, NumberKind::I64).is_err());
    }
}
