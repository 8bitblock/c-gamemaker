use crate::{Result, RuntimeError, asset_io as io};
use serde::Deserializer as _;
use serde::de::{IgnoredAny, MapAccess, Visitor};
use serde_json::Value;
use std::{collections::HashSet, io::Read, path::Path};
pub const TERRARIA: &str = "960A03BFF6050CF7BE16DFC1A7B19E10FC2C4F8F835A6A3B135A50DD9E6BA2F3";
pub const BAROTRAUMA: [&str; 2] = [
    "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756",
    "4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5",
];
fn bounded(value: &Value, max: usize) -> bool {
    value.as_str().is_some_and(|text| {
        !text.trim().is_empty()
            && text.encode_utf16().count() <= max
            && !text.chars().any(char::is_control)
    })
}
pub fn member_id(member: &Value) -> Result<String> {
    let args = member["parameterTypes"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Runtime member parameter types are required."))?;
    let value = format!(
        "{}\n{}\n{}\n{}\n{}\n{}\n{}\n{}\n{}",
        io::text(member, "module"),
        io::text(member, "declaringType"),
        io::text(member, "name"),
        io::text(member, "kind"),
        if member["isStatic"] == true {
            "True"
        } else {
            "False"
        },
        if member["isReadOnly"] == true {
            "True"
        } else {
            "False"
        },
        io::text(member, "valueType"),
        args.iter()
            .map(|arg| arg.as_str().unwrap_or(""))
            .collect::<Vec<_>>()
            .join("\n"),
        member["metadataToken"].as_i64().unwrap_or(0)
    );
    Ok(io::hash(value.as_bytes()))
}
pub fn binding_id(catalog: &Value) -> Result<String> {
    let mut modules = catalog["modules"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Runtime modules are required."))?
        .iter()
        .collect::<Vec<_>>();
    modules.sort_by(|a, b| io::text(a, "relativePath").cmp(io::text(b, "relativePath")));
    let mut members = catalog["members"]
        .as_array()
        .ok_or_else(|| RuntimeError::argument("Runtime members are required."))?
        .iter()
        .collect::<Vec<_>>();
    members.sort_by(|a, b| io::text(a, "id").cmp(io::text(b, "id")));
    let signatures = members
        .into_iter()
        .map(member_id)
        .collect::<Result<Vec<_>>>()?
        .join("\n");
    let identity = format!(
        "1\n{}\n{}\n{}",
        io::text(catalog, "runtime"),
        modules
            .into_iter()
            .map(|module| format!(
                "{}|{}",
                io::text(module, "relativePath"),
                io::text(module, "sha256").to_ascii_uppercase()
            ))
            .collect::<Vec<_>>()
            .join("\n"),
        signatures
    );
    Ok(io::hash(identity.as_bytes()))
}
pub fn validate(catalog: &Value) -> Result<()> {
    let modules = catalog["modules"].as_array();
    let members = catalog["members"].as_array();
    let runtime = io::text(catalog, "runtime");
    if catalog["protocol"] != 1
        || !matches!(
            runtime,
            "UnityMono" | "UnityIl2Cpp" | "Barotrauma" | "ClrFramework"
        )
        || modules.is_none_or(|modules| modules.is_empty() || modules.len() > 128)
        || members.is_none_or(|members| members.len() > 250_000)
        || !io::valid_hash(io::text(catalog, "bindingId"))
    {
        return Err(RuntimeError::argument(
            "The helper runtime catalog is invalid or unsupported.",
        ));
    }
    let mut paths = HashSet::new();
    for module in modules.unwrap() {
        if !io::relative(io::text(module, "relativePath"))
            || !io::valid_hash(io::text(module, "sha256"))
            || !paths.insert(io::text(module, "relativePath").to_lowercase())
        {
            return Err(RuntimeError::argument(
                "Runtime modules require distinct relative paths and SHA-256 hashes.",
            ));
        }
    }
    let mut ids = HashSet::new();
    for member in members.unwrap() {
        if !bounded(&member["module"], 256)
            || io::text(member, "module").contains(['/', '\\', ':'])
            || !bounded(&member["declaringType"], 2048)
            || !bounded(&member["name"], 512)
            || !bounded(&member["valueType"], 4096)
            || !matches!(member["kind"].as_str(), Some("Field" | "Method"))
            || member["parameterTypes"].as_array().is_none_or(|args| {
                args.len() > 16
                    || member["kind"] == "Field" && !args.is_empty()
                    || args.iter().any(|arg| !bounded(arg, 4096))
            })
            || member["id"] != member_id(member)?
            || !ids.insert(io::text(member, "id"))
        {
            return Err(RuntimeError::argument(
                "The helper runtime catalog contains an invalid or duplicate member signature.",
            ));
        }
    }
    if !io::text(catalog, "bindingId").eq_ignore_ascii_case(&binding_id(catalog)?) {
        return Err(RuntimeError::argument(
            "The helper runtime catalog hash does not match its contents.",
        ));
    }
    if runtime == "Barotrauma"
        && !modules.unwrap().iter().any(|module| {
            io::text(module, "relativePath").eq_ignore_ascii_case("Barotrauma.dll")
                && BAROTRAUMA
                    .iter()
                    .any(|hash| hash.eq_ignore_ascii_case(io::text(module, "sha256")))
        })
    {
        return Err(RuntimeError::argument(
            "The Barotrauma provider requires an exactly verified 1.13.4.0 or 1.13.5.0 assembly.",
        ));
    }
    if runtime == "ClrFramework"
        && !modules.unwrap().iter().any(|module| {
            io::text(module, "relativePath").eq_ignore_ascii_case("Terraria.exe")
                && io::text(module, "sha256").eq_ignore_ascii_case(TERRARIA)
        })
    {
        return Err(RuntimeError::argument(
            "The .NET Framework provider requires the verified Terraria 1.4.5.8 executable.",
        ));
    }
    Ok(())
}
pub fn load(assets: &Value, binding: &str) -> Result<Value> {
    if !io::valid_hash(binding) {
        return Err(RuntimeError::argument("Choose a valid runtime binding."));
    }
    let mut failure = None;
    for file in assets["files"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|file| {
            io::text(file, "relativePath")
                .to_ascii_lowercase()
                .ends_with(".runtime.json")
        })
    {
        let path = Path::new(io::text(file, "storedPath"));
        let selected = (|| -> Result<bool> {
            let mut input = io::open(path)?;
            let mut prefix = Vec::new();
            input
                .by_ref()
                .take(16_384)
                .read_to_end(&mut prefix)
                .map_err(io::error)?;
            let selected = serde_json::Deserializer::from_slice(&prefix)
                .deserialize_map(BindingPrefix)
                .map_err(io::error)?;
            Ok(selected.eq_ignore_ascii_case(binding))
        })();
        if selected != Ok(true) {
            continue;
        }
        match (|| {
            io::project_file(file)?;
            let catalog = io::json(path, io::MAX_FILE)?;
            validate(&catalog)?;
            if !io::text(&catalog, "bindingId").eq_ignore_ascii_case(binding) {
                return Err(RuntimeError::invalid(
                    "The runtime catalog identity changed.",
                ));
            }
            Ok(catalog)
        })() {
            Ok(catalog) => return Ok(catalog),
            Err(error) => failure = Some(error.message),
        }
    }
    Err(RuntimeError::invalid(
        failure
            .map(|message| {
                format!("The selected helper runtime catalog changed or is unreadable: {message}")
            })
            .unwrap_or_else(|| {
                "The script does not include this helper runtime's verified catalog.".into()
            }),
    ))
}
struct BindingPrefix;
impl<'de> Visitor<'de> for BindingPrefix {
    type Value = String;
    fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        f.write_str("a runtime catalog with an early binding identity")
    }
    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> std::result::Result<String, A::Error> {
        while let Some(key) = map.next_key::<String>()? {
            if key == "bindingId" {
                return map.next_value();
            }
            map.next_value::<IgnoredAny>()?;
        }
        Ok(String::new())
    }
}
pub fn verify_target(catalog: &Value, executable: &Path) -> Result<()> {
    validate(catalog)?;
    let executable = io::absolute(executable)?;
    let root = executable
        .parent()
        .ok_or_else(|| RuntimeError::argument("The game executable has no directory."))?;
    for module in catalog["modules"].as_array().unwrap() {
        let path = io::asset(root, io::text(module, "relativePath"))?;
        if !io::file_hash(&path, u64::MAX)?.eq_ignore_ascii_case(io::text(module, "sha256")) {
            return Err(RuntimeError::invalid(format!(
                "A helper runtime input changed: {}. Regenerate the helper and review Runtime setup.",
                io::text(module, "relativePath")
            )));
        }
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn catalog_identity_covers_signatures_and_rejects_mutations() {
        let mut member = json!({"module":"Fixture.dll","declaringType":"Game.Player","name":"Health","kind":"Field","isStatic":false,"isReadOnly":false,"valueType":"System.Int32","parameterTypes":[],"metadataToken":0x04000001});
        member["id"] = json!(member_id(&member).unwrap());
        let mut catalog = json!({"protocol":1,"runtime":"UnityMono","modules":[{"relativePath":"Fixture.dll","sha256":"A".repeat(64)}],"members":[member]});
        catalog["bindingId"] = json!(binding_id(&catalog).unwrap());
        validate(&catalog).unwrap();
        catalog["members"][0]["isReadOnly"] = json!(true);
        assert!(validate(&catalog).is_err());
    }
}
