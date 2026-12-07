use serde_json::{Value, json};
use std::collections::HashSet;

pub type Result<T> = std::result::Result<T, String>;
pub fn s<'a>(v: &'a Value, key: &str) -> &'a str {
    v.get(key).and_then(Value::as_str).unwrap_or("")
}
pub fn b(v: &Value, key: &str) -> bool {
    v.get(key).and_then(Value::as_bool).unwrap_or(false)
}
pub fn n(v: &Value, key: &str) -> i64 {
    v.get(key).and_then(Value::as_i64).unwrap_or(0)
}
pub fn a<'a>(v: &'a Value, key: &str) -> &'a [Value] {
    v.get(key)
        .and_then(Value::as_array)
        .map(Vec::as_slice)
        .unwrap_or(&[])
}
pub fn string(v: &Value) -> &str {
    v.as_str().unwrap_or("")
}
pub fn short(name: &str) -> &str {
    name.rsplit(['.', '+']).next().unwrap_or(name)
}
pub fn file_name(name: &str) -> &str {
    name.rsplit(['/', '\\']).next().unwrap_or(name)
}
pub fn identifier(value: &str, fallback: &str) -> String {
    let mut name = String::new();
    let mut upper = true;
    for c in value.chars() {
        if !c.is_ascii_alphanumeric() {
            upper = true;
            continue;
        }
        name.push(if upper { c.to_ascii_uppercase() } else { c });
        upper = false;
    }
    if name.is_empty() {
        name = fallback.into();
    }
    if name.starts_with(|c: char| c.is_ascii_digit()) {
        name.insert_str(0, "Game");
    }
    name.truncate(48);
    name
}
pub fn identifier_recipe(value: &str, fallback: &str) -> String {
    let mut name = value
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '_' {
                c
            } else {
                '_'
            }
        })
        .collect::<String>()
        .trim_matches('_')
        .to_string();
    if name.is_empty() {
        name = fallback.into();
    }
    if name.starts_with(|c: char| c.is_ascii_digit()) || keyword(&name) {
        name.insert_str(0, "Game_");
    }
    name.truncate(60);
    name
}
pub fn keyword(name: &str) -> bool {
    matches!(
        name,
        "abstract"
            | "as"
            | "base"
            | "bool"
            | "break"
            | "byte"
            | "case"
            | "catch"
            | "char"
            | "checked"
            | "class"
            | "const"
            | "continue"
            | "decimal"
            | "default"
            | "delegate"
            | "do"
            | "double"
            | "else"
            | "enum"
            | "event"
            | "explicit"
            | "extern"
            | "false"
            | "finally"
            | "fixed"
            | "float"
            | "for"
            | "foreach"
            | "goto"
            | "if"
            | "implicit"
            | "in"
            | "int"
            | "interface"
            | "internal"
            | "is"
            | "lock"
            | "long"
            | "namespace"
            | "new"
            | "null"
            | "object"
            | "operator"
            | "out"
            | "override"
            | "params"
            | "private"
            | "protected"
            | "public"
            | "readonly"
            | "ref"
            | "return"
            | "sbyte"
            | "sealed"
            | "short"
            | "sizeof"
            | "stackalloc"
            | "static"
            | "string"
            | "struct"
            | "switch"
            | "this"
            | "throw"
            | "true"
            | "try"
            | "typeof"
            | "uint"
            | "ulong"
            | "unchecked"
            | "unsafe"
            | "ushort"
            | "using"
            | "virtual"
            | "void"
            | "volatile"
            | "while"
    )
}
pub fn property_name(raw: &str) -> Option<String> {
    let raw = raw
        .strip_prefix('<')
        .and_then(|n| n.strip_suffix(">k__BackingField"))
        .unwrap_or(raw);
    if raw.is_empty()
        || !raw.starts_with(|c: char| c == '_' || c.is_alphabetic())
        || !raw.chars().all(|c| c == '_' || c.is_alphanumeric())
    {
        return None;
    }
    Some(if keyword(raw) {
        format!("@{raw}")
    } else {
        raw.into()
    })
}
pub fn unique(names: &mut HashSet<String>, stem: &str, property: bool) -> String {
    let bare = stem.trim_start_matches('@');
    for suffix in 1..=1_000_001 {
        let candidate = if suffix == 1 {
            bare.into()
        } else {
            format!("{bare}{suffix}")
        };
        if property
            && (names.contains(&format!("get_{candidate}"))
                || names.contains(&format!("set_{candidate}")))
        {
            continue;
        }
        if !names.insert(candidate.clone()) {
            continue;
        }
        if property {
            names.insert(format!("get_{candidate}"));
            names.insert(format!("set_{candidate}"));
        }
        return if suffix == 1 { stem.into() } else { candidate };
    }
    unreachable!("bounded members")
}
pub fn reserved(class: &str) -> HashSet<String> {
    [
        class,
        "_api",
        "Equals",
        "GetType",
        "ToString",
        "GetHashCode",
    ]
    .into_iter()
    .map(str::to_string)
    .collect()
}
pub fn scalar(name: &str) -> Option<(&'static str, &'static str, bool)> {
    Some(match name {
        "System.Boolean" => ("bool", "UInt8", true),
        "System.SByte" => ("sbyte", "Int8", false),
        "System.Byte" => ("byte", "UInt8", false),
        "System.Int16" => ("short", "Int16", false),
        "System.UInt16" => ("ushort", "UInt16", false),
        "System.Int32" => ("int", "Int32", false),
        "System.UInt32" => ("uint", "UInt32", false),
        "System.Int64" => ("long", "Int64", false),
        "System.UInt64" => ("ulong", "UInt64", false),
        "System.Single" => ("float", "Float32", false),
        "System.Double" => ("double", "Float64", false),
        _ => return None,
    })
}
pub fn value_type(kind: &str, boolean: bool) -> Result<&'static str> {
    if boolean {
        return Ok("bool");
    }
    Ok(match kind {
        "Int8" => "sbyte",
        "UInt8" => "byte",
        "Int16" => "short",
        "UInt16" => "ushort",
        "Int32" => "int",
        "UInt32" => "uint",
        "Int64" => "long",
        "UInt64" => "ulong",
        "Float32" => "float",
        "Float64" => "double",
        _ => return Err(format!("Unsupported numeric kind {kind}")),
    })
}
pub fn sig(name: &str) -> Value {
    json!(match name {
        "void" | "System.Void" => "void",
        "bool" | "System.Boolean" => "bool",
        "sbyte" | "System.SByte" => "i1",
        "byte" | "System.Byte" => "u1",
        "short" | "System.Int16" => "i2",
        "ushort" | "System.UInt16" => "u2",
        "int" | "System.Int32" => "i4",
        "uint" | "System.UInt32" => "u4",
        "long" | "System.Int64" => "i8",
        "ulong" | "System.UInt64" => "u8",
        "float" | "System.Single" => "r4",
        "double" | "System.Double" => "r8",
        "string" | "System.String" => "string",
        "object" | "System.Object" => "object",
        other => other.trim_start_matches('@'),
    })
}
pub fn csharp_literal(value: &str) -> String {
    serde_json::to_string(value).expect("string JSON")
}
pub fn dotnet_json(value: &Value) -> String {
    // Match System.Text.Json's default encoder, including embedded quotes and
    // UTF-16 surrogate pairs. Preserve insertion order of object properties.
    fn quote(value: &str) -> String {
        let mut out = String::from("\"");
        for c in value.chars() {
            match c {
                '\\' => out.push_str("\\\\"),
                '\n' => out.push_str("\\n"),
                '\r' => out.push_str("\\r"),
                '\t' => out.push_str("\\t"),
                '\u{8}' => out.push_str("\\b"),
                '\u{c}' => out.push_str("\\f"),
                c if !((' '..='~').contains(&c))
                    || matches!(c, '"' | '<' | '>' | '&' | '\'' | '+' | '`') =>
                {
                    let mut units = [0; 2];
                    for unit in c.encode_utf16(&mut units) {
                        out.push_str(&format!("\\u{unit:04X}"));
                    }
                }
                _ => out.push(c),
            }
        }
        out.push('"');
        out
    }
    match value {
        Value::String(text) => quote(text),
        Value::Array(values) => format!(
            "[{}]",
            values.iter().map(dotnet_json).collect::<Vec<_>>().join(",")
        ),
        Value::Object(fields) => format!(
            "{{{}}}",
            fields
                .iter()
                .map(|(key, value)| format!("{}:{}", quote(key), dotnet_json(value)))
                .collect::<Vec<_>>()
                .join(",")
        ),
        _ => value.to_string(),
    }
}
pub fn member_index(
    ty: &str,
    name: &str,
    signature: &str,
    availability: (bool, &str),
    module: &str,
    token: i64,
    kind: &str,
) -> Value {
    let (available, reason) = availability;
    json!({"type":ty,"member":name,"signature":signature,"available":available,"reason":reason,"module":module,"metadataToken":token,"kind":kind})
}
