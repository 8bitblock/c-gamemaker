use crate::{Result, RuntimeError};
use serde_json::{Value, json};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NumberKind {
    I8,
    U8,
    I16,
    U16,
    I32,
    U32,
    I64,
    U64,
    F32,
    F64,
    Bool,
}
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Number {
    Signed(i128, NumberKind),
    Unsigned(u128, NumberKind),
    Float(f64, NumberKind),
    Bool(bool),
}
impl NumberKind {
    pub fn parse(name: &str) -> Result<Self> {
        match name {
            "System.SByte" | "Int8" => Ok(Self::I8),
            "System.Byte" | "UInt8" => Ok(Self::U8),
            "System.Int16" | "Int16" => Ok(Self::I16),
            "System.UInt16" | "UInt16" => Ok(Self::U16),
            "System.Int32" | "Int32" => Ok(Self::I32),
            "System.UInt32" | "UInt32" => Ok(Self::U32),
            "System.Int64" | "Int64" => Ok(Self::I64),
            "System.UInt64" | "UInt64" => Ok(Self::U64),
            "System.Single" | "Float32" => Ok(Self::F32),
            "System.Double" | "Float64" => Ok(Self::F64),
            "System.Boolean" | "Boolean" | "Bool" => Ok(Self::Bool),
            _ => Err(RuntimeError::new(
                "unsupported",
                "Helpers support integer and floating-point value types.",
            )),
        }
    }
    pub fn clr_name(self) -> &'static str {
        match self {
            Self::I8 => "System.SByte",
            Self::U8 => "System.Byte",
            Self::I16 => "System.Int16",
            Self::U16 => "System.UInt16",
            Self::I32 => "System.Int32",
            Self::U32 => "System.UInt32",
            Self::I64 => "System.Int64",
            Self::U64 => "System.UInt64",
            Self::F32 => "System.Single",
            Self::F64 => "System.Double",
            Self::Bool => "System.Boolean",
        }
    }
}
impl Number {
    pub fn parse(kind: &str, text: &str) -> Result<Self> {
        Self::with_kind(NumberKind::parse(kind)?, text)
    }
    pub fn with_kind(kind: NumberKind, text: &str) -> Result<Self> {
        let text = text.trim();
        let invalid = || {
            RuntimeError::new(
                "range",
                "The numeric value is invalid or outside its type range.",
            )
        };
        match kind {
            NumberKind::I8 | NumberKind::I16 | NumberKind::I32 | NumberKind::I64 => {
                let value: i128 = text.parse().map_err(|_| invalid())?;
                let (min, max) = match kind {
                    NumberKind::I8 => (i8::MIN as i128, i8::MAX as i128),
                    NumberKind::I16 => (i16::MIN as i128, i16::MAX as i128),
                    NumberKind::I32 => (i32::MIN as i128, i32::MAX as i128),
                    _ => (i64::MIN as i128, i64::MAX as i128),
                };
                if !(min..=max).contains(&value) {
                    return Err(invalid());
                }
                Ok(Self::Signed(value, kind))
            }
            NumberKind::U8 | NumberKind::U16 | NumberKind::U32 | NumberKind::U64 => {
                let value: u128 = text.parse().map_err(|_| invalid())?;
                let max = match kind {
                    NumberKind::U8 => u8::MAX as u128,
                    NumberKind::U16 => u16::MAX as u128,
                    NumberKind::U32 => u32::MAX as u128,
                    _ => u64::MAX as u128,
                };
                if value > max {
                    return Err(invalid());
                }
                Ok(Self::Unsigned(value, kind))
            }
            NumberKind::F32 | NumberKind::F64 => {
                let mut value: f64 = text.parse().map_err(|_| invalid())?;
                if kind == NumberKind::F32 {
                    value = (value as f32) as f64;
                }
                if !value.is_finite() {
                    return Err(RuntimeError::new(
                        "range",
                        "Use a finite floating-point value.",
                    ));
                }
                Ok(Self::Float(value, kind))
            }
            NumberKind::Bool => {
                if text.eq_ignore_ascii_case("true") {
                    Ok(Self::Bool(true))
                } else if text.eq_ignore_ascii_case("false") {
                    Ok(Self::Bool(false))
                } else {
                    Err(invalid())
                }
            }
        }
    }
    pub fn text(self) -> String {
        match self {
            Self::Signed(value, _) => value.to_string(),
            Self::Unsigned(value, _) => value.to_string(),
            Self::Float(value, NumberKind::F32) => (value as f32).to_string(),
            Self::Float(value, _) => value.to_string(),
            Self::Bool(value) => value.to_string(),
        }
    }
    pub fn kind(self) -> NumberKind {
        match self {
            Self::Signed(_, kind) | Self::Unsigned(_, kind) | Self::Float(_, kind) => kind,
            Self::Bool(_) => NumberKind::Bool,
        }
    }
    pub fn checked_add(self, amount: Self) -> Result<Self> {
        if self.kind() != amount.kind() {
            return Err(RuntimeError::argument("Numeric types differ."));
        }
        let overflow =
            || RuntimeError::new("overflow", "The numeric addition exceeds the value type.");
        let text = match (self, amount) {
            (Self::Signed(left, _), Self::Signed(right, _)) => {
                left.checked_add(right).ok_or_else(overflow)?.to_string()
            }
            (Self::Unsigned(left, _), Self::Unsigned(right, _)) => {
                left.checked_add(right).ok_or_else(overflow)?.to_string()
            }
            (Self::Float(left, _), Self::Float(right, _)) => (left + right).to_string(),
            _ => {
                return Err(RuntimeError::new(
                    "unsupported",
                    "Boolean values cannot be added.",
                ));
            }
        };
        Self::with_kind(self.kind(), &text).map_err(|_| overflow())
    }
    pub fn compare(self, other: Self) -> Option<std::cmp::Ordering> {
        match (self, other) {
            (Self::Signed(a, kind), Self::Signed(b, right)) if kind == right => a.partial_cmp(&b),
            (Self::Unsigned(a, kind), Self::Unsigned(b, right)) if kind == right => {
                a.partial_cmp(&b)
            }
            (Self::Float(a, kind), Self::Float(b, right)) if kind == right => a.partial_cmp(&b),
            (Self::Bool(a), Self::Bool(b)) => a.partial_cmp(&b),
            _ => None,
        }
    }
    pub fn validate_range(self, field: &Value) -> Result<Self> {
        for (key, ordering, message) in [
            (
                "minimum",
                std::cmp::Ordering::Less,
                "below the configured minimum",
            ),
            (
                "maximum",
                std::cmp::Ordering::Greater,
                "above the configured maximum",
            ),
        ] {
            if let Some(limit) = field[key]
                .as_str()
                .map(str::trim)
                .filter(|text| !text.is_empty())
            {
                let limit = Self::with_kind(self.kind(), limit)?;
                if self.compare(limit) == Some(ordering) {
                    return Err(RuntimeError::new(
                        "range",
                        format!(
                            "{} is {message}.",
                            field["name"].as_str().unwrap_or("Value")
                        ),
                    ));
                }
            }
        }
        Ok(self)
    }
}
pub fn validate_recipe(recipe: &Value) -> Result<Value> {
    let object = recipe
        .as_object()
        .ok_or_else(|| RuntimeError::argument("A persistent address recipe is required."))?;
    let kind = object.get("kind").and_then(Value::as_str).unwrap_or("");
    if !matches!(
        kind,
        "ModuleOffset" | "PointerChain" | "Pattern" | "PatternPointerChain"
    ) {
        return Err(RuntimeError::argument(
            "Helpers require a persistent module, pointer, or pattern recipe.",
        ));
    }
    let module = recipe["module"].as_str().unwrap_or("");
    if module.trim().is_empty()
        || module.encode_utf16().count() > 1024
        || module.chars().any(char::is_control)
    {
        return Err(RuntimeError::argument(
            "The recipe needs a valid module name or path.",
        ));
    }
    let offsets = recipe["pointerOffsets"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("A pointer recipe needs 1–32 offsets."))?;
    if offsets.len() > 32 || kind == "PointerChain" && offsets.is_empty() {
        return Err(RuntimeError::argument(
            "A pointer recipe needs 1–32 offsets.",
        ));
    }
    if kind == "ModuleOffset" && recipe["offset"].as_i64().unwrap_or(0) < 0 {
        return Err(RuntimeError::argument(
            "A module offset must not be negative.",
        ));
    }
    let pattern = recipe["pattern"].as_str().unwrap_or("");
    if pattern.encode_utf16().count() > 16384 {
        return Err(RuntimeError::argument("The byte pattern is too long."));
    }
    let relative = recipe["patternRelative32"].as_bool().unwrap_or(false);
    if relative && kind != "PatternPointerChain" {
        return Err(RuntimeError::argument(
            "Relative addressing requires a pattern pointer recipe.",
        ));
    }
    if kind == "PatternPointerChain" && offsets.is_empty() && !relative {
        return Err(RuntimeError::argument(
            "A pattern pointer recipe needs offsets or a relative address.",
        ));
    }
    if matches!(kind, "Pattern" | "PatternPointerChain") {
        let parts: Vec<_> = pattern
            .split(' ')
            .map(str::trim)
            .filter(|part| !part.is_empty())
            .collect();
        if parts.is_empty()
            || parts.len() > 4096
            || parts.iter().all(|part| matches!(*part, "?" | "??"))
            || parts.iter().any(|part| {
                !matches!(*part, "?" | "??")
                    && (part.len() != 2 || !part.bytes().all(|byte| byte.is_ascii_hexdigit()))
            })
        {
            return Err(RuntimeError::argument(
                "Use a valid byte pattern with at least one concrete byte.",
            ));
        }
    }
    let mut result = recipe.clone();
    result["address"] = json!(0);
    result["sessionId"] = Value::Null;
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_u64_arithmetic_and_overflow() {
        let max = Number::parse("UInt64", "18446744073709551615").unwrap();
        assert_eq!(max.text(), "18446744073709551615");
        assert!(
            max.checked_add(Number::parse("UInt64", "1").unwrap())
                .is_err()
        );
    }
    #[test]
    fn rejects_nonfinite_and_out_of_range_values() {
        assert!(Number::parse("Float32", "3.5e38").is_err());
        assert!(Number::parse("Float64", "NaN").is_err());
        assert!(Number::parse("UInt8", "256").is_err());
    }
    #[test]
    fn persistent_recipe_cannot_keep_session_address() {
        let result=validate_recipe(&json!({"kind":"ModuleOffset","module":"fixture.exe","pointerOffsets":[],"offset":8,"address":12345,"sessionId":"stale"})).unwrap();
        assert_eq!(result["address"], 0);
        assert!(result["sessionId"].is_null());
    }
    #[test]
    fn rejects_unqualified_pattern_and_absolute_address() {
        assert!(
            validate_recipe(&json!({"kind":"Absolute","module":"fixture","pointerOffsets":[]}))
                .is_err()
        );
        assert!(
            validate_recipe(
                &json!({"kind":"Pattern","module":"fixture","pointerOffsets":[],"pattern":"?? ?"})
            )
            .is_err()
        );
    }
}
