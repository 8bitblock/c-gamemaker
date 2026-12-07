use crate::{runtime_ir, source, util::*};
use base64::Engine;
use serde_json::{Map, Value, json};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};

const MAX_MEMBERS: usize = 250_000;
const MAX_INDEX: usize = 1_000_000;
const VECTORS: [(&str, &str, &str); 5] = [
    ("UnityEngine.Vector2", "GameVector2", "xy"),
    ("Microsoft.Xna.Framework.Vector2", "GameXnaVector2", "XY"),
    ("UnityEngine.Vector3", "GameVector3", "xyz"),
    ("UnityEngine.Vector4", "GameVector4", "xyzw"),
    ("UnityEngine.Quaternion", "GameQuaternion", "xyzw"),
];
type Key = (String, String);
fn key(ty: &Value) -> Key {
    (s(ty, "module").into(), s(ty, "fullName").into())
}
fn hash(value: &str) -> String {
    format!("{:X}", Sha256::digest(value.as_bytes()))
}
fn cs_name(name: &str) -> String {
    property_name(name).unwrap_or_else(|| identifier(name, "Member"))
}
fn element(name: &str) -> Option<&str> {
    name.strip_suffix("[]").or_else(|| {
        name.strip_prefix("System.Collections.Generic.List`1<")
            .and_then(|v| v.strip_suffix('>'))
    })
}
fn engine(name: &str) -> bool {
    let n = name.to_ascii_lowercase();
    [
        "unityengine",
        "unityeditor",
        "system",
        "mscorlib",
        "netstandard",
        "microsoft",
        "newtonsoft",
        "il2cpp",
    ]
    .iter()
    .any(|v| n.starts_with(v))
}
fn boolean(value: bool) -> &'static str {
    if value { "True" } else { "False" }
}
fn member_id(m: &Value) -> String {
    hash(
        &[
            s(m, "module").to_string(),
            s(m, "declaringType").into(),
            s(m, "name").into(),
            s(m, "kind").into(),
            boolean(b(m, "isStatic")).into(),
            boolean(b(m, "isReadOnly")).into(),
            s(m, "valueType").into(),
            a(m, "parameterTypes")
                .iter()
                .map(string)
                .collect::<Vec<_>>()
                .join("\n"),
            n(m, "metadataToken").to_string(),
        ]
        .join("\n"),
    )
}
fn text_valid(value: &str, max: usize) -> bool {
    !value.is_empty() && value.encode_utf16().count() <= max && !value.chars().any(char::is_control)
}
fn signature_valid(m: &Value) -> bool {
    text_valid(s(m, "module"), 256)
        && !s(m, "module").contains(['/', '\\', ':'])
        && text_valid(s(m, "declaringType"), 2048)
        && text_valid(s(m, "name"), 512)
        && text_valid(s(m, "valueType"), 4096)
        && a(m, "parameterTypes").len() <= 16
        && a(m, "parameterTypes")
            .iter()
            .all(|v| text_valid(string(v), 4096))
}
fn signature(result: &str, parameters: &[Value]) -> String {
    format!(
        "{}({})",
        result,
        parameters.iter().map(string).collect::<Vec<_>>().join(",")
    )
}
fn canonical_interop(name: &str) -> String {
    let name = name.replace("Il2CppSystem.", "System.");
    for prefix in [
        "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray`1<",
        "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray`1<",
    ] {
        if let Some(inner) = name.strip_prefix(prefix).and_then(|v| v.strip_suffix('>')) {
            return format!("{inner}[]");
        }
    }
    if name == "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray" {
        "System.String[]".into()
    } else {
        name
    }
}
struct Context {
    types: Vec<Value>,
    by_name: HashMap<String, Vec<usize>>,
    names: HashMap<Key, String>,
    flat: HashMap<Key, Value>,
    omitted: HashSet<String>,
    runtime: String,
}
impl Context {
    fn resolve(&self, name: &str, module: &str) -> Option<&Value> {
        let found = self.by_name.get(name)?;
        found
            .iter()
            .find(|i| s(&self.types[**i], "module") == module)
            .or_else(|| {
                if found.len() == 1 {
                    found.first()
                } else {
                    None
                }
            })
            .map(|i| &self.types[*i])
    }
    fn limitation(&self, module: &str) -> Option<String> {
        if self.omitted.contains(&module.to_ascii_lowercase()) {
            Some("Module left out: a helper verifies at most 128 game files".into())
        } else if self.runtime == "UnityIl2Cpp"
            && file_name(module).eq_ignore_ascii_case("Newtonsoft.Json.dll")
        {
            Some("The IL2CPP assembly identity conflicts with the runtime bridge's managed JSON serializer".into())
        } else {
            None
        }
    }
    fn type_name(&self, name: &str, module: &str) -> Option<String> {
        if let Some((ty, _, _)) = scalar(name) {
            return Some(ty.into());
        }
        if name == "System.Void" {
            return Some("void".into());
        }
        if name == "System.String" {
            return Some("string".into());
        }
        if name == "System.Object" {
            return Some("GameObject".into());
        }
        if let Some((_, name, _)) = VECTORS.iter().find(|v| v.0 == name) {
            return Some((*name).into());
        }
        if let Some(inner) = element(name) {
            if element(inner).is_some() {
                return None;
            }
            return self
                .type_name(inner, module)
                .map(|name| format!("GameCollection<{name}>"));
        }
        let found = self.resolve(name, module)?;
        if let Some(flat) = self.flat.get(&key(found)) {
            return Some(s(flat, "name").into());
        }
        if self.limitation(s(found, "module")).is_some()
            || b(found, "isValueType") && !b(found, "isEnum")
            || ["System.MulticastDelegate", "System.Delegate"].contains(&s(found, "baseType"))
        {
            None
        } else {
            self.names.get(&key(found)).cloned()
        }
    }
    fn parent(&self, ty: &Value) -> Option<&Value> {
        let parent = self.resolve(s(ty, "baseType"), s(ty, "module"))?;
        if self.limitation(s(parent, "module")).is_some()
            || b(parent, "isValueType")
            || b(parent, "isEnum")
            || key(ty) == key(parent)
        {
            return None;
        }
        let mut seen = HashSet::from([key(ty)]);
        let mut current = Some(parent);
        while let Some(item) = current {
            if !seen.insert(key(item)) || seen.len() > 64 {
                return None;
            }
            current = self.resolve(s(item, "baseType"), s(item, "module"));
        }
        Some(parent)
    }
    fn writable_hook(&self, m: &Value) -> bool {
        s(m, "kind") == "Field"
            && !b(m, "isReadOnly")
            && (scalar(s(m, "valueType")).is_some()
                || self
                    .resolve(s(m, "valueType"), s(m, "module"))
                    .is_some_and(|t| b(t, "isEnum")))
    }
}

pub fn plan(request: &Value) -> Result<Value> {
    let metadata = &request["catalog"];
    let game = s(request, "gameName");
    let runtime = s(request, "runtime");
    if !["UnityMono", "UnityIl2Cpp", "Barotrauma", "ClrFramework"].contains(&runtime) {
        return Err("Unknown helper runtime kind".into());
    }
    let mut groups: HashMap<Key, Vec<&Value>> = HashMap::new();
    for ty in a(metadata, "types")
        .iter()
        .filter(|t| !b(t, "isGeneric") && !s(t, "fullName").contains('<'))
    {
        groups.entry(key(ty)).or_default().push(ty);
    }
    let mut types: Vec<Value> = groups
        .into_values()
        .filter(|v| v.len() == 1)
        .map(|v| v[0].clone())
        .collect();
    types.sort_by_key(key);
    let mut by_name = HashMap::new();
    for (i, ty) in types.iter().enumerate() {
        by_name
            .entry(s(ty, "fullName").to_string())
            .or_insert_with(Vec::new)
            .push(i);
    }
    let catalog_modules: HashSet<String> = a(metadata, "assemblies")
        .iter()
        .map(|v| s(v, "module").to_ascii_lowercase())
        .collect();
    let mut omitted = HashSet::new();
    if a(request, "modules").len() > 128 {
        let anchors = a(request, "modules")
            .iter()
            .filter(|m| {
                !catalog_modules.contains(&file_name(s(m, "relativePath")).to_ascii_lowercase())
            })
            .count();
        let mut counts: HashMap<String, usize> = HashMap::new();
        for ty in &types {
            if !b(ty, "isValueType") && !b(ty, "isEnum") {
                *counts.entry(s(ty, "module").into()).or_default() +=
                    a(ty, "fields").len() + a(ty, "methodSignatures").len();
            }
        }
        let mut counts: Vec<_> = counts.into_iter().filter(|v| v.1 > 0).collect();
        counts.sort_by(|a, b| {
            engine(&a.0)
                .cmp(&engine(&b.0))
                .then_with(|| b.1.cmp(&a.1))
                .then_with(|| a.0.cmp(&b.0))
        });
        omitted.extend(
            counts
                .into_iter()
                .skip(128_usize.saturating_sub(anchors))
                .map(|v| v.0.to_ascii_lowercase()),
        );
    }
    let prefix = identifier(game, "Game");
    let mut used_types: HashSet<String> = [
        format!("{prefix}Game"),
        format!("{prefix}Types"),
        "GameVector2".into(),
        "GameXnaVector2".into(),
        "GameVector3".into(),
        "GameVector4".into(),
        "GameQuaternion".into(),
        "GameRuntime".into(),
        "GameObject".into(),
        "GameCollection".into(),
        "IGameStruct".into(),
    ]
    .into_iter()
    .collect();
    let mut names = HashMap::new();
    for ty in &types {
        let stem = format!("{prefix}{}", identifier(short(s(ty, "fullName")), "Type"));
        names.insert(key(ty), unique(&mut used_types, &stem, false));
    }
    let mut ctx = Context {
        types,
        by_name,
        names,
        flat: HashMap::new(),
        omitted,
        runtime: runtime.into(),
    };
    for ty in &ctx.types {
        if !b(ty, "isValueType")
            || b(ty, "isEnum")
            || VECTORS.iter().any(|v| v.0 == s(ty, "fullName"))
            || ctx.limitation(s(ty, "module")).is_some()
        {
            continue;
        }
        let fields: Vec<_> = a(ty, "fields")
            .iter()
            .filter(|f| !b(f, "isStatic") && !b(f, "isLiteral"))
            .collect();
        if fields.is_empty()
            || fields.len() > 4
            || fields.iter().any(|f| {
                scalar(s(f, "fieldType")).is_none()
                    || s(f, "name").len() > 32
                    || s(f, "name").chars().any(char::is_control)
            })
        {
            continue;
        }
        let name = &ctx.names[&key(ty)];
        let mut reserved: HashSet<String> = [
            name.as_str(),
            "EqualityContract",
            "Equals",
            "GetHashCode",
            "ToString",
            "Deconstruct",
            "PrintMembers",
            "FromRuntime",
            "ToRuntimeValue",
        ]
        .into_iter()
        .map(str::to_string)
        .collect();
        let shape:Vec<Value>=fields.iter().map(|f|json!({"name":s(f,"name"),"type":scalar(s(f,"fieldType")).unwrap().0,"property":cs_name(s(f,"name"))})).collect();
        if shape
            .iter()
            .all(|f| reserved.insert(s(f, "property").trim_start_matches('@').into()))
        {
            ctx.flat
                .insert(key(ty), json!({"name":name,"fields":shape}));
        }
    }
    let interop = request.get("interopMetadata").filter(|v| !v.is_null());
    let mut interop_fields = HashSet::new();
    let mut interop_methods = HashSet::new();
    if let Some(interop) = interop {
        for ty in a(interop, "types") {
            for f in a(ty, "fields") {
                interop_fields.insert((
                    s(ty, "module").to_string(),
                    s(ty, "fullName").to_string(),
                    s(f, "name").to_string(),
                ));
            }
            for m in a(ty, "methodSignatures") {
                let parameters: Vec<_> = a(m, "parameterTypes")
                    .iter()
                    .map(|v| json!(canonical_interop(string(v))))
                    .collect();
                interop_methods.insert((
                    s(ty, "module").to_string(),
                    s(ty, "fullName").to_string(),
                    s(m, "name").to_string(),
                    b(m, "isStatic"),
                    signature(&canonical_interop(s(m, "returnType")), &parameters),
                ));
            }
        }
    }
    let mut members = Vec::new();
    let mut index = Vec::new();
    let mut rows = Vec::new();
    for ty in ctx
        .types
        .iter()
        .filter(|t| !b(t, "isValueType") && !b(t, "isEnum"))
    {
        for (is_method, items) in [(false, a(ty, "fields")), (true, a(ty, "methodSignatures"))] {
            for item in items {
                let mut reason = ctx.limitation(s(ty, "module"));
                let result = if is_method {
                    s(item, "returnType")
                } else {
                    s(item, "fieldType")
                };
                if reason.is_none() {
                    reason = if is_method {
                        if s(item, "name").starts_with('.') {
                            Some("Constructors are not generated".into())
                        } else if b(item, "isGeneric") {
                            Some("Generic methods are not supported".into())
                        } else if s(item, "name").contains('<') {
                            Some("Compiler-generated method".into())
                        } else if !s(item, "limitation").is_empty() {
                            Some(s(item, "limitation").into())
                        } else if a(item, "parameterTypes").len() > 16 {
                            Some("Too many parameters".into())
                        } else if ctx.type_name(result, s(ty, "module")).is_none()
                            || a(item, "parameterTypes").iter().any(|p| {
                                string(p) == "System.Void"
                                    || ctx.type_name(string(p), s(ty, "module")).is_none()
                            })
                        {
                            Some("Unsupported argument or result type".into())
                        } else {
                            None
                        }
                    } else if b(item, "isThreadStatic") {
                        Some("Thread-local fields need an explicit thread".into())
                    } else if b(item, "isLiteral") {
                        Some("Literal fields on reference types are not generated".into())
                    } else if result == "System.Void"
                        || ctx.type_name(result, s(ty, "module")).is_none()
                    {
                        Some("Unsupported field type".into())
                    } else {
                        None
                    };
                }
                if reason.is_none() && interop.is_some() {
                    let exists = if is_method {
                        interop_methods.contains(&(
                            s(ty, "module").into(),
                            s(ty, "fullName").into(),
                            s(item, "name").into(),
                            b(item, "isStatic"),
                            signature(result, a(item, "parameterTypes")),
                        ))
                    } else {
                        interop_fields.contains(&(
                            s(ty, "module").into(),
                            s(ty, "fullName").into(),
                            format!("NativeFieldInfoPtr_{}", s(item, "name")),
                        ))
                    };
                    if !exists {
                        reason=Some(if is_method{"Method signature is unavailable in the generated IL2CPP runtime bindings"}else{"Field is unavailable in the generated IL2CPP runtime bindings"}.into());
                    }
                }
                let display = if is_method {
                    format!(
                        "{} {}({})",
                        result,
                        s(item, "name"),
                        a(item, "parameterTypes")
                            .iter()
                            .map(string)
                            .collect::<Vec<_>>()
                            .join(", ")
                    )
                } else {
                    result.into()
                };
                index.push(member_index(
                    s(ty, "fullName"),
                    s(item, "name"),
                    &display,
                    (reason.is_none(), reason.as_deref().unwrap_or("")),
                    s(ty, "module"),
                    n(item, "metadataToken"),
                    if is_method {
                        "Method"
                    } else if element(result).is_some() {
                        "Collection"
                    } else {
                        "Field"
                    },
                ));
                if reason.is_some() {
                    continue;
                }
                let mut member = json!({"id":"","module":s(ty,"module"),"declaringType":s(ty,"fullName"),"name":s(item,"name"),"kind":if is_method{"Method"}else{"Field"},"isStatic":b(item,"isStatic"),"isReadOnly":!is_method&&b(item,"isReadOnly"),"valueType":result,"parameterTypes":if is_method{a(item,"parameterTypes").to_vec()}else{vec![]},"metadataToken":if runtime=="UnityIl2Cpp"{0}else{n(item,"metadataToken")}});
                if !signature_valid(&member) {
                    let row = index.last_mut().unwrap();
                    row["available"] = json!(false);
                    row["reason"] =
                        json!("Metadata signature cannot be represented by the helper runtime");
                    continue;
                }
                if members.len() >= MAX_MEMBERS {
                    return Err("The runtime member catalog exceeds 250,000 supported members. Narrow the selected game assemblies.".into());
                }
                member["id"] = json!(member_id(&member));
                members.push(member);
                rows.push(index.len() - 1);
            }
        }
    }
    let generated: HashSet<Key> = ctx.types.iter().map(key).collect();
    for ty in a(metadata, "types") {
        let included = generated.contains(&key(ty));
        if included && !b(ty, "isValueType") && !b(ty, "isEnum") {
            continue;
        }
        let reason = if b(ty, "isGeneric") {
            "Generic declaring types are not supported"
        } else if s(ty, "fullName").contains('<') {
            "Compiler-generated declaring type"
        } else if !included {
            "Declaring type identity is ambiguous within its module"
        } else if b(ty, "isEnum") {
            "Enum backing storage is not exposed"
        } else {
            "Members on value-type declaring types are not supported"
        };
        for f in a(ty, "fields") {
            let constant = included
                && b(ty, "isEnum")
                && b(f, "isLiteral")
                && !s(f, "constantValue").is_empty();
            let mut helper = None;
            let mut helper_name = None;
            if constant {
                let name = cs_name(s(f, "name"));
                helper = Some(format!(
                    "{}.{} = {}",
                    ctx.names[&key(ty)],
                    name,
                    s(f, "constantValue")
                ));
                helper_name = Some(name);
            }
            let mut component = false;
            if !b(f, "isStatic") {
                if let Some(shape) = ctx.flat.get(&key(ty)) {
                    if let Some(part) = a(shape, "fields")
                        .iter()
                        .find(|p| s(p, "name") == s(f, "name"))
                    {
                        component = true;
                        helper_name = Some(s(part, "property").into());
                        helper = Some(format!(
                            "{} {}.{} {{ get; init; }}",
                            s(part, "type"),
                            s(shape, "name"),
                            s(part, "property")
                        ));
                    }
                } else if included
                    && b(ty, "isValueType")
                    && s(f, "fieldType") == "System.Single"
                    && s(f, "name").len() == 1
                    && let Some(vector) = VECTORS.iter().find(|v| {
                        v.0 == s(ty, "fullName")
                            && v.2.to_uppercase().contains(&s(f, "name").to_uppercase())
                    })
                {
                    component = true;
                    helper_name = Some(s(f, "name").to_uppercase());
                    helper = Some(format!(
                        "float {}.{} {{ get; init; }}",
                        vector.1,
                        s(f, "name").to_uppercase()
                    ));
                }
            }
            let mut row = member_index(
                s(ty, "fullName"),
                s(f, "name"),
                &format!(
                    "{}{}",
                    s(f, "fieldType"),
                    if constant {
                        format!(" = {}", s(f, "constantValue"))
                    } else {
                        String::new()
                    }
                ),
                (
                    constant || component,
                    if constant {
                        "Compile-time enum value"
                    } else if component {
                        "Component of a struct passed by value"
                    } else {
                        reason
                    },
                ),
                s(ty, "module"),
                n(f, "metadataToken"),
                if constant { "EnumConstant" } else { "Field" },
            );
            if let Some(helper) = helper {
                row["helperSignature"] = json!(helper);
            }
            if let Some(name) = helper_name.filter(|name| name != s(f, "name")) {
                row["helperName"] = json!(name);
            }
            index.push(row);
        }
        for m in a(ty, "methodSignatures") {
            index.push(member_index(
                s(ty, "fullName"),
                s(m, "name"),
                &format!(
                    "{} {}({})",
                    s(m, "returnType"),
                    s(m, "name"),
                    a(m, "parameterTypes")
                        .iter()
                        .map(string)
                        .collect::<Vec<_>>()
                        .join(", ")
                ),
                (
                    false,
                    if b(ty, "isEnum") && included {
                        "Enum methods are not generated"
                    } else {
                        reason
                    },
                ),
                s(ty, "module"),
                n(m, "metadataToken"),
                "Method",
            ));
        }
    }
    if index.len() > MAX_INDEX {
        return Err(
            "The member index exceeds 1,000,000 entries. Narrow the selected game assemblies."
                .into(),
        );
    }
    let bound: HashSet<String> = members
        .iter()
        .map(|m| s(m, "module").to_ascii_lowercase())
        .collect();
    let mut modules = a(request, "modules").to_vec();
    if modules.len() > 128 {
        modules.retain(|m| {
            let name = file_name(s(m, "relativePath")).to_ascii_lowercase();
            !catalog_modules.contains(&name) || bound.contains(&name)
        });
    }
    validate_modules(&modules, runtime)?;
    let mut sorted_modules = modules.clone();
    sorted_modules.sort_by(|a, b| s(a, "relativePath").cmp(s(b, "relativePath")));
    let mut ids: Vec<_> = members.iter().map(|m| s(m, "id")).collect();
    ids.sort();
    if ids.windows(2).any(|v| v[0] == v[1]) {
        return Err("The helper runtime catalog contains duplicate member signatures".into());
    }
    let binding = hash(&format!(
        "1\n{runtime}\n{}\n{}",
        sorted_modules
            .iter()
            .map(|m| format!("{}|{}", s(m, "relativePath"), s(m, "sha256").to_uppercase()))
            .collect::<Vec<_>>()
            .join("\n"),
        ids.join("\n")
    ));
    let mut notes = a(metadata, "warnings").to_vec();
    if b(metadata, "truncated") {
        notes.push(json!(
            "The member catalog is partial because metadata discovery limits were reached."
        ));
    }
    if !ctx.omitted.is_empty() {
        notes.push(json!(format!(
            "{} modules were left out because a helper verifies at most 128 game files.",
            ctx.omitted.len()
        )));
    }
    let player = find_player(&ctx, &members, &mut notes);
    let player_ty = player
        .as_ref()
        .and_then(|p| ctx.resolve(s(p, "playerType"), s(p, "playerModule")));
    let mut hierarchy = HashSet::new();
    let mut current = player_ty;
    while let Some(ty) = current {
        if !hierarchy.insert(key(ty)) {
            break;
        }
        current = ctx.parent(ty);
    }
    let player_values = members
        .iter()
        .filter(|m| {
            s(m, "kind") == "Field"
                && !b(m, "isStatic")
                && hierarchy.contains(&(s(m, "module").into(), s(m, "declaringType").into()))
        })
        .count();
    let mut data = json!({"prefix":prefix,"binding":binding,"framework":runtime=="ClrFramework","roots":[],"classes":[],"enums":[],"structs":[]});
    for (_, name, fields) in VECTORS {
        data["structs"].as_array_mut().unwrap().push(json!({"name":name,"fields":fields.chars().map(|f|json!({"name":f.to_string(),"type":"float","property":f.to_uppercase().to_string()})).collect::<Vec<_>>()}));
    }
    if let Some(player) = &player {
        let mut path = Vec::new();
        for m in &members {
            if s(m, "module") == s(player, "module")
                && s(m, "declaringType") == s(player, "declaringType")
                && b(m, "isStatic")
            {
                if s(m, "name") == s(player, "field") {
                    path.insert(0, json!({"memberId":s(m,"id")}));
                } else if !s(player, "indexField").is_empty()
                    && s(m, "name") == s(player, "indexField")
                {
                    path.push(json!({"indexMemberId":s(m,"id")}));
                }
            }
        }
        if !player["hop"].is_null() {
            path.push(json!({"index":n(&player["hop"],"slot")}));
            if let Some(hop) = members.iter().find(|m| {
                s(m, "module") == s(&player["hop"], "module")
                    && s(m, "declaringType") == s(&player["hop"], "declaringType")
                    && s(m, "name") == s(&player["hop"], "field")
            }) {
                path.push(json!({"memberId":s(hop,"id")}));
            }
        }
        data["playerType"] = json!(
            ctx.type_name(s(player, "playerType"), s(player, "playerModule"))
                .unwrap()
        );
        data["playerTarget"] = json!({"handle":"","path":path});
    }
    let mut statics = HashMap::new();
    let mut roots = reserved(&format!("{prefix}Types"));
    for ty in &ctx.types {
        if b(ty, "isEnum")
            || !members.iter().any(|m| {
                s(m, "module") == s(ty, "module")
                    && s(m, "declaringType") == s(ty, "fullName")
                    && b(m, "isStatic")
            })
        {
            continue;
        }
        let root = unique(
            &mut roots,
            &identifier(short(s(ty, "fullName")), "Type"),
            false,
        );
        let class = unique(
            &mut used_types,
            &format!("{}Statics", ctx.names[&key(ty)]),
            false,
        );
        data["roots"]
            .as_array_mut()
            .unwrap()
            .push(json!({"name":root,"type":class}));
        statics.insert(key(ty), (root, class));
    }
    let mut first_read = None;
    for ty in &ctx.types {
        let class_name = &ctx.names[&key(ty)];
        if b(ty, "isEnum") {
            let storage = a(ty, "fields")
                .iter()
                .find(|f| s(f, "name") == "value__")
                .and_then(|f| ctx.type_name(s(f, "fieldType"), s(ty, "module")))
                .unwrap_or_else(|| "int".into());
            data["enums"].as_array_mut().unwrap().push(json!({"name":class_name,"storage":storage,"values":a(ty,"fields").iter().filter(|f|b(f,"isLiteral")&&!s(f,"constantValue").is_empty()).map(|f|json!({"name":cs_name(s(f,"name")),"value":s(f,"constantValue")})).collect::<Vec<_>>()}));
            continue;
        }
        if b(ty, "isValueType") {
            if let Some(shape) = ctx.flat.get(&key(ty)) {
                data["structs"].as_array_mut().unwrap().push(shape.clone());
            }
            continue;
        }
        for static_class in [false, true] {
            if static_class && !statics.contains_key(&key(ty)) {
                continue;
            }
            let name = if static_class {
                &statics[&key(ty)].1
            } else {
                class_name
            };
            let parent = if static_class { None } else { ctx.parent(ty) };
            let mut class = json!({"name":name,"parent":parent.map(|p|ctx.names[&key(p)].as_str()).unwrap_or("GameObject"),"identity":format!("{}|{}",s(ty,"module"),s(ty,"fullName")),"statics":static_class,"properties":[],"methods":[]});
            let owned: Vec<(usize, &Value)> = members
                .iter()
                .enumerate()
                .filter(|(_, m)| {
                    s(m, "module") == s(ty, "module")
                        && s(m, "declaringType") == s(ty, "fullName")
                        && (b(m, "isStatic") == static_class
                            || !static_class
                                && runtime == "ClrFramework"
                                && b(m, "isStatic")
                                && ctx.writable_hook(m))
                })
                .collect();
            let mut names = reserved(name);
            names.extend(
                ["_target", "_hookMemberId", "ToRuntimeValue"]
                    .into_iter()
                    .map(str::to_string),
            );
            if runtime == "ClrFramework" {
                names.extend(["After".into(), "ClearAfter".into()]);
            }
            let mut field_names = HashMap::new();
            let mut method_names = HashMap::new();
            for (_, m) in &owned {
                if s(m, "kind") == "Field" {
                    field_names.insert(
                        s(m, "id").to_string(),
                        unique(&mut names, &cs_name(s(m, "name")), true),
                    );
                }
            }
            for (_, m) in &owned {
                if s(m, "kind") == "Method" {
                    let raw = cs_name(s(m, "name"));
                    if !method_names.contains_key(&raw) {
                        method_names.insert(raw.clone(), unique(&mut names, &raw, false));
                    }
                }
            }
            let player_receiver = !static_class && player_ty.is_some_and(|p| key(p) == key(ty));
            let receiver = if static_class {
                format!("game.Types.{}", statics[&key(ty)].0)
            } else if player_receiver {
                "game.Player".into()
            } else if hierarchy.contains(&key(ty)) {
                format!("(({name})game.Player)")
            } else {
                name.clone()
            };
            let mut signatures = HashSet::new();
            for (position, m) in owned {
                let mut method_name = if s(m, "kind") == "Field" {
                    field_names[s(m, "id")].clone()
                } else {
                    method_names[&cs_name(s(m, "name"))].clone()
                };
                let mapped = ctx.type_name(s(m, "valueType"), s(m, "module")).unwrap();
                let helper = if s(m, "kind") == "Field" {
                    class["properties"].as_array_mut().unwrap().push(json!({"name":method_name,"type":mapped,"member":m,"writable":!b(m,"isReadOnly")}));
                    if b(m, "isStatic") != static_class {
                        continue;
                    }
                    let access = format!("{receiver}.{method_name}");
                    if first_read.is_none()
                        && (player_receiver || static_class)
                        && scalar(s(m, "valueType")).is_some()
                    {
                        first_read = Some(access.clone());
                    }
                    format!(
                        "{mapped} {access} {}",
                        if b(m, "isReadOnly") {
                            "{ get; }"
                        } else {
                            "{ get; set; }"
                        }
                    )
                } else {
                    let parameters: Vec<String> = a(m, "parameterTypes")
                        .iter()
                        .map(|p| ctx.type_name(string(p), s(m, "module")).unwrap())
                        .collect();
                    let display = parameters
                        .iter()
                        .enumerate()
                        .map(|(i, p)| format!("{p} arg{i}"))
                        .collect::<Vec<_>>()
                        .join(", ");
                    if !signatures.insert(format!("{method_name}({display})")) {
                        method_name = unique(&mut names, &method_name, false);
                    }
                    class["methods"].as_array_mut().unwrap().push(json!({"name":method_name,"type":mapped,"parameters":parameters,"member":m}));
                    format!("{mapped} {receiver}.{method_name}({display})")
                };
                let row = &mut index[rows[position]];
                row["helperSignature"] = json!(helper);
                if method_name != s(m, "name") {
                    row["helperName"] = json!(method_name);
                }
            }
            data["classes"].as_array_mut().unwrap().push(class);
        }
    }
    let mut keys = Map::new();
    let mut parents = Map::new();
    let mut after_methods = Map::new();
    let mut after_fields = Map::new();
    for ty in ctx.types.iter().filter(|t| !b(t, "isValueType")) {
        let identity = format!("{}|{}", s(ty, "module"), s(ty, "fullName"));
        if let Some(p) = ctx.parent(ty) {
            parents.insert(
                identity.clone(),
                json!(format!("{}|{}", s(p, "module"), s(p, "fullName"))),
            );
        }
        for m in members.iter().filter(|m| {
            s(m, "module") == s(ty, "module") && s(m, "declaringType") == s(ty, "fullName")
        }) {
            let qualified = format!("{identity}|{}", s(m, "name"));
            if s(m, "kind") == "Field"
                && !b(m, "isStatic")
                && ([
                    "System.String",
                    "System.Byte",
                    "System.SByte",
                    "System.Int16",
                    "System.UInt16",
                    "System.Int32",
                    "System.UInt32",
                    "System.Int64",
                    "System.UInt64",
                ]
                .contains(&s(m, "valueType"))
                    || ctx
                        .resolve(s(m, "valueType"), s(m, "module"))
                        .is_some_and(|t| b(t, "isEnum")))
            {
                keys.entry(qualified.clone())
                    .or_insert(json!([s(m, "id"), s(m, "valueType")]));
            }
            if runtime == "ClrFramework" {
                let map = if s(m, "kind") == "Method"
                    && !b(m, "isStatic")
                    && s(m, "valueType") == "System.Void"
                    && a(m, "parameterTypes").is_empty()
                {
                    Some(&mut after_methods)
                } else if ctx.writable_hook(m) {
                    Some(&mut after_fields)
                } else {
                    None
                };
                if let Some(map) = map {
                    map.entry(qualified)
                        .or_insert_with(|| json!([]))
                        .as_array_mut()
                        .unwrap()
                        .push(json!(s(m, "id")));
                }
            }
        }
    }
    let shapes: Map<String, Value> = a(&data, "structs")
        .iter()
        .map(|shape| {
            (
                s(shape, "name").into(),
                Value::Object(
                    a(shape, "fields")
                        .iter()
                        .map(|f| {
                            (
                                s(f, "property").trim_start_matches('@').into(),
                                json!(s(f, "name")),
                            )
                        })
                        .collect(),
                ),
            )
        })
        .collect();
    let resource_values = [
        (
            "TrainerHelper.Members",
            json!(members.iter().map(|m| s(m, "id")).collect::<Vec<_>>()),
        ),
        ("TrainerHelper.Keys", Value::Object(keys)),
        ("TrainerHelper.KeyParents", Value::Object(parents)),
        ("TrainerHelper.AfterMethods", Value::Object(after_methods)),
        ("TrainerHelper.AfterFields", Value::Object(after_fields)),
        ("TrainerHelper.RustShapes", Value::Object(shapes)),
    ];
    let mut resources = Map::new();
    let mut assembly = runtime_ir::assembly(&data)?;
    for (name, value) in resource_values {
        let bytes = dotnet_json(&value).into_bytes();
        let base64 = base64::engine::general_purpose::STANDARD.encode(bytes);
        resources.insert(name.into(), json!(base64));
        assembly["resources"]
            .as_array_mut()
            .unwrap()
            .push(json!({"name":name,"dataBase64":base64}));
    }
    let reference = source::render(&assembly)?;
    let access = match runtime {
        "ClrFramework" => {
            "Attach to the verified Terraria build. Supported numeric and Boolean static-root fields use the attached process; game methods, objects and After hooks use the bundled runtime."
        }
        "Barotrauma" => {
            "Supported CLR scalar fields use the attached process. For game-thread methods, set up the Barotrauma runtime and launch through Maker or Launcher."
        }
        "UnityIl2Cpp" => {
            "Start normally and attach. Trainer Studio loads its native IL2CPP runtime on first use; no BepInEx or game-folder installation is required."
        }
        _ => {
            "Start normally and attach. Trainer Studio loads its own Mono runtime on first use; no BepInEx or game-folder installation is required."
        }
    };
    notes.push(json!(format!(
        "{} runtime members generated. {access}",
        members.len()
    )));
    if runtime == "ClrFramework" {
        notes.push(json!("After keeps a writable numeric, Boolean or enum field after a game method; ClearAfter removes it. Ordinary assignments remain one-shot writes."));
    }
    let starter = format!(
        "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\n{}\n// Start coding here. Type game.Types. to explore the game API.\n{}",
        player
            .as_ref()
            .map(|p| format!(
                "var me = game.Player;{}\n",
                if p["hop"].is_null() {
                    String::new()
                } else {
                    format!(" // {}", s(p, "reason"))
                }
            ))
            .unwrap_or_default(),
        first_read
            .map(|r| format!("// Uncomment after attaching to inspect the value.\n// Log({r});\n"))
            .unwrap_or_default()
    );
    let plan = json!({"gameName":game,"prefix":prefix,"rootModule":player.as_ref().map(|p|s(p,"module")).unwrap_or(""),"rootType":player.as_ref().map(|p|s(p,"declaringType")).unwrap_or("Runtime"),"player":player,"playerMembers":[],"rootMembers":[],"notes":notes,"sourceOverride":reference,"starterOverride":starter,"runtimeCatalog":{"protocol":1,"bindingId":binding,"runtime":runtime,"modules":modules,"members":members},"playerValueCount":player_values,"memberIndexJson":dotnet_json(&json!(index)),"embeddedResources":resources,"accessInstructions":access});
    Ok(json!({"plan":plan,"assemblyPlan":assembly,"referenceSource":reference}))
}

fn validate_modules(modules: &[Value], runtime: &str) -> Result<()> {
    if modules.is_empty() || modules.len() > 128 {
        return Err(
            "[InvalidOperation] A helper requires at least one and at most 128 verified game files"
                .into(),
        );
    }
    let mut paths = HashSet::new();
    for m in modules {
        let p = s(m, "relativePath");
        let hash = s(m, "sha256");
        if p.is_empty()
            || p.len() > 512
            || p.starts_with(['/', '\\'])
            || p.contains(':')
            || p.split(['/', '\\'])
                .any(|p| p.is_empty() || p == "." || p == "..")
            || hash.len() != 64
            || !hash.bytes().all(|b| b.is_ascii_hexdigit())
            || !paths.insert(p.to_ascii_lowercase())
        {
            return Err(
                "Runtime modules require distinct safe relative paths and SHA-256 hashes".into(),
            );
        }
    }
    if runtime == "ClrFramework"
        && !modules.iter().any(|m| {
            s(m, "relativePath").eq_ignore_ascii_case("Terraria.exe")
                && s(m, "sha256").eq_ignore_ascii_case(
                    "960A03BFF6050CF7BE16DFC1A7B19E10FC2C4F8F835A6A3B135A50DD9E6BA2F3",
                )
        })
    {
        return Err(
            "The .NET Framework provider requires the verified Terraria 1.4.5.8 executable.".into(),
        );
    }
    if runtime == "Barotrauma"
        && !modules.iter().any(|m| {
            s(m, "relativePath").eq_ignore_ascii_case("Barotrauma.dll")
                && [
                    "BF61BB1B1E0C4B225924AC4CBF023091457ACFB2802E1C32B9E022B5C023A756",
                    "4E6F3B7CCD5F81E12397E1BD489F9E14278E48C6ACA3FD5E4EC481A265D65DD5",
                ]
                .iter()
                .any(|hash| s(m, "sha256").eq_ignore_ascii_case(hash))
        })
    {
        return Err(
            "The Barotrauma provider requires an exactly verified 1.13.4.0 or 1.13.5.0 assembly."
                .into(),
        );
    }
    Ok(())
}

fn words(value: &str) -> Vec<String> {
    let chars: Vec<char> = value.chars().collect();
    let mut result = Vec::new();
    let mut word = String::new();
    for (i, c) in chars.iter().copied().enumerate() {
        if !c.is_ascii_alphanumeric() {
            if !word.is_empty() {
                result.push(std::mem::take(&mut word).to_ascii_lowercase());
            }
            continue;
        }
        if i > 0
            && c.is_ascii_uppercase()
            && (chars[i - 1].is_ascii_lowercase()
                || chars[i - 1].is_ascii_digit()
                || chars[i - 1].is_ascii_uppercase()
                    && chars.get(i + 1).is_some_and(char::is_ascii_lowercase))
            && !word.is_empty()
        {
            result.push(std::mem::take(&mut word).to_ascii_lowercase());
        }
        word.push(c);
    }
    if !word.is_empty() {
        result.push(word.to_ascii_lowercase());
    }
    result
}
fn normalized(value: &str) -> String {
    let value = value
        .strip_prefix('<')
        .and_then(|v| v.strip_suffix(">k__BackingField"))
        .unwrap_or(value);
    value
        .strip_prefix("m_")
        .unwrap_or(value)
        .chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}
fn local_name(name: &str, noun: &str, index: bool) -> bool {
    let name = normalized(name);
    [
        "my",
        "local",
        "current",
        "controlled",
        "main",
        "active",
        "own",
    ]
    .iter()
    .any(|prefix| {
        name == format!("{prefix}{noun}")
            || index
                && (name == format!("{prefix}{noun}index") || name == format!("{prefix}{noun}slot"))
            || !index && name == *prefix
    })
}
fn find_player(ctx: &Context, members: &[Value], notes: &mut Vec<Value>) -> Option<Value> {
    let static_fields: Vec<_> = members
        .iter()
        .filter(|m| s(m, "kind") == "Field" && b(m, "isStatic"))
        .collect();
    if static_fields.iter().any(|m| {
        s(m, "module") == "RoR2.dll"
            && s(m, "declaringType") == "RoR2.LocalUserManager"
            && s(m, "name") == "localUsersList"
            && s(m, "valueType") == "System.Collections.Generic.List`1<RoR2.LocalUser>"
    }) && members.iter().any(|m| {
        s(m, "module") == "RoR2.dll"
            && s(m, "declaringType") == "RoR2.LocalUser"
            && s(m, "name") == "<cachedBody>k__BackingField"
            && s(m, "valueType") == "RoR2.CharacterBody"
            && !b(m, "isStatic")
    }) && ctx
        .resolve("RoR2.CharacterBody", "RoR2.dll")
        .is_some_and(|t| !b(t, "isValueType") && !b(t, "isEnum"))
    {
        let reason = "LocalUserManager.localUsersList[0].cachedBody, the first local player's survivor body (null outside a run)";
        notes.push(json!(format!(
            "Player alias from the known Risk of Rain 2 path {reason}."
        )));
        return Some(
            json!({"module":"RoR2.dll","declaringType":"RoR2.LocalUserManager","field":"localUsersList","fieldType":"System.Collections.Generic.List`1<RoR2.LocalUser>","playerModule":"RoR2.dll","playerType":"RoR2.CharacterBody","indexField":null,"reason":reason,"hop":{"slot":0,"module":"RoR2.dll","declaringType":"RoR2.LocalUser","field":"<cachedBody>k__BackingField"}}),
        );
    }
    let bad = [
        "sdk",
        "service",
        "services",
        "api",
        "auth",
        "authentication",
        "account",
        "accounts",
        "profile",
        "profiles",
        "social",
        "platform",
        "lobby",
        "network",
        "networking",
        "server",
        "client",
        "clone",
        "copy",
        "cache",
        "cached",
        "dead",
        "preview",
        "template",
        "dummy",
        "ghost",
    ];
    let mut candidates = Vec::new();
    let mut ambiguous = false;
    for root in &static_fields {
        let array = s(root, "valueType").ends_with("[]");
        let element = s(root, "valueType")
            .strip_suffix("[]")
            .unwrap_or(s(root, "valueType"));
        let short = short(element).to_ascii_lowercase();
        let noun = if short.ends_with("character") {
            "character"
        } else if short.ends_with("player") {
            "player"
        } else {
            continue;
        };
        let normal = normalized(s(root, "name"));
        if (!array && !local_name(s(root, "name"), noun, false))
            || (array
                && normal != noun
                && normal != format!("{noun}s")
                && !(normal.ends_with(&format!("{noun}s"))
                    && local_name(s(root, "name"), &format!("{noun}s"), false)))
        {
            continue;
        }
        if words(&format!(
            "{}.{}.{}",
            s(root, "module"),
            s(root, "declaringType"),
            s(root, "name")
        ))
        .iter()
        .any(|w| bad.contains(&w.as_str()))
            || !words(s(root, "declaringType")).iter().any(|w| {
                [
                    "game",
                    "gameplay",
                    "world",
                    "player",
                    "character",
                    "actor",
                    "scene",
                    "level",
                    "main",
                ]
                .contains(&w.as_str())
            })
        {
            continue;
        }
        let Some(ty) = ctx.resolve(element, s(root, "module")) else {
            continue;
        };
        if b(ty, "isEnum")
            || b(ty, "isValueType")
            || b(ty, "isGeneric")
            || words(&format!("{}.{}", s(ty, "module"), s(ty, "fullName")))
                .iter()
                .any(|w| bad.contains(&w.as_str()))
            || !gameplay(ctx, ty)
        {
            continue;
        }
        let index = if array {
            let found: Vec<_> = static_fields
                .iter()
                .filter(|m| {
                    s(m, "module") == s(root, "module")
                        && s(m, "declaringType") == s(root, "declaringType")
                        && s(m, "valueType") == "System.Int32"
                        && local_name(s(m, "name"), noun, true)
                })
                .collect();
            if found.len() > 1 {
                ambiguous = true;
                continue;
            }
            if found.len() != 1 {
                continue;
            }
            Some(s(found[0], "name"))
        } else {
            None
        };
        let owner = crate::util::short(s(root, "declaringType"));
        let reason = format!(
            "{owner}.{}{}",
            s(root, "name"),
            index.map(|i| format!("[{owner}.{i}]")).unwrap_or_default()
        );
        candidates.push(json!({"module":s(root,"module"),"declaringType":s(root,"declaringType"),"field":s(root,"name"),"fieldType":s(root,"valueType"),"playerModule":s(ty,"module"),"playerType":s(ty,"fullName"),"indexField":index,"reason":reason}));
    }
    if ambiguous || candidates.len() > 1 {
        notes.push(json!("Several local gameplay player roots or selectors are possible; no player alias was selected. Use game.Types to choose an explicit path."));
        None
    } else if candidates.is_empty() {
        notes.push(json!("No unambiguous local gameplay player root was found. Use game.Types to explore the API without a player alias."));
        None
    } else {
        notes.push(json!(format!(
            "Player alias from an explicit local/controlled gameplay root: {}.",
            s(&candidates[0], "reason")
        )));
        candidates.pop()
    }
}
fn gameplay(ctx: &Context, ty: &Value) -> bool {
    let mut current = Some(ty);
    let mut seen = HashSet::new();
    let (mut state, mut behavior, mut health, mut spatial) = (false, false, false, false);
    while let Some(t) = current {
        if seen.len() >= 32 || !seen.insert(key(t)) {
            break;
        }
        if [
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Behaviour",
            "UnityEngine.Component",
        ]
        .contains(&s(t, "baseType"))
        {
            return true;
        }
        for f in a(t, "fields")
            .iter()
            .filter(|f| !b(f, "isStatic") && !b(f, "isLiteral"))
        {
            let ws = words(s(f, "name"));
            state |= ws.iter().any(|w| {
                [
                    "health",
                    "hp",
                    "vitality",
                    "life",
                    "stamina",
                    "mana",
                    "ammo",
                    "inventory",
                    "weapon",
                    "position",
                    "velocity",
                    "transform",
                ]
                .contains(&w.as_str())
            });
            health |= ws
                .iter()
                .any(|w| ["health", "hp", "vitality"].contains(&w.as_str()));
            spatial |= [
                "UnityEngine.Vector2",
                "UnityEngine.Vector3",
                "Microsoft.Xna.Framework.Vector2",
            ]
            .contains(&s(f, "fieldType"))
                || ws
                    .iter()
                    .any(|w| ["position", "transform"].contains(&w.as_str()));
        }
        behavior |= a(t, "methodSignatures").iter().any(|m| {
            !b(m, "isStatic")
                && words(s(m, "name")).iter().any(|w| {
                    [
                        "heal", "damage", "kill", "revive", "move", "teleport", "jump", "attack",
                        "shoot", "respawn",
                    ]
                    .contains(&w.as_str())
                })
        });
        current = ctx.resolve(s(t, "baseType"), s(t, "module"));
    }
    state && behavior || health && spatial
}
