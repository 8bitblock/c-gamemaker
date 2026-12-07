use crate::{ir::*, recipe, source, util::*};
use base64::Engine;
use serde_json::{Map, Value, json};
use std::collections::{BTreeMap, HashSet};

const RECIPE_LIMIT: &str = "User-defined memory recipe; verify its meaning in the selected game. Raw writes do not run engine setters.";
const GLACIER_HASHES: [&str; 2] = [
    "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF",
    "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52",
];
const APEX_HASH: &str = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
fn complete(mut plan: Value, mut assembly: Value, resources: Vec<(&str, Value)>) -> Result<Value> {
    let mut embedded = Map::new();
    for (name, value) in resources {
        let encoded = base64::engine::general_purpose::STANDARD.encode(dotnet_json(&value));
        embedded.insert(name.into(), json!(encoded));
        assembly["resources"]
            .as_array_mut()
            .unwrap()
            .push(json!({"name":name,"dataBase64":encoded}));
    }
    let source = format!(
        "// Runtime operations retain executable and attachment checks; no engine setter is implied by a raw memory write.\n{}",
        source::render(&assembly)?
    );
    plan["sourceOverride"] = json!(source);
    plan["embeddedResources"] = Value::Object(embedded);
    Ok(json!({"plan":plan,"assemblyPlan":assembly,"referenceSource":source}))
}
fn base(game: &str, prefix: &str, module: &str, root: &str, notes: Vec<Value>) -> Value {
    json!({"gameName":game,"prefix":prefix,"rootModule":module,"rootType":root,"player":null,"playerMembers":[],"rootMembers":[],"notes":notes,"playerValueCount":0,"rootValueCount":0,"methodCount":0,"collectionCount":0})
}
fn api_row(
    owner: &str,
    name: &str,
    signature: &str,
    reason: &str,
    module: &str,
    receiver: &str,
) -> Value {
    let mut row = member_index(owner, name, signature, (true, reason), module, 0, "Method");
    let insertion = signature
        .find(&format!("{name}("))
        .or_else(|| signature.find(&format!("{name}<")));
    row["helperSignature"] = json!(
        insertion
            .map(|i| format!(
                "{}{}.{name}{}",
                &signature[..i],
                receiver,
                &signature[i + name.len()..]
            ))
            .unwrap_or_else(|| signature.into())
    );
    row["helperName"] = json!(format!("{receiver}.{name}"));
    row
}
pub fn general(request: &Value) -> Result<Value> {
    let profile = &request["profile"];
    let binary = &request["binary"];
    let game = s(profile, "displayName");
    let prefix = identifier(game, "Native");
    let module = s(binary, "module");
    if !["X86", "X64"].contains(&s(binary, "architecture")) || s(binary, "sha256").len() != 64 {
        return Err("Native snapshot requires a valid image identity".into());
    }
    let mut notes = a(binary, "warnings").to_vec();
    notes.extend(["General native helper: executable identity, a static discovery catalog, and typed memory recipes work without an engine-specific provider.","Discovered exports, imports, function boundaries, strings and possible RTTI names are evidence only. Native calling conventions, field layouts, player roots and game-thread scheduling are not inferred.","Memory reads and writes require a persistent recipe that you have verified. Writes verify read-back; they do not invoke engine setters or preserve unknown engine invariants.","Build checks bind the selected executable only. Recipes rooted in other DLLs need separate revalidation after changes.","No external game SDK, mod loader, injected runtime or game-folder installation is required for the general memory route."].map(|v|json!(v)));
    let helpers = profile
        .get("helpers")
        .and_then(Value::as_array)
        .ok_or("Saved helper groups must be an array")?;
    if helpers.len() > 64 {
        return Err("A general native helper supports up to 64 saved recipe groups".into());
    }
    let mut groups = Vec::new();
    let mut names = HashSet::from([format!("{prefix}__Recipes")]);
    let mut ids = HashSet::new();
    for helper in helpers {
        if !ids.insert(s(helper, "id").to_ascii_lowercase()) {
            return Err("Saved helper recipe groups need distinct identities".into());
        }
        let mut native = helper.clone();
        let fields = helper
            .get("fields")
            .and_then(Value::as_array)
            .ok_or("Saved helper fields must be an array")?;
        let count = fields.iter().filter(|f| !f["managed"].is_null()).count();
        if count > 0 {
            notes.push(json!(format!(
                "Skipped {count} managed field recipes from {}; this is a native executable.",
                s(helper, "className")
            )));
        }
        native["fields"] = json!(
            fields
                .iter()
                .filter(|f| f["managed"].is_null())
                .cloned()
                .collect::<Vec<_>>()
        );
        recipe::validate(&native)?;
        if a(&native, "fields").is_empty() {
            continue;
        }
        let property = unique(&mut names, s(&native, "className"), false);
        native["className"] = json!(format!("{prefix}__Recipe{}", groups.len()));
        recipe::validate(&native)?;
        groups.push(json!({"property":property,"definition":native}));
    }
    let values: usize = groups
        .iter()
        .map(|g| a(&g["definition"], "fields").len())
        .sum();
    let mut index = Vec::new();
    let root = format!("{prefix}Game");
    for (name, signature, reason) in [
        (
            "Describe",
            "string Describe()",
            "Offline summary of static evidence and available recipe access.",
        ),
        (
            "GetCatalogJson",
            "string GetCatalogJson()",
            "Reads this helper's embedded static discovery catalog without attaching.",
        ),
        (
            "CheckTarget",
            "NativeTargetInfo CheckTarget()",
            "Verifies this executable build and current attachment before memory access.",
        ),
        (
            "Read",
            "T Read<T>(AddressRecipe recipe) where T : struct",
            RECIPE_LIMIT,
        ),
        (
            "Set",
            "T Set<T>(AddressRecipe recipe, T value) where T : struct",
            RECIPE_LIMIT,
        ),
        (
            "FindDataExports",
            "IReadOnlyList<NativeDataExport> FindDataExports(string query = \"\", int offset = 0, int count = 50)",
            "Searches this executable's readable data exports offline. Each result includes its section and write permission.",
        ),
        (
            "ReadDataExport",
            "T ReadDataExport<T>(string name) where T : struct",
            "Reads a named data export from the matching executable. Supply its confirmed numeric type.",
        ),
        (
            "SetDataExport",
            "T SetDataExport<T>(string name, T value) where T : struct",
            "Writes a named data export in a writable section and checks read-back. Confirm the exported variable's type and size first.",
        ),
    ] {
        index.push(api_row(&root, name, signature, reason, module, "game"));
    }
    for group in &groups {
        let def = &group["definition"];
        let receiver = format!("game.Recipes.{}", s(group, "property"));
        index.push(api_row(
            s(def, "className"),
            "InspectAll",
            "void InspectAll()",
            RECIPE_LIMIT,
            module,
            &receiver,
        ));
        for f in a(def, "fields") {
            let ty = value_type(s(f, "valueKind"), false)?;
            for (op, parameters, result) in [
                ("Read", String::new(), ty),
                ("Set", format!("{ty} value"), ty),
                ("Add", format!("{ty} amount"), ty),
                ("Toggle", format!("{ty} offValue, {ty} onValue"), ty),
                (
                    "Freeze",
                    format!("{ty} value, int intervalMs = 100"),
                    "Task",
                ),
            ] {
                let name = format!("{op}{}", s(f, "name"));
                index.push(api_row(
                    s(def, "className"),
                    &name,
                    &format!("{result} {name}({parameters})"),
                    RECIPE_LIMIT,
                    module,
                    &receiver,
                ));
            }
        }
    }
    let project = &request["projectCatalog"];
    let project_entries = a(project, "entries");
    if project.is_object() {
        notes.push(json!(format!(
            "{} project contains {} indexed resources. Browse them with game.Project.Find().",
            s(project, "engine"),
            project_entries.len()
        )));
        notes.extend(a(project, "notes").iter().cloned());
        index.push(api_row("EngineProjectCatalog", "Find", "IReadOnlyList<EngineProjectEntry> Find(string query = \"\", string? kind = null, int offset = 0, int count = 50)", "Search the embedded project by name, path and resource kind.", module, "game.Project"));
    }
    let callable = index.len();
    let mut evidence = Vec::new();
    for entry in project_entries.iter().take(100_000) {
        let kind = s(entry, "kind");
        let name = s(entry, "name");
        let owner = format!("{} {kind}", s(project, "engine"));
        let reason = entry["id"].as_i64().map_or_else(
            || "Offline project resource.".into(),
            |id| format!("Offline project resource with {kind} ID {id}."),
        );
        let mut row = member_index(
            &owner,
            name,
            s(entry, "location"),
            (true, &reason),
            module,
            0,
            "ProjectResource",
        );
        row["helperSignature"] = json!(format!(
            "game.Project.Find({}, kind: {})",
            csharp_literal(name),
            csharp_literal(kind)
        ));
        row["helperType"] = json!("TrainerStudio.Core.EngineProjectEntry");
        evidence.push(row);
    }
    let mut indexed_types = HashSet::new();
    let legacy_msvc = !binary["typeNames"].is_array();
    let data_rows = data_export_rows(binary, module);
    let remaining = 100_000 - evidence.len();
    let mut truncated = data_rows.len() > remaining;
    evidence.extend(data_rows.into_iter().take(remaining));
    'catalog: for (list, kind, owner, reason) in [
        (
            "sections",
            "NativeSection",
            module,
            "PE section description; not a value mapping",
        ),
        (
            "exports",
            "NativeExport",
            module,
            "Export identity only; data type or function ABI has not been qualified",
        ),
        (
            "imports",
            "NativeImport",
            "",
            "Import dependency only; not a game method or field",
        ),
        (
            "typeNames",
            "NativeType",
            "Possible native RTTI",
            "Possible compiler RTTI name; no object layout or instance path is established",
        ),
        (
            "strings",
            "NativeString",
            "Native strings",
            "Literal text only; it does not identify a live game value",
        ),
        (
            "functions",
            "NativeFunction",
            module,
            "Static function boundary only; arguments, return type and game-thread requirements are unqualified",
        ),
    ] {
        for item in a(binary, list) {
            let rva = if list == "imports" {
                n(item, "iatRva")
            } else {
                n(item, "rva")
            };
            let mut kind = kind;
            let mut owner = owner;
            let mut reason = reason;
            let name = if matches!(list, "strings" | "typeNames") {
                s(item, "text")
            } else {
                s(item, "name")
            };
            if list == "strings" && (indexed_types.contains(name) || looks_type(name, legacy_msvc))
            {
                kind = "NativeType";
                owner = "Possible native RTTI";
                reason =
                    "Possible compiler RTTI name; no object layout or instance path is established";
            }
            if kind == "NativeType" && !indexed_types.insert(name) {
                continue;
            }
            if evidence.len() == 100_000 {
                truncated = true;
                break 'catalog;
            }
            if list == "imports" {
                owner = s(item, "module");
            }
            let signature = match list {
                "sections" => format!(
                    "RVA 0x{rva:08X}; {} virtual bytes; read={}, write={}, execute={}",
                    n(item, "virtualSize"),
                    b(item, "readable"),
                    b(item, "writable"),
                    b(item, "executable")
                ),
                "exports" => format!(
                    "Export ordinal {}{}",
                    n(item, "ordinal"),
                    if s(item, "forwarder").is_empty() {
                        String::new()
                    } else {
                        format!("; forwarded to {}", s(item, "forwarder"))
                    }
                ),
                "imports" => "Imported symbol; IAT entry".into(),
                "strings" | "typeNames" => format!("{} string", s(item, "encoding")),
                _ => format!("{}; {} bytes", s(item, "source"), n(item, "size")),
            };
            evidence.push(member_index(
                owner,
                name,
                &signature,
                (false, &format!("{reason} RVA 0x{rva:08X}.")),
                module,
                0,
                kind,
            ));
        }
    }
    if truncated {
        notes.push(json!("The helper inspector includes the first 100,000 discovered entries. The embedded catalog retains the bounded PE recovery result."));
    }
    index.extend(evidence);
    if values == 0 {
        notes.push(json!("No named native recipes are saved yet. Create custom helper recipes and regenerate, or pass a verified AddressRecipe to game.Read<T>/Set<T>."));
    }
    let mut summary = format!(
        "General native helper for {game}: {}, {} sections, {} exports, {} imports, {} function boundaries, {} strings, {values} named memory recipes. No automatic player mapping or native function calls are available.",
        s(binary, "architecture"),
        a(binary, "sections").len(),
        a(binary, "exports").len(),
        a(binary, "imports").len(),
        a(binary, "functions").len(),
        a(binary, "strings").len()
    );
    if project.is_object() {
        summary.push_str(&format!(
            " {}: {} indexed project resources.",
            s(project, "engine"),
            project_entries.len()
        ));
    }
    let binding = json!({"module":module,"hash":s(binary,"sha256"),"pointerSize":if s(binary,"architecture")=="X64"{8}else{4},"imageSize":binary["imageSize"],"summary":summary});
    let assembly = general_assembly(&prefix, &binding, &groups)?;
    let mut catalog = json!({"schemaVersion":1,"provider":"GeneralNative"});
    for key in [
        "module",
        "sha256",
        "architecture",
        "imageBase",
        "imageSize",
        "entryPointRva",
        "sections",
        "imports",
        "exports",
        "functions",
        "strings",
        "typeNames",
    ] {
        catalog[key] = binary[key].clone();
    }
    catalog["recipes"] = json!(
        groups
            .iter()
            .map(|g| json!({"property":g["property"],"fields":g["definition"]["fields"]}))
            .collect::<Vec<_>>()
    );
    catalog["notes"] = json!(notes);
    if project.is_object() {
        catalog["project"] = json!({"engine":project["engine"],"count":project_entries.len(),"resource":"TrainerStudio.EngineProject.json"});
    }
    let mut plan = base(game, &prefix, module, "NativeCatalog", notes);
    plan["rootValueCount"] = json!(values);
    plan["methodCount"] = json!(callable);
    plan["memberIndexJson"] = json!(dotnet_json(&json!(index)));
    plan["playerPathOverride"] = json!("No automatic player mapping; use verified memory recipes.");
    plan["accessInstructions"] = json!(
        "Attach to the executable build used for generation. Use verified module, pointer or signature recipes through the memory broker; no game SDK, mod loader or installation is needed. Native symbols are not callable game APIs."
    );
    plan["starterOverride"] = json!(format!(
        "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\nLog(game.Describe());\n// foreach (var data in game.FindDataExports()) Log(data.Name); // Search exported data before attaching.\n// game.ReadDataExport<int>(\"exact export name\") reads a variable whose numeric type you have confirmed.\n{}",
        groups
            .iter()
            .flat_map(
                |g| a(&g["definition"], "fields").iter().map(move |f| format!(
                    "// Log(game.Recipes.{}.Read{}());\n",
                    s(g, "property"),
                    s(f, "name")
                ))
            )
            .collect::<String>()
    ));
    plan["readmeOverride"] = json!(format!(
        "{summary}\n\nDescribe() and GetCatalogJson() work without attachment. Every memory operation verifies the exact executable hash and attachment identity. Saved groups provide typed Read/Set/Add/Toggle/Freeze and InspectAll. Freeze stops on cancellation and leaves the last value in place. No atomic snapshot, engine setter or game-thread callback is implied. Recipes in dependent DLLs need their own revalidation. Generation requires no running game.\n"
    ));
    let mut resources = vec![("TrainerStudio.GeneralNativeCatalog.json", catalog)];
    if project.is_object() {
        plan["starterOverride"] = json!(format!(
            "{}foreach (var entry in game.Project.Find(count: 5)) Log(entry.Kind + \"  \" + entry.Name + \"  \" + entry.Location);\n",
            s(&plan, "starterOverride")
        ));
        resources.push(("TrainerStudio.EngineProject.json", project.clone()));
    }
    complete(plan, assembly, resources)
}
fn data_export_rows(binary: &Value, module: &str) -> Vec<Value> {
    let mut by_address = BTreeMap::<i64, Vec<&Value>>::new();
    let mut names = HashSet::new();
    let mut ambiguous = HashSet::new();
    for export in a(binary, "exports") {
        let name = s(export, "name");
        if !names.insert(name) {
            ambiguous.insert(name);
        }
        by_address.entry(n(export, "rva")).or_default().push(export);
    }

    // Match the runtime NativeExportTable, including zero-filled data and names aliased at one address.
    let mut rows = Vec::new();
    let mut upper = n(binary, "imageSize");
    for (rva, group) in by_address.into_iter().rev() {
        if rva <= 0 || rva >= upper {
            continue;
        }
        let next = upper;
        upper = rva;
        let section = a(binary, "sections").iter().find_map(|section| {
            let start = n(section, "rva");
            let size = match n(section, "virtualSize") {
                0 => n(section, "rawSize"),
                value => value,
            };
            let end = start + size;
            (rva >= start && rva < end).then_some((section, end))
        });
        let Some((section, end)) = section else {
            continue;
        };
        if !b(section, "readable") || b(section, "executable") {
            continue;
        }
        let width = match next.min(end) - rva {
            1 => 1,
            2..=3 => 2,
            4..=7 => 4,
            _ => 8,
        };
        let writable = b(section, "writable");
        let permissions = if writable { "read/write" } else { "read-only" };
        let signature = format!("{} {permissions}, RVA 0x{rva:08X}", s(section, "name"));
        for export in group {
            let name = s(export, "name");
            if !export["forwarder"].is_null() || name.trim().is_empty() || ambiguous.contains(name)
            {
                continue;
            }
            let literal = csharp_literal(name);
            let mut reason = format!(
                "Use the confirmed scalar type for T. The section and next export allow an access of at most {width} bytes."
            );
            if writable {
                reason.push_str(&format!(
                    " Write with game.SetDataExport<T>({literal}, value)."
                ));
            }
            let mut row = member_index(
                "Native data exports",
                name,
                &signature,
                (true, &reason),
                module,
                0,
                "DataExport",
            );
            row["helperSignature"] = json!(format!("game.ReadDataExport<T>({literal})"));
            row["helperType"] = json!("TrainerStudio.Core.NativeDataExport");
            rows.push(row);
        }
    }
    rows.sort_by(|left, right| s(left, "member").cmp(s(right, "member")));
    rows
}

fn looks_type(name: &str, legacy_msvc: bool) -> bool {
    (legacy_msvc
        && name.len() >= 7
        && name.ends_with("@@")
        && (name.starts_with(".?AV") || name.starts_with(".?AU") || name.starts_with(".?AW4")))
        || name.starts_with("_ZTS")
        || name.starts_with("_ZTI")
        || name.starts_with("typeinfo for ")
        || name.contains("Rtti_GetTypeId<")
}
fn general_assembly(prefix: &str, binding: &Value, groups: &[Value]) -> Result<Value> {
    let mut e = Builder::new(&format!("{prefix}GameHelper"));
    let parent = e.external("RustNativeGame", false);
    let api = e.external("ITrainerScriptApi", false);
    let system_type = e.external("System.Type", false);
    let handle = e.external("System.RuntimeTypeHandle", true);
    let get_type = e.method_ref(
        system_type.clone(),
        "GetTypeFromHandle",
        system_type.clone(),
        vec![handle],
        false,
        0,
    );
    let ctor = e.method_ref(
        parent.clone(),
        ".ctor",
        json!("void"),
        vec![api.clone(), system_type, json!("string")],
        true,
        0,
    );
    let root_name = format!("{prefix}Game");
    let root = e.class(&root_name, parent.clone(), true);
    let binding = dotnet_json(binding);
    e.method(
        root,
        ".ctor",
        json!("void"),
        vec![param("api", api.clone())],
        vec![
            arg(0),
            arg(1),
            typed("ldtoken", json!(root_name)),
            call(&get_type, vec![]),
            text(&binding),
            call(&ctor, vec![]),
            op("ret"),
        ],
        None,
    );
    let groups_name = format!("{prefix}__Recipes");
    let guard = e.field_ref(parent, "Guard", api.clone());
    e.property(
        root,
        "Recipes",
        json!(groups_name),
        vec![
            arg(0),
            field("ldfld", &guard),
            new(&format!("{groups_name}.ctor")),
            op("ret"),
        ],
        None,
    );
    let object = e.external("System.Object", false);
    let object_ctor = e.method_ref(object.clone(), ".ctor", json!("void"), vec![], true, 0);
    let owner = e.class(&groups_name, object, true);
    let stored = e.field(owner, "_api", api.clone(), "private");
    e.method(
        owner,
        ".ctor",
        json!("void"),
        vec![param("api", api.clone())],
        vec![
            arg(0),
            call(&object_ctor, vec![]),
            arg(0),
            arg(1),
            field("stfld", &stored),
            op("ret"),
        ],
        Some(format!("{groups_name}.ctor")),
    );
    for group in groups {
        let definition = &group["definition"];
        let name = s(definition, "className");
        e.property(
            owner,
            s(group, "property"),
            json!(name),
            vec![
                arg(0),
                field("ldfld", &stored),
                new(&format!("{name}.ctor")),
                op("ret"),
            ],
            None,
        );
        let parent = e.external("RustNativeRecipeGroup", false);
        let ctor = e.method_ref(
            parent.clone(),
            ".ctor",
            json!("void"),
            vec![api.clone(), json!("string"), json!("string")],
            true,
            0,
        );
        let child = e.class(name, parent.clone(), true);
        e.method(
            child,
            ".ctor",
            json!("void"),
            vec![param("api", api.clone())],
            vec![
                arg(0),
                arg(1),
                text(&binding),
                text(&dotnet_json(definition)),
                call(&ctor, vec![]),
                op("ret"),
            ],
            Some(format!("{name}.ctor")),
        );
        for (index, f) in a(definition, "fields").iter().enumerate() {
            let value = sig(value_type(s(f, "valueKind"), false)?);
            for operation in ["Read", "Set", "Add", "Toggle", "Freeze"] {
                let mut parameters = Vec::new();
                if ["Set", "Add", "Freeze"].contains(&operation) {
                    parameters.push(param(
                        if operation == "Add" {
                            "amount"
                        } else {
                            "value"
                        },
                        value.clone(),
                    ));
                }
                if operation == "Toggle" {
                    parameters.extend([
                        param("offValue", value.clone()),
                        param("onValue", value.clone()),
                    ]);
                }
                if operation == "Freeze" {
                    parameters.push(json!({"name":"intervalMs","type":"i4","default":100}));
                }
                let result = if operation == "Freeze" {
                    e.external("System.Threading.Tasks.Task", false)
                } else {
                    value.clone()
                };
                let mut args = vec![json!("i4")];
                args.extend(parameters.iter().map(|p| {
                    json!(if s(p, "name") == "intervalMs" {
                        "i4"
                    } else {
                        "!!0"
                    })
                }));
                let method = e.method_ref(
                    parent.clone(),
                    operation,
                    if operation == "Freeze" {
                        result.clone()
                    } else {
                        json!("!!0")
                    },
                    args,
                    true,
                    1,
                );
                let mut body = vec![arg(0), int(index as i64)];
                body.extend((1..=parameters.len()).map(arg));
                body.extend([call(&method, vec![value.clone()]), op("ret")]);
                e.method(
                    child,
                    &format!("{operation}{}", s(f, "name")),
                    result,
                    parameters,
                    body,
                    None,
                );
            }
        }
    }
    Ok(e.root)
}
pub fn qualified(request: &Value) -> Result<Value> {
    let provider = s(request, "provider");
    let catalog = &request["catalog"];
    let game = s(request, "gameName");
    let module = if provider == "Glacier" {
        file_name(s(request, "executablePath"))
    } else {
        s(catalog, "module")
    };
    let hash = if provider == "Glacier" {
        s(request, "expectedSha256")
    } else {
        s(catalog, "sha256")
    }
    .to_uppercase();
    let enfusion = if provider == "Enfusion" {
        studio_discovery::enfusion_build(&hash)?
    } else {
        None
    };
    let valid = match provider {
        "Glacier" => {
            module.eq_ignore_ascii_case("HITMAN3.exe") && GLACIER_HASHES.contains(&hash.as_str())
        }
        "Enfusion" => enfusion.is_some_and(|build| {
            module.eq_ignore_ascii_case(&build.module)
                && n(catalog, "imageSize") == i64::from(build.image_size)
        }),
        "Apex" => {
            module.eq_ignore_ascii_case("theHunterCotW_F.exe")
                && hash == APEX_HASH
                && n(catalog, "imageSize") == 0x2A0E000
        }
        _ => false,
    };
    if !valid {
        return Err(format!(
            "[NotSupported] A qualified {provider} executable and image layout are required; an unknown native build cannot be accepted by regeneration."
        ));
    }
    let prefix = if provider == "Glacier" {
        let mut prefix = game
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || *c == '_')
            .collect::<String>();
        if prefix.is_empty() {
            prefix = "Hitman".into();
        }
        if prefix.starts_with(|c: char| c.is_ascii_digit()) {
            prefix.insert_str(0, "Game");
        }
        prefix.truncate(80);
        prefix
    } else {
        identifier_native(
            game,
            if provider == "Apex" {
                "TheHunter"
            } else {
                "ArmaReforger"
            },
        )
    };
    let mut notes = a(catalog, "notes").to_vec();
    let access = match provider {
        "Glacier" => {
            "Start the supported HITMAN build normally, enter a mission and attach Trainer Studio. First use loads Trainer Studio's bundled native runtime. No game SDK, external mod loader or game-folder installation is required. Initial runtime attachment requires enabled writes. Live-game acceptance is pending."
        }
        "Enfusion" => {
            "Start the qualified Arma Reforger build normally and enter a loaded world with a controlled character before attaching. First use loads Trainer Studio's bundled native runtime; initial loading requires enabled writes. Read-only samples need no game SDK, Workbench plugin, mod loader or game-folder installation. Live-game acceptance is pending."
        }
        _ => {
            "Enter a reserve in the supported theHunter build and attach Trainer Studio. Reads use the memory broker. HealTo and RestoreHealth use the bundled native runtime with enabled writes and heal a living local player during its engine update. Damage, death, revival and maximum-health changes are excluded. No game SDK, mod loader or game-folder installation is needed. Live-game acceptance is pending."
        }
    };
    notes.push(json!(access));
    let mut plan = base(
        game,
        &prefix,
        module,
        if provider == "Apex" {
            "NativeLocalPlayer"
        } else if provider == "Enfusion" {
            "NativeControlledPlayer"
        } else {
            "GlacierGame"
        },
        notes,
    );
    plan["accessInstructions"] = json!(access);
    let mut index = Vec::new();
    let mut resources = Vec::new();
    let assembly = if provider == "Apex" {
        apex_assembly(&prefix)
    } else {
        let mut e = Builder::new(&format!("{prefix}GameHelper"));
        let parent = e.external(
            if provider == "Glacier" {
                "GlacierGame"
            } else {
                "EnfusionGame"
            },
            false,
        );
        let api = e.external("ITrainerScriptApi", false);
        let ctor = e.method_ref(
            parent.clone(),
            ".ctor",
            json!("void"),
            vec![api.clone(), json!("string"), json!("string")],
            true,
            0,
        );
        let owner = e.class(&format!("{prefix}Game"), parent, true);
        e.method(
            owner,
            ".ctor",
            json!("void"),
            vec![param("api", api)],
            vec![
                arg(0),
                arg(1),
                text(module),
                text(&hash),
                call(&ctor, vec![]),
                op("ret"),
            ],
            None,
        );
        if enfusion.is_some_and(|build| build.searchable_catalog) {
            let base = e.external("EnfusionCatalogGame", false);
            let ctor = e.method_ref(base.clone(), ".ctor", json!("void"), vec![], true, 0);
            let ty = e.class(&format!("{prefix}Catalog"), base, true);
            e.method(
                ty,
                ".ctor",
                json!("void"),
                vec![],
                vec![arg(0), call(&ctor, vec![]), op("ret")],
                None,
            );
        }
        e.root
    };
    match provider {
        "Glacier" => {
            for (owner, name, kind, signature) in [
                (
                    "GlacierGame",
                    "Describe",
                    "Method",
                    "GlacierResult game.Describe()",
                ),
                (
                    "GlacierGame",
                    "Player",
                    "Object",
                    "GlacierEntity game.Player { get; }",
                ),
                (
                    "GlacierGame",
                    "Camera",
                    "Object",
                    "GlacierEntity game.Camera { get; }",
                ),
                (
                    "GlacierEntities",
                    "List",
                    "Method",
                    "GlacierResult game.Entities.List(string filter = \"\", int offset = 0, int count = 100)",
                ),
                (
                    "GlacierEntities",
                    "Get",
                    "Method",
                    "GlacierEntity game.Entities.Get(GlacierEntitySelector selector)",
                ),
            ] {
                let mut row = member_index(
                    owner,
                    name,
                    signature,
                    (true, "Exact-build native runtime operation"),
                    module,
                    0,
                    kind,
                );
                row["helperSignature"] = json!(signature);
                index.push(row);
            }
            for receiver in ["game.Player", "game.Camera"] {
                for (name, kind, result, tail, reason) in [
                    (
                        "Inspect",
                        "Method",
                        "GlacierEntitySnapshot",
                        "()",
                        "Reads current entity, native type, reflected properties and transform.",
                    ),
                    (
                        "Properties",
                        "Collection",
                        "IReadOnlyDictionary<string, GlacierPropertyValue>",
                        " { get; }",
                        "Actual reflected properties from the live scene.",
                    ),
                    (
                        "InputPins",
                        "Collection",
                        "IReadOnlyList<string>",
                        " { get; }",
                        "Qualified no-payload input pin IDs.",
                    ),
                    (
                        "OutputPins",
                        "Collection",
                        "IReadOnlyList<string>",
                        " { get; }",
                        "Qualified no-payload output pin IDs.",
                    ),
                    (
                        "Position",
                        "Property",
                        "GlacierVector3",
                        " { get; set; }",
                        "Writes require rigid unit-scale transforms and verify read-back.",
                    ),
                    (
                        "Transform",
                        "Property",
                        "GlacierTransform",
                        " { get; set; }",
                        "Scale changes, shear and mirrored transforms are unavailable.",
                    ),
                    (
                        "Get<T>",
                        "Method",
                        "T",
                        "(string property)",
                        "Reads an observed reflected property by its real name.",
                    ),
                    (
                        "Set<T>",
                        "Method",
                        "T",
                        "(string property, T value)",
                        "Writes qualified scalar, string, vector or color properties once; arrays, matrices and pointer-bearing values remain unsupported.",
                    ),
                    (
                        "SignalInput",
                        "Method",
                        "GlacierResult",
                        "(string pin)",
                        "DispatchCompleted does not confirm gameplay effects.",
                    ),
                    (
                        "SignalOutput",
                        "Method",
                        "GlacierResult",
                        "(string pin)",
                        "DispatchCompleted does not confirm gameplay effects.",
                    ),
                ] {
                    let helper = format!("{result} {receiver}.{name}{tail}");
                    let mut row = member_index(
                        "GlacierEntity",
                        name,
                        reason,
                        (true, reason),
                        module,
                        0,
                        kind,
                    );
                    row["helperSignature"] = json!(helper);
                    index.push(row);
                }
            }
            plan["playerValueCount"] = json!(2);
            plan["methodCount"] = json!(8);
            plan["collectionCount"] = json!(3);
            plan["playerPathOverride"] = json!(
                "game.Player — current local HITMAN entity through Trainer Studio's native runtime"
            );
            plan["starterOverride"] = json!(format!(
                "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\nvar access = game.Describe();\nLog(access.Message);\nif (access.Ready)\n{{\n    var player = game.Player.Inspect();\n    Log(player.Name + \" (\" + player.Type + \"): \" + player.Properties.Count + \" reflected properties\");\n    // Type game.Player. or game.Entities. to explore the callable API.\n}}\n"
            ));
        }
        "Enfusion" => {
            for (name, signature) in [
                ("Describe", "EnfusionResult Describe()"),
                ("ReadPlayer", "EnfusionPlayerSnapshot ReadPlayer()"),
                (
                    "TryReadPlayer",
                    "bool TryReadPlayer(out EnfusionPlayerSnapshot? player, out string? reason)",
                ),
            ] {
                index.push(api_row(
                    &format!("{prefix}Game"),
                    name,
                    signature,
                    "Read-only controlled-player sample on the qualified engine update.",
                    module,
                    "game",
                ));
            }
            for (name, ty) in [
                ("PlayerId", "int"),
                ("Name", "string"),
                ("Origin", "EnfusionVector3"),
            ] {
                let mut row = member_index(
                    "EnfusionPlayer",
                    name,
                    ty,
                    (
                        true,
                        "Read-only; requires a qualified controlled character.",
                    ),
                    module,
                    0,
                    "Field",
                );
                row["helperSignature"] = json!(format!("{ty} {name} {{ get; }}"));
                row["helperName"] = json!(format!("game.Player.{name}"));
                index.push(row);
            }
            for binding in a(catalog, "bindings") {
                index.push(member_index(if s(binding,"declaringType").is_empty(){"Unresolved native registration"}else{s(binding,"declaringType")}, s(binding,"name"), if s(binding,"scriptSignature").is_empty(){"Native VM binding; signature unqualified"}else{s(binding,"scriptSignature")}, (false, &format!("Observed registration RVA 0x{:X}; wrapper RVA 0x{:X}. Discovery evidence, not an arbitrary-call API.",n(binding,"registrationRva"),n(binding,"wrapperRva"))), module, 0, "NativeBinding"));
            }
            plan["playerValueCount"] = json!(3);
            plan["methodCount"] = json!(3);
            plan["playerPathOverride"] = json!(
                "Current Enfusion Game → local PlayerController → controlled ChimeraCharacter, resolved afresh"
            );
            plan["starterOverride"] = json!(format!(
                "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\nLog(game.Describe().Message);\nif (game.TryReadPlayer(out var player, out var reason))\n{{\n    Log($\"Player ID: {{player!.PlayerId}}; entity name: {{player.Name}}\");\n    Log($\"Origin: {{player.Origin.X}}, {{player.Origin.Y}}, {{player.Origin.Z}}\");\n}}\nelse Log(reason);\n"
            ));
            let build = enfusion.ok_or("Missing Enfusion build profile")?;
            if build.searchable_catalog {
                let owner = format!("{prefix}Catalog");
                for (name, signature) in [
                    (
                        "FindTypes",
                        "IReadOnlyList<EnfusionNativeType> FindTypes(string query, int offset = 0, int count = 50)",
                    ),
                    (
                        "FindBindings",
                        "IReadOnlyList<EnfusionNativeBinding> FindBindings(string query, int offset = 0, int count = 50)",
                    ),
                ] {
                    index.push(api_row(
                        &owner,
                        name,
                        signature,
                        "Search the embedded registration catalog offline.",
                        module,
                        "catalog",
                    ));
                }
                for name in ["TypeCount", "BindingCount"] {
                    let mut row = member_index(
                        &owner,
                        name,
                        "int",
                        (true, "Entry count in the embedded registration catalog."),
                        module,
                        0,
                        "Field",
                    );
                    row["helperName"] = json!(format!("catalog.{name}"));
                    row["helperSignature"] = json!(format!("int {name} {{ get; }}"));
                    index.push(row);
                }
                for ty in a(catalog, "types") {
                    let reason = format!(
                        "Name recovered from type construction at RVA 0x{:X}.",
                        n(ty, "registrationFunctionRva")
                    );
                    index.push(member_index(
                        s(ty, "name"),
                        s(ty, "name"),
                        "Native type name",
                        (false, &reason),
                        module,
                        0,
                        "NativeType",
                    ));
                }
                let catalog_example = format!(
                    "var catalog = new {prefix}Catalog();\nforeach (var binding in catalog.FindBindings(\"IEntity.GetOrigin\")) Log(binding.Name);\n"
                );
                plan["starterOverride"] =
                    json!(format!("{catalog_example}{}", s(&plan, "starterOverride")));
                plan["methodCount"] = json!(5);
                plan["rootValueCount"] = json!(2);
                plan["accessInstructions"] = json!(format!(
                    "Use new {prefix}Catalog() to search types and bindings with the game closed. {access}"
                ));
            }
            resources.push(("TrainerStudio.EnfusionNativeEvidence.json",json!({"provider":"ArmaReforgerEnfusion","version":build.version,"module":module,"sha256":hash,"imageSize":catalog["imageSize"],"types":catalog["types"],"bindings":catalog["bindings"],"codeAnchors":build.anchors,"qualification":"Static executable registrations and owned fixtures; live-game acceptance pending."})));
        }
        _ => {
            let property =
                |owner: &str, path: &str, name: &str, ty: &str, reason: &str, kind: &str| {
                    let mut row = member_index(
                        &format!("{prefix}{owner}"),
                        name,
                        ty,
                        (true, reason),
                        module,
                        0,
                        kind,
                    );
                    row["helperSignature"] = json!(format!("{ty} {path}.{name} {{ get; }}"));
                    row["helperName"] = json!(format!("{path}.{name}"));
                    row
                };
            index.push(property(
                "Game",
                "game",
                "Player",
                &format!("{prefix}Player"),
                "Local hunter values and healing operations.",
                "Object",
            ));
            index.push(property(
                "Player",
                "game.Player",
                "Character",
                &format!("{prefix}Character"),
                "Local character health, position and healing operations.",
                "Object",
            ));
            for (name, ty, description, on_character) in [
                (
                    "Health",
                    "short",
                    "Signed current health from the character getter used by the HUD.",
                    true,
                ),
                (
                    "MaxHealth",
                    "short",
                    "Signed maximum health used by the HUD.",
                    true,
                ),
                (
                    "HealthRatio",
                    "float",
                    "Current health divided by maximum health, with a lower bound of zero.",
                    true,
                ),
                (
                    "Visibility",
                    "float",
                    "Local hunter visibility supplied to the HUD.",
                    false,
                ),
                (
                    "PlayerNoise",
                    "float",
                    "Noise produced by the local hunter.",
                    false,
                ),
                (
                    "BackgroundNoise",
                    "float",
                    "Ambient noise supplied to the HUD.",
                    false,
                ),
                (
                    "PositionX",
                    "float",
                    "X coordinate used by the HUD's positional wind query.",
                    true,
                ),
                (
                    "PositionY",
                    "float",
                    "Y coordinate used by the HUD's positional wind query.",
                    true,
                ),
                (
                    "PositionZ",
                    "float",
                    "Z coordinate used by the HUD's positional wind query.",
                    true,
                ),
            ] {
                let reason = format!("{description} Read-only. Requires a loaded local hunter.");
                index.push(property(
                    "Player",
                    "game.Player",
                    name,
                    ty,
                    &reason,
                    "Field",
                ));
                if on_character {
                    index.push(property(
                        "Character",
                        "game.Player.Character",
                        name,
                        ty,
                        &reason,
                        "Field",
                    ));
                }
            }
            for (name, signature) in [
                ("ReadPlayer", "ApexNativePlayerSnapshot ReadPlayer()"),
                (
                    "TryReadPlayer",
                    "bool TryReadPlayer(out ApexNativePlayerSnapshot? player, out string? reason)",
                ),
            ] {
                index.push(api_row(&format!("{prefix}Game"),name,signature,"Reads one identity-checked sample. Missing players are unavailable; broker failures still throw.",module,"game"));
            }
            for (owner, receiver) in [
                ("Player", "game.Player"),
                ("Character", "game.Player.Character"),
            ] {
                for (name, parameters) in [("HealTo", "short health"), ("RestoreHealth", "")] {
                    index.push(api_row(&format!("{prefix}{owner}"),name,&format!("ApexNativePlayerSnapshot {name}({parameters})"),"Heals a living local player within current bounds through its qualified engine setter; requires enabled writes. Damage and revival are unsupported.",module,receiver));
                }
            }
            for ty in a(catalog, "typeNames") {
                let reason = format!(
                    "Game RTTI diagnostic string at RVA 0x{:08X}. This identifies a type name only.",
                    n(ty, "diagnosticStringRva")
                );
                index.push(member_index(
                    "Apex RTTI",
                    s(ty, "name"),
                    "Native type name",
                    (false, &reason),
                    module,
                    0,
                    "NativeType",
                ));
            }
            plan["playerValueCount"] = json!(9);
            plan["methodCount"] = json!(6);
            plan["playerPathOverride"] = json!(
                "Native local CPlayer → CCharacter (resolved afresh with exact-build and type checks)"
            );
            plan["starterOverride"] = json!(format!(
                "Cancellation.ThrowIfCancellationRequested();\nvar game = new {prefix}Game(Api);\nif (game.TryReadPlayer(out var player, out var reason))\n{{\n    Log($\"Health: {{player!.Health}} / {{player.MaxHealth}} ({{player.HealthRatio:P0}})\");\n    Log($\"Visibility: {{player.Visibility}}; player noise: {{player.PlayerNoise}}; background noise: {{player.BackgroundNoise}}\");\n    Log($\"Position: {{player.PositionX}}, {{player.PositionY}}, {{player.PositionZ}}\");\n}}\nelse Log(reason);\n"
            ));
            resources.push(("TrainerStudio.ApexNativeEvidence.json",json!({"provider":"TheHunterApex","steamBuild":"26051119","module":module,"sha256":hash,"imageSize":catalog["imageSize"],"access":"ReadOnlyFieldsAndLivingPlayerHealing","typeNames":catalog["typeNames"],"qualification":"Static mappings and owned fixtures; live-game acceptance pending"})));
        }
    }
    plan["memberIndexJson"] = json!(dotnet_json(&json!(index)));
    let access = s(&plan, "accessInstructions");
    plan["readmeOverride"] = json!(format!(
        "{provider} helper for {game}\n\nEntry point: new {prefix}Game(Api).\nExecutable SHA-256: {hash}\n\n{access}\nLive operations retain exact build and attachment validation. Unknown native layouts are not accepted by regeneration. Requests are submitted once; interruption after sending can leave an uncertain outcome. No game mutation is automatically retried.\n"
    ));
    complete(plan, assembly, resources)
}
fn identifier_native(name: &str, fallback: &str) -> String {
    let mut value = String::new();
    let mut upper = true;
    for c in name.chars() {
        if !c.is_ascii_alphanumeric() {
            upper = true;
            continue;
        }
        if value.is_empty() && c.is_ascii_digit() {
            value.push_str("Game");
        }
        value.push(if upper { c.to_ascii_uppercase() } else { c });
        upper = false;
        if value.len() >= 80 {
            break;
        }
    }
    if value.is_empty() {
        fallback.into()
    } else {
        value
    }
}
fn apex_assembly(prefix: &str) -> Value {
    let mut e = Builder::new(&format!("{prefix}GameHelper"));
    let client = e.external("ApexNativeClient", false);
    let api = e.external("ITrainerScriptApi", false);
    let snapshot = e.external("ApexNativePlayerSnapshot", false);
    let read = e.method_ref(
        client.clone(),
        "ReadPlayer",
        snapshot.clone(),
        vec![],
        true,
        0,
    );
    let create = e.method_ref(
        client.clone(),
        ".ctor",
        json!("void"),
        vec![api.clone()],
        true,
        0,
    );
    let object = e.external("System.Object", false);
    let object_ctor = e.method_ref(object.clone(), ".ctor", json!("void"), vec![], true, 0);
    for suffix in ["Game", "Player", "Character"] {
        let name = format!("{prefix}{suffix}");
        let owner = e.class(&name, object.clone(), true);
        let stored = e.field(owner, "_client", client.clone(), "private");
        let mut body = vec![arg(0), call(&object_ctor, vec![]), arg(0), arg(1)];
        if suffix == "Game" {
            body.push(new(&create));
        }
        body.extend([field("stfld", &stored), op("ret")]);
        e.method(
            owner,
            ".ctor",
            json!("void"),
            vec![param(
                if suffix == "Game" { "api" } else { "client" },
                if suffix == "Game" {
                    api.clone()
                } else {
                    client.clone()
                },
            )],
            body,
            Some(format!("{name}.ctor")),
        );
        if suffix != "Character" {
            let child = format!(
                "{prefix}{}",
                if suffix == "Game" {
                    "Player"
                } else {
                    "Character"
                }
            );
            e.property(
                owner,
                if suffix == "Game" {
                    "Player"
                } else {
                    "Character"
                },
                json!(child),
                vec![
                    arg(0),
                    field("ldfld", &stored),
                    new(&format!("{child}.ctor")),
                    op("ret"),
                ],
                None,
            );
        }
        if suffix == "Game" {
            e.method(
                owner,
                "ReadPlayer",
                snapshot.clone(),
                vec![],
                vec![
                    arg(0),
                    field("ldfld", &stored),
                    call(&read, vec![]),
                    op("ret"),
                ],
                None,
            );
            let snapshot_ref = json!(format!("{}&", string(&snapshot)));
            let try_read = e.method_ref(
                client.clone(),
                "TryReadPlayer",
                json!("bool"),
                vec![snapshot_ref.clone(), json!("string&")],
                true,
                0,
            );
            e.method(
                owner,
                "TryReadPlayer",
                json!("bool"),
                vec![
                    json!({"name":"player","type":snapshot_ref,"out":true}),
                    json!({"name":"reason","type":"string&","out":true}),
                ],
                vec![
                    arg(0),
                    field("ldfld", &stored),
                    arg(1),
                    arg(2),
                    call(&try_read, vec![]),
                    op("ret"),
                ],
                None,
            );
        } else {
            for p in [
                "Health",
                "MaxHealth",
                "HealthRatio",
                "Visibility",
                "PlayerNoise",
                "BackgroundNoise",
                "PositionX",
                "PositionY",
                "PositionZ",
            ] {
                if suffix == "Character"
                    && ["Visibility", "PlayerNoise", "BackgroundNoise"].contains(&p)
                {
                    continue;
                }
                let ty = json!(if ["Health", "MaxHealth"].contains(&p) {
                    "i2"
                } else {
                    "r4"
                });
                let get = e.method_ref(
                    snapshot.clone(),
                    &format!("get_{p}"),
                    ty.clone(),
                    vec![],
                    true,
                    0,
                );
                e.property(
                    owner,
                    p,
                    ty,
                    vec![
                        arg(0),
                        field("ldfld", &stored),
                        call(&read, vec![]),
                        call(&get, vec![]),
                        op("ret"),
                    ],
                    None,
                );
            }
            for op_name in ["HealTo", "RestoreHealth"] {
                let parameters = if op_name == "HealTo" {
                    vec![param("health", json!("i2"))]
                } else {
                    vec![]
                };
                let call_target = e.method_ref(
                    client.clone(),
                    op_name,
                    snapshot.clone(),
                    parameters.iter().map(|p| p["type"].clone()).collect(),
                    true,
                    0,
                );
                let mut body = vec![arg(0), field("ldfld", &stored)];
                if op_name == "HealTo" {
                    body.push(arg(1));
                }
                body.extend([call(&call_target, vec![]), op("ret")]);
                e.method(owner, op_name, snapshot.clone(), parameters, body, None);
            }
        }
    }
    e.root
}
