//! Game metadata -> supported typed API -> managed assembly IR, entirely in Rust.
mod adapter_build;
pub mod adapters;
mod assets;
pub mod authoring;
mod build_tools;
mod companions;
mod compiler;
mod composer;
mod declarations;
mod direct;
pub mod inputs;
mod ir;
mod native;
mod recipe;
mod runtime;
mod runtime_ir;
pub mod services;
mod source;
mod unity;
mod util;

pub use companions::artifacts as artifact_companions;
use serde_json::{Value, json};
use util::*;
pub use util::{Result, dotnet_json};

pub fn plan(request: &Value) -> Result<Value> {
    if n(request, "schemaVersion") != 1 {
        return Err("Unsupported planner request schema".into());
    }
    let mut result = match s(request, "operation") {
        "service" => services::invoke(s(request, "method"), &request["parameters"]),
        "companions" => companions::artifacts(&request["response"]),
        "runtime" => runtime::plan(request),
        "native" => native::general(request),
        "qualifiedNative" => native::qualified(request),
        "direct" => {
            let mut plan = direct::plan(&request["catalog"], s(request, "gameName"))?;
            let assembly = direct::assembly(&plan)?;
            let reference = source::render(&assembly)?;
            let prefix = s(&plan, "prefix");
            let starter = format!(
                "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\n{}\n// Start coding here. Type game. to explore fields and collections.\n",
                if plan["player"].is_null() {
                    ""
                } else {
                    "var me = game.Player;\n"
                }
            );
            plan["sourceOverride"] = json!(reference);
            plan["starterOverride"] = json!(starter);
            Ok(json!({"plan":plan,"assemblyPlan":assembly,"referenceSource":reference}))
        }
        "directIr" => {
            let assembly = direct::assembly(&request["plan"])?;
            let reference = source::render(&assembly)?;
            Ok(json!({"assemblyPlan":assembly,"referenceSource":reference}))
        }
        "validateRecipe" => {
            recipe::validate(&request["definition"])?;
            Ok(json!({"valid":true}))
        }
        "managedDefinition" => Ok(
            json!({"definition":recipe::managed_definition(a(request,"candidates"),s(request,"className"))?}),
        ),
        "recipeInvocation" => Ok(json!({"invocation":recipe::invocation(request)?})),
        "recipe" => {
            let definitions = if request.get("definitions").is_some() {
                a(request, "definitions").to_vec()
            } else {
                vec![request["definition"].clone()]
            };
            if definitions.is_empty() {
                return Err("Choose at least one helper definition".into());
            }
            let name = if s(request, "assemblyName").is_empty() {
                s(&definitions[0], "className")
            } else {
                s(request, "assemblyName")
            };
            let assembly = recipe::assembly(
                name,
                &definitions,
                request
                    .get("includeGenericMethods")
                    .and_then(Value::as_bool)
                    .unwrap_or(true),
            )?;
            let reference = source::render(&assembly)?;
            Ok(
                json!({"assemblyPlan":assembly,"referenceSource":reference,"definitions":definitions}),
            )
        }
        "managedLibrary" => {
            let definitions = recipe::managed_definitions(&request["catalog"])?;
            let stem = identifier_recipe(s(request, "gameName"), "Game");
            let name = format!("{}ManagedApi", &stem[..stem.len().min(48)]);
            let assembly = recipe::assembly(&name, &definitions, false)?;
            let reference = source::render(&assembly)?;
            let sources: Result<Vec<String>> = definitions
                .iter()
                .map(|d| {
                    source::render(&recipe::assembly(
                        s(d, "className"),
                        std::slice::from_ref(d),
                        false,
                    )?)
                })
                .collect();
            let example = format!(
                "// No game operations run until you invoke a method.\n{}",
                definitions
                    .iter()
                    .enumerate()
                    .map(|(i, d)| format!(
                        "var group{} = new {}(Api); // group{}.Read{}();\n",
                        i + 1,
                        s(d, "className"),
                        i + 1,
                        s(&a(d, "fields")[0], "name")
                    ))
                    .collect::<String>()
            );
            let readme = format!(
                "{} metadata-discovered values in {} helper classes.\nNo game source or PDB files were read. Names and declared types come from compiled assemblies.\nThe Rust planner creates typed source and CIL; the Rust emitter writes the managed DLL. Fields and bounds resolve again in each atomic operation. Read-only fields omit mutations; Boolean methods use bool; enum values retain their exact underlying numeric type. InspectAll reports unavailable values individually. Collection templates require an explicit slot or unique key. A broad catalog does not establish gameplay semantics or coordinated multi-field actions.\n",
                a(&request["catalog"], "candidates").len(),
                definitions.len()
            );
            Ok(
                json!({"assemblyPlan":assembly,"referenceSource":reference,"definitions":definitions,"assemblyName":name,"sources":sources?,"example":example,"readme":readme,"values":a(&request["catalog"],"candidates").len(),"classes":definitions.len()}),
            )
        }
        operation => Err(format!("Unsupported planner operation {operation}")),
    }?;
    if result.get("plan").is_some() && result.get("assemblyPlan").is_some() {
        let companions = companions::artifacts(&result)?;
        for (key, value) in companions.as_object().unwrap() {
            result[key] = value.clone();
        }
    }
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn system_text_json_escaping_matches_verified_encoder() {
        assert_eq!(
            dotnet_json(&json!({"value":"\"'<>&+`é中🎮\n"})),
            "{\"value\":\"\\u0022\\u0027\\u003C\\u003E\\u0026\\u002B\\u0060\\u00E9\\u4E2D\\uD83C\\uDFAE\\n\"}"
        );
    }
    #[test]
    fn pure_recipe_plan_contains_typed_methods_and_broker_calls() {
        let definition = json!({"id":"00000001-0000-0000-0000-000000000001","className":"Probe","fields":[{"id":"00000001-0000-0000-0000-000000000002","name":"Money","valueKind":"Int32","recipe":{"kind":"ModuleOffset","module":"Game.exe","offset":1,"pointerOffsets":[]},"minimum":"0","maximum":"100"}]});
        let result =
            plan(&json!({"schemaVersion":1,"operation":"recipe","definition":definition})).unwrap();
        let methods = a(&result["assemblyPlan"]["types"][0], "methods");
        assert!(
            methods
                .iter()
                .any(|m| s(m, "name") == "AddMoney" && m["returnType"] == "i4")
        );
        assert!(s(&result, "referenceSource").contains("AddField<int>"));
    }
    #[test]
    fn unknown_operations_are_rejected() {
        assert!(plan(&json!({"schemaVersion":1,"operation":"CSharpFallback"})).is_err());
    }
}
