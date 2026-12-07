use crate::{Result, assets, io, string, validation};
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
};
fn validate(draft: &Value, id: &str) -> Result<()> {
    if !matches!(draft["schemaVersion"].as_u64(), Some(1 | 2))
        || draft["profileId"] != id
        || validation::identity(draft, "profileId").is_err()
        || validation::identity(&draft["identity"], "id").is_err()
        || !draft["identity"]["recipe"]["pointerOffsets"].is_array()
        || !draft["fields"]
            .as_object()
            .is_some_and(|f| f.values().all(Value::is_string))
    {
        return Err("The recovery draft is invalid or uses a newer schema. Its original file was preserved.".into());
    }
    Ok(())
}
fn base(args: &Value) -> Result<PathBuf> {
    let root = io::absolute(Path::new(string(args, "root")?))?.join("drafts");
    io::no_links(&root)?;
    Ok(root)
}
fn read(path: &Path, id: &str) -> Result<Value> {
    let mut value: Value = serde_json::from_slice(&io::read_bounded(path, 16 * 1024 * 1024)?)
        .map_err(|e| e.to_string())?;
    validate(&value, id)?;
    compatible(&mut value);
    Ok(value)
}
fn modern(draft: &Value) -> bool {
    draft["fields"].as_object().is_some_and(|f| {
        [
            "VisualActionDefinition",
            "ActionParameters",
            "ControlInterval",
            "ControlTimeout",
        ]
        .iter()
        .any(|key| f.contains_key(*key))
    }) || validation::required_schema(&json!({"controls":[draft["identity"]]})) > 1
}
fn compatible(draft: &mut Value) {
    let recipe = draft["fields"]["RecipeKind"]
        .as_str()
        .unwrap_or_else(|| {
            draft["identity"]["recipe"]["kind"]
                .as_str()
                .unwrap_or("Absolute")
        })
        .to_owned();
    let fields = draft["fields"].as_object_mut().unwrap();
    for (a, b) in [
        ("ControlName", "control-name"),
        ("ControlKindBox", "control-kind"),
        ("ControlHotkey", "control-hotkey"),
        ("ControlTimeout", "control-timeout"),
        ("ControlValueType", "recipe-value-kind"),
        ("ControlValue", "recipe-value"),
        ("RecipeKind", "recipe-kind"),
        ("RecipeModule", "recipe-module"),
        ("RecipeOffsets", "recipe-pointers"),
        ("RecipePattern", "recipe-pattern"),
        ("RecipePatternOffset", "recipe-pattern-offset"),
        ("RecipeRelative32", "recipe-relative"),
        ("ControlMin", "recipe-min"),
        ("ControlMax", "recipe-max"),
        ("ControlStep", "recipe-step"),
        ("ControlInterval", "recipe-interval"),
        ("ScriptEditor", "script"),
        ("ScriptOffEditor", "disableScript"),
        (
            "RecipeAddress",
            if recipe == "Absolute" {
                "recipe-address"
            } else {
                "recipe-offset"
            },
        ),
    ] {
        if !fields.contains_key(a)
            && let Some(value) = fields.get(b).cloned()
        {
            fields.insert(a.into(), value);
        }
        if !fields.contains_key(b)
            && let Some(value) = fields.get(a).cloned()
        {
            fields.insert(b.into(), value);
        }
    }
}
pub fn dispatch(operation: &str, args: &Value) -> Result<Value> {
    let root = base(args)?;
    let mut draft = args["draft"].clone();
    let id = if draft.is_null() {
        validation::identity(args, "profileId")?
    } else {
        validation::identity(&draft, "profileId")?
    };
    let id = id.to_string();
    let legacy = root.join(format!("{id}.json"));
    let current = root.join(format!("{id}.v2.json"));
    match operation {
        "drafts.load" => {
            if current.exists() {
                read(&current, &id)
            } else if legacy.exists() {
                read(&legacy, &id)
            } else {
                Ok(Value::Null)
            }
        }
        "drafts.save" => {
            validate(&draft, &id)?;
            fs::create_dir_all(&root).map_err(|e| e.to_string())?;
            let _lock = io::lock(&root.join(format!("{id}.lock")))?;
            for path in [&legacy, &current] {
                if path.exists() {
                    read(path, &id)?;
                }
            }
            let version = if current.exists() || modern(&draft) || draft["schemaVersion"] == 2 {
                2
            } else {
                1
            };
            draft["schemaVersion"] = json!(version);
            if draft["savedAt"].is_null() {
                draft["savedAt"] = json!(assets::now());
            }
            let path = if version == 2 { current } else { legacy };
            io::atomic_write(
                &path,
                &serde_json::to_vec(&draft).map_err(|e| e.to_string())?,
                None,
            )?;
            Ok(Value::Null)
        }
        "drafts.delete" => {
            if !root.exists() {
                return Ok(Value::Null);
            }
            let _lock = io::lock(&root.join(format!("{id}.lock")))?;
            for path in [&legacy, &current] {
                if path.exists() {
                    read(path, &id)?;
                }
            }
            for path in [&legacy, &current] {
                if path.exists() {
                    fs::remove_file(path).map_err(|e| e.to_string())?;
                }
            }
            Ok(Value::Null)
        }
        "drafts.snapshot" => {
            validate(&draft, &id)?;
            let snapshot = uuid::Uuid::new_v4();
            draft["schemaVersion"] = json!(if modern(&draft) || draft["schemaVersion"] == 2 {
                2
            } else {
                1
            });
            draft["savedAt"] = json!(assets::now());
            compatible(&mut draft);
            let path = root
                .join(&id)
                .join("snapshots")
                .join(format!("{}.json", snapshot.simple()));
            io::atomic_write(
                &path,
                &serde_json::to_vec(&draft).map_err(|e| e.to_string())?,
                None,
            )?;
            Ok(json!(snapshot.to_string()))
        }
        "drafts.loadSnapshot" => read(
            &root.join(&id).join("snapshots").join(format!(
                "{}.json",
                validation::identity(args, "snapshotId")?.simple()
            )),
            &id,
        ),
        "drafts.list" => {
            let path = root.join(&id).join("snapshots");
            io::no_links(&path)?;
            let mut result = Vec::new();
            if path.exists() {
                for file in fs::read_dir(path).map_err(|e| e.to_string())? {
                    let file = file.map_err(|e| e.to_string())?;
                    let name = file.file_name().to_string_lossy().into_owned();
                    let Some(stem) = name.strip_suffix(".json") else {
                        continue;
                    };
                    let Ok(snapshot) = uuid::Uuid::parse_str(stem) else {
                        continue;
                    };
                    let draft = read(&file.path(), &id)?;
                    let name = draft["fields"]["ControlName"]
                        .as_str()
                        .or(draft["fields"]["control-name"].as_str())
                        .or(draft["identity"]["name"].as_str())
                        .filter(|s| !s.trim().is_empty())
                        .unwrap_or("Untitled control");
                    result.push(json!({"id":snapshot.to_string(),"profileId":id,"controlId":draft["identity"]["id"],"name":name,"savedAt":draft["savedAt"]}));
                }
            }
            result.sort_by(|a, b| b["savedAt"].as_str().cmp(&a["savedAt"].as_str()));
            Ok(json!(result))
        }
        _ => Err("Unknown draft operation.".into()),
    }
}
