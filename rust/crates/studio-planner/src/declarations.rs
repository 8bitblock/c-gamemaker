use crate::{compiler, inputs, util::*};
use serde_json::{Value, json};
use std::collections::HashSet;
fn numeric_type(name: &str) -> bool {
    matches!(
        name.strip_prefix("global::").unwrap_or(name),
        "sbyte"
            | "byte"
            | "short"
            | "ushort"
            | "int"
            | "uint"
            | "long"
            | "ulong"
            | "float"
            | "double"
            | "System.SByte"
            | "System.Byte"
            | "System.Int16"
            | "System.UInt16"
            | "System.Int32"
            | "System.UInt32"
            | "System.Int64"
            | "System.UInt64"
            | "System.Single"
            | "System.Double"
    )
}
fn literal(value: &Value) -> bool {
    match s(value, "kind") {
        "literal" => true,
        "unary" => matches!(s(value, "operation"), "+" | "-") && literal(&value["operand"]),
        "parentheses" => literal(&value["operand"]),
        "cast" => numeric_type(s(value, "type")) && literal(&value["operand"]),
        _ => false,
    }
}
fn error(call: &Value, message: &str) -> String {
    format!(
        "{message} (line {}, column {})",
        n(call, "line"),
        n(call, "column")
    )
}
pub fn read(code: &str) -> Result<(Vec<Value>, HashSet<String>)> {
    if code.encode_utf16().count() > 1_000_000 {
        return Err("Script input discovery supports scripts up to 1,000,000 characters".into());
    }
    if !code.contains("Inputs") {
        return Ok((vec![], HashSet::new()));
    }
    let syntax = compiler::syntax(code)?;
    let calls: Vec<_> = a(&syntax, "calls")
        .iter()
        .filter(|c| {
            matches!(s(c, "receiver"), "Inputs" | "this.Inputs")
                && matches!(s(c, "name"), "Text" | "Number" | "Slider")
        })
        .collect();
    let legacy = a(&syntax, "calls")
        .iter()
        .filter(|c| {
            matches!(s(c, "receiver"), "Inputs" | "this.Inputs")
                && s(c, "name") == "Get"
                && a(c, "arguments").len() == 1
        })
        .filter_map(|c| {
            let mut e = &c["arguments"][0]["expression"];
            while s(e, "kind") == "parentheses" {
                e = &e["operand"];
            }
            if s(e, "kind") == "literal" {
                e["value"].as_str().map(str::to_owned)
            } else {
                None
            }
        })
        .collect();
    if calls.is_empty() {
        return Ok((vec![], legacy));
    }
    if calls.len() > 64 {
        return Err(error(
            calls[64],
            "Use at most 32 distinct inputs and at most 64 input declarations per script",
        ));
    }
    if a(&syntax, "bindings").iter().any(|v| v == "Inputs") {
        return Err(error(
            calls[0],
            "The name Inputs is reserved for script inputs; rename the local variable, parameter, member or alias",
        ));
    }
    let mut expressions = vec![];
    for call in &calls {
        if b(call, "diagnostics") {
            return Err(error(call, "Finish the input declaration before using it"));
        }
        if a(call, "arguments")
            .iter()
            .any(|v| !s(v, "modifier").is_empty() || !literal(&v["expression"]))
        {
            return Err(error(
                call,
                "Input settings must be literals; put game logic after the declaration",
            ));
        }
        if a(call, "typeArguments")
            .iter()
            .any(|v| !numeric_type(v.as_str().unwrap_or("")))
        {
            return Err(error(
                call,
                "Numeric inputs support C# integer, float and double types",
            ));
        }
        expressions.push(format!(
            "new global::TrainerStudio.Core.ScriptInputs().{}{}",
            s(call, "nameSyntax"),
            s(call, "syntax")
        ));
    }
    let binding = compiler::invoke("bindExpressions", &json!({"expressions":expressions}))?;
    if a(&binding, "calls").len() != calls.len() {
        return Err("The compiler returned an inconsistent declaration count".into());
    }
    let mut result = vec![];
    for (call, bound) in calls.iter().zip(a(&binding, "calls")) {
        if let Some(d) = a(bound, "diagnostics")
            .iter()
            .find(|d| s(d, "severity") == "Error")
        {
            return Err(error(
                call,
                &format!("Invalid input declaration: {}", s(d, "message")),
            ));
        }
        if s(bound, "owner") != "TrainerStudio.Core.ScriptInputs"
            || a(bound, "arguments").iter().any(|a| !b(a, "constant"))
        {
            return Err(error(
                call,
                "Use Inputs.Text, Inputs.Number<T> or Inputs.Slider with literal settings",
            ));
        }
        let args = a(bound, "arguments");
        let get = |name: &str| {
            args.iter()
                .find(|a| s(a, "name") == name)
                .unwrap_or(&Value::Null)
        };
        let key = get("key");
        if b(key, "isNull") || s(key, "type") != "System_String" {
            return Err(error(call, "Input keys must be quoted strings"));
        }
        let default = get("defaultValue");
        if b(default, "isNull") {
            return Err(error(call, "Input defaults cannot be null"));
        }
        let text = s(bound, "name") == "Text";
        let slider = s(bound, "name") == "Slider";
        let kind = if text {
            "Int32"
        } else {
            match a(bound, "typeArguments")
                .first()
                .and_then(Value::as_str)
                .unwrap_or("")
            {
                "System_SByte" => "Int8",
                "System_Byte" => "UInt8",
                "System_Int16" => "Int16",
                "System_UInt16" => "UInt16",
                "System_Int32" => "Int32",
                "System_UInt32" => "UInt32",
                "System_Int64" => "Int64",
                "System_UInt64" => "UInt64",
                "System_Single" => "Float32",
                "System_Double" => "Float64",
                _ => {
                    return Err(error(
                        call,
                        "Numeric inputs support C# integer, float and double types",
                    ));
                }
            }
        };
        let label = get("label");
        let mut definition = json!({"key":s(key,"value"),"label":if label.is_null()||b(label,"isNull"){s(key,"value")}else{s(label,"value")},"kind":if text{"Identifier"}else{"Number"},"valueKind":kind,"defaultValue":s(default,"value"),"minimum":if slider{s(get("minimum"),"value")}else{""},"maximum":if slider{s(get("maximum"),"value")}else{""},"step":if slider{s(get("step"),"value")}else{""},"useSlider":slider,"choices":[]});
        inputs::validate(&[definition.clone()]).map_err(|e| error(call, &e))?;
        definition["defaultValue"] = json!(
            inputs::normalize(&definition, s(&definition, "defaultValue"))
                .map_err(|e| error(call, &e))?
        );
        result.push(definition);
    }
    Ok((result, legacy))
}
fn merge(values: Vec<Value>) -> Result<Vec<Value>> {
    let mut result: Vec<Value> = vec![];
    for value in values {
        if let Some(existing) = result.iter().find(|v| s(v, "key") == s(&value, "key")) {
            if existing != &value {
                return Err(format!(
                    "Input '{}' has conflicting declarations; use identical settings on every side",
                    s(&value, "key")
                ));
            }
        } else {
            result.push(value);
        }
    }
    Ok(result)
}
pub fn preview(
    code: &str,
    disable: Option<&str>,
    parameters: &[Value],
    owns: bool,
) -> Result<Value> {
    let (mut declared, mut legacy) = read(code)?;
    if let Some(disable) = disable {
        let (other, reads) = read(disable)?;
        declared.extend(other);
        legacy.extend(reads);
    }
    let new = owns || !declared.is_empty();
    let result = if new {
        merge(declared)?
    } else {
        parameters.to_vec()
    };
    if !owns && new {
        inputs::validate(parameters)?;
        let missing = parameters
            .iter()
            .filter(|p| {
                legacy.contains(s(p, "key")) && !result.iter().any(|d| s(d, "key") == s(p, "key"))
            })
            .map(|p| s(p, "key"))
            .collect::<Vec<_>>();
        if !missing.is_empty() {
            return Err(format!(
                "Add a one-line input declaration for existing inputs {} before switching to script-defined inputs; these are still read with Inputs.Get<T>",
                missing.join(", ")
            ));
        }
    }
    inputs::validate(&result)?;
    Ok(json!({"parameters":result,"scriptDefinesInputs":new}))
}
pub fn for_run(code: &str, parameters: &[Value]) -> Result<Vec<Value>> {
    inputs::validate(parameters)?;
    let declared = merge(read(code)?.0)?;
    let mut result = parameters
        .iter()
        .filter(|p| !declared.iter().any(|d| s(d, "key") == s(p, "key")))
        .cloned()
        .collect::<Vec<_>>();
    result.extend(declared);
    inputs::validate(&result)?;
    Ok(result)
}
