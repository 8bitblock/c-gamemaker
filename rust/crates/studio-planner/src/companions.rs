use crate::util::*;
use serde_json::{Value, json};
use std::collections::HashMap;

fn xml(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}
pub fn artifacts(response: &Value) -> Result<Value> {
    let plan = &response["plan"];
    let assembly = &response["assemblyPlan"];
    let mut types = HashMap::new();
    for t in a(assembly, "typeRefs").iter().chain(a(assembly, "types")) {
        types.insert(
            s(t, "id").to_string(),
            format!(
                "{}{}{}",
                s(t, "namespace"),
                if s(t, "namespace").is_empty() {
                    ""
                } else {
                    "."
                },
                s(t, "name")
            ),
        );
    }
    fn ty(value: &Value, names: &HashMap<String, String>) -> String {
        if let Some(value) = value.as_str() {
            if let Some(inner) = value.strip_suffix('&') {
                return format!("{}@", ty(&json!(inner), names));
            }
            if let Some(inner) = value.strip_suffix("[]") {
                return format!("{}[]", ty(&json!(inner), names));
            }
            if let Some(n) = value.strip_prefix("!!") {
                return format!("``{n}");
            }
            if let Some(n) = value.strip_prefix('!') {
                return format!("`{n}");
            }
            return match value {
                "void" => "System.Void",
                "bool" => "System.Boolean",
                "i1" => "System.SByte",
                "u1" => "System.Byte",
                "i2" => "System.Int16",
                "u2" => "System.UInt16",
                "i4" => "System.Int32",
                "u4" => "System.UInt32",
                "i8" => "System.Int64",
                "u8" => "System.UInt64",
                "r4" => "System.Single",
                "r8" => "System.Double",
                "string" => "System.String",
                "object" => "System.Object",
                other => names.get(other).map(String::as_str).unwrap_or(other),
            }
            .into();
        }
        if value.get("modifier").is_some() {
            return ty(&value["type"], names);
        }
        let base = ty(&value["generic"], names);
        format!(
            "{}{{{}}}",
            base.split('`').next().unwrap_or(&base),
            a(value, "args")
                .iter()
                .map(|v| ty(v, names))
                .collect::<Vec<_>>()
                .join(",")
        )
    }
    let mut documentation = format!(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<doc><assembly><name>{}</name></assembly><members>\n",
        xml(s(assembly, "assemblyName"))
    );
    let index: Vec<Value> = serde_json::from_str(s(plan, "memberIndexJson")).unwrap_or_default();
    for t in a(assembly, "types") {
        let owner = ty(&t["id"], &types);
        documentation.push_str(&format!("<member name=\"T:{}\"><summary>Typed helper facade for {}. Operations use the current trainer broker and preserve runtime validation.</summary></member>\n",xml(&owner),xml(if s(plan,"gameName").is_empty(){s(t,"name")}else{s(plan,"gameName")})));
        for property in a(t, "properties") {
            let name = s(property, "name");
            let detail=index.iter().find(|r|s(r,"helperSignature").contains(&format!(".{name} "))).map(|r|s(r,"reason")).filter(|v|!v.is_empty()).unwrap_or("Resolves this named value through the current helper runtime. Read-back and target checks remain enforced.");
            documentation.push_str(&format!(
                "<member name=\"P:{}.{}\"><summary>{}</summary></member>\n",
                xml(&owner),
                xml(name),
                xml(detail)
            ));
        }
        for method in a(t, "methods") {
            let name = s(method, "name");
            if name.starts_with("get_") || name.starts_with("set_") {
                continue;
            }
            let name = if name == ".ctor" { "#ctor" } else { name };
            let parameters = a(method, "parameters");
            let generic = a(method, "genericParameters");
            let identifier = format!(
                "M:{}.{}{}{}",
                owner,
                name,
                if generic.is_empty() {
                    String::new()
                } else {
                    format!("``{}", generic.len())
                },
                if parameters.is_empty() {
                    String::new()
                } else {
                    format!(
                        "({})",
                        parameters
                            .iter()
                            .map(|p| ty(&p["type"], &types))
                            .collect::<Vec<_>>()
                            .join(",")
                    )
                }
            );
            let detail = if name == "#ctor" {
                "Connects this helper to the current script API."
            } else if name.starts_with("Read") {
                "Reads the current named value through the attached trainer session."
            } else if name.starts_with("Set") || name.starts_with("Write") {
                "Applies an explicit validated write and preserves the runtime's read-back checks."
            } else if name.starts_with("Freeze") {
                "Repeats the validated value until cancellation or the script deadline."
            } else {
                "Invokes this typed helper operation through its configured runtime."
            };
            documentation.push_str(&format!(
                "<member name=\"{}\"><summary>{}</summary></member>\n",
                xml(&identifier),
                xml(detail)
            ));
        }
    }
    documentation.push_str("</members></doc>\n");
    let readme = if !s(plan, "readmeOverride").is_empty() {
        s(plan, "readmeOverride").to_string()
    } else {
        format!(
            "{} helper\n\nEntry point: new {}Game(Api).\n{}\n\n{}\n\nGenerated offline by Rust metadata planning and the Rust PE/CLI emitter. The .cs reference companion is rendered from the same instruction plan. The .il source and portable PDB map the actual emitted methods. No game source or game PDB files were needed.\n",
            s(plan, "gameName"),
            s(plan, "prefix"),
            s(plan, "accessInstructions"),
            a(plan, "notes")
                .iter()
                .map(string)
                .collect::<Vec<_>>()
                .join("\n")
        )
    };
    Ok(
        json!({"xmlDocumentation":documentation,"readme":readme,"example":s(plan,"starterOverride")}),
    )
}
