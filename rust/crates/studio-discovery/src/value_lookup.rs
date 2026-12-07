use serde_json::{Value, json};
use std::collections::{HashMap, HashSet};
#[derive(Clone, Default)]
pub struct ValueLookup {
    pub entries: Vec<Value>,
    enums: HashMap<String, Vec<(String, String)>>,
    field_enums: HashMap<(String, String, String, String), Option<String>>,
}
impl ValueLookup {
    pub fn new(catalog: &Value) -> Self {
        let mut this = Self::default();
        let types = catalog["types"]
            .as_array()
            .map(Vec::as_slice)
            .unwrap_or_default();
        let mut enums_by_assembly: HashMap<(String, String), Vec<String>> = HashMap::new();
        for ty in types.iter().filter(|t| t["isEnum"] == true) {
            this.enums
                .entry(s(ty, "fullName").into())
                .or_default()
                .push((s(ty, "module").into(), s(ty, "assembly").into()));
            enums_by_assembly
                .entry((s(ty, "assembly").into(), s(ty, "fullName").into()))
                .or_default()
                .push(s(ty, "module").into());
        }
        for ty in types {
            for f in array(ty, "fields") {
                if let Some(assembly) = f["fieldTypeAssembly"].as_str() {
                    let modules =
                        enums_by_assembly.get(&(assembly.into(), s(f, "fieldType").into()));
                    let context = modules.filter(|m| m.len() == 1).map(|m| m[0].clone());
                    let key = (
                        s(ty, "module").to_lowercase(),
                        s(ty, "fullName").into(),
                        s(f, "name").into(),
                        s(f, "fieldType").into(),
                    );
                    if let std::collections::hash_map::Entry::Vacant(entry) =
                        this.field_enums.entry(key.clone())
                    {
                        entry.insert(context);
                    } else {
                        this.field_enums.insert(key, None);
                    }
                }
                if f["isLiteral"] != true
                    || f["isStatic"] != true
                    || ty["isEnum"] != true
                        && !integral(s(f, "fieldType"))
                        && !this.enums.contains_key(s(f, "fieldType"))
                {
                    continue;
                }
                if let Some(value) = normalize_integer(s(f, "constantValue")) {
                    this.entries.push(json!({"module":ty["module"],"typeName":ty["fullName"],"name":f["name"],"displayName":display_name(s(f,"displayName")),"value":value,"isEnum":ty["isEnum"],"qualifiedName":format!("{}.{}",s(ty,"fullName"),s(f,"name"))}));
                }
            }
        }
        let mut seen = HashSet::new();
        this.entries.retain(|e| seen.insert(e.to_string()));
        this.entries.sort_by(|a, b| {
            s(a, "typeName")
                .cmp(s(b, "typeName"))
                .then_with(|| {
                    s(a, "module")
                        .to_lowercase()
                        .cmp(&s(b, "module").to_lowercase())
                })
                .then_with(|| integer_cmp(s(a, "value"), s(b, "value")))
                .then_with(|| s(a, "name").cmp(s(b, "name")))
        });
        this
    }
    pub fn search(&self, query: &str) -> Vec<Value> {
        let tokens: Vec<_> = query
            .split_whitespace()
            .map(|t| (t.to_lowercase(), normalize_integer(t)))
            .collect();
        self.entries
            .iter()
            .filter(|entry| {
                tokens.iter().all(|(word, number)| {
                    if let Some(n) = number {
                        return s(entry, "value") == n;
                    }
                    ["name", "typeName", "displayName", "module", "qualifiedName"]
                        .iter()
                        .any(|k| s(entry, k).to_lowercase().contains(word))
                })
            })
            .cloned()
            .collect()
    }
    pub fn meaning(&self, recipe: &Value, value: &Value) -> Value {
        let Some(value) = value.as_str().and_then(normalize_integer) else {
            return Value::Null;
        };
        let Some((module, ty, enumeration)) = self.context(recipe) else {
            return Value::Null;
        };
        let mut names = Vec::new();
        for e in &self.entries {
            if s(e, "module").eq_ignore_ascii_case(&module)
                && s(e, "typeName") == ty
                && s(e, "value") == value
                && (!enumeration || e["isEnum"] == true)
            {
                let name = s(e, "displayName").to_string();
                if !names.contains(&name) {
                    names.push(name);
                }
            }
        }
        if names.is_empty() {
            Value::Null
        } else {
            json!(names.join(" / "))
        }
    }
    fn enum_module(&self, name: &str, module: Option<&str>) -> Option<String> {
        let values = self.enums.get(name)?;
        let matches: Vec<_> = values
            .iter()
            .filter(|(m, _)| module.is_none_or(|expected| m.eq_ignore_ascii_case(expected)))
            .collect();
        if matches.len() == 1 {
            Some(matches[0].0.clone())
        } else {
            None
        }
    }
    fn field_enum(&self, field: &Value, name: &str) -> Option<(String, String, bool)> {
        let key = (
            s(field, "declaringModule").to_lowercase(),
            s(field, "declaringType").into(),
            s(field, "name").into(),
            name.into(),
        );
        let module = match self.field_enums.get(&key) {
            Some(context) => context.clone(),
            None => self.enum_module(name, None),
        }?;
        Some((module, name.into(), true))
    }
    fn context(&self, input: &Value) -> Option<(String, String, bool)> {
        if input.get("fieldPath").is_some() {
            if input["isBoolean"] == true || s(input, "valueKind").starts_with("Float") {
                return None;
            }
            let field=array(input,"fieldPath").last().cloned().unwrap_or_else(||json!({"declaringModule":input["module"],"declaringType":input["typeName"],"name":input["staticField"],"fieldType":input["staticFieldType"]}));
            let enum_name = s(input, "enumTypeName");
            if field.get("kind").is_some() && field["kind"] != "Field" {
                if enum_name.is_empty() {
                    return None;
                }
                return Some((
                    self.enum_module(enum_name, field["elementModule"].as_str())?,
                    enum_name.into(),
                    true,
                ));
            }
            if !enum_name.is_empty() {
                return self.field_enum(&field, enum_name);
            }
            return self.context(&field);
        }
        if input.get("field").is_some() {
            let field = &input["field"];
            if let Some(module) = input["enumModule"].as_str() {
                let name = s(field, "fieldType");
                return Some((self.enum_module(name, Some(module))?, name.into(), true));
            }
            return self.context(field);
        }
        if input.get("kind").is_some() && input["kind"] != "Field" {
            return None;
        }
        let name = s(input, "fieldType");
        if self.enums.contains_key(name) {
            return self.field_enum(input, name);
        }
        if !integral(name) {
            return None;
        }
        let ty = match (s(input, "declaringType"), s(input, "name")) {
            ("Terraria.Item", "type" | "netID") => "Terraria.ID.ItemID",
            ("Terraria.NPC", "type" | "netID") => "Terraria.ID.NPCID",
            ("Terraria.Projectile", "type") => "Terraria.ID.ProjectileID",
            ("Terraria.Tile", "type" | "TileType") => "Terraria.ID.TileID",
            ("Terraria.Tile", "wall" | "WallType") => "Terraria.ID.WallID",
            _ => return None,
        };
        let module = s(input, "declaringModule");
        if self
            .entries
            .iter()
            .any(|e| s(e, "module").eq_ignore_ascii_case(module) && s(e, "typeName") == ty)
        {
            Some((module.into(), ty.into(), false))
        } else {
            None
        }
    }
}
pub fn normalize_integer(text: &str) -> Option<String> {
    if text.trim().is_empty() || text.encode_utf16().count() > 256 {
        return None;
    }
    let text = text.trim();
    let negative = text.starts_with('-');
    let text = text.strip_prefix(['+', '-']).unwrap_or(text);
    let (radix, digits) = if text.to_ascii_lowercase().starts_with("0x") {
        (16, &text[2..])
    } else if text.to_ascii_lowercase().starts_with("0b") {
        (2, &text[2..])
    } else {
        (10, text)
    };
    if digits.is_empty() || digits.ends_with('_') || radix == 10 && digits.starts_with('_') {
        return None;
    }
    let digits = digits.replace('_', "");
    if digits.is_empty() || digits.len() > 100 {
        return None;
    }
    let mut magnitude = vec![0u32];
    for c in digits.chars() {
        if !c.is_ascii() {
            return None;
        }
        let digit = c.to_digit(radix)?;
        let mut carry = digit;
        for n in &mut magnitude {
            let value = *n * radix + carry;
            *n = value % 10;
            carry = value / 10;
        }
        while carry > 0 {
            magnitude.push(carry % 10);
            carry /= 10;
        }
    }
    while magnitude.len() > 1 && magnitude.last() == Some(&0) {
        magnitude.pop();
    }
    let mut result = String::new();
    if negative && magnitude != [0] {
        result.push('-');
    }
    for n in magnitude.iter().rev() {
        result.push(char::from(b'0' + *n as u8));
    }
    Some(result)
}
fn integer_cmp(a: &str, b: &str) -> std::cmp::Ordering {
    let negative_a = a.starts_with('-');
    let negative_b = b.starts_with('-');
    if negative_a != negative_b {
        return negative_b.cmp(&negative_a);
    }
    let order = a.len().cmp(&b.len()).then_with(|| a.cmp(b));
    if negative_a { order.reverse() } else { order }
}
fn integral(s: &str) -> bool {
    matches!(
        s,
        "System.SByte"
            | "System.Byte"
            | "System.Int16"
            | "System.UInt16"
            | "System.Int32"
            | "System.UInt32"
            | "System.Int64"
            | "System.UInt64"
    )
}
fn display_name(name: &str) -> String {
    let chars: Vec<_> = name.chars().collect();
    let mut result = String::new();
    for (i, c) in chars.iter().enumerate() {
        if *c == '_' {
            if !result.ends_with(' ') {
                result.push(' ');
            }
            continue;
        }
        if i > 0
            && c.is_ascii_uppercase()
            && (chars[i - 1].is_ascii_lowercase()
                || chars[i - 1].is_ascii_digit()
                || chars[i - 1].is_ascii_uppercase()
                    && chars.get(i + 1).is_some_and(char::is_ascii_lowercase))
        {
            result.push(' ');
        }
        result.push(*c);
    }
    result.trim().into()
}
fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v[k].as_str().unwrap_or_default()
}
fn array<'a>(v: &'a Value, k: &str) -> &'a [Value] {
    v[k].as_array().map(Vec::as_slice).unwrap_or_default()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn arbitrary_integral_search_numbers_keep_full_precision() {
        assert_eq!(
            normalize_integer("0xFFFF_FFFF_FFFF_FFFF"),
            Some("18446744073709551615".into())
        );
        assert_eq!(normalize_integer("-0b101"), Some("-5".into()));
        assert_eq!(normalize_integer("1_000"), Some("1000".into()));
        assert!(normalize_integer("0x_").is_none());
        assert_eq!(display_name("NPCType_ID"), "NPC Type ID");
    }
}
