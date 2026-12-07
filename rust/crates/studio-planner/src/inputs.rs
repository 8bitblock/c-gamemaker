use crate::util::*;
use serde_json::{Map, Value, json};
use std::collections::HashSet;
use studio_runtime::Number;
pub fn numeric_kind(kind: &str) -> bool {
    matches!(
        kind,
        "Int8"
            | "UInt8"
            | "Int16"
            | "UInt16"
            | "Int32"
            | "UInt32"
            | "Int64"
            | "UInt64"
            | "Float32"
            | "Float64"
    )
}
pub fn defaults(input: &Value) -> Result<Value> {
    let mut result = json!({"key":"amount","label":"Amount","kind":"Number","valueKind":"Int32","defaultValue":"0","minimum":"","maximum":"","step":"","useSlider":false,"choices":[]});
    for (key, value) in input.as_object().ok_or("Script input must be an object")? {
        result[key] = value.clone();
    }
    if let Some(choices) = result["choices"].as_array_mut() {
        for choice in choices {
            if let Some(object) = choice.as_object_mut() {
                object.entry("label").or_insert(json!(""));
                object.entry("value").or_insert(json!(""));
            }
        }
    }
    Ok(result)
}
pub fn number(kind: &str, value: &str) -> Result<Number> {
    if value.len() > 100 {
        return Err("Numeric value exceeds 100 characters".into());
    }
    Number::parse(kind, value).map_err(|e| e.to_string())
}
pub fn normalize(input: &Value, value: &str) -> Result<String> {
    if value.encode_utf16().count() > 512 {
        return Err(format!("{} is too long", s(input, "label")));
    }
    if s(input, "kind") == "Identifier" {
        if value.chars().any(char::is_control) {
            return Err("Identifiers cannot contain control characters".into());
        }
        return Ok(value.into());
    }
    if s(input, "kind") == "Boolean" {
        return match value.trim().to_ascii_lowercase().as_str() {
            "true" | "1" => Ok("true".into()),
            "false" | "0" => Ok("false".into()),
            _ => Err("Use true or false for a Boolean input".into()),
        };
    }
    let v = number(s(input, "valueKind"), value)?;
    let normalized = v.text();
    if s(input, "kind") == "Choice"
        && !a(input, "choices").iter().any(|c| {
            number(s(input, "valueKind"), s(c, "value")).is_ok_and(|n| n.text() == normalized)
        })
    {
        return Err(format!(
            "Select a published choice for {}",
            s(input, "label")
        ));
    }
    for (bound, ordering) in [
        ("minimum", std::cmp::Ordering::Less),
        ("maximum", std::cmp::Ordering::Greater),
    ] {
        if !s(input, bound).is_empty()
            && v.compare(number(s(input, "valueKind"), s(input, bound))?) == Some(ordering)
        {
            return Err(format!(
                "{} is outside its configured bounds",
                s(input, "label")
            ));
        }
    }
    if !s(input, "step").is_empty() {
        let step = number(s(input, "valueKind"), s(input, "step"))?;
        let min = number(
            s(input, "valueKind"),
            if s(input, "minimum").is_empty() {
                "0"
            } else {
                s(input, "minimum")
            },
        )?;
        let valid = match (v, min, step) {
            (Number::Signed(v, _), Number::Signed(min, _), Number::Signed(step, _)) => {
                step > 0 && (v - min) % step == 0
            }
            (Number::Unsigned(v, _), Number::Unsigned(min, _), Number::Unsigned(step, _)) => {
                step > 0 && (v as i128 - min as i128) % (step as i128) == 0
            }
            (Number::Float(v, _), Number::Float(min, _), Number::Float(step, _)) => {
                let steps = (v - min) / step;
                let next = f64::from_bits(steps.to_bits().saturating_add(1));
                let tolerance = ((next - steps).abs() * 4.0).clamp(1e-7, 1e-5);
                step > 0.0
                    && steps.is_finite()
                    && (steps - steps.round_ties_even()).abs() <= tolerance
            }
            _ => false,
        };
        if !valid {
            return Err(format!("{} does not match its step", s(input, "label")));
        }
    }
    Ok(normalized)
}
pub fn validate(definitions: &[Value]) -> Result<()> {
    if definitions.len() > 32 {
        return Err("Use at most 32 inputs".into());
    }
    let mut keys = HashSet::new();
    for input in definitions {
        let key = s(input, "key");
        let valid_key = !key.is_empty()
            && key.len() <= 64
            && key.starts_with(|c: char| c.is_ascii_alphabetic() || c == '_')
            && key.chars().all(|c| c.is_ascii_alphanumeric() || c == '_');
        if !valid_key
            || !keys.insert(key)
            || s(input, "label").trim().is_empty()
            || s(input, "label").encode_utf16().count() > 128
            || s(input, "label").chars().any(char::is_control)
            || !["Number", "Boolean", "Choice", "Identifier"].contains(&s(input, "kind"))
            || !numeric_kind(s(input, "valueKind"))
            || input.get("choices").is_none_or(|v| !v.is_array())
            || a(input, "choices").len() > 256
            || ["minimum", "maximum", "step", "defaultValue"]
                .iter()
                .any(|k| input.get(k).is_none_or(|v| !v.is_string()))
        {
            return Err("Input keys, kinds, labels or choices are invalid".into());
        }
        if s(input, "kind") == "Choice" {
            let mut choices = HashSet::new();
            if a(input, "choices").is_empty() {
                return Err("Choice inputs require choices".into());
            }
            for c in a(input, "choices") {
                if s(c, "label").trim().is_empty()
                    || s(c, "label").len() > 128
                    || s(c, "label").chars().any(char::is_control)
                    || !choices.insert(number(s(input, "valueKind"), s(c, "value"))?.text())
                {
                    return Err("Choice inputs require distinct labeled numeric values".into());
                }
            }
        }
        if ["Number", "Choice"].contains(&s(input, "kind")) {
            let low = if s(input, "minimum").is_empty() {
                None
            } else {
                Some(number(s(input, "valueKind"), s(input, "minimum"))?)
            };
            let high = if s(input, "maximum").is_empty() {
                None
            } else {
                Some(number(s(input, "valueKind"), s(input, "maximum"))?)
            };
            if low
                .zip(high)
                .is_some_and(|(a, b)| a.compare(b) == Some(std::cmp::Ordering::Greater))
            {
                return Err("Input bounds are reversed".into());
            }
            if !s(input, "step").is_empty()
                && number(s(input, "valueKind"), s(input, "step"))?
                    .compare(number(s(input, "valueKind"), "0")?)
                    != Some(std::cmp::Ordering::Greater)
            {
                return Err("Input steps must be positive".into());
            }
        }
        if b(input, "useSlider") {
            if s(input, "kind") != "Number"
                || ["minimum", "maximum", "step"]
                    .iter()
                    .any(|k| s(input, k).is_empty())
            {
                return Err("Sliders require numeric minimum, maximum and step".into());
            }
            if ["Int64", "UInt64"].contains(&s(input, "valueKind"))
                && ["minimum", "maximum"].iter().any(|k| {
                    s(input, k)
                        .parse::<i128>()
                        .map_or(true, |v| v.abs() > 9_007_199_254_740_991)
                })
            {
                return Err("Use numeric entry instead of a slider outside the exact JavaScript integer range".into());
            }
        }
        normalize(input, s(input, "defaultValue"))?;
        if s(input, "kind") == "Choice" {
            for c in a(input, "choices") {
                normalize(input, s(c, "value"))?;
            }
        }
    }
    Ok(())
}
pub fn resolve(definitions: &[Value], provided: &Value) -> Result<Value> {
    validate(definitions)?;
    if !provided.is_null() && !provided.is_object() {
        return Err("Script inputs must be a string map".into());
    }
    if let Some(map) = provided.as_object()
        && (map.len() > 32
            || map
                .keys()
                .any(|k| !definitions.iter().any(|d| s(d, "key") == k)))
    {
        return Err("Unknown script input was supplied".into());
    }
    let mut result = Map::new();
    for d in definitions {
        let key = s(d, "key");
        let raw = provided
            .get(key)
            .map(|v| v.as_str().ok_or("Input values must be strings"))
            .transpose()?
            .unwrap_or(s(d, "defaultValue"));
        result.insert(key.into(), json!(normalize(d, raw)?));
    }
    Ok(Value::Object(result))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_large_input_steps_do_not_round() {
        let input = json!({"key":"x","label":"X","kind":"Number","valueKind":"UInt64","defaultValue":"18446744073709551614","minimum":"0","maximum":"18446744073709551615","step":"2","useSlider":false,"choices":[]});
        assert!(validate(std::slice::from_ref(&input)).is_ok());
        assert!(normalize(&input, "18446744073709551615").is_err());
    }
    #[test]
    fn unknown_inputs_are_rejected() {
        assert!(resolve(&[], &json!({"unexpected":"1"})).is_err());
    }
}
