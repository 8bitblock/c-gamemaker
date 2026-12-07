//! CLR metadata is a raw primitive; all path selection, inheritance checks,
//! collection bounds, arithmetic and target read/write/read-back live here.
use crate::{
    Number, NumberKind, Result, RuntimeError, asset_io as io,
    memory::{self, Memory},
    windows::ProcessMemory,
};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
use studio_discovery::semantic::SemanticProcess;
pub struct Clr {
    process: SemanticProcess,
    opened: bool,
    modules: Vec<Value>,
    types: HashMap<u64, Value>,
    deadline: Option<Instant>,
}
#[derive(Clone)]
struct Cursor {
    address: u64,
    ty: Value,
    element: String,
    size: usize,
    reference: bool,
    readonly: bool,
    name: String,
}
struct Collection {
    address: u64,
    array_type: Value,
    element: Value,
    count: usize,
}
impl Clr {
    pub fn start(architecture: &str) -> Result<Self> {
        let base = std::env::var_os("TRAINER_STUDIO_SEMANTIC_BRIDGE")
            .map(PathBuf::from)
            .unwrap_or_else(|| {
                std::env::current_exe()
                    .unwrap_or_default()
                    .parent()
                    .unwrap_or(Path::new("."))
                    .join("semantic/TrainerStudio.SemanticBridge.exe")
            });
        let path = if architecture == "x86" {
            std::env::var_os("TRAINER_STUDIO_SEMANTIC_BRIDGE_X86")
                .map(PathBuf::from)
                .unwrap_or_else(|| {
                    base.parent()
                        .and_then(Path::parent)
                        .unwrap_or(Path::new("."))
                        .join("semantic-x86/TrainerStudio.SemanticBridge.exe")
                })
        } else {
            base
        };
        let mut process = SemanticProcess::start(&path).map_err(RuntimeError::invalid)?;
        let ready = process
            .invoke("runtime.clr.ready", json!({}))
            .map_err(RuntimeError::invalid)?;
        if ready["pointerSize"] != if architecture == "x86" { 4 } else { 8 } {
            return Err(RuntimeError::invalid(
                "The CLR primitive architecture does not match the target process.",
            ));
        }
        Ok(Self {
            process,
            opened: false,
            modules: Vec::new(),
            types: HashMap::new(),
            deadline: None,
        })
    }
    fn call(&mut self, method: &str, request: Value) -> Result<Value> {
        self.check()?;
        self.process
            .invoke_timeout(
                method,
                request,
                self.deadline
                    .map(|time| time.saturating_duration_since(Instant::now()))
                    .unwrap_or(Duration::from_secs(10)),
            )
            .map_err(RuntimeError::invalid)
    }
    fn check(&self) -> Result<()> {
        crate::transactions::check_cancelled()?;
        if self
            .deadline
            .is_some_and(|deadline| Instant::now() >= deadline)
        {
            return Err(RuntimeError::new(
                "timeout",
                "Managed inspection exceeded its native deadline. No incomplete selection was used.",
            ));
        }
        Ok(())
    }
    fn open(&mut self, memory: &ProcessMemory) -> Result<()> {
        if self.opened {
            return Ok(());
        }
        self.deadline = Some(Instant::now() + Duration::from_secs(9));
        let attached = self.call("runtime.clr.attach", json!({"processId":memory.process_id}))?;
        let versions=attached["versions"].as_array().filter(|versions|versions.len()==1).ok_or_else(||RuntimeError::new("unsupported","Expected one loaded CLR/CoreCLR runtime. Mono, IL2CPP, native games, and multiple runtimes are not supported by managed field actions."))?;
        let info = &versions[0];
        let dac = Path::new(io::text(info, "modulePath"))
            .parent()
            .ok_or_else(|| RuntimeError::invalid("The target runtime path is unavailable."))?
            .join(if info["flavor"] == "Core" {
                "mscordaccore.dll"
            } else {
                "mscordacwks.dll"
            });
        if !dac.is_absolute() || !dac.is_file() {
            return Err(RuntimeError::invalid(
                "The matching local CLR diagnostic library is unavailable. Managed inspection does not download or substitute a DAC.",
            ));
        }
        let runtime = self.call(
            "runtime.clr.runtime",
            json!({"index":info["index"],"dacPath":dac}),
        )?;
        if runtime["canWalkHeap"] != true {
            return Err(RuntimeError::invalid(
                "The CLR heap is in a collection or unavailable; retry when the game is idle.",
            ));
        }
        self.modules = self
            .call("runtime.clr.modules", json!({}))?
            .as_array()
            .filter(|modules| modules.len() <= 16_384)
            .cloned()
            .ok_or_else(|| {
                RuntimeError::invalid("The CLR module inventory is invalid or oversized.")
            })?;
        self.opened = true;
        Ok(())
    }
    fn cache_type(&mut self, ty: Value) -> Result<Value> {
        if ty.is_null() {
            return Ok(ty);
        }
        let id = ty["id"].as_u64().ok_or_else(|| {
            RuntimeError::invalid("The CLR primitive returned an invalid type identity.")
        })?;
        if ty["fields"]
            .as_array()
            .is_none_or(|fields| fields.len() > 65_536)
            || ty["staticFields"]
                .as_array()
                .is_none_or(|fields| fields.len() > 65_536)
            || self.types.len() > 65_536
        {
            return Err(RuntimeError::invalid(
                "CLR type metadata exceeds its bounded inventory.",
            ));
        }
        self.types.insert(id, ty.clone());
        Ok(ty)
    }
    fn type_info(&mut self, id: &Value) -> Result<Value> {
        if id.is_null() {
            return Ok(Value::Null);
        }
        let id = id
            .as_u64()
            .ok_or_else(|| RuntimeError::invalid("Invalid CLR type handle."))?;
        if let Some(ty) = self.types.get(&id) {
            return Ok(ty.clone());
        }
        let ty = self.call("runtime.clr.typeInfo", json!({"typeId":id}))?;
        self.cache_type(ty)
    }
    fn ancestors(&mut self, ty: &Value) -> Result<Vec<Value>> {
        let mut values = Vec::new();
        let mut current = ty.clone();
        let mut seen = HashSet::new();
        while !current.is_null() {
            self.check()?;
            if values.len() == 64 || !seen.insert(current["id"].clone().to_string()) {
                return Err(RuntimeError::invalid(
                    "The managed inheritance chain is cyclic or exceeds 64 levels.",
                ));
            }
            let parent = current["baseTypeId"].clone();
            values.push(current);
            current = self.type_info(&parent)?;
        }
        Ok(values)
    }
    fn field_cursor(&mut self, field: &Value, address: u64, inherited: bool) -> Result<Cursor> {
        if address == 0 {
            return Err(RuntimeError::invalid(
                "The managed field has no initialized storage.",
            ));
        }
        Ok(Cursor {
            address,
            ty: self.type_info(&field["typeId"])?,
            element: io::text(field, "elementType").into(),
            size: field["size"]
                .as_u64()
                .ok_or_else(|| RuntimeError::invalid("The managed field has no storage width."))?
                as usize,
            reference: field["isObjectReference"] == true,
            readonly: inherited || field["attributes"].as_u64().unwrap_or(0) & 0x60 != 0,
            name: io::text(field, "name").into(),
        })
    }
    fn root(&mut self, memory: &dyn Memory, recipe: &Value) -> Result<Cursor> {
        let matching = self
            .modules
            .iter()
            .filter(|module| {
                filename(io::text(module, "path")).eq_ignore_ascii_case(io::text(recipe, "module"))
            })
            .cloned()
            .collect::<Vec<_>>();
        if matching.len() != 1 {
            return Err(RuntimeError::invalid(format!(
                "Managed module '{}' is missing or ambiguous across loaded application domains.",
                io::text(recipe, "module")
            )));
        }
        let module = &matching[0];
        let ty = self.call(
            "runtime.clr.type",
            json!({"moduleId":module["id"],"name":recipe["typeName"]}),
        )?;
        let ty = self.cache_type(ty)?;
        if ty.is_null() {
            return Err(RuntimeError::invalid(format!(
                "Managed type '{}' is not loaded.",
                io::text(recipe, "typeName")
            )));
        }
        let fields = ty["staticFields"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|field| {
                field["name"] == recipe["staticField"]
                    && field["declaringType"] == recipe["typeName"]
            })
            .collect::<Vec<_>>();
        if fields.len() != 1 {
            return Err(RuntimeError::invalid(format!(
                "Static field '{}.{}' is missing or ambiguous.",
                io::text(recipe, "typeName"),
                io::text(recipe, "staticField")
            )));
        }
        let field = fields[0];
        declared(field, io::text(recipe, "staticFieldType"))?;
        let storage = self.call(
            "runtime.clr.staticStorage",
            json!({"moduleId":module["id"],"fieldId":field["id"]}),
        )?;
        if storage["initialized"] != true {
            return Err(RuntimeError::invalid(
                "The static root is not initialized. Load a game/session before using this action.",
            ));
        }
        let mut cursor = self.field_cursor(field, crate::unsigned(&storage["address"])?, false)?;
        if cursor.ty["isValueType"] == true
            && cursor.ty["isPrimitive"] != true
            && cursor.ty["isEnum"] != true
        {
            let boxed = pointer(memory, cursor.address)?;
            if boxed == 0 {
                return Err(RuntimeError::invalid(
                    "The static value-struct storage is uninitialized.",
                ));
            }
            let object = self.call("runtime.clr.object", json!({"address":boxed}))?;
            if object["isValid"] != true
                || object["type"]["name"] != cursor.ty["name"]
                || object["type"]["module"] != cursor.ty["module"]
            {
                return Err(RuntimeError::invalid(
                    "The static value-struct box does not match its declared type.",
                ));
            }
            cursor.address = boxed
                .checked_add(memory.pointer_size() as u64)
                .ok_or_else(|| RuntimeError::invalid("Static value-struct address overflow."))?;
        }
        Ok(cursor)
    }
    fn object(&mut self, memory: &dyn Memory, cursor: &Cursor) -> Result<(u64, Value)> {
        if !cursor.reference {
            return Err(RuntimeError::invalid(format!(
                "'{}' is not an object reference.",
                cursor.name
            )));
        }
        let pointer = pointer(memory, cursor.address)?;
        if pointer == 0 {
            return Err(RuntimeError::invalid(format!(
                "'{}' is null. Its game object is not currently available.",
                cursor.name
            )));
        }
        let value = self.call("runtime.clr.object", json!({"address":pointer}))?;
        let ty = self.cache_type(value["type"].clone())?;
        if value["isValid"] != true
            || ty.is_null()
            || cursor.ty.is_null()
            || !self.ancestors(&ty)?.iter().any(|actual| {
                canonical(io::text(actual, "name")) == canonical(io::text(&cursor.ty, "name"))
            })
        {
            return Err(RuntimeError::invalid(format!(
                "'{}' does not reference the expected managed object type.",
                cursor.name
            )));
        }
        Ok((pointer, ty))
    }
    fn step(&mut self, memory: &dyn Memory, cursor: Cursor, step: &Value) -> Result<Cursor> {
        self.check()?;
        if !is_field(step) {
            let collection = self.collection(memory, &cursor, step)?;
            let selector = &step["selector"];
            let index = match selector["kind"].as_str().unwrap_or("Index") {
                "Index" => selector["index"].as_u64().unwrap_or(0) as usize,
                "StaticFieldIndex" => {
                    let index = &selector["staticIndex"];
                    let root=self.root(memory,&json!({"module":index["module"],"typeName":index["typeName"],"staticField":index["field"],"staticFieldType":"System.Int32"}))?;
                    if root.element != "Int32" || root.size != 4 {
                        return Err(RuntimeError::invalid(
                            "The current player index is not an initialized, unique Int32 field.",
                        ));
                    }
                    let value =
                        i32::from_le_bytes(memory.read(root.address, 4)?.try_into().unwrap());
                    if value < 0 {
                        return Err(RuntimeError::invalid(
                            "The current player index is negative.",
                        ));
                    }
                    value as usize
                }
                "Key" => self.find_key(memory, &collection, &selector["key"])?,
                _ => {
                    return Err(RuntimeError::argument(
                        "Choose a valid collection item before running this action.",
                    ));
                }
            };
            return self.element(&collection, index);
        }
        let (address, ty, interior) = if cursor.reference {
            let (address, ty) = self.object(memory, &cursor)?;
            (address, ty, false)
        } else if cursor.ty["isValueType"] == true
            && cursor.ty["isEnum"] != true
            && cursor.ty["isPrimitive"] != true
        {
            (cursor.address, cursor.ty.clone(), true)
        } else {
            return Err(RuntimeError::new(
                "unsupported",
                format!(
                    "'{}' is not a traversable named object or struct field.",
                    cursor.name
                ),
            ));
        };
        let matching = self
            .ancestors(&ty)?
            .into_iter()
            .filter(|ty| {
                ty["name"] == step["declaringType"]
                    && filename(io::text(ty, "module"))
                        .eq_ignore_ascii_case(io::text(step, "declaringModule"))
            })
            .collect::<Vec<_>>();
        if matching.len() != 1 {
            return Err(RuntimeError::invalid(format!(
                "Declaring type '{}' from '{}' no longer matches this object.",
                io::text(step, "declaringType"),
                io::text(step, "declaringModule")
            )));
        }
        let fields = matching[0]["fields"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|field| {
                field["name"] == step["name"]
                    && field["declaringType"] == step["declaringType"]
                    && filename(io::text(field, "declaringModule"))
                        .eq_ignore_ascii_case(io::text(step, "declaringModule"))
            })
            .collect::<Vec<_>>();
        if fields.len() != 1 {
            return Err(RuntimeError::invalid(format!(
                "Field '{}.{}' is missing or ambiguous.",
                io::text(step, "declaringType"),
                io::text(step, "name")
            )));
        }
        let field = fields[0];
        declared(field, io::text(step, "fieldType"))?;
        let storage = self.call(
            "runtime.clr.fieldAddress",
            json!({"fieldId":field["id"],"address":address,"interior":interior}),
        )?;
        self.field_cursor(
            field,
            crate::unsigned(&storage["address"])?,
            interior && cursor.readonly,
        )
    }
    fn collection(
        &mut self,
        memory: &dyn Memory,
        cursor: &Cursor,
        step: &Value,
    ) -> Result<Collection> {
        let (mut address, mut ty) = self.object(memory, cursor)?;
        let mut count = None;
        if step["kind"] == "ListElement" {
            if !matches!(
                filename(io::text(&ty, "module")),
                "System.Private.CoreLib.dll" | "mscorlib.dll"
            ) || canonical(io::text(&ty, "name"))
                != format!(
                    "System.Collections.Generic.List<{}>",
                    canonical(io::text(step, "elementType"))
                )
            {
                return Err(RuntimeError::invalid(
                    "The collection is not the expected exact BCL List<T> type.",
                ));
            }
            let fields = ty["fields"].as_array().unwrap();
            let own = |name: &str| {
                fields
                    .iter()
                    .filter(|field| field["name"] == name && field["declaringType"] == ty["name"])
                    .cloned()
                    .collect::<Vec<_>>()
            };
            let sizes = own("_size");
            let arrays = own("_items");
            if sizes.len() != 1
                || arrays.len() != 1
                || sizes[0]["elementType"] != "Int32"
                || sizes[0]["size"] != 4
                || arrays[0]["isObjectReference"] != true
            {
                return Err(RuntimeError::invalid(
                    "The runtime List<T> storage shape is unsupported.",
                ));
            }
            let size_address = self.call(
                "runtime.clr.fieldAddress",
                json!({"fieldId":sizes[0]["id"],"address":address,"interior":false}),
            )?;
            let size = i32::from_le_bytes(
                memory
                    .read(crate::unsigned(&size_address["address"])?, 4)?
                    .try_into()
                    .unwrap(),
            );
            if size < 0 {
                return Err(RuntimeError::invalid(
                    "The collection's logical count is invalid.",
                ));
            }
            count = Some(size as usize);
            let storage = self.call(
                "runtime.clr.fieldAddress",
                json!({"fieldId":arrays[0]["id"],"address":address,"interior":false}),
            )?;
            let items =
                self.field_cursor(&arrays[0], crate::unsigned(&storage["address"])?, false)?;
            (address, ty) = self.object(memory, &items)?;
        }
        if ty["isArray"] != true || ty["componentTypeId"].is_null() {
            return Err(RuntimeError::invalid(
                "Expected a one-dimensional array with a known element type.",
            ));
        }
        let array = self.call("runtime.clr.array", json!({"address":address}))?;
        let element = self.cache_type(array["element"].clone())?;
        let length = array["length"]
            .as_u64()
            .ok_or_else(|| RuntimeError::invalid("The array length is invalid."))?
            as usize;
        if array["rank"] != 1
            || array["lowerBound"] != 0
            || io::text(&ty, "name") != format!("{}[]", io::text(&element, "name"))
        {
            return Err(RuntimeError::new(
                "unsupported",
                "Only zero-based one-dimensional arrays are supported.",
            ));
        }
        if canonical(io::text(&element, "name")) != canonical(io::text(step, "elementType"))
            || step["elementModule"].as_str().is_some_and(|module| {
                !filename(io::text(&element, "module")).eq_ignore_ascii_case(module)
            })
        {
            return Err(RuntimeError::invalid(
                "The collection element type or module changed.",
            ));
        }
        let count = count.unwrap_or(length);
        if count > length {
            return Err(RuntimeError::invalid(
                "The collection's logical count is invalid.",
            ));
        }
        Ok(Collection {
            address,
            array_type: ty,
            element,
            count,
        })
    }
    fn element(&mut self, collection: &Collection, index: usize) -> Result<Cursor> {
        if index >= collection.count || index > i32::MAX as usize {
            return Err(RuntimeError::invalid(format!(
                "Collection slot {index} is outside the current count {}.",
                collection.count
            )));
        }
        let storage = self.call(
            "runtime.clr.arrayAddress",
            json!({"address":collection.address,"index":index}),
        )?;
        let address = crate::unsigned(&storage["address"])?;
        if address == 0 {
            return Err(RuntimeError::invalid(
                "The array element has no readable storage.",
            ));
        }
        Ok(Cursor {
            address,
            ty: collection.element.clone(),
            element: io::text(&collection.element, "elementType").into(),
            size: collection.array_type["componentSize"].as_u64().unwrap_or(0) as usize,
            reference: collection.element["isObjectReference"] == true,
            readonly: false,
            name: format!("slot {index}"),
        })
    }
    fn read_key(
        &mut self,
        memory: &dyn Memory,
        cursor: Cursor,
        key: &Value,
    ) -> Result<Option<String>> {
        let leaf = self.step(memory, cursor, &key["field"])?;
        if key["isString"] != true {
            let recipe = key_recipe(key);
            require_leaf(&leaf, &recipe)?;
            return read_value(memory, &leaf, &recipe).map(|value| Some(value.text()));
        }
        if pointer(memory, leaf.address)? == 0 {
            return Ok(None);
        }
        let (address, ty) = self.object(memory, &leaf)?;
        if ty["isString"] != true {
            return Err(RuntimeError::invalid(
                "The key field changed from a string.",
            ));
        }
        let value = self.call(
            "runtime.clr.string",
            json!({"address":address,"maximumLength":257}),
        )?;
        let value = value
            .as_str()
            .ok_or_else(|| RuntimeError::invalid("The string key could not be read."))?;
        if value.encode_utf16().count() > 256 {
            return Err(RuntimeError::invalid(
                "The string key exceeds 256 characters; truncated keys cannot identify an item.",
            ));
        }
        Ok(Some(value.into()))
    }
    fn find_key(
        &mut self,
        memory: &dyn Memory,
        collection: &Collection,
        key: &Value,
    ) -> Result<usize> {
        if collection.count > 1024 {
            return Err(RuntimeError::invalid(
                "Unique-key selection is limited to 1,024 items. Use an explicit slot for larger collections.",
            ));
        }
        let until = Instant::now() + Duration::from_secs(2);
        let expected = if key["isString"] == true {
            io::text(key, "value").into()
        } else {
            normalize(&key_recipe(key), io::text(key, "value"))?.text()
        };
        let mut selected = None;
        for index in 0..collection.count {
            budget(until)?;
            let element = self.element(collection, index)?;
            if element.reference && pointer(memory, element.address)? == 0 {
                continue;
            }
            if self.read_key(memory, element, key)?.as_deref() == Some(&expected) {
                if selected.is_some() {
                    return Err(RuntimeError::invalid(
                        "The selected collection key matches multiple items. No value was written.",
                    ));
                }
                selected = Some(index);
            }
        }
        budget(until)?;
        selected.ok_or_else(|| {
            RuntimeError::invalid("No current collection item matches the saved key.")
        })
    }
    fn resolve(&mut self, memory: &dyn Memory, recipe: &Value) -> Result<Cursor> {
        let mut cursor = self.root(memory, recipe)?;
        for step in recipe["fieldPath"].as_array().unwrap() {
            cursor = self.step(memory, cursor, step)?;
        }
        require_leaf(&cursor, recipe)?;
        Ok(cursor)
    }
}
fn filename(path: &str) -> &str {
    path.rsplit(['/', '\\']).next().unwrap_or(path)
}
fn canonical(value: &str) -> String {
    value.replace("`1", "")
}
fn is_field(step: &Value) -> bool {
    step["kind"].is_null() || step["kind"] == "Field"
}
fn primitive(element: &str) -> &str {
    match element {
        "Boolean" => "System.Boolean",
        "Char" => "System.Char",
        "Int8" => "System.SByte",
        "UInt8" => "System.Byte",
        "Int16" => "System.Int16",
        "UInt16" => "System.UInt16",
        "Int32" => "System.Int32",
        "UInt32" => "System.UInt32",
        "Int64" => "System.Int64",
        "UInt64" => "System.UInt64",
        "Float" => "System.Single",
        "Double" => "System.Double",
        _ => "",
    }
}
fn field_type(field: &Value) -> &str {
    field["typeName"]
        .as_str()
        .unwrap_or_else(|| primitive(io::text(field, "elementType")))
}
fn declared(field: &Value, expected: &str) -> Result<()> {
    if canonical(field_type(field)) != canonical(expected) {
        return Err(RuntimeError::invalid(format!(
            "Field '{}' changed declared type; expected '{expected}', found '{}'.",
            io::text(field, "name"),
            field_type(field)
        )));
    }
    Ok(())
}
fn pointer(memory: &dyn Memory, address: u64) -> Result<u64> {
    let bytes = memory.read(address, memory.pointer_size())?;
    Ok(if memory.pointer_size() == 4 {
        u64::from(u32::from_le_bytes(bytes.try_into().unwrap()))
    } else {
        u64::from_le_bytes(bytes.try_into().unwrap())
    })
}
fn kind(recipe: &Value) -> Result<NumberKind> {
    if recipe["isBoolean"] == true {
        Ok(NumberKind::Bool)
    } else {
        NumberKind::parse(recipe["valueKind"].as_str().unwrap_or("Int32"))
    }
}
fn normalize(recipe: &Value, value: &str) -> Result<Number> {
    if value.encode_utf16().count() > 100 {
        return Err(RuntimeError::argument(
            "A managed value is invalid or too long.",
        ));
    }
    let value = if recipe["isBoolean"] == true {
        match value.trim() {
            "1" => "true",
            "0" => "false",
            other => other,
        }
    } else {
        value
    };
    Number::with_kind(kind(recipe)?, value)
}
fn read_value(memory: &dyn Memory, leaf: &Cursor, recipe: &Value) -> Result<Number> {
    let bytes = memory.read(leaf.address, leaf.size)?;
    if recipe["isBoolean"] == true {
        if bytes.len() != 1 || bytes[0] > 1 {
            return Err(RuntimeError::invalid(
                "The boolean field has an invalid storage value.",
            ));
        }
        return Ok(Number::Bool(bytes[0] == 1));
    }
    normalize(recipe, &memory::decode(&bytes, kind(recipe)?)?.text())
}
fn require_leaf(leaf: &Cursor, recipe: &Value) -> Result<()> {
    let mut element = leaf.element.as_str();
    let enum_type = io::text(recipe, "enumTypeName");
    if !enum_type.is_empty() {
        if leaf.ty["isEnum"] != true || leaf.ty["name"] != enum_type {
            return Err(RuntimeError::invalid(
                "The enum field's declared type has changed.",
            ));
        }
        let fields = leaf.ty["fields"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|field| field["name"] == "value__")
            .collect::<Vec<_>>();
        if fields.len() != 1 {
            return Err(RuntimeError::invalid(
                "The enum's underlying storage is unavailable.",
            ));
        }
        element = io::text(fields[0], "elementType");
    } else if leaf.ty["isEnum"] == true {
        return Err(RuntimeError::invalid("A numeric field changed to an enum."));
    }
    let kind = kind(recipe)?;
    if primitive(element) != kind.clr_name() || leaf.size != memory::size(kind) {
        return Err(RuntimeError::invalid(
            "The managed value's numeric type or width has changed. No action was run.",
        ));
    }
    Ok(())
}
fn budget(until: Instant) -> Result<()> {
    if Instant::now() >= until {
        Err(RuntimeError::new(
            "timeout",
            "Collection inspection exceeded two seconds. No incomplete selection was used.",
        ))
    } else {
        Ok(())
    }
}
pub(crate) fn path_name(recipe: &Value) -> String {
    format!(
        "{}.{}{}",
        io::text(recipe, "typeName"),
        io::text(recipe, "staticField"),
        recipe["fieldPath"]
            .as_array()
            .into_iter()
            .flatten()
            .map(|step| if is_field(step) {
                format!(".{}", io::text(step, "name"))
            } else {
                let selector = &step["selector"];
                match selector["kind"].as_str() {
                    Some("Index") => format!("[{}]", selector["index"]),
                    Some("Key") => format!(
                        "[{}={}]",
                        io::text(&selector["key"]["field"], "name"),
                        studio_discovery::dotnet_json(&selector["key"]["value"])
                    ),
                    Some("StaticFieldIndex") => format!(
                        "[{}.{}]",
                        io::text(&selector["staticIndex"], "typeName"),
                        io::text(&selector["staticIndex"], "field")
                    ),
                    _ => "[choose item]".into(),
                }
            })
            .collect::<String>()
    )
}
fn key_recipe(key: &Value) -> Value {
    json!({"valueKind":key["valueKind"].as_str().unwrap_or("Int32"),"isBoolean":false,"enumTypeName":io::text(key,"enumTypeName")})
}
fn canonical_recipe(recipe: &Value) -> Value {
    let mut recipe = recipe.clone();
    if recipe.is_object() {
        for (key, value) in [
            ("fieldPath", json!([])),
            ("valueKind", json!("Int32")),
            ("enumTypeName", json!("")),
            ("isBoolean", json!(false)),
            ("isReadOnly", json!(false)),
        ] {
            if recipe[key].is_null() {
                recipe[key] = value;
            }
        }
    }
    recipe
}
fn check_bounds(recipe: &Value, request: &Value, value: Number) -> Result<()> {
    for (key, order) in [
        ("minimum", std::cmp::Ordering::Less),
        ("maximum", std::cmp::Ordering::Greater),
    ] {
        if let Some(limit) = request[key].as_str().filter(|value| !value.is_empty())
            && value.compare(normalize(recipe, limit)?) == Some(order)
        {
            return Err(RuntimeError::new(
                "range",
                "The managed value is outside its configured bounds.",
            ));
        }
    }
    Ok(())
}
pub fn execute(memory: &ProcessMemory, clr: &mut Clr, request: &Value) -> Result<Value> {
    let recipe = canonical_recipe(&request["recipe"]);
    crate::recipes::validate_managed(&recipe, false)?;
    let operation = request["operation"].as_str().unwrap_or("Read");
    if !matches!(operation, "Read" | "Set" | "Add" | "Toggle") {
        return Err(RuntimeError::argument(
            "The managed operation is not supported.",
        ));
    }
    if operation != "Read" && (recipe["isReadOnly"] == true || !memory.can_write || memory.paused())
    {
        return Err(RuntimeError::invalid(
            "This managed value is read-only or its writes are paused.",
        ));
    }
    if recipe["isBoolean"] == true && operation == "Add" {
        return Err(RuntimeError::argument("Boolean fields do not support Add."));
    }
    memory.check(request["sessionId"].as_str())?;
    for key in ["minimum", "maximum"] {
        if !io::text(request, key).is_empty() {
            normalize(&recipe, io::text(request, key))?;
        }
    }
    if !io::text(request, "minimum").is_empty()
        && !io::text(request, "maximum").is_empty()
        && normalize(&recipe, io::text(request, "minimum"))?
            .compare(normalize(&recipe, io::text(request, "maximum"))?)
            == Some(std::cmp::Ordering::Greater)
    {
        return Err(RuntimeError::argument(
            "The managed minimum exceeds the maximum.",
        ));
    }
    if operation != "Read" {
        normalize(&recipe, io::text(request, "value"))?;
    }
    if operation == "Toggle" {
        normalize(&recipe, io::text(request, "alternateValue"))?;
    }
    clr.open(memory)?;
    for condition in request["preconditions"].as_array().into_iter().flatten() {
        let required = canonical_recipe(&condition["recipe"]);
        crate::recipes::validate_managed(&required, false)?;
        let leaf = clr.resolve(memory, &required)?;
        if read_value(memory, &leaf, &required)?
            .compare(normalize(&required, io::text(condition, "expected"))?)
            != Some(std::cmp::Ordering::Equal)
        {
            return Err(RuntimeError::invalid(io::text(condition, "message")));
        }
    }
    let leaf = clr.resolve(memory, &recipe)?;
    if leaf.readonly && operation != "Read" {
        return Err(RuntimeError::invalid(
            "The current game metadata marks this value or containing struct as readonly. No write was performed.",
        ));
    }
    let before = read_value(memory, &leaf, &recipe)?;
    check_bounds(&recipe, request, before)?;
    let mut after = before;
    if operation != "Read" {
        let value = normalize(&recipe, io::text(request, "value"))?;
        after = match operation {
            "Set" => value,
            "Add" => before.checked_add(value)?,
            "Toggle" => {
                if before.compare(value) == Some(std::cmp::Ordering::Equal) {
                    normalize(&recipe, io::text(request, "alternateValue"))?
                } else {
                    value
                }
            }
            _ => unreachable!(),
        };
        check_bounds(&recipe, request, after)?;
        clr.check()?;
        memory.require_data(leaf.address, leaf.size)?;
        let bytes = if let Number::Bool(value) = after {
            vec![u8::from(value)]
        } else {
            memory::encode(&after.text(), after.kind())?
        };
        memory.write(leaf.address, &bytes)?;
        let actual = read_value(memory, &leaf, &recipe)?;
        if after.compare(actual) != Some(std::cmp::Ordering::Equal) {
            return Err(RuntimeError::new(
                "io",
                "The managed field read-back did not match the requested value. Inspect before retrying.",
            ));
        }
        after = actual;
    }
    Ok(
        json!({"value":after.text(),"previousValue":if operation=="Read"{Value::Null}else{json!(before.text())},"valueKind":recipe["valueKind"],"isBoolean":recipe["isBoolean"],"field":path_name(&recipe),"sessionId":memory.id()}),
    )
}
pub fn browse(memory: &ProcessMemory, clr: &mut Clr, request: &Value) -> Result<Value> {
    let recipe = canonical_recipe(&request["recipe"]);
    crate::recipes::validate_managed(&recipe, true)?;
    let offset = request["offset"].as_i64().unwrap_or(0);
    let count = request["count"].as_i64().unwrap_or(64);
    if offset < 0 || !(1..=64).contains(&count) {
        return Err(RuntimeError::argument(
            "Choose a nonnegative offset and between 1 and 64 items.",
        ));
    }
    let field_offset = request["fieldOffset"].as_i64();
    if field_offset.is_some_and(|offset| offset < 0)
        || field_offset.is_some()
            && (count != 1
                || request["sessionId"].as_str() != Some(memory.id())
                || !request["key"].is_null() && request["expectedKey"].is_null())
        || !request["expectedKey"].is_null()
            && (field_offset.is_none()
                || request["key"].is_null()
                || io::text(request, "expectedKey").encode_utf16().count() > 256)
    {
        return Err(RuntimeError::argument(
            "Browse the collection and select one current slot with a valid key or slot binding to inspect its fields.",
        ));
    }
    if !request["key"].is_null() {
        let mut key = request["key"].clone();
        if key["isString"] != true && io::text(&key, "value").is_empty() {
            key["value"] = json!("0");
        }
        crate::recipes::validate_key(&key)?;
    }
    memory.check(request["sessionId"].as_str())?;
    let steps = recipe["fieldPath"].as_array().unwrap();
    let selector = steps
        .iter()
        .position(|step| !is_field(step))
        .ok_or_else(|| RuntimeError::argument("Choose a collection field to browse."))?;
    clr.open(memory)?;
    let mut cursor = clr.root(memory, &recipe)?;
    for step in &steps[..selector] {
        cursor = clr.step(memory, cursor, step)?;
    }
    let collection = clr.collection(memory, &cursor, &steps[selector])?;
    if recipe["inspectObjectsOnly"] == true
        && ["isPrimitive", "isEnum", "isString", "isArray"]
            .iter()
            .any(|key| collection.element[*key] == true)
    {
        return Err(RuntimeError::argument(
            "Choose a collection of managed objects or structs to inspect.",
        ));
    }
    let until = Instant::now() + Duration::from_secs(2);
    let mut items = Vec::new();
    let end = collection
        .count
        .min((offset as usize).saturating_add(count as usize));
    for index in offset as usize..end {
        budget(until)?;
        let mut runtime_type = io::text(&collection.element, "name").to_owned();
        let mut key = Value::Null;
        let row = (|| -> Result<Value> {
            let element = clr.element(&collection, index)?;
            let mut object = None;
            if element.reference {
                if pointer(memory, element.address)? == 0 {
                    return Ok(
                        json!({"index":index,"runtimeType":runtime_type,"value":null,"keyValue":null,"isNull":true,"error":null}),
                    );
                }
                let instance = clr.object(memory, &element)?;
                runtime_type = io::text(&instance.1, "name").into();
                object = Some(instance);
            }
            if !request["key"].is_null() {
                key = json!(clr.read_key(memory, element.clone(), &request["key"])?);
            }
            if let Some(offset) = field_offset {
                if key != request["expectedKey"] {
                    return Err(RuntimeError::invalid(
                        "The item at this slot changed. Browse the collection again.",
                    ));
                }
                let (address, ty) = object.unwrap_or((element.address, collection.element.clone()));
                let fields = inspect_fields(
                    memory,
                    clr,
                    &ty,
                    address,
                    !element.reference,
                    offset as usize,
                    until,
                )?;
                return Ok(
                    json!({"index":index,"runtimeType":runtime_type,"value":null,"keyValue":key,"isNull":false,"error":null,"fields":fields}),
                );
            }
            if recipe["inspectObjectsOnly"] == true {
                return Ok(
                    json!({"index":index,"runtimeType":runtime_type,"value":null,"keyValue":key,"isNull":false,"error":null}),
                );
            }
            let mut leaf = element;
            for step in &steps[selector + 1..] {
                leaf = clr.step(memory, leaf, step)?;
            }
            require_leaf(&leaf, &recipe)?;
            Ok(
                json!({"index":index,"runtimeType":runtime_type,"value":read_value(memory,&leaf,&recipe)?.text(),"keyValue":key,"isNull":false,"error":null}),
            )
        })();
        items.push(match row{Ok(row)=>row,Err(error)if error.kind=="timeout"=>return Err(error),Err(error)=>json!({"index":index,"runtimeType":runtime_type,"value":null,"keyValue":key,"isNull":false,"error":error.message})});
    }
    budget(until)?;
    Ok(
        json!({"count":collection.count,"offset":offset,"items":items,"sessionId":memory.id(),"field":path_name(&recipe)}),
    )
}
fn inspect_fields(
    memory: &dyn Memory,
    clr: &mut Clr,
    ty: &Value,
    address: u64,
    interior: bool,
    offset: usize,
    until: Instant,
) -> Result<Value> {
    if ["isPrimitive", "isEnum", "isString", "isArray"]
        .iter()
        .any(|key| ty[*key] == true)
    {
        return Ok(json!({"count":0,"offset":0,"items":[]}));
    }
    let fields = ty["fields"].as_array().unwrap();
    let offset = if offset >= fields.len() {
        fields.len().saturating_sub(1) / 32 * 32
    } else {
        offset
    };
    let mut items = Vec::new();
    for field in fields.iter().skip(offset).take(32) {
        budget(until)?;
        let step = json!({"declaringModule":filename(io::text(field,"declaringModule")),"declaringType":field["declaringType"],"name":field["name"],"fieldType":field_type(field)});
        let result = (|| {
            let storage = clr.call(
                "runtime.clr.fieldAddress",
                json!({"fieldId":field["id"],"address":address,"interior":interior}),
            )?;
            let cursor = clr.field_cursor(field, crate::unsigned(&storage["address"])?, false)?;
            let value = preview(memory, clr, &cursor)?;
            Ok::<_, RuntimeError>((
                value,
                if cursor.ty["isEnum"] == true {
                    Some(filename(io::text(&cursor.ty, "module")).to_owned())
                } else {
                    None
                },
            ))
        })();
        items.push(match result {
            Ok((value, module)) => {
                json!({"field":step,"value":value,"error":null,"enumModule":module})
            }
            Err(error) => json!({"field":step,"value":null,"error":error.message}),
        });
    }
    Ok(json!({"count":fields.len(),"offset":offset,"items":items}))
}
fn preview(memory: &dyn Memory, clr: &mut Clr, cursor: &Cursor) -> Result<String> {
    if cursor.reference {
        if pointer(memory, cursor.address)? == 0 {
            return Ok("null".into());
        }
        let (address, ty) = clr.object(memory, cursor)?;
        if ty["isArray"] == true {
            let array = clr.call("runtime.clr.array", json!({"address":address}))?;
            return Ok(format!(
                "{} ({} elements)",
                io::text(&ty, "name"),
                array["length"]
            ));
        }
        if ty["isString"] != true {
            return Ok(io::text(&ty, "name").into());
        }
        let value = clr.call(
            "runtime.clr.string",
            json!({"address":address,"maximumLength":257}),
        )?;
        let value = value
            .as_str()
            .ok_or_else(|| RuntimeError::invalid("String is unreadable."))?;
        let utf16 = value.encode_utf16().collect::<Vec<_>>();
        return Ok(if utf16.len() > 256 {
            format!(
                "{}…",
                serde_json::to_string(&String::from_utf16_lossy(&utf16[..256]))
                    .map_err(io::error)?
            )
        } else {
            serde_json::to_string(value).map_err(io::error)?
        });
    }
    let element = if cursor.ty["isEnum"] == true {
        cursor.ty["fields"]
            .as_array()
            .unwrap()
            .iter()
            .find(|field| field["name"] == "value__")
            .map(|field| io::text(field, "elementType"))
            .ok_or_else(|| RuntimeError::invalid("Enum storage is unavailable."))?
    } else {
        &cursor.element
    };
    if element == "Char" {
        let value = u16::from_le_bytes(memory.read(cursor.address, 2)?.try_into().unwrap());
        return serde_json::to_string(&String::from_utf16_lossy(&[value])).map_err(io::error);
    }
    let kind = match NumberKind::parse(primitive(element)) {
        Ok(kind) => kind,
        Err(_) if cursor.ty["isValueType"] == true => {
            return Ok(format!("Inline {}", io::text(&cursor.ty, "name")));
        }
        Err(error) => return Err(error),
    };
    if memory::size(kind) != cursor.size {
        return Err(RuntimeError::invalid("Field storage width is unavailable."));
    }
    let bytes = memory.read(cursor.address, cursor.size)?;
    if kind == NumberKind::Bool {
        return match bytes[0] {
            0 => Ok("false".into()),
            1 => Ok("true".into()),
            _ => Err(RuntimeError::invalid("Invalid boolean value.")),
        };
    }
    Ok(memory::decode(&bytes, kind)?.text())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn managed_boolean_and_numeric_contracts_are_strict() {
        let bool_recipe = json!({"isBoolean":true,"valueKind":"UInt8"});
        assert_eq!(normalize(&bool_recipe, "1").unwrap(), Number::Bool(true));
        assert!(normalize(&bool_recipe, "2").is_err());
        let recipe = json!({"valueKind":"UInt64"});
        let value = normalize(&recipe, "18446744073709551615").unwrap();
        assert!(value.checked_add(normalize(&recipe, "1").unwrap()).is_err());
        assert!(check_bounds(&recipe, &json!({"maximum":"100"}), value).is_err());
    }
}
