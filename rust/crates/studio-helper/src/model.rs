use serde::{Deserialize, Serialize};
use serde_json::Value;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    pub schema_version: u32,
    pub assembly_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub core_library: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub metadata_version: Option<String>,
    #[serde(default = "assembly_version")]
    pub assembly_version: [u16; 4],
    #[serde(default)]
    pub assembly_refs: Vec<AssemblyRef>,
    #[serde(default)]
    pub type_refs: Vec<TypeRef>,
    #[serde(default)]
    pub method_refs: Vec<MethodRef>,
    #[serde(default)]
    pub field_refs: Vec<FieldRef>,
    pub types: Vec<TypeDef>,
    #[serde(default)]
    pub resources: Vec<Resource>,
    #[serde(default)]
    pub source_document: Option<String>,
    #[serde(default)]
    pub source_text: Option<String>,
}

fn assembly_version() -> [u16; 4] {
    [1, 0, 0, 0]
}
fn public() -> String {
    "public".into()
}
fn private() -> String {
    "private".into()
}
fn class() -> String {
    "class".into()
}
fn void() -> TypeSig {
    TypeSig::Name("void".into())
}
fn yes() -> bool {
    true
}
fn stack_size() -> u16 {
    32
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AssemblyRef {
    pub name: String,
    #[serde(default = "assembly_version")]
    pub version: [u16; 4],
    #[serde(default)]
    pub public_key_token: String,
    #[serde(default)]
    pub culture: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TypeRef {
    pub id: String,
    pub assembly: String,
    #[serde(default)]
    pub namespace: String,
    pub name: String,
    #[serde(default)]
    pub value_type: bool,
    /// An enclosing TypeRef id for a nested external type.
    #[serde(default)]
    pub enclosing: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(untagged)]
pub enum TypeSig {
    Name(String),
    Generic {
        generic: String,
        args: Vec<TypeSig>,
    },
    Modified {
        modifier: String,
        #[serde(default = "yes")]
        required: bool,
        r#type: Box<TypeSig>,
    },
}

impl TypeSig {
    pub fn is_void(&self) -> bool {
        match self {
            Self::Name(name) => name == "void",
            Self::Modified { r#type, .. } => r#type.is_void(),
            _ => false,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GenericParam {
    pub name: String,
    #[serde(default)]
    pub flags: u16,
    #[serde(default)]
    pub constraints: Vec<TypeSig>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TypeDef {
    pub id: String,
    pub name: String,
    #[serde(default)]
    pub namespace: String,
    #[serde(default = "class")]
    pub kind: String,
    #[serde(default)]
    pub base: Option<TypeSig>,
    #[serde(default = "public")]
    pub visibility: String,
    #[serde(default)]
    pub sealed: bool,
    #[serde(default, rename = "abstract")]
    pub is_abstract: bool,
    #[serde(default)]
    pub interfaces: Vec<TypeSig>,
    #[serde(default)]
    pub generic_parameters: Vec<GenericParam>,
    #[serde(default)]
    pub fields: Vec<FieldDef>,
    #[serde(default)]
    pub methods: Vec<MethodDef>,
    #[serde(default)]
    pub properties: Vec<Property>,
    #[serde(default)]
    pub overrides: Vec<Override>,
    #[serde(default)]
    pub enclosing: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Override {
    pub body: String,
    pub declaration: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FieldDef {
    pub id: String,
    pub name: String,
    pub r#type: TypeSig,
    #[serde(default, rename = "static")]
    pub is_static: bool,
    #[serde(default)]
    pub readonly: bool,
    #[serde(default)]
    pub literal: bool,
    #[serde(default = "private")]
    pub visibility: String,
    #[serde(default, deserialize_with = "present_value")]
    pub constant: Option<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MethodDef {
    pub id: String,
    pub name: String,
    #[serde(default = "void")]
    pub return_type: TypeSig,
    #[serde(default)]
    pub parameters: Vec<Parameter>,
    #[serde(default, rename = "static")]
    pub is_static: bool,
    #[serde(default = "public")]
    pub visibility: String,
    #[serde(default, rename = "virtual")]
    pub is_virtual: bool,
    #[serde(default)]
    pub new_slot: bool,
    #[serde(default, rename = "final")]
    pub is_final: bool,
    #[serde(default, rename = "abstract")]
    pub is_abstract: bool,
    #[serde(default)]
    pub generic_parameters: Vec<GenericParam>,
    #[serde(default)]
    pub locals: Vec<TypeSig>,
    #[serde(default = "stack_size")]
    pub max_stack: u16,
    #[serde(default)]
    pub body: Vec<Instruction>,
    #[serde(default)]
    pub source_line: Option<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Parameter {
    #[serde(default)]
    pub name: String,
    pub r#type: TypeSig,
    #[serde(default)]
    pub out: bool,
    #[serde(default)]
    pub optional: bool,
    #[serde(default, deserialize_with = "present_value")]
    pub default: Option<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Property {
    pub name: String,
    pub r#type: TypeSig,
    #[serde(default)]
    pub get: Option<String>,
    #[serde(default)]
    pub set: Option<String>,
    #[serde(default)]
    pub parameters: Vec<TypeSig>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MethodRef {
    pub id: String,
    pub parent: TypeSig,
    pub name: String,
    #[serde(default = "void")]
    pub return_type: TypeSig,
    #[serde(default)]
    pub parameters: Vec<TypeSig>,
    #[serde(default = "yes")]
    pub has_this: bool,
    #[serde(default)]
    pub generic_arity: u32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FieldRef {
    pub id: String,
    pub parent: TypeSig,
    pub name: String,
    pub r#type: TypeSig,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Resource {
    pub name: String,
    pub data_base64: String,
    #[serde(default)]
    pub public: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Instruction {
    pub op: String,
    #[serde(default)]
    pub target: Option<String>,
    #[serde(default)]
    pub index: Option<u32>,
    #[serde(default)]
    pub value: Option<Value>,
    #[serde(default)]
    pub r#type: Option<TypeSig>,
    #[serde(default)]
    pub type_arguments: Vec<TypeSig>,
    #[serde(default)]
    pub line: Option<u32>,
}

fn present_value<'de, D: serde::Deserializer<'de>>(
    deserializer: D,
) -> std::result::Result<Option<Value>, D::Error> {
    Value::deserialize(deserializer).map(Some)
}
