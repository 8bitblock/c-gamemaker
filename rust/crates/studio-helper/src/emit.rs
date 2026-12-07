use crate::{
    metadata::{self, Cell as C, Coded as K, Heaps, Result, Tables, align, compressed, u32le},
    model::*,
};
use base64::Engine;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};

#[derive(Clone, Copy, Debug)]
pub struct Token {
    pub table: usize,
    pub row: u32,
}
impl Token {
    pub fn raw(self) -> u32 {
        ((self.table as u32) << 24) | self.row
    }
}
#[derive(Clone)]
pub struct MethodShape {
    pub parameters: usize,
    pub has_this: bool,
    pub returns: bool,
    pub generic_arity: usize,
}

pub struct Compiler<'a> {
    pub plan: &'a Plan,
    pub heaps: Heaps,
    pub tables: Tables,
    pub types: HashMap<String, (Token, bool)>,
    pub methods: HashMap<String, Token>,
    pub fields: HashMap<String, Token>,
    pub method_shapes: HashMap<String, MethodShape>,
    type_specs: HashMap<TypeSig, Token>,
    method_specs: HashMap<(String, Vec<TypeSig>), Token>,
    pub method_info: Vec<MethodInfo>,
    pub text: Vec<u8>,
    pub resource_offset: u32,
    pub resource_size: u32,
}

pub struct MethodInfo {
    pub id: String,
    pub code_offsets: Vec<u32>,
    pub local_signature: u32,
}

impl<'a> Compiler<'a> {
    pub fn new(plan: &'a Plan) -> Result<Self> {
        validate_name(&plan.assembly_name)?;
        if plan
            .core_library
            .as_deref()
            .is_some_and(|v| !matches!(v, "System.Runtime" | "mscorlib"))
            || plan
                .metadata_version
                .as_deref()
                .is_some_and(|v| !matches!(v, "v4.0.30319" | "v2.0.50727"))
        {
            return Err("Unsupported core library or CLR metadata version".into());
        }
        if plan.schema_version != 1 {
            return Err(format!(
                "Unsupported helper IR schema {}",
                plan.schema_version
            ));
        }
        if plan.types.is_empty() {
            return Err("Helper must declare at least one type".into());
        }
        if plan.types.len() > 100_000 {
            return Err("Helper exceeds 100,000 type definitions".into());
        }
        Ok(Self {
            plan,
            heaps: Heaps::new(),
            tables: Tables::default(),
            types: HashMap::new(),
            methods: HashMap::new(),
            fields: HashMap::new(),
            method_shapes: HashMap::new(),
            type_specs: HashMap::new(),
            method_specs: HashMap::new(),
            method_info: Vec::new(),
            text: vec![0; 72],
            resource_offset: 0,
            resource_size: 0,
        })
    }
    pub fn build(&mut self) -> Result<()> {
        self.references()?;
        self.index_definitions()?;
        self.external_members()?;
        self.definitions()?;
        self.resources()?;
        Ok(())
    }
    fn references(&mut self) -> Result<()> {
        let mut assemblies = HashMap::new();
        let mut references = self.plan.assembly_refs.clone();
        let core_library = self
            .plan
            .core_library
            .as_deref()
            .unwrap_or("System.Runtime");
        if !references.iter().any(|r| r.name == core_library) {
            references.push(AssemblyRef {
                name: core_library.into(),
                version: if core_library == "mscorlib" {
                    [2, 0, 0, 0]
                } else {
                    [10, 0, 0, 0]
                },
                public_key_token: if core_library == "mscorlib" {
                    "b77a5c561934e089"
                } else {
                    "b03f5f7f11d50a3a"
                }
                .into(),
                culture: String::new(),
            });
        }
        for reference in references {
            validate_name(&reference.name)?;
            if assemblies.contains_key(&reference.name) {
                return Err(format!("Duplicate assembly reference {}", reference.name));
            }
            let name = self.heaps.string(&reference.name)?;
            let culture = self.heaps.string(&reference.culture)?;
            let key = metadata::hex(&reference.public_key_token)?;
            if !key.is_empty() && key.len() != 8 {
                return Err("Assembly public key token must contain eight bytes".into());
            }
            let blob = self.heaps.blob(&key)?;
            let [a, b, c, d] = reference.version;
            let row = self.tables.push(
                35,
                vec![
                    C::U16(a),
                    C::U16(b),
                    C::U16(c),
                    C::U16(d),
                    C::U32(0),
                    C::Blob(blob),
                    C::String(name),
                    C::String(culture),
                    C::Blob(0),
                ],
            )?;
            assemblies.insert(reference.name, row);
        }
        let system = *assemblies.get(core_library).expect("builtin reference");
        for (id, name, value_type) in [
            ("object", "Object", false),
            ("string", "String", false),
            ("bool", "Boolean", true),
            ("i1", "SByte", true),
            ("u1", "Byte", true),
            ("i2", "Int16", true),
            ("u2", "UInt16", true),
            ("i4", "Int32", true),
            ("u4", "UInt32", true),
            ("i8", "Int64", true),
            ("u8", "UInt64", true),
            ("r4", "Single", true),
            ("r8", "Double", true),
            ("char", "Char", true),
            ("nativeint", "IntPtr", true),
            ("nativeuint", "UIntPtr", true),
            ("__ValueType", "ValueType", false),
            ("__Enum", "Enum", false),
        ] {
            let row = self.tables.push(
                1,
                vec![
                    C::Code(K::ResolutionScope, K::ResolutionScope.encode(35, system)?),
                    C::String(self.heaps.string(name)?),
                    C::String(self.heaps.string("System")?),
                ],
            )?;
            self.types
                .insert(id.into(), (Token { table: 1, row }, value_type));
        }
        // Assign rows first so nested references may point forward.
        for (index, reference) in self.plan.type_refs.iter().enumerate() {
            validate_id(&reference.id)?;
            validate_name(&reference.name)?;
            if self
                .types
                .insert(
                    reference.id.clone(),
                    (
                        Token {
                            table: 1,
                            row: (self.tables.rows[1].len() + index + 1) as u32,
                        },
                        reference.value_type,
                    ),
                )
                .is_some()
            {
                return Err(format!("Duplicate/reserved type id {}", reference.id));
            }
        }
        for reference in &self.plan.type_refs {
            let scope = if let Some(parent) = &reference.enclosing {
                let token = self
                    .types
                    .get(parent)
                    .ok_or_else(|| format!("Unknown enclosing type {parent}"))?
                    .0;
                if token.table != 1 {
                    return Err("External enclosing type must be a TypeRef".into());
                }
                K::ResolutionScope.encode(1, token.row)?
            } else {
                K::ResolutionScope.encode(
                    35,
                    *assemblies
                        .get(&reference.assembly)
                        .ok_or_else(|| format!("Unknown assembly {}", reference.assembly))?,
                )?
            };
            self.tables.push(
                1,
                vec![
                    C::Code(K::ResolutionScope, scope),
                    C::String(self.heaps.string(&reference.name)?),
                    C::String(self.heaps.string(&reference.namespace)?),
                ],
            )?;
        }
        let hash = Sha256::digest(serde_json::to_vec(self.plan).map_err(|e| e.to_string())?);
        let mut mvid = [0u8; 16];
        mvid.copy_from_slice(&hash[..16]);
        let guid = self.heaps.guid(mvid);
        self.tables.push(
            0,
            vec![
                C::U16(0),
                C::String(
                    self.heaps
                        .string(&format!("{}.dll", self.plan.assembly_name))?,
                ),
                C::Guid(guid),
                C::Guid(0),
                C::Guid(0),
            ],
        )?;
        let [a, b, c, d] = self.plan.assembly_version;
        self.tables.push(
            32,
            vec![
                C::U32(0x8004),
                C::U16(a),
                C::U16(b),
                C::U16(c),
                C::U16(d),
                C::U32(0),
                C::Blob(0),
                C::String(self.heaps.string(&self.plan.assembly_name)?),
                C::String(0),
            ],
        )?;
        self.tables.push(
            2,
            vec![
                C::U32(0),
                C::String(self.heaps.string("<Module>")?),
                C::String(0),
                C::Code(K::TypeDefOrRef, 0),
                C::Index(4, 1),
                C::Index(6, 1),
            ],
        )?;
        Ok(())
    }
    fn index_definitions(&mut self) -> Result<()> {
        let mut field_row = 1;
        let mut method_row = 1;
        let mut names = HashSet::new();
        for (index, ty) in self.plan.types.iter().enumerate() {
            validate_id(&ty.id)?;
            validate_name(&ty.name)?;
            if !names.insert((&ty.namespace, &ty.name, &ty.enclosing)) {
                return Err(format!("Duplicate type name {}.{}", ty.namespace, ty.name));
            }
            if self
                .types
                .insert(
                    ty.id.clone(),
                    (
                        Token {
                            table: 2,
                            row: index as u32 + 2,
                        },
                        matches!(ty.kind.as_str(), "struct" | "enum"),
                    ),
                )
                .is_some()
            {
                return Err(format!("Duplicate/reserved type id {}", ty.id));
            }
            for field in &ty.fields {
                validate_id(&field.id)?;
                if self
                    .fields
                    .insert(
                        field.id.clone(),
                        Token {
                            table: 4,
                            row: field_row,
                        },
                    )
                    .is_some()
                {
                    return Err(format!("Duplicate field id {}", field.id));
                }
                field_row += 1;
            }
            for method in &ty.methods {
                validate_id(&method.id)?;
                if self
                    .methods
                    .insert(
                        method.id.clone(),
                        Token {
                            table: 6,
                            row: method_row,
                        },
                    )
                    .is_some()
                {
                    return Err(format!("Duplicate method id {}", method.id));
                }
                self.method_shapes.insert(
                    method.id.clone(),
                    MethodShape {
                        parameters: method.parameters.len(),
                        has_this: !method.is_static,
                        returns: !method.return_type.is_void(),
                        generic_arity: method.generic_parameters.len(),
                    },
                );
                method_row += 1;
            }
        }
        if field_row > 0x00ff_ffff || method_row > 0x00ff_ffff {
            return Err("Helper has too many members for metadata tokens".into());
        }
        Ok(())
    }
    fn external_members(&mut self) -> Result<()> {
        for method in &self.plan.method_refs {
            validate_id(&method.id)?;
            validate_name(&method.name)?;
            let parent = self.type_token(&method.parent)?;
            let signature = self.method_signature(
                &method.return_type,
                &method.parameters,
                method.has_this,
                method.generic_arity,
            )?;
            let row = self.tables.push(
                10,
                vec![
                    C::Code(
                        K::MemberRefParent,
                        K::MemberRefParent.encode(parent.table, parent.row)?,
                    ),
                    C::String(self.heaps.string(&method.name)?),
                    C::Blob(self.heaps.blob(&signature)?),
                ],
            )?;
            if self
                .methods
                .insert(method.id.clone(), Token { table: 10, row })
                .is_some()
            {
                return Err(format!("Duplicate method id {}", method.id));
            }
            self.method_shapes.insert(
                method.id.clone(),
                MethodShape {
                    parameters: method.parameters.len(),
                    has_this: method.has_this,
                    returns: !method.return_type.is_void(),
                    generic_arity: method.generic_arity as usize,
                },
            );
        }
        for field in &self.plan.field_refs {
            validate_id(&field.id)?;
            validate_name(&field.name)?;
            let parent = self.type_token(&field.parent)?;
            let mut signature = vec![6];
            self.signature(&field.r#type, &mut signature)?;
            let row = self.tables.push(
                10,
                vec![
                    C::Code(
                        K::MemberRefParent,
                        K::MemberRefParent.encode(parent.table, parent.row)?,
                    ),
                    C::String(self.heaps.string(&field.name)?),
                    C::Blob(self.heaps.blob(&signature)?),
                ],
            )?;
            if self
                .fields
                .insert(field.id.clone(), Token { table: 10, row })
                .is_some()
            {
                return Err(format!("Duplicate field id {}", field.id));
            }
        }
        Ok(())
    }
    fn definitions(&mut self) -> Result<()> {
        let mut generic_parameters = Vec::new();
        for ty in &self.plan.types {
            let token = self.types[&ty.id].0;
            let base = ty.base.clone().or_else(|| match ty.kind.as_str() {
                "interface" => None,
                "enum" => Some(TypeSig::Name("__Enum".into())),
                "struct" => Some(TypeSig::Name("__ValueType".into())),
                _ => Some(TypeSig::Name("object".into())),
            });
            if !matches!(ty.kind.as_str(), "class" | "struct" | "enum" | "interface") {
                return Err(format!("Unknown type kind {}", ty.kind));
            }
            let extends = if let Some(base) = base {
                let t = self.type_token(&base)?;
                K::TypeDefOrRef.encode(t.table, t.row)?
            } else {
                0
            };
            let visible = match (ty.enclosing.is_some(), ty.visibility.as_str()) {
                (false, "public") => 1,
                (false, "internal") => 0,
                (true, "public") => 2,
                (true, "private") => 3,
                (true, "protected") => 4,
                (true, "internal") => 5,
                _ => return Err(format!("Unsupported type visibility {}", ty.visibility)),
            };
            let flags = visible
                | 0x0010_0000
                | if ty.sealed || matches!(ty.kind.as_str(), "struct" | "enum") {
                    0x100
                } else {
                    0
                }
                | if ty.is_abstract || ty.kind == "interface" {
                    0x80
                } else {
                    0
                }
                | if ty.kind == "interface" { 0x20 } else { 0 }
                | if ty.kind == "struct" { 0x8 } else { 0 };
            self.tables.push(
                2,
                vec![
                    C::U32(flags),
                    C::String(self.heaps.string(&ty.name)?),
                    C::String(self.heaps.string(&ty.namespace)?),
                    C::Code(K::TypeDefOrRef, extends),
                    C::Index(4, self.tables.rows[4].len() as u32 + 1),
                    C::Index(6, self.tables.rows[6].len() as u32 + 1),
                ],
            )?;
            for interface in &ty.interfaces {
                let target = self.type_token(interface)?;
                self.tables.push(
                    9,
                    vec![
                        C::Index(2, token.row),
                        C::Code(
                            K::TypeDefOrRef,
                            K::TypeDefOrRef.encode(target.table, target.row)?,
                        ),
                    ],
                )?;
            }
            if let Some(parent) = &ty.enclosing {
                let parent = self
                    .types
                    .get(parent)
                    .ok_or_else(|| format!("Unknown enclosing type {parent}"))?
                    .0;
                if parent.table != 2 || parent.row == token.row {
                    return Err("Invalid enclosing type".into());
                }
                self.tables
                    .push(41, vec![C::Index(2, token.row), C::Index(2, parent.row)])?;
            }
            for (index, param) in ty.generic_parameters.iter().enumerate() {
                generic_parameters.push((
                    K::TypeOrMethodDef.encode(2, token.row)?,
                    index as u16,
                    param.clone(),
                ));
            }
            let mut field_names = HashSet::new();
            for field in &ty.fields {
                validate_name(&field.name)?;
                if !field_names.insert(&field.name) {
                    return Err(format!("Duplicate field {}.{}", ty.name, field.name));
                }
                if field.r#type.is_void() {
                    return Err("A field cannot have void type".into());
                }
                if field.literal && (!field.is_static || field.constant.is_none()) {
                    return Err("Literal fields must be static and declare a constant".into());
                }
                let mut signature = vec![6];
                self.signature(&field.r#type, &mut signature)?;
                let mut flags = visibility(&field.visibility)?;
                if field.is_static {
                    flags |= 0x10;
                }
                if field.readonly {
                    flags |= 0x20;
                }
                if field.literal {
                    flags |= 0x40;
                }
                if field.constant.is_some() {
                    flags |= 0x8000;
                }
                if field.name == "value__" {
                    flags |= 0x600;
                }
                let row = self.tables.push(
                    4,
                    vec![
                        C::U16(flags),
                        C::String(self.heaps.string(&field.name)?),
                        C::Blob(self.heaps.blob(&signature)?),
                    ],
                )?;
                if let Some(value) = &field.constant {
                    self.constant(4, row, &field.r#type, value)?;
                }
            }
            let accessors: HashSet<&str> = ty
                .properties
                .iter()
                .flat_map(|p| [p.get.as_deref(), p.set.as_deref()].into_iter().flatten())
                .collect();
            for method in &ty.methods {
                validate_name(&method.name)?;
                let parameters: Vec<_> =
                    method.parameters.iter().map(|p| p.r#type.clone()).collect();
                let signature = self.method_signature(
                    &method.return_type,
                    &parameters,
                    !method.is_static,
                    method.generic_parameters.len() as u32,
                )?;
                let mut flags = visibility(&method.visibility)? | 0x80;
                if method.is_static {
                    flags |= 0x10;
                }
                if method.is_final {
                    flags |= 0x20;
                }
                if method.is_virtual {
                    flags |= 0x40;
                }
                if method.new_slot {
                    flags |= 0x100;
                }
                if method.is_abstract {
                    flags |= 0x400;
                }
                if accessors.contains(method.id.as_str()) || method.name.starts_with("op_") {
                    flags |= 0x800;
                }
                if matches!(method.name.as_str(), ".ctor" | ".cctor") {
                    flags |= 0x1800;
                    if !method.return_type.is_void() {
                        return Err("Constructor must return void".into());
                    }
                }
                let (rva, info) = if method.is_abstract {
                    if !method.body.is_empty() {
                        return Err("Abstract method cannot have a body".into());
                    }
                    (
                        0,
                        MethodInfo {
                            id: method.id.clone(),
                            code_offsets: vec![],
                            local_signature: 0,
                        },
                    )
                } else {
                    self.method_body(method)
                        .map_err(|e| format!("{}: {e}", method.id))?
                };
                let row = self.tables.push(
                    6,
                    vec![
                        C::U32(rva),
                        C::U16(0),
                        C::U16(flags),
                        C::String(self.heaps.string(&method.name)?),
                        C::Blob(self.heaps.blob(&signature)?),
                        C::Index(8, self.tables.rows[8].len() as u32 + 1),
                    ],
                )?;
                self.method_info.push(info);
                for (index, parameter) in method.parameters.iter().enumerate() {
                    let flags = (u16::from(parameter.out) * 2)
                        | if parameter.optional || parameter.default.is_some() {
                            0x10
                        } else {
                            0
                        }
                        | if parameter.default.is_some() {
                            0x1000
                        } else {
                            0
                        };
                    let param = self.tables.push(
                        8,
                        vec![
                            C::U16(flags),
                            C::U16((index + 1).try_into().map_err(|_| "Too many parameters")?),
                            C::String(self.heaps.string(&parameter.name)?),
                        ],
                    )?;
                    if let Some(value) = &parameter.default {
                        self.constant(8, param, &parameter.r#type, value)?;
                    }
                }
                for (index, param) in method.generic_parameters.iter().enumerate() {
                    generic_parameters.push((
                        K::TypeOrMethodDef.encode(6, row)?,
                        index as u16,
                        param.clone(),
                    ));
                }
            }
            if !ty.properties.is_empty() {
                self.tables.push(
                    21,
                    vec![
                        C::Index(2, token.row),
                        C::Index(23, self.tables.rows[23].len() as u32 + 1),
                    ],
                )?;
            }
            let mut property_names = HashSet::new();
            for property in &ty.properties {
                validate_name(&property.name)?;
                if !property_names.insert((&property.name, &property.parameters)) {
                    return Err(format!("Duplicate property {}.{}", ty.name, property.name));
                }
                let getter = property
                    .get
                    .as_ref()
                    .map(|id| {
                        ty.methods.iter().find(|m| &m.id == id).ok_or_else(|| {
                            format!("Property getter {id} must be declared on {}", ty.id)
                        })
                    })
                    .transpose()?;
                let setter = property
                    .set
                    .as_ref()
                    .map(|id| {
                        ty.methods.iter().find(|m| &m.id == id).ok_or_else(|| {
                            format!("Property setter {id} must be declared on {}", ty.id)
                        })
                    })
                    .transpose()?;
                if getter.is_none() && setter.is_none() {
                    return Err("Property requires an accessor".into());
                }
                let is_static = getter.or(setter).expect("accessor").is_static;
                if let Some(getter) = getter
                    && (getter.return_type != property.r#type
                        || getter
                            .parameters
                            .iter()
                            .map(|p| &p.r#type)
                            .ne(property.parameters.iter()))
                {
                    return Err(format!(
                        "Getter signature does not match property {}",
                        property.name
                    ));
                }
                if let Some(setter) = setter {
                    let mut expected = property.parameters.clone();
                    expected.push(property.r#type.clone());
                    if !setter.return_type.is_void()
                        || setter.is_static != is_static
                        || setter
                            .parameters
                            .iter()
                            .map(|p| &p.r#type)
                            .ne(expected.iter())
                    {
                        return Err(format!(
                            "Setter signature does not match property {}",
                            property.name
                        ));
                    }
                }
                let mut signature = vec![8 | if is_static { 0 } else { 0x20 }];
                compressed(&mut signature, property.parameters.len() as u32)?;
                self.signature(&property.r#type, &mut signature)?;
                for p in &property.parameters {
                    self.signature(p, &mut signature)?;
                }
                let row = self.tables.push(
                    23,
                    vec![
                        C::U16(0),
                        C::String(self.heaps.string(&property.name)?),
                        C::Blob(self.heaps.blob(&signature)?),
                    ],
                )?;
                for (flag, method) in [(2, &property.get), (1, &property.set)] {
                    if let Some(method) = method {
                        let method = self.methods[method];
                        self.tables.push(
                            24,
                            vec![
                                C::U16(flag),
                                C::Index(6, method.row),
                                C::Code(K::HasSemantics, K::HasSemantics.encode(23, row)?),
                            ],
                        )?;
                    }
                }
            }
            for item in &ty.overrides {
                let body = *self
                    .methods
                    .get(&item.body)
                    .ok_or_else(|| format!("Unknown override body {}", item.body))?;
                let declaration = *self
                    .methods
                    .get(&item.declaration)
                    .ok_or_else(|| format!("Unknown override target {}", item.declaration))?;
                self.tables.push(
                    25,
                    vec![
                        C::Index(2, token.row),
                        C::Code(
                            K::MethodDefOrRef,
                            K::MethodDefOrRef.encode(body.table, body.row)?,
                        ),
                        C::Code(
                            K::MethodDefOrRef,
                            K::MethodDefOrRef.encode(declaration.table, declaration.row)?,
                        ),
                    ],
                )?;
            }
        }
        generic_parameters.sort_by_key(|(owner, index, _)| (*owner, *index));
        for (owner, index, param) in generic_parameters {
            if param.flags & !0x1f != 0 {
                return Err("Unknown generic parameter flags".into());
            }
            let row = self.tables.push(
                42,
                vec![
                    C::U16(index),
                    C::U16(param.flags),
                    C::Code(K::TypeOrMethodDef, owner),
                    C::String(self.heaps.string(&param.name)?),
                ],
            )?;
            for constraint in param.constraints {
                let token = self.type_token(&constraint)?;
                self.tables.push(
                    44,
                    vec![
                        C::Index(42, row),
                        C::Code(
                            K::TypeDefOrRef,
                            K::TypeDefOrRef.encode(token.table, token.row)?,
                        ),
                    ],
                )?;
            }
        }
        Ok(())
    }
    pub fn type_token(&mut self, signature: &TypeSig) -> Result<Token> {
        if let TypeSig::Name(name) = signature
            && let Some((token, _)) = self.types.get(name)
        {
            return Ok(*token);
        }
        if let Some(token) = self.type_specs.get(signature) {
            return Ok(*token);
        }
        let mut bytes = Vec::new();
        self.signature(signature, &mut bytes)?;
        if signature.is_void() {
            return Err("Void cannot be used as a type token".into());
        }
        let blob = self.heaps.blob(&bytes)?;
        let row = self.tables.push(27, vec![C::Blob(blob)])?;
        let token = Token { table: 27, row };
        self.type_specs.insert(signature.clone(), token);
        Ok(token)
    }
    pub fn signature(&self, ty: &TypeSig, out: &mut Vec<u8>) -> Result<()> {
        match ty {
            TypeSig::Name(name) => {
                if let Some(element) = name.strip_suffix("[]") {
                    out.push(0x1d);
                    return self.signature(&TypeSig::Name(element.into()), out);
                }
                if let Some(element) = name.strip_suffix('&') {
                    out.push(0x10);
                    return self.signature(&TypeSig::Name(element.into()), out);
                }
                if let Some(element) = name.strip_suffix('*') {
                    out.push(0xf);
                    return self.signature(&TypeSig::Name(element.into()), out);
                }
                if let Some(index) = name.strip_prefix("!!") {
                    out.push(0x1e);
                    return compressed(
                        out,
                        index
                            .parse()
                            .map_err(|_| "Invalid method generic variable")?,
                    );
                }
                if let Some(index) = name.strip_prefix('!') {
                    out.push(0x13);
                    return compressed(
                        out,
                        index.parse().map_err(|_| "Invalid type generic variable")?,
                    );
                }
                if let Some(code) = primitive(name) {
                    out.push(code);
                    return Ok(());
                }
                let (token, value) = self
                    .types
                    .get(name)
                    .ok_or_else(|| format!("Unknown signature type {name}"))?;
                out.push(if *value { 0x11 } else { 0x12 });
                compressed(out, K::TypeDefOrRef.encode(token.table, token.row)?)?;
            }
            TypeSig::Generic { generic, args } => {
                let (token, value) = self
                    .types
                    .get(generic)
                    .ok_or_else(|| format!("Unknown generic type {generic}"))?;
                out.extend([0x15, if *value { 0x11 } else { 0x12 }]);
                compressed(out, K::TypeDefOrRef.encode(token.table, token.row)?)?;
                compressed(out, args.len() as u32)?;
                for arg in args {
                    self.signature(arg, out)?;
                }
            }
            TypeSig::Modified {
                modifier,
                required,
                r#type,
            } => {
                let (token, _) = self
                    .types
                    .get(modifier)
                    .ok_or_else(|| format!("Unknown modifier {modifier}"))?;
                out.push(if *required { 0x1f } else { 0x20 });
                compressed(out, K::TypeDefOrRef.encode(token.table, token.row)?)?;
                self.signature(r#type, out)?;
            }
        }
        Ok(())
    }
    fn method_signature(
        &self,
        result: &TypeSig,
        parameters: &[TypeSig],
        has_this: bool,
        arity: u32,
    ) -> Result<Vec<u8>> {
        if parameters.len() > 65534 {
            return Err("Too many method parameters".into());
        }
        let mut out = vec![if has_this { 0x20 } else { 0 } | if arity > 0 { 0x10 } else { 0 }];
        if arity > 0 {
            compressed(&mut out, arity)?;
        }
        compressed(&mut out, parameters.len() as u32)?;
        self.signature(result, &mut out)?;
        for parameter in parameters {
            if parameter.is_void() {
                return Err("A parameter cannot be void".into());
            }
            self.signature(parameter, &mut out)?;
        }
        Ok(out)
    }
    pub fn method_token(&mut self, id: &str, args: &[TypeSig]) -> Result<Token> {
        let token = *self
            .methods
            .get(id)
            .ok_or_else(|| format!("Unknown method {id}"))?;
        let arity = self.method_shapes[id].generic_arity;
        if arity != args.len() {
            return Err(format!(
                "Method {id} expects {arity} type arguments, got {}",
                args.len()
            ));
        }
        if args.is_empty() {
            return Ok(token);
        }
        let key = (id.into(), args.to_vec());
        if let Some(token) = self.method_specs.get(&key) {
            return Ok(*token);
        }
        let mut signature = vec![0x0a];
        compressed(&mut signature, args.len() as u32)?;
        for arg in args {
            self.signature(arg, &mut signature)?;
        }
        let row = self.tables.push(
            43,
            vec![
                C::Code(
                    K::MethodDefOrRef,
                    K::MethodDefOrRef.encode(token.table, token.row)?,
                ),
                C::Blob(self.heaps.blob(&signature)?),
            ],
        )?;
        let token = Token { table: 43, row };
        self.method_specs.insert(key, token);
        Ok(token)
    }
    fn constant(
        &mut self,
        table: usize,
        row: u32,
        ty: &TypeSig,
        value: &serde_json::Value,
    ) -> Result<()> {
        let storage = if let TypeSig::Name(name) = ty {
            self.plan
                .types
                .iter()
                .find(|t| &t.id == name && t.kind == "enum")
                .and_then(|t| t.fields.iter().find(|f| f.name == "value__"))
                .map(|f| &f.r#type)
                .unwrap_or(ty)
        } else {
            ty
        };
        let (kind, bytes) = constant_bytes(storage, value)?;
        let blob = self.heaps.blob(&bytes)?;
        self.tables.push(
            11,
            vec![
                C::U16(kind as u16),
                C::Code(K::HasConstant, K::HasConstant.encode(table, row)?),
                C::Blob(blob),
            ],
        )?;
        Ok(())
    }
    fn resources(&mut self) -> Result<()> {
        align(&mut self.text, 4);
        self.resource_offset = self.text.len() as u32;
        let mut names = HashSet::new();
        for resource in &self.plan.resources {
            validate_name(&resource.name)?;
            if !names.insert(&resource.name) {
                return Err("Duplicate embedded resource".into());
            }
            let bytes = base64::engine::general_purpose::STANDARD
                .decode(&resource.data_base64)
                .map_err(|e| format!("Invalid resource base64: {e}"))?;
            if bytes.len() > 128 * 1024 * 1024 {
                return Err("Embedded resource exceeds 128 MiB".into());
            }
            let offset = self.text.len() as u32 - self.resource_offset;
            u32le(&mut self.text, bytes.len() as u32);
            self.text.extend(bytes);
            align(&mut self.text, 8);
            self.tables.push(
                40,
                vec![
                    C::U32(offset),
                    C::U32(if resource.public { 1 } else { 2 }),
                    C::String(self.heaps.string(&resource.name)?),
                    C::Code(K::Implementation, 0),
                ],
            )?;
        }
        self.resource_size = self.text.len() as u32 - self.resource_offset;
        Ok(())
    }
}

pub fn primitive(name: &str) -> Option<u8> {
    Some(match name {
        "void" => 1,
        "bool" => 2,
        "char" => 3,
        "i1" => 4,
        "u1" => 5,
        "i2" => 6,
        "u2" => 7,
        "i4" => 8,
        "u4" => 9,
        "i8" => 10,
        "u8" => 11,
        "r4" => 12,
        "r8" => 13,
        "string" => 14,
        "nativeint" => 0x18,
        "nativeuint" => 0x19,
        "object" => 0x1c,
        _ => return None,
    })
}
fn visibility(name: &str) -> Result<u16> {
    match name {
        "private" => Ok(1),
        "internal" => Ok(3),
        "protected" => Ok(4),
        "protectedInternal" => Ok(5),
        "public" => Ok(6),
        _ => Err(format!("Unknown member visibility {name}")),
    }
}
fn validate_name(name: &str) -> Result<()> {
    if name.is_empty() || name.len() > 65535 || name.chars().any(|c| c == '\0' || c.is_control()) {
        Err("Metadata name is empty, too long or contains control characters".into())
    } else {
        Ok(())
    }
}
fn validate_id(id: &str) -> Result<()> {
    validate_name(id)?;
    if id.ends_with(['&', '*']) || id.ends_with("[]") || id.starts_with('!') {
        return Err(format!("Reserved signature syntax in id {id}"));
    }
    Ok(())
}
fn constant_bytes(ty: &TypeSig, value: &serde_json::Value) -> Result<(u8, Vec<u8>)> {
    if value.is_null() {
        return Ok((0x12, vec![0; 4]));
    }
    let TypeSig::Name(name) = ty else {
        return Err("Constant requires primitive or enum storage type".into());
    };
    let kind = primitive(name)
        .ok_or_else(|| format!("Constant type {name} must use its primitive enum storage type"))?;
    let signed = || {
        value
            .as_i64()
            .or_else(|| value.as_str().and_then(|s| s.parse().ok()))
            .ok_or_else(|| "Invalid signed constant".to_string())
    };
    let unsigned = || {
        value
            .as_u64()
            .or_else(|| value.as_str().and_then(|s| s.parse().ok()))
            .ok_or_else(|| "Invalid unsigned constant".to_string())
    };
    let bytes = match kind {
        2 => vec![u8::from(value.as_bool().ok_or("Invalid Boolean constant")?)],
        4 => i8::try_from(signed()?)
            .map_err(|_| "Int8 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        5 => u8::try_from(unsigned()?)
            .map_err(|_| "UInt8 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        6 => i16::try_from(signed()?)
            .map_err(|_| "Int16 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        3 | 7 => u16::try_from(unsigned()?)
            .map_err(|_| "UInt16 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        8 => i32::try_from(signed()?)
            .map_err(|_| "Int32 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        9 => u32::try_from(unsigned()?)
            .map_err(|_| "UInt32 constant overflow")?
            .to_le_bytes()
            .to_vec(),
        10 => signed()?.to_le_bytes().to_vec(),
        11 => unsigned()?.to_le_bytes().to_vec(),
        12 => (value.as_f64().ok_or("Invalid float constant")? as f32)
            .to_le_bytes()
            .to_vec(),
        13 => value
            .as_f64()
            .ok_or("Invalid double constant")?
            .to_le_bytes()
            .to_vec(),
        14 => value
            .as_str()
            .ok_or("Invalid string constant")?
            .encode_utf16()
            .flat_map(u16::to_le_bytes)
            .collect(),
        _ => return Err("Unsupported constant type".into()),
    };
    Ok((kind, bytes))
}
