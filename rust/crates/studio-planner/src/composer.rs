use crate::{authoring, inputs, recipe, services, source, util::*};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    fs,
    io::Write,
    path::Path,
};
pub const TEMPLATES: &[&str] = &[
    "Set resource",
    "Add resource",
    "Set multiple values",
    "Conditional action",
    "Delayed sequence",
    "On / Off toggle",
];
fn quote(value: &str) -> String {
    serde_json::to_string(value).unwrap()
}
fn typename(kind: &str) -> Result<&'static str> {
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
        _ => return Err("Unknown numeric type".into()),
    })
}
pub fn flatten(steps: &[Value]) -> Vec<&Value> {
    let mut result = vec![];
    for step in steps {
        result.push(step);
        result.extend(flatten(a(step, "steps")));
        result.extend(flatten(a(step, "elseSteps")));
    }
    result
}
pub fn generate(request: &Value) -> Result<Value> {
    let name = s(request, "name").trim();
    if name.is_empty() {
        return Err("Give this action a name".into());
    }
    let mut definition = request["definition"].clone();
    authoring::validate_visual(&definition)?;
    if a(&definition, "onSteps").is_empty()
        || b(&definition, "isToggle") && a(&definition, "offSteps").is_empty()
    {
        return Err("Add action steps; toggles need both On and Off actions".into());
    }
    let parameters = a(request, "parameters");
    inputs::validate(parameters)?;
    let all = flatten(a(&definition, "onSteps"))
        .into_iter()
        .chain(flatten(a(&definition, "offSteps")))
        .collect::<Vec<_>>();
    let used = all
        .iter()
        .filter(|s| matches!(crate::util::s(s, "kind"), "Read" | "Set" | "Add" | "Toggle"))
        .map(|s| crate::util::s(s, "fieldId").to_owned())
        .collect::<HashSet<_>>();
    let active = flatten(a(&definition, "onSteps"))
        .into_iter()
        .chain(if b(&definition, "isToggle") {
            flatten(a(&definition, "offSteps"))
        } else {
            vec![]
        })
        .collect::<Vec<_>>();
    let adapters = active
        .iter()
        .any(|step| s(step, "kind") == "AdapterCommand");
    let active_ids = active
        .iter()
        .map(|step| s(step, "fieldId").to_owned())
        .collect::<HashSet<_>>();
    let fields = a(&definition, "fields")
        .iter()
        .filter(|f| used.contains(s(f, "id")))
        .cloned()
        .collect::<Vec<_>>();
    definition["fields"] = json!(fields);
    let helper = json!({"id":"b3c9bd7a-7f07-4ecd-bb59-4b0ff6350c7e","className":"ComposerValues","fields":fields.iter().enumerate().map(|(i,f)|{let mut f=f.clone();f["name"]=json!(format!("Value{i}"));f}).collect::<Vec<_>>()});
    let mut control = services::default_control();
    if let Some(original) = request["original"].as_object() {
        for (key, value) in original {
            control[key] = value.clone();
        }
    }
    control["name"] = json!(name);
    control["kind"] = json!(if b(&definition, "isToggle") {
        "ScriptToggle"
    } else {
        "Script"
    });
    control["parameters"] = json!(parameters);
    control["timeoutSeconds"] = json!(
        request
            .get("timeoutSeconds")
            .and_then(Value::as_i64)
            .unwrap_or(30)
    );
    control["scriptDefinesInputs"] = json!(false);
    control["script"] =
        json!(Writer::new(&helper, parameters).generate(a(&definition, "onSteps"))?);
    control["disableScript"] = json!(if b(&definition, "isToggle") {
        Writer::new(&helper, parameters).generate(a(&definition, "offSteps"))?
    } else {
        String::new()
    });
    definition["customCode"] = json!(false);
    definition["generatedScriptSha256"] = json!(authoring::hash(s(&control, "script")));
    definition["generatedDisableScriptSha256"] =
        json!(authoring::hash(s(&control, "disableScript")));
    control["actionDefinition"] = definition;
    authoring::validate_control(&control)?;
    control["updateCompatibility"] = if adapters {
        Value::Null
    } else {
        authoring::compatibility(
            &control,
            fields
                .into_iter()
                .filter(|f| active_ids.contains(s(f, "id")))
                .collect(),
        )
    };
    Ok(control)
}
#[derive(Clone)]
struct Expression {
    code: String,
    ty: String,
}
struct Writer<'a> {
    helper: &'a Value,
    inputs: &'a [Value],
    source: String,
    serial: u64,
}
impl<'a> Writer<'a> {
    fn new(helper: &'a Value, inputs: &'a [Value]) -> Self {
        Self {
            helper,
            inputs,
            source: String::new(),
            serial: 0,
        }
    }
    fn next(&mut self, prefix: &str) -> String {
        let id = self.serial;
        self.serial += 1;
        format!("__{prefix}{id}")
    }
    fn line(&mut self, line: impl AsRef<str>, indent: usize) {
        self.source.push_str(&" ".repeat(indent * 4));
        self.source.push_str(line.as_ref());
        self.source.push('\n');
    }
    fn generate(mut self, steps: &[Value]) -> Result<String> {
        self.line("// Generated by the visual action composer. Steps stop on the first failure; earlier writes remain applied.",0);
        if !a(self.helper, "fields").is_empty() {
            self.line("var __values = new ComposerValues(Api);", 0);
        }
        self.steps(steps, &mut HashMap::new(), 0)?;
        if !a(self.helper, "fields").is_empty() {
            let ir = recipe::assembly("ComposerValues", &[self.helper.clone()], false)?;
            self.source.push_str(&source::render(&ir)?);
        }
        if self.source.encode_utf16().count() > 1_000_000 {
            return Err("The composed script exceeds the source size limit".into());
        }
        Ok(self.source)
    }
    fn expression(
        &self,
        operand: &Value,
        expected: &str,
        variables: &HashMap<String, Expression>,
    ) -> Result<String> {
        if s(operand, "kind") == "Literal" {
            return literal(s(operand, "value"), expected);
        }
        let expression = self.any(operand, variables)?;
        if expression.ty != expected {
            return Err(format!(
                "'{}' is {}; this step requires {expected}",
                s(operand, "value"),
                expression.ty
            ));
        }
        Ok(expression.code)
    }
    fn any(&self, operand: &Value, variables: &HashMap<String, Expression>) -> Result<Expression> {
        match s(operand, "kind") {
            "Variable" => variables.get(s(operand, "value")).cloned().ok_or_else(|| {
                format!(
                    "Read '{}' into a result earlier in this branch",
                    s(operand, "value")
                )
            }),
            "Parameter" => {
                let p = self
                    .inputs
                    .iter()
                    .find(|p| s(p, "key") == s(operand, "value"))
                    .ok_or_else(|| {
                        format!("Add input '{}' before using it", s(operand, "value"))
                    })?;
                let ty = match s(p, "kind") {
                    "Boolean" => "bool",
                    "Identifier" => "string",
                    _ => typename(s(p, "valueKind"))?,
                };
                Ok(Expression {
                    code: format!("Inputs.Get<{ty}>({})", quote(s(p, "key"))),
                    ty: ty.into(),
                })
            }
            _ => Ok(Expression {
                code: quote(s(operand, "value")),
                ty: "string".into(),
            }),
        }
    }
    fn result(
        &mut self,
        step: &Value,
        call: String,
        ty: &str,
        vars: &mut HashMap<String, Expression>,
        indent: usize,
    ) -> Result<()> {
        let name = s(step, "resultName");
        if name.is_empty() {
            self.line(call + ";", indent);
            return Ok(());
        }
        if name.len() > 64
            || !name.starts_with(|c: char| c.is_ascii_alphabetic() || c == '_')
            || !name.chars().all(|c| c.is_ascii_alphanumeric() || c == '_')
            || vars.contains_key(name)
        {
            return Err("Result names must be unique identifiers within their branch".into());
        }
        let local = self.next("value");
        self.line(format!("{ty} {local} = {call};"), indent);
        if ["float", "double"].contains(&ty) {
            self.line(format!("if (!{ty}.IsFinite({local})) throw new System.ArgumentException(\"The returned value must be finite.\");"),indent);
        }
        vars.insert(
            name.into(),
            Expression {
                code: local,
                ty: ty.into(),
            },
        );
        Ok(())
    }
    fn block(
        &mut self,
        steps: &[Value],
        vars: &HashMap<String, Expression>,
        indent: usize,
    ) -> Result<()> {
        self.line("{", indent);
        self.line("Cancellation.ThrowIfCancellationRequested();", indent + 1);
        self.steps(steps, &mut vars.clone(), indent + 1)?;
        self.line("}", indent);
        Ok(())
    }
    fn steps(
        &mut self,
        steps: &[Value],
        vars: &mut HashMap<String, Expression>,
        indent: usize,
    ) -> Result<()> {
        for step in steps {
            self.line("Cancellation.ThrowIfCancellationRequested();", indent);
            let kind = s(step, "kind");
            if matches!(kind, "Read" | "Set" | "Add" | "Toggle") {
                let field = a(self.helper, "fields")
                    .iter()
                    .find(|f| f["id"] == step["fieldId"])
                    .ok_or("Saved helper value missing")?;
                let ty = if b(&field["managed"], "isBoolean") {
                    "bool"
                } else {
                    typename(s(field, "valueKind"))?
                };
                if kind != "Read" && b(&field["managed"], "isReadOnly") {
                    return Err("A read-only field can only be read".into());
                }
                if kind == "Add" && ty == "bool" {
                    return Err("Boolean fields do not support Add".into());
                }
                if matches!(kind, "Set" | "Toggle") {
                    check_bounds(&step["value"], field)?;
                    if kind == "Toggle" {
                        check_bounds(&step["alternateValue"], field)?;
                    }
                }
                let mut args = if kind == "Read" {
                    String::new()
                } else {
                    self.expression(&step["value"], ty, vars)?
                };
                if kind == "Toggle" {
                    args.push_str(&format!(
                        ", {}",
                        self.expression(&step["alternateValue"], ty, vars)?
                    ));
                }
                self.result(
                    step,
                    format!("__values.{kind}{}({args})", s(field, "name")),
                    ty,
                    vars,
                    indent,
                )?;
                continue;
            }
            match kind {
                "If" => {
                    let ty = match s(step, "valueType") {
                        "Boolean" => "bool",
                        "Text" => "string",
                        _ => typename(s(step, "valueKind"))?,
                    };
                    let comparison = s(step, "comparison");
                    if ["bool", "string"].contains(&ty)
                        && !["Equal", "NotEqual"].contains(&comparison)
                    {
                        return Err("Text and Boolean conditions support Equal and NotEqual".into());
                    }
                    let op = match comparison {
                        "Equal" => "==",
                        "NotEqual" => "!=",
                        "Less" => "<",
                        "LessOrEqual" => "<=",
                        "Greater" => ">",
                        _ => ">=",
                    };
                    self.line(
                        format!(
                            "if ({} {op} {})",
                            self.expression(&step["value"], ty, vars)?,
                            self.expression(&step["alternateValue"], ty, vars)?
                        ),
                        indent,
                    );
                    self.block(a(step, "steps"), vars, indent)?;
                    if !a(step, "elseSteps").is_empty() {
                        self.line("else", indent);
                        self.block(a(step, "elseSteps"), vars, indent)?;
                    }
                }
                "Delay" => {
                    let name = self.next("delay");
                    self.line(
                        format!(
                            "int {name} = {};",
                            self.expression(&step["value"], "int", vars)?
                        ),
                        indent,
                    );
                    self.line(format!("if ({name} < 0 || {name} > 60000) throw new System.ArgumentOutOfRangeException(\"delay\", \"Delay must be 0–60000 milliseconds.\");"),indent);
                    self.line(format!("await Delay({name});"), indent);
                }
                "Repeat" => {
                    let count = self.next("count");
                    let index = self.next("i");
                    self.line(
                        format!(
                            "int {count} = {};",
                            self.expression(&step["value"], "int", vars)?
                        ),
                        indent,
                    );
                    self.line(format!("if ({count} < 1 || {count} > 1000) throw new System.ArgumentOutOfRangeException(\"repeat\", \"Repeat count must be 1–1000.\");"),indent);
                    self.line(
                        format!("for (int {index} = 0; {index} < {count}; {index}++)"),
                        indent,
                    );
                    self.block(a(step, "steps"), vars, indent)?;
                }
                "Log" => self.line(
                    format!("Log({});", self.any(&step["value"], vars)?.code),
                    indent,
                ),
                "ReportState" => {
                    if s(step, "key").trim().is_empty() || s(step, "label").trim().is_empty() {
                        return Err("Report state needs a key and label".into());
                    }
                    self.line(format!("ReportState({}, {}, System.Convert.ToString({}, System.Globalization.CultureInfo.InvariantCulture) ?? \"\", {});",quote(s(step,"key")),quote(s(step,"label")),self.any(&step["value"],vars)?.code,if s(step,"subject").is_empty(){"null".into()}else{quote(s(step,"subject"))}),indent);
                }
                "AdapterCommand" => {
                    if uuid::Uuid::parse_str(s(step, "adapterId")).is_err()
                        || s(step, "commandId").trim().is_empty()
                    {
                        return Err("Select an adapter and command".into());
                    }
                    let result = self.next("adapter");
                    let arguments=step["arguments"].as_object().ok_or("Arguments missing")?.iter().map(|(k,v)|Ok(format!("[{}] = System.Convert.ToString({}, System.Globalization.CultureInfo.InvariantCulture) ?? \"\"",quote(k),self.any(v,vars)?.code))).collect::<Result<Vec<_>>>()?.join(", ");
                    self.line(format!("var {result} = Api.CallGameAction(new TrainerStudio.Core.AdapterCallRequest(new System.Guid({}), {}, new System.Collections.Generic.Dictionary<string, string> {{ {arguments} }}));",quote(s(step,"adapterId")),quote(s(step,"commandId"))),indent);
                    self.line(format!("if (!{result}.Success) throw new System.InvalidOperationException({result}.Message);"),indent);
                    if s(step, "resultName").is_empty() {
                        self.line(format!("Log({result}.Message);"), indent);
                    } else {
                        let key = s(step, "adapterResultKey");
                        let ty = if key.is_empty() {
                            "string"
                        } else {
                            match s(step, "valueType") {
                                "Boolean" => "bool",
                                "Text" => "string",
                                _ => typename(s(step, "valueKind"))?,
                            }
                        };
                        let mut returned = if key.is_empty() {
                            format!("{result}.Message")
                        } else {
                            format!("{result}.Values[{}]", quote(key))
                        };
                        if ty != "string" {
                            returned = format!(
                                "({ty})System.Convert.ChangeType({returned}, typeof({ty}), System.Globalization.CultureInfo.InvariantCulture)"
                            );
                        }
                        self.result(step, returned, ty, vars, indent)?;
                    }
                }
                _ => return Err("Unsupported visual action".into()),
            }
        }
        Ok(())
    }
}
fn literal(value: &str, ty: &str) -> Result<String> {
    if ty == "string" {
        return Ok(quote(value));
    }
    if ty == "bool" {
        return match value.trim().to_ascii_lowercase().as_str() {
            "true" | "1" => Ok("true".into()),
            "false" | "0" => Ok("false".into()),
            _ => Err("Use true or false for a Boolean value".into()),
        };
    }
    let kind = [
        "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Float32",
        "Float64",
    ]
    .into_iter()
    .find(|k| typename(k).ok() == Some(ty))
    .ok_or("Unknown literal type")?;
    Ok(format!(
        "{ty}.Parse({}, System.Globalization.CultureInfo.InvariantCulture)",
        quote(&inputs::number(kind, value)?.text())
    ))
}
fn check_bounds(operand: &Value, field: &Value) -> Result<()> {
    if s(operand, "kind") != "Literal" || b(&field["managed"], "isBoolean") {
        return Ok(());
    }
    let value = inputs::number(s(field, "valueKind"), s(operand, "value"))?;
    for (key, ordering) in [
        ("minimum", std::cmp::Ordering::Less),
        ("maximum", std::cmp::Ordering::Greater),
    ] {
        if !s(field, key).trim().is_empty()
            && value.compare(inputs::number(s(field, "valueKind"), s(field, key))?)
                == Some(ordering)
        {
            return Err("Action value is outside configured field bounds".into());
        }
    }
    Ok(())
}
fn validate_template(template: &Value) -> Result<()> {
    if n(template, "schemaVersion") != 1
        || !uuid::Uuid::parse_str(s(template, "id")).is_ok_and(|id| !id.is_nil())
        || s(template, "name").trim().is_empty()
        || s(template, "name").encode_utf16().count() > 200
        || !(1..=3600).contains(&n(template, "timeoutSeconds"))
        || template["definition"].is_null()
    {
        return Err("The action template is invalid or unsupported".into());
    }
    authoring::validate_visual(&template["definition"])?;
    inputs::validate(a(template, "parameters"))
}
pub fn load_templates(root: &Path) -> Result<Vec<Value>> {
    let directory = root.join("action-templates");
    if !directory.exists() {
        return Ok(vec![]);
    }
    let mut result = vec![];
    for entry in fs::read_dir(directory)
        .map_err(|e| e.to_string())?
        .take(256)
    {
        let Ok(entry) = entry else {
            continue;
        };
        if entry.path().extension().is_none_or(|v| v != "json")
            || entry.metadata().is_err_and(|_| true)
            || entry.metadata().is_ok_and(|m| m.len() > 4_000_000)
        {
            continue;
        }
        if let Ok(bytes) = fs::read(entry.path())
            && let Ok(template) = serde_json::from_slice::<Value>(&bytes)
            && validate_template(&template).is_ok()
        {
            result.push(template);
        }
    }
    result.sort_by_key(|t| s(t, "name").to_lowercase());
    Ok(result)
}
pub fn save_template(root: &Path, control: &Value) -> Result<Value> {
    let template = json!({"schemaVersion":1,"id":uuid::Uuid::new_v4().to_string(),"name":control["name"],"definition":control["actionDefinition"],"parameters":control["parameters"],"timeoutSeconds":control["timeoutSeconds"]});
    validate_template(&template)?;
    let directory = root.join("action-templates");
    fs::create_dir_all(&directory).map_err(|e| e.to_string())?;
    let path = directory.join(format!("{}.json", s(&template, "id").replace('-', "")));
    let temp = path.with_extension("json.tmp");
    let mut output = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&temp)
        .map_err(|e| e.to_string())?;
    output
        .write_all(&serde_json::to_vec(&template).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    output.sync_all().map_err(|e| e.to_string())?;
    drop(output);
    fs::rename(temp, path).map_err(|e| e.to_string())?;
    Ok(template)
}
pub fn bind(
    template: &Value,
    profile: &Value,
    bindings: &Value,
    adapter_bindings: &Value,
) -> Result<Value> {
    validate_template(template)?;
    let available = a(profile, "helpers")
        .iter()
        .flat_map(|h| a(h, "fields"))
        .collect::<Vec<_>>();
    let mut definition = template["definition"].clone();
    let mut fields = vec![];
    let mut map = HashMap::new();
    for field in a(&definition, "fields") {
        let chosen = available
            .iter()
            .find(|f| f["id"] == bindings[s(field, "id")])
            .ok_or_else(|| format!("Bind '{}' to a current helper value", s(field, "name")))?;
        if chosen["valueKind"] != field["valueKind"]
            || b(&chosen["managed"], "isBoolean") != b(&field["managed"], "isBoolean")
        {
            return Err("Template binding requires the same value type".into());
        }
        map.insert(s(field, "id").to_owned(), s(chosen, "id").to_owned());
        if !fields.iter().any(|f: &Value| f["id"] == chosen["id"]) {
            fields.push((*chosen).clone());
        }
    }
    fn remap(
        steps: &mut Value,
        map: &HashMap<String, String>,
        adapters: &Value,
        profile: &Value,
    ) -> Result<()> {
        for step in steps.as_array_mut().ok_or("Template steps missing")? {
            step["id"] = json!(uuid::Uuid::new_v4().to_string());
            if let Some(id) = map.get(s(step, "fieldId")) {
                step["fieldId"] = json!(id);
            }
            if s(step, "kind") == "AdapterCommand" {
                let chosen = &adapters[s(step, "adapterId")];
                if chosen.is_null() || !a(profile, "adapters").iter().any(|a| a["id"] == *chosen) {
                    return Err("Bind every game adapter command to a current adapter".into());
                }
                step["adapterId"] = chosen.clone();
            }
            remap(&mut step["steps"], map, adapters, profile)?;
            remap(&mut step["elseSteps"], map, adapters, profile)?;
        }
        Ok(())
    }
    remap(&mut definition["onSteps"], &map, adapter_bindings, profile)?;
    remap(&mut definition["offSteps"], &map, adapter_bindings, profile)?;
    definition["fields"] = json!(fields);
    definition["customCode"] = json!(false);
    definition["generatedScriptSha256"] = json!("");
    definition["generatedDisableScriptSha256"] = json!("");
    Ok(definition)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn numeric_literals_preserve_uint64() {
        assert!(
            literal("18446744073709551615", "ulong")
                .unwrap()
                .contains("18446744073709551615")
        );
        assert!(literal("18446744073709551616", "ulong").is_err());
    }
    #[test]
    fn branch_variables_cannot_escape() {
        let helper = json!({"fields":[]});
        let writer = Writer::new(&helper, &[]);
        assert!(
            writer
                .any(
                    &json!({"kind":"Variable","value":"hidden"}),
                    &HashMap::new()
                )
                .is_err()
        );
    }
}
