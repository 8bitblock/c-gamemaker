//! Typed managed facades over the fixed runtime ABI. Every declaration and CIL
//! instruction is constructed here, without loading a target assembly.
use crate::{ir::*, util::*};
use serde_json::{Value, json};

fn runtime_sig(name: &str) -> Value {
    if let Some(inner) = name
        .strip_prefix("GameCollection<")
        .and_then(|v| v.strip_suffix('>'))
    {
        return generic(json!("GameCollection`1"), vec![runtime_sig(inner)]);
    }
    sig(name.trim_start_matches('@'))
}
pub fn assembly(data: &Value) -> Result<Value> {
    let prefix = s(data, "prefix");
    let mut e = Builder::new(&format!("{prefix}GameHelper"));
    let context = e.external("RustRuntimeContext", false);
    let target = e.external("RuntimeTarget", false);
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
    let make_context = e.core_method(
        "RustRuntimeContext",
        ".ctor",
        json!("void"),
        vec![api.clone(), system_type, json!("string")],
        true,
        0,
    );
    let core_object = e.external("GameObject", false);
    let base_ctor = e.method_ref(
        core_object.clone(),
        ".ctor",
        json!("void"),
        vec![context.clone(), target.clone(), json!("string")],
        true,
        0,
    );
    let proxy = e.method_ref(
        core_object.clone(),
        "Proxy",
        json!("!!0"),
        vec![json!("string")],
        true,
        1,
    );
    let read = e.method_ref(
        core_object.clone(),
        "Read",
        json!("!!0"),
        vec![json!("string"), json!("bool"), json!("string")],
        true,
        1,
    );
    let write = e.method_ref(
        core_object.clone(),
        "Write",
        json!("void"),
        vec![
            json!("string"),
            json!("bool"),
            json!("string"),
            json!("!!0"),
        ],
        true,
        1,
    );
    let invoke = e.method_ref(
        core_object.clone(),
        "Invoke",
        json!("!!0"),
        vec![
            json!("string"),
            json!("string"),
            json!("object[]"),
            json!("string"),
        ],
        true,
        1,
    );
    let invoke_void = e.method_ref(
        core_object.clone(),
        "InvokeVoid",
        json!("void"),
        vec![json!("string"), json!("string"), json!("object[]")],
        true,
        0,
    );
    let after = e.method_ref(
        core_object.clone(),
        "After",
        json!("!!0"),
        vec![json!("string"), json!("string")],
        true,
        1,
    );
    let clear_after = e.method_ref(
        core_object.clone(),
        "ClearAfter",
        json!("void"),
        vec![json!("string"), json!("string"), json!("string")],
        true,
        0,
    );
    let proxy_params = vec![
        param("context", context.clone()),
        param("target", target.clone()),
        param("hook", json!("string")),
    ];
    let object = e.class("GameObject", core_object.clone(), false);
    e.method(
        object,
        ".ctor",
        json!("void"),
        proxy_params.clone(),
        vec![
            arg(0),
            arg(1),
            arg(2),
            arg(3),
            call(&base_ctor, vec![]),
            op("ret"),
        ],
        Some("GameObject.ctor.proxy".into()),
    );
    let root_name = format!("{prefix}Game");
    let root = e.class(&root_name, json!("GameObject"), true);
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
            text(s(data, "binding")),
            new(&make_context),
            op("ldnull"),
            text(""),
            call("GameObject.ctor.proxy", vec![]),
            op("ret"),
        ],
        None,
    );
    let types_name = format!("{prefix}Types");
    for name in ["Types", "Statics"] {
        e.property(
            root,
            name,
            json!(types_name),
            vec![
                arg(0),
                text(""),
                call(&proxy, vec![json!(types_name)]),
                op("ret"),
            ],
            None,
        );
    }
    if !s(data, "playerType").is_empty() {
        let ty = runtime_sig(s(data, "playerType"));
        e.property(
            root,
            "Player",
            ty.clone(),
            vec![
                arg(0),
                text(&dotnet_json(&data["playerTarget"])),
                call(&proxy, vec![ty]),
                op("ret"),
            ],
            None,
        );
    }
    let roots = e.class(&types_name, json!("GameObject"), true);
    e.method(
        roots,
        ".ctor",
        json!("void"),
        proxy_params.clone(),
        vec![
            arg(0),
            arg(1),
            arg(2),
            arg(3),
            call("GameObject.ctor.proxy", vec![]),
            op("ret"),
        ],
        Some(format!("{types_name}.ctor.proxy")),
    );
    for item in a(data, "roots") {
        let ty = runtime_sig(s(item, "type"));
        e.property(
            roots,
            s(item, "name"),
            ty.clone(),
            vec![arg(0), text(""), call(&proxy, vec![ty]), op("ret")],
            None,
        );
    }
    for item in a(data, "classes") {
        let name = s(item, "name");
        let parent = s(item, "parent");
        let owner = e.class(name, json!(parent), false);
        e.method(
            owner,
            ".ctor",
            json!("void"),
            proxy_params.clone(),
            vec![
                arg(0),
                arg(1),
                arg(2),
                arg(3),
                call(&format!("{parent}.ctor.proxy"), vec![]),
                op("ret"),
            ],
            Some(format!("{name}.ctor.proxy")),
        );
        let mut compat = vec![param("api", api.clone())];
        if !b(item, "statics") {
            compat.push(param("target", target.clone()));
            if b(data, "framework") {
                let mut p = param("hookMemberId", json!("string"));
                p["default"] = json!("");
                compat.push(p);
            }
        }
        e.method(
            owner,
            ".ctor",
            json!("void"),
            compat,
            vec![
                arg(0),
                arg(1),
                typed("ldtoken", json!(root_name)),
                call(&get_type, vec![]),
                text(s(data, "binding")),
                new(&make_context),
                if b(item, "statics") {
                    op("ldnull")
                } else {
                    arg(2)
                },
                if !b(item, "statics") && b(data, "framework") {
                    arg(3)
                } else {
                    text("")
                },
                call(&format!("{name}.ctor.proxy"), vec![]),
                op("ret"),
            ],
            None,
        );
        e.last_method(owner)["visibility"] = json!("internal");
        for property in a(item, "properties") {
            let member = &property["member"];
            let ty = runtime_sig(s(property, "type"));
            let identity = format!("{}|{}", s(member, "module"), s(member, "valueType"));
            let getter = vec![
                arg(0),
                text(s(member, "id")),
                int(i64::from(b(member, "isStatic"))),
                text(&identity),
                call(&read, vec![ty.clone()]),
                op("ret"),
            ];
            let setter = if b(property, "writable") {
                Some(vec![
                    arg(0),
                    text(s(member, "id")),
                    int(i64::from(b(member, "isStatic"))),
                    text(s(member, "valueType")),
                    arg(1),
                    call(&write, vec![ty.clone()]),
                    op("ret"),
                ])
            } else {
                None
            };
            e.property(owner, s(property, "name"), ty, getter, setter);
        }
        for method in a(item, "methods") {
            let member = &method["member"];
            let parameters = a(method, "parameters");
            let mut body = vec![
                arg(0),
                text(s(member, "id")),
                text(&dotnet_json(&member["parameterTypes"])),
                int(parameters.len() as i64),
                typed("newarr", json!("object")),
            ];
            for (index, parameter) in parameters.iter().enumerate() {
                let ty = parameter.as_str().unwrap_or("");
                body.extend([op("dup"), int(index as i64), arg(index + 1)]);
                if ty != "string"
                    && ty != "object"
                    && ty != "GameObject"
                    && !ty.starts_with("GameCollection<")
                    && !a(data, "classes").iter().any(|c| s(c, "name") == ty)
                {
                    body.push(typed("box", runtime_sig(ty)));
                }
                body.push(op("stelem.ref"));
            }
            let result = runtime_sig(s(method, "type"));
            if s(method, "type") == "void" {
                body.push(call(&invoke_void, vec![]));
            } else {
                body.push(text(&format!(
                    "{}|{}",
                    s(member, "module"),
                    s(member, "valueType")
                )));
                body.push(call(&invoke, vec![result.clone()]));
            }
            body.push(op("ret"));
            e.method(
                owner,
                s(method, "name"),
                result,
                parameters
                    .iter()
                    .enumerate()
                    .map(|(i, p)| param(&format!("arg{i}"), runtime_sig(p.as_str().unwrap_or(""))))
                    .collect(),
                body,
                None,
            );
        }
        if b(data, "framework") && !b(item, "statics") {
            e.method(
                owner,
                "After",
                json!(name),
                vec![param("methodName", json!("string"))],
                vec![
                    arg(0),
                    text(s(item, "identity")),
                    arg(1),
                    call(&after, vec![json!(name)]),
                    op("ret"),
                ],
                None,
            );
            e.method(
                owner,
                "ClearAfter",
                json!("void"),
                vec![
                    param("methodName", json!("string")),
                    param("fieldName", json!("string")),
                ],
                vec![
                    arg(0),
                    text(s(item, "identity")),
                    arg(1),
                    arg(2),
                    call(&clear_after, vec![]),
                    op("ret"),
                ],
                None,
            );
        }
    }
    for item in a(data, "enums") {
        let parent = e.external("System.Enum", false);
        let name = s(item, "name");
        let owner = e.class(name, parent, true);
        e.owner(owner)["kind"] = json!("enum");
        e.field(owner, "value__", runtime_sig(s(item, "storage")), "public");
        for value in a(item, "values") {
            e.field(owner, s(value, "name"), json!(name), "public");
            let f = e.owner(owner)["fields"]
                .as_array_mut()
                .unwrap()
                .last_mut()
                .unwrap();
            f["static"] = json!(true);
            f["literal"] = json!(true);
            f["constant"] = if ["byte", "ushort", "uint", "ulong"].contains(&s(item, "storage")) {
                json!(
                    s(value, "value")
                        .parse::<u64>()
                        .map_err(|_| "Invalid unsigned enum constant")?
                )
            } else {
                json!(
                    s(value, "value")
                        .parse::<i64>()
                        .map_err(|_| "Invalid enum constant")?
                )
            };
        }
    }
    let runtime_value = e.external("RuntimeValue", false);
    let structure_interface = e.class("IGameStruct", Value::Null, false);
    e.owner(structure_interface)
        .as_object_mut()
        .unwrap()
        .remove("base");
    e.owner(structure_interface)["kind"] = json!("interface");
    e.owner(structure_interface)["abstract"] = json!(true);
    e.method(
        structure_interface,
        "ToRuntimeValue",
        runtime_value.clone(),
        vec![param("type", json!("string"))],
        vec![],
        None,
    );
    for flag in ["abstract", "virtual", "newSlot"] {
        e.last_method(structure_interface)[flag] = json!(true);
    }
    for structure in a(data, "structs") {
        let name = s(structure, "name");
        let parent = e.external("System.ValueType", false);
        let owner = e.class(name, parent, true);
        e.owner(owner)["kind"] = json!("struct");
        let mut constructor = Vec::new();
        let mut deconstruct = Vec::new();
        for (index, f) in a(structure, "fields").iter().enumerate() {
            let ty = runtime_sig(s(f, "type"));
            let id = e.field(
                owner,
                &format!("_{}", s(f, "property").trim_start_matches('@')),
                ty.clone(),
                "private",
            );
            constructor.extend([arg(0), arg(index + 1), field("stfld", &id)]);
            e.property(
                owner,
                s(f, "property"),
                ty.clone(),
                vec![arg(0), field("ldfld", &id), op("ret")],
                Some(vec![arg(0), arg(1), field("stfld", &id), op("ret")]),
            );
            let modifier = e.external("System.Runtime.CompilerServices.IsExternalInit", false);
            e.last_method(owner)["returnType"] =
                json!({"modifier":modifier,"required":true,"type":"void"});
            deconstruct.extend([
                arg(index + 1),
                arg(0),
                field("ldfld", &id),
                typed("stobj", ty),
            ]);
        }
        constructor.push(op("ret"));
        e.method(
            owner,
            ".ctor",
            json!("void"),
            a(structure, "fields")
                .iter()
                .map(|f| param(s(f, "property"), runtime_sig(s(f, "type"))))
                .collect(),
            constructor,
            None,
        );
        deconstruct.push(op("ret"));
        e.method(
            owner,
            "Deconstruct",
            json!("void"),
            a(structure, "fields")
                .iter()
                .map(|f| {
                    let mut p = param(
                        s(f, "property"),
                        json!(format!("{}&", runtime_sig(s(f, "type")).as_str().unwrap())),
                    );
                    p["out"] = json!(true);
                    p
                })
                .collect(),
            deconstruct,
            None,
        );
        let equatable = e.external("System.IEquatable`1", false);
        e.owner(owner)["interfaces"]
            .as_array_mut()
            .unwrap()
            .push(generic(equatable, vec![json!(name)]));
        let equal = e.core_method(
            "RustGeneratedValueSupport",
            "Equal",
            json!("bool"),
            vec![json!("!!0"), json!("!!0")],
            false,
            1,
        );
        let eq_object = e.core_method(
            "RustGeneratedValueSupport",
            "EqualObject",
            json!("bool"),
            vec![json!("!!0"), json!("object")],
            false,
            1,
        );
        e.method(
            owner,
            "Equals",
            json!("bool"),
            vec![param("other", json!(name))],
            vec![
                arg(0),
                typed("ldobj", json!(name)),
                arg(1),
                call(&equal, vec![json!(name)]),
                op("ret"),
            ],
            None,
        );
        for flag in ["virtual", "newSlot", "final"] {
            e.last_method(owner)[flag] = json!(true);
        }
        e.method(
            owner,
            "Equals",
            json!("bool"),
            vec![param("other", json!("object"))],
            vec![
                arg(0),
                typed("ldobj", json!(name)),
                arg(1),
                call(&eq_object, vec![json!(name)]),
                op("ret"),
            ],
            None,
        );
        e.last_method(owner)["virtual"] = json!(true);
        for (method, support, result) in [
            ("GetHashCode", "Hash", "i4"),
            ("ToString", "Display", "string"),
        ] {
            let support = e.core_method(
                "RustGeneratedValueSupport",
                support,
                json!(result),
                vec![json!("!!0")],
                false,
                1,
            );
            e.method(
                owner,
                method,
                json!(result),
                vec![],
                vec![
                    arg(0),
                    typed("ldobj", json!(name)),
                    call(&support, vec![json!(name)]),
                    op("ret"),
                ],
                None,
            );
            e.last_method(owner)["virtual"] = json!(true);
        }
        for method in ["op_Equality", "op_Inequality"] {
            let mut body = vec![arg(0), arg(1), call(&equal, vec![json!(name)])];
            if method == "op_Inequality" {
                body.extend([int(0), op("ceq")]);
            }
            body.push(op("ret"));
            e.method(
                owner,
                method,
                json!("bool"),
                vec![param("left", json!(name)), param("right", json!(name))],
                body,
                None,
            );
            e.last_method(owner)["static"] = json!(true);
        }
        if ![
            "GameVector2",
            "GameXnaVector2",
            "GameVector3",
            "GameVector4",
            "GameQuaternion",
        ]
        .contains(&name)
        {
            e.owner(owner)["interfaces"]
                .as_array_mut()
                .unwrap()
                .push(json!("IGameStruct"));
            let shape: serde_json::Map<String, Value> = a(structure, "fields")
                .iter()
                .map(|f| {
                    (
                        s(f, "property").trim_start_matches('@').into(),
                        json!(s(f, "name")),
                    )
                })
                .collect();
            let serialize = e.core_method(
                "RustGeneratedValueSupport",
                "Serialize",
                runtime_value.clone(),
                vec![json!("!!0"), json!("string"), json!("string")],
                false,
                1,
            );
            e.method(
                owner,
                "ToRuntimeValue",
                runtime_value.clone(),
                vec![param("type", json!("string"))],
                vec![
                    arg(0),
                    typed("ldobj", json!(name)),
                    arg(1),
                    text(&dotnet_json(&Value::Object(shape))),
                    call(&serialize, vec![json!(name)]),
                    op("ret"),
                ],
                None,
            );
            for flag in ["virtual", "newSlot", "final"] {
                e.last_method(owner)[flag] = json!(true);
            }
        }
    }
    let collection = e.class("GameCollection`1", json!("GameObject"), true);
    e.owner(collection)["genericParameters"] = json!([{"name":"T","flags":0,"constraints":[]}]);
    let element = e.field(collection, "_elementType", json!("string"), "private");
    e.method(
        collection,
        ".ctor",
        json!("void"),
        vec![
            param("context", context),
            param("target", target),
            param("elementType", json!("string")),
        ],
        vec![
            arg(0),
            arg(1),
            arg(2),
            text(""),
            call("GameObject.ctor.proxy", vec![]),
            arg(0),
            arg(3),
            field("stfld", &element),
            op("ret"),
        ],
        None,
    );
    let list = e.external("System.Collections.Generic.IReadOnlyList`1", false);
    for (name, support, parameters) in [
        (
            "Page",
            "CollectionPage",
            vec![("offset", "i4"), ("count", "i4")],
        ),
        ("At", "CollectionAt", vec![("index", "i4")]),
        (
            "SetAt",
            "CollectionSetAt",
            vec![("index", "i4"), ("value", "!0")],
        ),
        (
            "ByKey",
            "CollectionByKey",
            vec![("fieldName", "string"), ("key", "object")],
        ),
    ] {
        let result = if name == "SetAt" {
            json!("void")
        } else if name == "Page" {
            generic(list.clone(), vec![json!("!0")])
        } else {
            json!("!0")
        };
        let support_result = if name == "SetAt" {
            json!("void")
        } else if name == "Page" {
            generic(list.clone(), vec![json!("!!0")])
        } else {
            json!("!!0")
        };
        let mut support_parameters = vec![json!("string")];
        support_parameters.extend(
            parameters
                .iter()
                .map(|(_, ty)| json!(if *ty == "!0" { "!!0" } else { ty })),
        );
        let support = e.method_ref(
            core_object.clone(),
            support,
            support_result,
            support_parameters,
            true,
            1,
        );
        let mut body = vec![arg(0), arg(0), field("ldfld", &element)];
        body.extend((1..=parameters.len()).map(arg));
        body.extend([call(&support, vec![json!("!0")]), op("ret")]);
        e.method(
            collection,
            name,
            result,
            parameters
                .iter()
                .map(|(name, ty)| param(name, json!(ty)))
                .collect(),
            body,
            None,
        );
        if name == "Page" {
            e.last_method(collection)["parameters"][0]["default"] = json!(0);
            e.last_method(collection)["parameters"][1]["default"] = json!(64);
        }
    }
    Ok(e.root)
}
