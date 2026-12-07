//! Provider qualification and target-context policy. Managed bootstrap code only
//! installs engine-specific CLR resolvers and game-thread callback mechanisms.
use crate::engine::text;
use serde_json::{Value, json};
use std::{collections::HashMap, path::Path};
use studio_runtime::{Broker, Result, RuntimeError};
use studio_target_common::windows;

fn same(left: &Path, right: &Path) -> bool {
    let canonical = |p: &Path| {
        std::path::absolute(p).ok().map(|p| {
            p.to_string_lossy()
                .replace('/', "\\")
                .trim_start_matches("\\\\?\\")
                .to_ascii_lowercase()
        })
    };
    canonical(left) == canonical(right)
}
pub fn bootstrap_location(executable: &str, configured: &str, bootstrap: &str) -> bool {
    let executable = Path::new(executable);
    let Some(parent) = executable.parent() else {
        return false;
    };
    let configured = Path::new(configured);
    configured.is_absolute()
        && same(
            configured,
            &parent.join("TrainerStudio.HelperRuntime/ClrFramework"),
        )
        && same(Path::new(bootstrap), parent)
}
pub fn dispatch(request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    match text(request, "op") {
        "provider.wait" => {
            let start = std::time::Instant::now();
            while start.elapsed() < std::time::Duration::from_secs(120) {
                let value = broker.call(json!({"op":"probe"}))?;
                if value == true {
                    return Ok(Value::Null);
                }
                std::thread::sleep(std::time::Duration::from_millis(100));
            }
            Err(RuntimeError::invalid(
                "The game did not expose its dispatcher within two minutes.",
            ))
        }
        "provider.assembly" => {
            let module = text(request, "module");
            let file = Path::new(text(request, "path"));
            let matches = request["assemblies"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("CLR assembly metadata is required."))?
                .iter()
                .enumerate()
                .filter(|(_, a)| {
                    a["isDynamic"] != true
                        && text(a, "name") == module
                        && same(Path::new(text(a, "path")), file)
                })
                .map(|(index, _)| index)
                .collect::<Vec<_>>();
            if matches.len() > 1 {
                return Err(RuntimeError::invalid(
                    "The verified game assembly is ambiguous.",
                ));
            }
            Ok(matches.first().map_or(Value::Null, |index| json!(index)))
        }
        "provider.dispatcher" => {
            let method = &request["method"];
            let runtime = text(request, "runtime");
            let valid = method["isStatic"] == true
                && method["returnType"] == "System.Void"
                && if runtime == "ClrFramework" {
                    method["name"] == "QueueMainThreadAction"
                        && method["token"] == 0x06000d12
                        && method["parameters"] == json!(["System.Action"])
                } else {
                    runtime == "Barotrauma"
                        && method["name"] == "RequestExecutionOnMainThread"
                        && method["parameters"]
                            .as_array()
                            .is_some_and(|a| a.len() == 1)
                        && request["callback"]["returnType"] == "System.Void"
                        && request["callback"]["parameters"] == json!([])
                };
            if !valid {
                return Err(RuntimeError::new(
                    "missingMethod",
                    "The verified game-thread dispatcher signature changed.",
                ));
            }
            Ok(Value::Null)
        }
        "provider.assemblyFilter" => {
            let interop = Path::new(text(request, "interop"));
            let interop =
                std::fs::canonicalize(interop).map_err(|e| RuntimeError::invalid(e.to_string()))?;
            let game = Path::new(text(request, "game"));
            let modules = request["modules"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("Runtime modules are required."))?;
            let mut selected = Vec::new();
            for (index, assembly) in request["assemblies"]
                .as_array()
                .ok_or_else(|| RuntimeError::argument("CLR assembly metadata is required."))?
                .iter()
                .enumerate()
            {
                if assembly["isDynamic"] == true || text(assembly, "path").is_empty() {
                    continue;
                }
                let location = Path::new(text(assembly, "path"));
                let beneath =
                    std::fs::canonicalize(location).is_ok_and(|path| path.starts_with(&interop));
                if beneath
                    || modules
                        .iter()
                        .any(|module| same(location, &game.join(text(module, "relativePath"))))
                {
                    selected.push(index)
                }
            }
            Ok(json!(selected))
        }
        "provider.verify" => {
            let executable = Path::new(text(request, "executable"));
            let runtime = text(request, "runtime");
            let parent = executable
                .parent()
                .ok_or_else(|| RuntimeError::argument("The executable has no game directory."))?;
            let valid = match runtime {
                "ClrFramework" => {
                    std::mem::size_of::<usize>() == 4
                        && executable.file_name().is_some_and(|n| {
                            n.to_string_lossy().eq_ignore_ascii_case("Terraria.exe")
                        })
                        && windows::hash(executable).is_ok_and(|h| {
                            h.eq_ignore_ascii_case(studio_runtime::runtime_catalog::TERRARIA)
                        })
                }
                "Barotrauma" => {
                    std::mem::size_of::<usize>() == 8
                        && executable.file_name().is_some_and(|n| {
                            n.to_string_lossy().eq_ignore_ascii_case("Barotrauma.exe")
                        })
                        && windows::hash(&parent.join("Barotrauma.dll")).is_ok_and(|h| {
                            studio_runtime::runtime_catalog::BAROTRAUMA
                                .iter()
                                .any(|expected| h.eq_ignore_ascii_case(expected))
                        })
                }
                "UnityIl2Cpp" => std::mem::size_of::<usize>() == 8,
                "UnityMono" => true,
                _ => false,
            };
            if !valid {
                return Err(RuntimeError::invalid(
                    "The target runtime requires its exactly verified executable and process architecture.",
                ));
            }
            let pure = runtime == "Barotrauma"
                && windows::hash(&parent.join("Farseer.NetStandard.dll")).is_ok_and(|h| {
                    h.eq_ignore_ascii_case(
                        "CCA5DDC205F3C1AE1BE565CE0808B47CCE74CF4BAC724B4878A513E21AC9003F",
                    )
                });
            Ok(json!({"runtime":runtime,"gameDirectory":parent,"allowPure":pure}))
        }
        "provider.bootstrap" => {
            let executable = Path::new(text(request, "executable"));
            let Some(parent) = executable.parent() else {
                return Ok(json!(false));
            };
            let configured = Path::new(text(request, "configured"));
            let bootstrap = Path::new(text(request, "bootstrapDirectory"));
            Ok(json!(
                configured.is_absolute()
                    && same(
                        configured,
                        &parent.join("TrainerStudio.HelperRuntime/ClrFramework")
                    )
                    && same(bootstrap, parent)
            ))
        }
        "provider.monoConfig" => {
            let path = Path::new(text(request, "path"));
            let metadata =
                std::fs::metadata(path).map_err(|e| RuntimeError::invalid(e.to_string()))?;
            if metadata.len() > 16384 {
                return Err(RuntimeError::argument(
                    "The runtime configuration is invalid.",
                ));
            }
            let source =
                std::fs::read_to_string(path).map_err(|e| RuntimeError::argument(e.to_string()))?;
            let mut values = HashMap::new();
            for line in source.lines() {
                if let Some((key, value)) = line.split_once('=')
                    && !key.is_empty()
                {
                    values.insert(key.to_owned(), value.trim_end_matches('\r').to_owned());
                }
            }
            for key in ["pid", "started", "binding", "bindings", "game", "log"] {
                if values.get(key).is_none_or(String::is_empty) {
                    return Err(RuntimeError::argument(format!(
                        "The runtime configuration is missing {key}."
                    )));
                }
            }
            let pid = values["pid"]
                .parse::<u32>()
                .map_err(|_| RuntimeError::argument("Invalid runtime process identity."))?;
            let started = values["started"]
                .parse::<i64>()
                .map_err(|_| RuntimeError::argument("Invalid runtime process start time."))?;
            if pid != std::process::id()
                || windows::process_ticks()
                    .map_err(RuntimeError::invalid)?
                    .abs_diff(started)
                    > 10_000_000
            {
                return Err(RuntimeError::invalid(
                    "The runtime configuration belongs to another process.",
                ));
            }
            if !studio_target_common::valid_hash(&values["binding"]) {
                return Err(RuntimeError::argument(
                    "The runtime configuration has an invalid binding.",
                ));
            }
            for key in ["bindings", "game", "log"] {
                if !Path::new(&values[key]).is_absolute() {
                    return Err(RuntimeError::argument("Runtime paths must be absolute."));
                }
            }
            Ok(serde_json::to_value(values).unwrap())
        }
        _ => Err(RuntimeError::argument("Unknown native provider operation.")),
    }
}

pub fn pure_conversion(member: &str) -> bool {
    [("ToDisplayUnits","System.Single",0x06000033),("ToDisplayUnits","Microsoft.Xna.Framework.Vector2",0x06000035),("ToSimUnits","System.Single",0x0600003a),("ToSimUnits","Microsoft.Xna.Framework.Vector2",0x0600003d)].iter().any(|(name,value,token)|studio_runtime::runtime_catalog::member_id(&json!({"module":"Farseer.NetStandard.dll","declaringType":"FarseerPhysics.ConvertUnits","name":name,"kind":"Method","isStatic":true,"isReadOnly":false,"valueType":value,"parameterTypes":[value],"metadataToken":token})).is_ok_and(|id|id==member))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bootstrap_rejects_unrelated_dependency_directories_before_loading_clr() {
        assert!(bootstrap_location(
            r"C:\Game\Terraria.exe",
            r"C:\Game\TrainerStudio.HelperRuntime\ClrFramework",
            r"C:\Game"
        ));
        assert!(!bootstrap_location(
            r"C:\Game\Terraria.exe",
            r"C:\Other\TrainerStudio.HelperRuntime\ClrFramework",
            r"C:\Game"
        ));
        assert!(!bootstrap_location(
            r"C:\Game\Terraria.exe",
            r"C:\Game\TrainerStudio.HelperRuntime\ClrFramework",
            r"C:\Game\Plugin"
        ));
    }
}
