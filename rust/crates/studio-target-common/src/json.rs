use crate::Result;
use serde::{
    Deserialize, Deserializer,
    de::{self, MapAccess, SeqAccess, Visitor},
};
use serde_json::{Map, Number, Value};
use std::{collections::HashSet, fmt};
struct Strict(Value);
struct Components(Value);
impl<'de> Deserialize<'de> for Components {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Self, D::Error> {
        struct ComponentVisitor;
        impl<'de> Visitor<'de> for ComponentVisitor {
            type Value = Components;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("case-sensitive component dictionary")
            }
            fn visit_unit<E: de::Error>(self) -> std::result::Result<Self::Value, E> {
                Ok(Components(Value::Null))
            }
            fn visit_map<A: MapAccess<'de>>(
                self,
                mut map: A,
            ) -> std::result::Result<Self::Value, A::Error> {
                let mut result = Map::new();
                while let Some(key) = map.next_key::<String>()? {
                    if result.contains_key(&key) {
                        return Err(de::Error::custom("Duplicate native runtime component key."));
                    }
                    result.insert(key, map.next_value::<Strict>()?.0);
                }
                Ok(Components(Value::Object(result)))
            }
        }
        deserializer.deserialize_any(ComponentVisitor)
    }
}
impl<'de> Deserialize<'de> for Strict {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Self, D::Error> {
        struct V;
        impl<'de> Visitor<'de> for V {
            type Value = Strict;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                write!(f, "bounded JSON")
            }
            fn visit_bool<E: de::Error>(self, v: bool) -> std::result::Result<Strict, E> {
                Ok(Strict(Value::Bool(v)))
            }
            fn visit_i64<E: de::Error>(self, v: i64) -> std::result::Result<Strict, E> {
                Ok(Strict(v.into()))
            }
            fn visit_u64<E: de::Error>(self, v: u64) -> std::result::Result<Strict, E> {
                Ok(Strict(v.into()))
            }
            fn visit_f64<E: de::Error>(self, v: f64) -> std::result::Result<Strict, E> {
                Number::from_f64(v)
                    .map(|n| Strict(Value::Number(n)))
                    .ok_or(E::custom("A finite JSON number is required"))
            }
            fn visit_str<E: de::Error>(self, v: &str) -> std::result::Result<Strict, E> {
                Ok(Strict(v.into()))
            }
            fn visit_string<E: de::Error>(self, v: String) -> std::result::Result<Strict, E> {
                Ok(Strict(v.into()))
            }
            fn visit_unit<E: de::Error>(self) -> std::result::Result<Strict, E> {
                Ok(Strict(Value::Null))
            }
            fn visit_none<E: de::Error>(self) -> std::result::Result<Strict, E> {
                Ok(Strict(Value::Null))
            }
            fn visit_seq<A: SeqAccess<'de>>(
                self,
                mut seq: A,
            ) -> std::result::Result<Strict, A::Error> {
                let mut values = Vec::new();
                while let Some(value) = seq.next_element::<Strict>()? {
                    values.push(value.0);
                }
                Ok(Strict(Value::Array(values)))
            }
            fn visit_map<A: MapAccess<'de>>(
                self,
                mut map: A,
            ) -> std::result::Result<Strict, A::Error> {
                let mut value = Map::new();
                let mut names = HashSet::new();
                while let Some(key) = map.next_key::<String>()? {
                    if !names.insert(key.to_lowercase()) {
                        return Err(de::Error::custom("Duplicate native runtime JSON property."));
                    }
                    let item = if key.eq_ignore_ascii_case("components") {
                        map.next_value::<Components>()?.0
                    } else {
                        map.next_value::<Strict>()?.0
                    };
                    value.insert(key, item);
                }
                Ok(Strict(Value::Object(value)))
            }
        }
        deserializer.deserialize_any(V)
    }
}
pub fn parse(bytes: &[u8], limit: usize) -> Result<Value> {
    if bytes.is_empty() || bytes.len() > limit {
        return Err("Native runtime JSON exceeds its size bound.".into());
    }
    let Strict(value) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    validate(&value, 0)?;
    Ok(value)
}
pub fn validate(value: &Value, depth: usize) -> Result<()> {
    if depth > 32 {
        return Err("Native runtime JSON nesting exceeds 32 levels.".into());
    }
    match value {
        Value::Array(a) => {
            for v in a {
                validate(v, depth + 1)?;
            }
        }
        Value::Object(m) => {
            for v in m.values() {
                validate(v, depth + 1)?;
            }
        }
        _ => {}
    }
    Ok(())
}
pub fn text<'a>(value: &'a Value, key: &str, limit: usize) -> Result<&'a str> {
    value
        .get(key)
        .and_then(Value::as_str)
        .filter(|s| s.len() <= limit && !s.contains('\0'))
        .ok_or_else(|| format!("Invalid native runtime text: {key}"))
}
pub fn integer(value: &Value, key: &str) -> Result<i64> {
    value
        .get(key)
        .and_then(Value::as_i64)
        .ok_or_else(|| format!("Invalid native runtime integer: {key}"))
}
pub fn serialize(value: &Value, limit: usize) -> Result<Vec<u8>> {
    validate(value, 0)?;
    let bytes = serde_json::to_vec(value).map_err(|e| e.to_string())?;
    if bytes.len() > limit {
        return Err("Native runtime response exceeds its size bound.".into());
    }
    Ok(bytes)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_ambiguous_properties_and_nested_payloads() {
        assert!(parse(br#"{"token":"a","Token":"b"}"#, 65536).is_err());
        assert!(parse(br#"{"request":{"id":1,"id":2}}"#, 65536).is_err());
        let deep = format!("{}0{}", "[".repeat(34), "]".repeat(34));
        assert!(parse(deep.as_bytes(), 65536).is_err());
        assert!(parse(r#"{"value":123,"text":"café"}"#.as_bytes(), 65536).is_ok());
        assert!(parse(br#"{"components":{"x":"1","X":"2"}}"#, 65536).is_ok());
        assert!(parse(br#"{"components":{"x":"1","x":"2"}}"#, 65536).is_err());
    }
}
