use crate::{ir::*, util::*};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashSet};

pub fn plan(catalog: &Value, game_name: &str) -> Result<Value> {
    let prefix = identifier(game_name, "Game");
    let mut notes = a(catalog, "warnings").to_vec();
    if b(catalog, "truncated") {
        notes.push(json!(
            "The metadata catalog is partial because discovery limits were reached."
        ));
    }
    let player = find_player(catalog, &mut notes);
    let mut result = json!({"gameName":game_name,"prefix":prefix,"rootModule":"","rootType":"Statics","player":player,"playerMembers":[],"rootMembers":[],"notes":notes,"reachableMembers":a(catalog,"candidates"),"collections":a(catalog,"collections"),"embeddedResources":{}});
    if let Some(player) = result.get("player").filter(|p| !p.is_null()).cloned() {
        let names = class_names(
            &prefix,
            s(&player, "playerType"),
            s(&player, "declaringType"),
        );
        let player_type = resolve(
            catalog,
            s(&player, "playerType"),
            s(&player, "playerModule"),
        )
        .ok_or("Selected player type disappeared")?;
        let root_type = resolve(catalog, s(&player, "declaringType"), s(&player, "module"))
            .ok_or("Selected root type disappeared")?;
        result["rootModule"] = player["module"].clone();
        result["rootType"] = player["declaringType"].clone();
        result["playerMembers"] = json!(members(catalog, player_type, &names.1, false));
        result["rootMembers"] = json!(members(catalog, root_type, &names.2, true));
    } else {
        result["notes"].as_array_mut().unwrap().push(json!("No unambiguous local player alias was found. Use game.Statics to explore the available roots."));
        if a(catalog, "candidates").is_empty() && a(catalog, "collections").is_empty() {
            return Err("No supported reachable game fields were found".into());
        }
    }
    result["memberIndexJson"] =
        json!(serde_json::to_string(&index(&result, catalog)?).map_err(|e| e.to_string())?);
    Ok(result)
}
fn resolve<'a>(catalog: &'a Value, name: &str, module: &str) -> Option<&'a Value> {
    let types = a(catalog, "types")
        .iter()
        .filter(|t| s(t, "fullName") == name)
        .collect::<Vec<_>>();
    let local = types
        .iter()
        .copied()
        .filter(|t| s(t, "module").eq_ignore_ascii_case(module))
        .collect::<Vec<_>>();
    if !local.is_empty() {
        return if local.len() == 1 {
            Some(local[0])
        } else {
            None
        };
    }
    let candidates = types
        .into_iter()
        .filter(|t| !s(t, "module").to_lowercase().contains("server"))
        .collect::<Vec<_>>();
    if candidates.len() == 1 {
        Some(candidates[0])
    } else {
        None
    }
}
fn local(name: &str) -> bool {
    let name = name.to_lowercase();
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
    .any(|p| name.starts_with(p))
}
fn copy(name: &str) -> bool {
    let name = name.to_lowercase();
    [
        "client", "clone", "visual", "net", "server", "temp", "dummy", "old", "last", "prev",
        "copy", "default", "template", "ghost", "preview", "cache", "dead",
    ]
    .iter()
    .any(|part| name.contains(part))
}
fn find_player(catalog: &Value, notes: &mut Vec<Value>) -> Value {
    let mut candidates = Vec::new();
    for ty in a(catalog, "types").iter().filter(|t| {
        !b(t, "isGeneric")
            && !b(t, "isEnum")
            && !s(t, "fullName").starts_with("System.")
            && !s(t, "fullName").starts_with("Microsoft.")
    }) {
        for field in a(ty, "fields")
            .iter()
            .filter(|f| b(f, "isStatic") && !b(f, "isLiteral") && !b(f, "isThreadStatic"))
        {
            let ft = s(field, "fieldType");
            let array = ft.ends_with("[]");
            let element = ft.strip_suffix("[]").unwrap_or(ft);
            if element.ends_with("[]") {
                continue;
            }
            let Some(player) = resolve(catalog, element, s(ty, "module")) else {
                continue;
            };
            let short_name = short(s(player, "fullName")).to_lowercase();
            if b(player, "isValueType")
                || b(player, "isEnum")
                || b(player, "isGeneric")
                || !(short_name.ends_with("player") || short_name.ends_with("character"))
            {
                continue;
            }
            let mut score = if s(ty, "module").to_lowercase().contains("server") {
                -200
            } else {
                0
            };
            if copy(s(field, "name")) {
                score -= 200;
            }
            let mut index = Value::Null;
            if array {
                let field_name = s(field, "name").to_lowercase();
                if ![
                    "player",
                    "players",
                    "character",
                    "characters",
                    &short_name,
                    &format!("{short_name}s"),
                ]
                .contains(&field_name.as_str())
                    && !local(s(field, "name"))
                {
                    continue;
                }
                let indices = a(ty, "fields")
                    .iter()
                    .filter(|f| {
                        b(f, "isStatic")
                            && !b(f, "isLiteral")
                            && !b(f, "isThreadStatic")
                            && s(f, "fieldType") == "System.Int32"
                            && local(s(f, "name"))
                            && !copy(s(f, "name"))
                            && (s(f, "name").to_lowercase().contains(&short_name)
                                || s(f, "name").to_lowercase().ends_with("index"))
                    })
                    .collect::<Vec<_>>();
                if indices.len() != 1 {
                    if indices.len() > 1 {
                        notes.push(json!(format!("Several local indices could select {}.{}; no player alias was selected from this array.",s(ty,"fullName"),s(field,"name"))));
                    }
                    continue;
                }
                index = indices[0]["name"].clone();
                score += 100;
            } else if local(s(field, "name")) {
                score += 90;
            }
            let reason = format!(
                "{}.{}{}",
                short(s(ty, "fullName")),
                s(field, "name"),
                if array {
                    format!("[{}.{}]", short(s(ty, "fullName")), string(&index))
                } else {
                    String::new()
                }
            );
            candidates.push((score,json!({"module":ty["module"],"declaringType":ty["fullName"],"field":field["name"],"fieldType":field["fieldType"],"playerModule":player["module"],"playerType":player["fullName"],"indexField":index,"reason":reason,"hop":null})));
        }
    }
    candidates.sort_by(|a, b| b.0.cmp(&a.0).then(s(&a.1, "reason").cmp(s(&b.1, "reason"))));
    if candidates.first().is_none_or(|c| c.0 <= 0) {
        return Value::Null;
    }
    if candidates
        .iter()
        .skip(1)
        .any(|c| c.0 > 0 && c.1 != candidates[0].1)
    {
        notes.push(json!(
            "Several local player roots are available; none was selected automatically."
        ));
        return Value::Null;
    }
    notes.push(json!(format!(
        "Local player: {}.",
        s(&candidates[0].1, "reason")
    )));
    for (_, candidate) in candidates.iter().skip(1) {
        if s(candidate, "reason") != s(&candidates[0].1, "reason") {
            notes.push(json!(format!(
                "Not used: {} - possible copy, cache or secondary player root.",
                s(candidate, "reason")
            )));
        }
    }
    candidates[0].1.clone()
}
fn scalar_field(
    catalog: &Value,
    name: &str,
    module: &str,
) -> Option<(String, String, bool, String)> {
    if let Some((cs, kind, boolean)) = scalar(name) {
        return Some((cs.into(), kind.into(), boolean, String::new()));
    }
    let ty = resolve(catalog, name, module)?;
    if !b(ty, "isEnum") {
        return None;
    }
    let backing = a(ty, "fields")
        .iter()
        .find(|f| !b(f, "isStatic") && s(f, "name") == "value__")?;
    let (cs, kind, boolean) = scalar(s(backing, "fieldType"))?;
    if boolean || cs == "float" || cs == "double" {
        return None;
    }
    Some((cs.into(), kind.into(), false, s(ty, "fullName").into()))
}
fn step(ty: &Value, field: &Value) -> Value {
    json!({"kind":"Field","declaringModule":ty["module"],"declaringType":ty["fullName"],"name":field["name"],"fieldType":field["fieldType"]})
}
fn members(catalog: &Value, start: &Value, class: &str, statics: bool) -> Vec<Value> {
    let mut result = Vec::new();
    let mut names = reserved(class);
    names.extend(["Slot", "At"].map(str::to_string));
    let mut declarations = names.clone();
    declarations.extend(["get_Slot", "set_Slot"].map(str::to_string));
    let mut current = Some(start);
    let mut depth = 0;
    while let Some(ty) = current {
        depth += 1;
        if depth > 32 {
            break;
        }
        for field in a(ty, "fields").iter().filter(|f| {
            b(f, "isStatic") == statics
                && !b(f, "isLiteral")
                && (!statics || !b(f, "isThreadStatic"))
        }) {
            let mut add = |raw: &str,
                           scalar: (String, String, bool, String),
                           readonly: bool,
                           path: Vec<Value>,
                           description: String| {
                if result.len() >= 2000 {
                    return;
                }
                let Some(property) = property_name(raw) else {
                    return;
                };
                if !names.insert(property.clone()) {
                    return;
                }
                let property = unique(&mut declarations, &property, true);
                result.push(json!({"property":property,"cSharpType":scalar.0,"valueKind":scalar.1,"isBoolean":scalar.2,"enumTypeName":scalar.3,"readOnly":readonly,"path":path,"description":description}));
            };
            if let Some(sc) = scalar_field(catalog, s(field, "fieldType"), s(ty, "module")) {
                add(
                    s(field, "name"),
                    sc,
                    b(field, "isReadOnly"),
                    vec![step(ty, field)],
                    format!(
                        "{}.{} ({})",
                        s(ty, "fullName"),
                        s(field, "name"),
                        s(field, "fieldType")
                    ),
                );
            } else if !statics
                && let Some(structure) = resolve(catalog, s(field, "fieldType"), s(ty, "module"))
                    .filter(|t| b(t, "isValueType") && !b(t, "isEnum") && !b(t, "isGeneric"))
            {
                let parts = a(structure, "fields")
                    .iter()
                    .filter(|f| !b(f, "isStatic") && !b(f, "isLiteral"))
                    .collect::<Vec<_>>();
                if (1..=8).contains(&parts.len()) {
                    for part in parts {
                        if let Some(sc) =
                            scalar_field(catalog, s(part, "fieldType"), s(structure, "module"))
                        {
                            add(
                                &format!("{}_{}", s(field, "name"), s(part, "name")),
                                sc,
                                b(field, "isReadOnly") || b(part, "isReadOnly"),
                                vec![step(ty, field), step(structure, part)],
                                format!(
                                    "{}.{}.{} ({})",
                                    s(ty, "fullName"),
                                    s(field, "name"),
                                    s(part, "name"),
                                    s(part, "fieldType")
                                ),
                            );
                        }
                    }
                }
            }
        }
        if statics {
            break;
        }
        current = resolve(catalog, s(ty, "baseType"), s(ty, "module"));
    }
    result
}
pub fn class_names(prefix: &str, player: &str, root: &str) -> (String, String, String, String) {
    let game = format!("{prefix}Game");
    let mut names: HashSet<String> = [
        game.clone(),
        "GameField".into(),
        "GameRecipes".into(),
        "GameCollectionValue".into(),
        "GameReadOnlyCollectionValue".into(),
    ]
    .into_iter()
    .collect();
    let mut pick = |stem: String| {
        let mut name = stem.clone();
        let mut suffix = 2;
        while !names.insert(name.clone()) {
            name = format!("{stem}{suffix}");
            suffix += 1;
        }
        name
    };
    let player = pick(format!("{prefix}{}", identifier(short(player), "Player")));
    let root_class = pick(format!("{prefix}{}", identifier(short(root), "Statics")));
    let mut root_property = identifier(short(root), "Statics");
    if ["Player", "PlayerAt", "Statics", game.as_str()].contains(&root_property.as_str()) {
        root_property.push_str("Statics");
    }
    (game, player, root_class, root_property)
}
#[derive(Clone)]
pub struct WorldMember {
    pub candidate: Value,
    pub collection: bool,
    pub name: String,
}
#[derive(Clone)]
pub struct WorldRoot {
    pub property: String,
    pub class: String,
    pub members: Vec<WorldMember>,
}
pub fn worlds(plan: &Value) -> Vec<WorldRoot> {
    let prefix = s(plan, "prefix");
    let mut groups: BTreeMap<(String, String), Vec<(Value, bool)>> = BTreeMap::new();
    for (candidate, collection) in a(plan, "reachableMembers")
        .iter()
        .map(|c| (c, false))
        .chain(
            a(plan, "collections")
                .iter()
                .map(|c| (&c["template"], true)),
        )
    {
        groups
            .entry((
                s(&candidate["recipe"], "module").into(),
                s(&candidate["recipe"], "typeName").into(),
            ))
            .or_default()
            .push((candidate.clone(), collection));
    }
    let mut used = reserved(&format!("{prefix}__WorldValues"));
    groups
        .into_iter()
        .enumerate()
        .map(|(index, ((_module, ty), values))| {
            let stem = identifier(short(&ty), "Root");
            let mut property = stem.clone();
            let mut suffix = 2;
            while !used.insert(property.clone()) {
                property = format!("{stem}{suffix}");
                suffix += 1;
            }
            let class = format!("{prefix}__RootValues{index}");
            let mut names = reserved(&class);
            let members = values
                .into_iter()
                .map(|(candidate, collection)| {
                    let recipe = &candidate["recipe"];
                    let raw = format!(
                        "{}{}",
                        s(recipe, "staticField"),
                        a(recipe, "fieldPath")
                            .iter()
                            .filter(|step| s(step, "kind") == "Field" || s(step, "kind").is_empty())
                            .map(|step| format!("_{}", s(step, "name")))
                            .collect::<String>()
                    );
                    let stem = property_name(&raw).unwrap_or_else(|| identifier(&raw, "Value"));
                    let name = unique(&mut names, &stem, true);
                    WorldMember {
                        candidate,
                        collection,
                        name,
                    }
                })
                .collect();
            WorldRoot {
                property,
                class,
                members,
            }
        })
        .collect()
}
fn index(plan: &Value, catalog: &Value) -> Result<Vec<Value>> {
    let mut result = Vec::new();
    let mut identities = HashSet::new();
    let token = |module: &str, ty: &str, name: &str| {
        let found = a(catalog, "types")
            .iter()
            .filter(|t| s(t, "module") == module && s(t, "fullName") == ty)
            .flat_map(|t| a(t, "fields"))
            .filter(|f| s(f, "name") == name)
            .collect::<Vec<_>>();
        if found.len() == 1 {
            n(found[0], "metadataToken")
        } else {
            0
        }
    };
    for root in worlds(plan) {
        for member in root.members {
            let c = &member.candidate;
            let recipe = &c["recipe"];
            let terminal = a(recipe, "fieldPath")
                .iter()
                .rev()
                .find(|step| s(step, "kind") == "Field" || s(step, "kind").is_empty());
            let (module, ty, name) = if let Some(t) = terminal {
                (s(t, "declaringModule"), s(t, "declaringType"), s(t, "name"))
            } else {
                (
                    s(recipe, "module"),
                    s(recipe, "typeName"),
                    s(recipe, "staticField"),
                )
            };
            let mut row = member_index(
                ty,
                name,
                s(c, "displayPath"),
                (
                    true,
                    if member.collection {
                        "Choose an index or unique key"
                    } else if b(c, "canWrite") {
                        ""
                    } else {
                        "Read-only"
                    },
                ),
                module,
                token(module, ty, name),
                if member.collection {
                    "Collection"
                } else {
                    "Field"
                },
            );
            let scalar = value_type(s(recipe, "valueKind"), b(recipe, "isBoolean"))?;
            let property_type = if member.collection {
                format!(
                    "{}<{scalar}>",
                    if b(c, "canWrite") {
                        "GameCollectionValue"
                    } else {
                        "GameReadOnlyCollectionValue"
                    }
                )
            } else {
                scalar.into()
            };
            row["helperSignature"] = json!(format!(
                "{property_type} game.Statics.{}.{} {}",
                root.property,
                member.name,
                if member.collection || !b(c, "canWrite") {
                    "{ get; }"
                } else {
                    "{ get; set; }"
                }
            ));
            if member.name != name {
                row["helperName"] = json!(member.name);
            }
            identities.insert((module.to_string(), ty.to_string(), name.to_string()));
            result.push(row);
        }
    }
    let names = class_names(
        s(plan, "prefix"),
        s(&plan["player"], "playerType"),
        s(plan, "rootType"),
    );
    for (members, receiver) in [
        (a(plan, "playerMembers"), "game.Player".to_string()),
        (a(plan, "rootMembers"), format!("game.{}", names.3)),
    ] {
        for member in members {
            let field = a(member, "path").last().ok_or("Alias has no field path")?;
            let (module, ty, name) = (
                s(field, "declaringModule"),
                s(field, "declaringType"),
                s(field, "name"),
            );
            let mut row = member_index(
                ty,
                name,
                s(member, "description"),
                (
                    true,
                    if b(member, "readOnly") {
                        "Read-only"
                    } else {
                        ""
                    },
                ),
                module,
                token(module, ty, name),
                "Field",
            );
            row["helperSignature"] = json!(format!(
                "{} {receiver}.{} {}",
                s(member, "cSharpType"),
                s(member, "property"),
                if b(member, "readOnly") {
                    "{ get; }"
                } else {
                    "{ get; set; }"
                }
            ));
            if s(member, "property") != name {
                row["helperName"] = member["property"].clone();
            }
            identities.insert((module.into(), ty.into(), name.into()));
            result.push(row);
        }
    }
    for ty in a(catalog, "types") {
        for f in a(ty, "fields") {
            if identities.contains(&(
                s(ty, "module").into(),
                s(ty, "fullName").into(),
                s(f, "name").into(),
            )) {
                continue;
            }
            result.push(member_index(s(ty,"fullName"), s(f,"name"), s(f,"fieldType"), (false, if b(f,"isLiteral"){"Constant has no runtime field storage"}else if b(f,"isThreadStatic"){"Thread-local field requires an explicit runtime thread"}else if !s(f,"limitation").is_empty(){s(f,"limitation")}else{"No supported scalar or collection path was discovered from an available static root"}), s(ty,"module"), n(f,"metadataToken"), "Field"));
        }
        for m in a(ty, "methodSignatures") {
            let signature = format!(
                "{}{} {}({})",
                if b(m, "isStatic") { "static " } else { "" },
                s(m, "returnType"),
                s(m, "name"),
                a(m, "parameterTypes")
                    .iter()
                    .map(string)
                    .collect::<Vec<_>>()
                    .join(", ")
            );
            result.push(member_index(
                s(ty, "fullName"),
                s(m, "name"),
                &signature,
                (
                    false,
                    "A compatible game-thread runtime provider is required",
                ),
                s(ty, "module"),
                n(m, "metadataToken"),
                "Method",
            ));
        }
    }
    if result.len() > 1_000_000 {
        return Err("Member index exceeds one million entries".into());
    }
    Ok(result)
}

pub fn assembly(plan: &Value) -> Result<Value> {
    let prefix = s(plan, "prefix");
    let mut context = DirectBuilder::new(prefix);
    let game = context.class(&format!("{prefix}Game"), false);
    let world = context.class(&format!("{prefix}__WorldValues"), false);
    context.child(game, "Statics", world);
    if let Some(player) = plan.get("player").filter(|p| !p.is_null()) {
        let names = class_names(prefix, s(player, "playerType"), s(plan, "rootType"));
        let player_class = context.class(&names.1, true);
        let root = context.class(&names.2, false);
        context.child(game, &names.3, root);
        let getter = vec![
            arg(0),
            call(&context.get_api, vec![]),
            int(-1),
            new(&format!("{}.ctor", names.1)),
            op("ret"),
        ];
        context
            .build
            .property(game, "Player", json!(names.1), getter, None);
        if player.get("indexField").is_some_and(|i| !i.is_null()) {
            context.build.method(
                game,
                "PlayerAt",
                json!(names.1),
                vec![param("slot", json!("i4"))],
                vec![
                    arg(0),
                    call(&context.get_api, vec![]),
                    arg(1),
                    new(&format!("{}.ctor", names.1)),
                    op("ret"),
                ],
                None,
            );
        }
        for member in a(plan, "playerMembers") {
            let mut steps = Vec::new();
            if !s(player, "indexField").is_empty() {
                steps.push(json!({"kind":"ArrayElement","elementType":player["playerType"],"elementModule":player["playerModule"],"selector":{"kind":"StaticFieldIndex","staticIndex":{"module":player["module"],"typeName":player["declaringType"],"field":player["indexField"]}}}));
            }
            steps.extend(a(member, "path").to_vec());
            let recipe = json!({"module":player["module"],"typeName":player["declaringType"],"staticField":player["field"],"staticFieldType":player["fieldType"],"fieldPath":steps,"valueKind":member["valueKind"],"isBoolean":member["isBoolean"],"enumTypeName":member["enumTypeName"],"isReadOnly":member["readOnly"]});
            context.scalar(
                player_class,
                s(member, "property"),
                sig(s(member, "cSharpType")),
                &recipe,
                !b(member, "readOnly"),
            );
        }
        for member in a(plan, "rootMembers") {
            let field = &a(member, "path")[0];
            let recipe = json!({"module":plan["rootModule"],"typeName":plan["rootType"],"staticField":field["name"],"staticFieldType":field["fieldType"],"fieldPath":[],"valueKind":member["valueKind"],"isBoolean":member["isBoolean"],"enumTypeName":member["enumTypeName"],"isReadOnly":member["readOnly"]});
            context.scalar(
                root,
                s(member, "property"),
                sig(s(member, "cSharpType")),
                &recipe,
                !b(member, "readOnly"),
            );
        }
    }
    let world_roots = worlds(plan);
    if world_roots
        .iter()
        .any(|r| r.members.iter().any(|m| m.collection))
    {
        context.collections();
    }
    let mut nested_count = 0;
    for root in world_roots {
        let owner = context.class(&root.class, false);
        context.child(world, &root.property, owner);
        let mut names = reserved(&root.class);
        let mut tree = Node::default();
        for member in root.members {
            unique(&mut names, &member.name, true);
            let recipe = &member.candidate["recipe"];
            let signature = sig(value_type(s(recipe, "valueKind"), b(recipe, "isBoolean"))?);
            if member.collection {
                let name = if b(&member.candidate, "canWrite") {
                    "GameCollectionValue`1"
                } else {
                    "GameReadOnlyCollectionValue`1"
                };
                let ty = generic(json!(name), vec![signature]);
                let constructor = context.build.method_ref(
                    ty.clone(),
                    ".ctor",
                    json!("void"),
                    vec![context.api.clone(), json!("string")],
                    true,
                    0,
                );
                context.build.property(
                    owner,
                    &member.name,
                    ty,
                    vec![
                        arg(0),
                        call(&context.get_api, vec![]),
                        text(&dotnet_json(recipe)),
                        new(&constructor),
                        op("ret"),
                    ],
                    None,
                );
            } else {
                context.scalar(
                    owner,
                    &member.name,
                    signature,
                    recipe,
                    b(&member.candidate, "canWrite"),
                );
                if a(recipe, "fieldPath")
                    .iter()
                    .all(|s| s.get("kind").is_none_or(|k| k == "Field"))
                {
                    let mut node = &mut tree;
                    let parts = std::iter::once(s(recipe, "staticField"))
                        .chain(a(recipe, "fieldPath").iter().map(|step| s(step, "name")));
                    for part in parts {
                        if !node.children.iter().any(|(name, _)| name == part) {
                            node.children.push((part.into(), Node::default()));
                        }
                        node = &mut node
                            .children
                            .iter_mut()
                            .find(|(name, _)| name == part)
                            .unwrap()
                            .1;
                    }
                    if node
                        .candidate
                        .as_ref()
                        .is_some_and(|c| c["recipe"] != *recipe)
                    {
                        node.ambiguous = true;
                    } else {
                        node.candidate = Some(member.candidate.clone());
                    }
                }
            }
        }
        context.nested(prefix, &tree, owner, &mut names, false, &mut nested_count)?;
    }
    Ok(context.build.root)
}
#[derive(Default)]
struct Node {
    children: Vec<(String, Node)>,
    candidate: Option<Value>,
    ambiguous: bool,
}
struct DirectBuilder {
    build: Builder,
    api: Value,
    base: Value,
    ctor: String,
    get_api: String,
    get_slot: String,
    read: String,
    write: String,
}
impl DirectBuilder {
    fn new(prefix: &str) -> Self {
        let mut build = Builder::new(&format!("{prefix}GameHelper"));
        let api = build.external("ITrainerScriptApi", false);
        let base = build.external("RustDirectHelperObject", false);
        let ctor = build.method_ref(
            base.clone(),
            ".ctor",
            json!("void"),
            vec![api.clone(), json!("i4")],
            true,
            0,
        );
        let get_api = build.method_ref(base.clone(), "get_Api", api.clone(), vec![], true, 0);
        let get_slot = build.method_ref(base.clone(), "get_Slot", json!("i4"), vec![], true, 0);
        let read = build.core_method(
            "RustDirectHelperRuntime",
            "Read",
            json!("!!0"),
            vec![api.clone(), json!("string"), json!("i4")],
            false,
            1,
        );
        let write = build.core_method(
            "RustDirectHelperRuntime",
            "Write",
            json!("void"),
            vec![api.clone(), json!("string"), json!("i4"), json!("!!0")],
            false,
            1,
        );
        Self {
            build,
            api,
            base,
            ctor,
            get_api,
            get_slot,
            read,
            write,
        }
    }
    fn class(&mut self, name: &str, slot: bool) -> usize {
        let owner = self.build.class(name, self.base.clone(), true);
        let mut parameters = vec![param("api", self.api.clone())];
        if slot {
            parameters.push(param("slot", json!("i4")));
        }
        self.build.method(
            owner,
            ".ctor",
            json!("void"),
            parameters,
            vec![
                arg(0),
                arg(1),
                if slot { arg(2) } else { int(-1) },
                call(&self.ctor, vec![]),
                op("ret"),
            ],
            Some(format!("{name}.ctor")),
        );
        owner
    }
    fn child(&mut self, owner: usize, name: &str, child: usize) {
        let child = self.build.name(child);
        self.build.property(
            owner,
            name,
            json!(child),
            vec![
                arg(0),
                call(&self.get_api, vec![]),
                new(&format!("{child}.ctor")),
                op("ret"),
            ],
            None,
        );
    }
    fn scalar(&mut self, owner: usize, name: &str, ty: Value, recipe: &Value, writable: bool) {
        let args = vec![
            arg(0),
            call(&self.get_api, vec![]),
            text(&dotnet_json(recipe)),
            arg(0),
            call(&self.get_slot, vec![]),
        ];
        let mut get = args.clone();
        get.extend([call(&self.read, vec![ty.clone()]), op("ret")]);
        let set = if writable {
            let mut set = args;
            set.extend([arg(1), call(&self.write, vec![ty.clone()]), op("ret")]);
            Some(set)
        } else {
            None
        };
        self.build.property(owner, name, ty, get, set);
    }
    fn collections(&mut self) {
        let support = self
            .build
            .external("RustGameReadOnlyCollectionValue`1", false);
        let support = generic(support, vec![json!("!0")]);
        let read_only = self
            .build
            .class("GameReadOnlyCollectionValue`1", support.clone(), false);
        let gp = struct_parameter(&mut self.build);
        self.build.owner(read_only)["genericParameters"] = json!([gp]);
        let ctor = self.build.method_ref(
            support.clone(),
            ".ctor",
            json!("void"),
            vec![self.api.clone(), json!("string")],
            true,
            0,
        );
        self.build.method(
            read_only,
            ".ctor",
            json!("void"),
            vec![
                param("api", self.api.clone()),
                param("recipe", json!("string")),
            ],
            vec![arg(0), arg(1), arg(2), call(&ctor, vec![]), op("ret")],
            None,
        );
        let base = generic(json!("GameReadOnlyCollectionValue`1"), vec![json!("!0")]);
        let writable = self
            .build
            .class("GameCollectionValue`1", base.clone(), true);
        let gp = struct_parameter(&mut self.build);
        self.build.owner(writable)["genericParameters"] = json!([gp]);
        let ctor = self.build.method_ref(
            base,
            ".ctor",
            json!("void"),
            vec![self.api.clone(), json!("string")],
            true,
            0,
        );
        self.build.method(
            writable,
            ".ctor",
            json!("void"),
            vec![
                param("api", self.api.clone()),
                param("recipe", json!("string")),
            ],
            vec![arg(0), arg(1), arg(2), call(&ctor, vec![]), op("ret")],
            None,
        );
        let key = self.build.external("ManagedCollectionKey", false);
        for (name, ty) in [("At", json!("i4")), ("Key", key)] {
            let target = self.build.method_ref(
                support.clone(),
                &format!("Write{name}"),
                json!("void"),
                vec![ty.clone(), json!("!0")],
                true,
                0,
            );
            self.build.method(
                writable,
                &format!("Set{name}"),
                json!("void"),
                vec![param("selector", ty), param("value", json!("!0"))],
                vec![arg(0), arg(1), arg(2), call(&target, vec![]), op("ret")],
                None,
            );
        }
    }
    fn nested(
        &mut self,
        prefix: &str,
        parent: &Node,
        owner: usize,
        names: &mut HashSet<String>,
        leaves: bool,
        count: &mut usize,
    ) -> Result<()> {
        for (raw, node) in &parent.children {
            if node.children.is_empty() && (!leaves || node.candidate.is_none() || node.ambiguous) {
                continue;
            }
            let name = unique(
                names,
                &property_name(raw).unwrap_or_else(|| identifier(raw, "Value")),
                true,
            );
            if node.children.is_empty() {
                let c = node.candidate.as_ref().unwrap();
                self.scalar(
                    owner,
                    &name,
                    sig(value_type(
                        s(&c["recipe"], "valueKind"),
                        b(&c["recipe"], "isBoolean"),
                    )?),
                    &c["recipe"],
                    b(c, "canWrite"),
                );
            } else {
                let class = format!("{prefix}__ObjectValues{}", *count);
                *count += 1;
                let child = self.class(&class, false);
                self.child(owner, &name, child);
                self.nested(prefix, node, child, &mut reserved(&class), true, count)?;
            }
        }
        Ok(())
    }
}
