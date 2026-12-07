//! Game-thread policy. The broker only supplies CLR metadata and individual CLR
//! reads, writes, calls, boxing and hook installation. No member selector, lease,
//! path, numeric bound or replay decision is delegated to managed code.
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashMap,
    time::{Duration, Instant},
};
use studio_runtime::{Broker, Number, NumberKind, Result, RuntimeError};

pub fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or("")
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn scalar_conversion_keeps_full_integer_precision_and_rejects_nonfinite() {
        assert_eq!(
            scalar_text("System.UInt64", "18446744073709551615").unwrap(),
            "18446744073709551615"
        );
        for (kind, value) in [
            ("System.UInt64", "18446744073709551616"),
            ("System.Single", "NaN"),
            ("System.Double", "Infinity"),
        ] {
            assert!(scalar_text(kind, value).is_err());
        }
    }
    #[test]
    fn leased_handles_are_bound_and_refresh_only_their_owner() {
        let mut engine = Engine::new(&[], false).unwrap();
        engine.handles.insert(
            "handle".into(),
            Handle {
                lease: "owner".into(),
                object: json!({"id":42,"typeId":1}),
                expires: Instant::now() + Duration::from_secs(1),
            },
        );
        assert!(engine.handle("handle", "other").is_err());
        assert_eq!(engine.handle("handle", "owner").unwrap()["id"], 42);
        engine.release("other");
        assert!(engine.handle("handle", "owner").is_ok());
        engine.release("owner");
        assert!(engine.handle("handle", "owner").is_err());
    }
    #[test]
    fn adding_a_binding_keeps_existing_handles_and_rejects_changed_identity() {
        let mut engine = Engine::new(&[], false).unwrap();
        let session = engine.session.clone();
        engine.handles.insert(
            "existing".into(),
            Handle {
                lease: "owner".into(),
                object: json!({"id":42,"typeId":1}),
                expires: Instant::now() + Duration::from_secs(120),
            },
        );
        let mut catalog = json!({"protocol":1,"runtime":"UnityMono","modules":[{"relativePath":"Fixture.dll","sha256":"A".repeat(64)}],"members":[]});
        catalog["bindingId"] =
            json!(studio_runtime::runtime_catalog::binding_id(&catalog).unwrap());
        engine.add_catalogs(&[catalog.clone()]).unwrap();
        assert_eq!(engine.session, session);
        assert_eq!(engine.handle("existing", "owner").unwrap()["id"], 42);
        catalog["modules"][0]["sha256"] = json!("B".repeat(64));
        assert!(engine.add_catalogs(&[catalog]).is_err());
        assert_eq!(engine.catalogs.len(), 1);
        assert!(engine.handle("existing", "owner").is_ok());
    }
    #[test]
    fn vector_layout_and_small_struct_fields_are_checked_before_conversion() {
        let engine = Engine::new(&[], false).unwrap();
        let fields = |names: &[&str]| {
            names.iter().map(|name|json!({"name":name,"isStatic":false,"isPublic":true,"type":{"name":"System.Single"}})).collect::<Vec<_>>()
        };
        assert!(
            engine
                .component_fields(
                    &json!({"name":"UnityEngine.Vector3","fields":fields(&["x","y","z"])})
                )
                .is_ok()
        );
        assert!(
            engine
                .component_fields(
                    &json!({"name":"UnityEngine.Vector3","fields":fields(&["x","y","other"])})
                )
                .is_err()
        );
        assert!(
            engine
                .component_fields(
                    &json!({"name":"Fixture.Struct","fields":fields(&["a","b","c","d","e"])})
                )
                .is_err()
        );
    }
}
fn invalid(message: impl Into<String>) -> RuntimeError {
    RuntimeError::invalid(message)
}
fn argument(message: impl Into<String>) -> RuntimeError {
    RuntimeError::argument(message)
}
fn error(kind: &str, message: impl Into<String>) -> RuntimeError {
    RuntimeError::new(kind, message)
}
fn id(v: &Value) -> u64 {
    v["id"].as_u64().unwrap_or(0)
}
fn ty(v: &Value) -> u64 {
    v["typeId"].as_u64().unwrap_or(0)
}
fn scalar(name: &str) -> bool {
    matches!(
        name,
        "System.Boolean"
            | "System.SByte"
            | "System.Byte"
            | "System.Int16"
            | "System.UInt16"
            | "System.Int32"
            | "System.UInt32"
            | "System.Int64"
            | "System.UInt64"
            | "System.Single"
            | "System.Double"
    )
}
fn scalar_text(name: &str, value: &str) -> Result<String> {
    let kind = NumberKind::parse(name)?;
    Ok(Number::with_kind(kind, value)
        .map_err(|e| argument(e.message))?
        .text())
}
fn object_arg(object: &Value) -> Value {
    if object.is_null() {
        Value::Null
    } else {
        json!(id(object))
    }
}
fn check(broker: &mut dyn Broker) -> Result<()> {
    broker.call(json!({"op":"check"})).map(|_| ())
}

struct Handle {
    lease: String,
    object: Value,
    expires: Instant,
}
#[derive(Clone)]
struct Rule {
    lease: String,
    request: Value,
    field: Value,
    method: Value,
    value: Value,
    expires: Instant,
    enabled: bool,
}

pub struct Engine {
    catalogs: HashMap<String, Value>,
    members: HashMap<String, HashMap<String, Value>>,
    handles: HashMap<String, Handle>,
    rules: HashMap<String, Rule>,
    types: HashMap<u64, Value>,
    thread: Option<u64>,
    session: String,
    hooks: bool,
    provider: Value,
}

impl Engine {
    pub fn new(catalogs: &[Value], hooks: bool) -> Result<Self> {
        let mut catalog_map = HashMap::new();
        let mut member_map = HashMap::new();
        for catalog in catalogs {
            studio_runtime::runtime_catalog::validate(catalog)?;
            let key = text(catalog, "bindingId").to_ascii_uppercase();
            if catalog_map.insert(key.clone(), catalog.clone()).is_some() {
                return Err(argument("Duplicate helper binding identity."));
            }
            member_map.insert(
                key,
                catalog["members"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .map(|v| (text(v, "id").to_owned(), v.clone()))
                    .collect(),
            );
        }
        Ok(Self {
            catalogs: catalog_map,
            members: member_map,
            handles: HashMap::new(),
            rules: HashMap::new(),
            types: HashMap::new(),
            thread: None,
            session: uuid::Uuid::new_v4().simple().to_string(),
            hooks,
            provider: Value::Null,
        })
    }
    pub fn bind(&mut self, thread: u64) -> Result<()> {
        match self.thread {
            None => {
                self.thread = Some(thread);
                Ok(())
            }
            Some(bound) if bound == thread => Ok(()),
            _ => Err(invalid("The runtime dispatcher changed its game thread.")),
        }
    }
    fn main_thread(&self, thread: u64) -> Result<()> {
        if self.thread != Some(thread) {
            Err(invalid("Runtime operations require the bound game thread."))
        } else {
            Ok(())
        }
    }
    pub fn operation(&mut self, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
        let thread = request["threadId"].as_u64().unwrap_or(0);
        match text(request, "op") {
            "configureProvider" => {
                self.provider = request["provider"].clone();
                return Ok(Value::Null);
            }
            "bind" => {
                self.bind(thread)?;
                return Ok(Value::Null);
            }
            "clearHooks" | "dispose" => {
                self.clear_hooks(broker)?;
                self.handles.clear();
                return Ok(Value::Null);
            }
            "hook" => {
                if self.thread != Some(thread) {
                    return Ok(Value::Null);
                }
            }
            _ => self.main_thread(thread)?,
        }
        broker.call(json!({"op":"scope.begin"}))?;
        let result = match text(request, "op") {
            "execute" => self.execute(text(request, "lease"), &request["request"], broker),
            "release" => {
                self.release(text(request, "lease"));
                Ok(Value::Null)
            }
            "abandon" => self
                .abandon(text(request, "lease"), broker)
                .map(|_| Value::Null),
            "cleanup" => self.expire(broker).map(|_| Value::Null),
            "hook" => {
                let _ = self.hook(text(request, "key"), &request["instance"], broker);
                Ok(Value::Null)
            }
            _ => Err(argument("Unknown managed target operation.")),
        };
        // A failed operation cannot strand temporary GC roots. Only live public
        // handles and active rules retain CLR objects beyond this call.
        let mut keep = self
            .handles
            .values()
            .map(|h| id(&h.object))
            .collect::<Vec<_>>();
        keep.extend(self.rules.values().map(|r| id(&r.value)));
        keep.retain(|v| *v != 0);
        let cleanup = broker.call(json!({"op":"scope.end","keep":keep}));
        match result {
            Ok(value) => {
                cleanup?;
                Ok(value)
            }
            Err(error) => Err(error),
        }
    }
    fn success(&self, value: Value) -> Value {
        json!({"success":true,"message":"","value":value,"items":[],"total":0,"hasMore":false,"runtimeSession":self.session})
    }
    fn catalog(&self, binding: &str) -> Result<Value> {
        self.catalogs
            .get(&binding.to_ascii_uppercase())
            .cloned()
            .ok_or_else(|| invalid("This runtime does not serve the requested binding."))
    }
    fn member(&self, catalog: &Value, member: &str) -> Result<Value> {
        self.members
            .get(&text(catalog, "bindingId").to_ascii_uppercase())
            .and_then(|m| m.get(member))
            .cloned()
            .ok_or_else(|| argument("Choose an exact member from this runtime catalog."))
    }
    fn type_info(&mut self, type_id: u64, broker: &mut dyn Broker) -> Result<Value> {
        if let Some(t) = self.types.get(&type_id) {
            return Ok(t.clone());
        }
        let t = broker.call(json!({"op":"type.info","type":type_id}))?;
        self.types.insert(type_id, t.clone());
        Ok(t)
    }
    fn find_type(&mut self, member: &Value, broker: &mut dyn Broker) -> Result<Value> {
        let types=broker.call(json!({"op":"type.find","module":text(member,"module"),"name":text(member,"declaringType")}))?;
        let list = types
            .as_array()
            .ok_or_else(|| invalid("CLR type inventory was invalid."))?;
        if list.len() != 1 {
            return Err(error(
                "typeLoad",
                "The exact runtime declaring type is unavailable or ambiguous.",
            ));
        }
        self.type_info(id(&list[0]), broker)
    }
    fn instance(&self, type_id: u64, object: &Value, broker: &mut dyn Broker) -> Result<bool> {
        if object.is_null() {
            return Ok(false);
        }
        Ok(
            broker.call(json!({"op":"type.isInstance","type":type_id,"object":id(object)}))?
                == true,
        )
    }
    fn resolve_field(
        &mut self,
        catalog: &Value,
        descriptor: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        let owner = self.find_type(descriptor, broker)?;
        let field = owner["fields"]
            .as_array()
            .and_then(|fields| fields.iter().find(|f| f["name"] == descriptor["name"]))
            .cloned();
        if let Some(field) = field {
            if field["isStatic"] != descriptor["isStatic"]
                || field["type"]["name"] != descriptor["valueType"]
                || field["isLiteral"] == true
                || field["isThreadStatic"] == true
                || catalog["runtime"] != "UnityIl2Cpp"
                    && descriptor["metadataToken"] != 0
                    && field["token"] != descriptor["metadataToken"]
            {
                return Err(error(
                    "missingField",
                    "The catalogued field signature changed.",
                ));
            }
            return Ok(field);
        }
        if catalog["runtime"] == "UnityIl2Cpp" {
            let marker = format!("NativeFieldInfoPtr_{}", text(descriptor, "name"));
            let marked = owner["fields"].as_array().is_some_and(|fields| {
                fields
                    .iter()
                    .any(|f| f["name"] == marker && f["type"]["name"] == "System.IntPtr")
            });
            if marked
                && let Some(property) = owner["properties"].as_array().and_then(|items| {
                    items.iter().find(|p| {
                        p["name"] == descriptor["name"]
                            && p["type"]["name"] == descriptor["valueType"]
                            && p["isStatic"] == descriptor["isStatic"]
                            && p["indexCount"] == 0
                            && p["canRead"] == true
                    })
                })
            {
                return Ok(property.clone());
            }
        }
        Err(error(
            "missingField",
            "The catalogued field is unavailable.",
        ))
    }
    fn resolve_method(
        &mut self,
        catalog: &Value,
        descriptor: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        let owner = self.find_type(descriptor, broker)?;
        let selected = owner["methods"]
            .as_array()
            .unwrap_or(&Vec::new())
            .iter()
            .filter(|m| {
                m["name"] == descriptor["name"]
                    && m["isStatic"] == descriptor["isStatic"]
                    && m["isGeneric"] == false
                    && m["returnType"]["name"] == descriptor["valueType"]
                    && m["parameters"].as_array().is_some_and(|args| {
                        args.iter()
                            .map(|v| v["type"]["name"].clone())
                            .collect::<Vec<_>>()
                            == *descriptor["parameterTypes"].as_array().unwrap()
                    })
                    && (catalog["runtime"] == "UnityIl2Cpp"
                        || descriptor["metadataToken"] == 0
                        || m["token"] == descriptor["metadataToken"])
            })
            .cloned()
            .collect::<Vec<_>>();
        if selected.len() != 1 {
            return Err(error(
                "missingMethod",
                "The exact catalogued method signature is unavailable or ambiguous.",
            ));
        }
        let m = &selected[0];
        let returned = &m["returnType"];
        if m["async"] == true
            || returned["name"] == "UnityEngine.Coroutine"
            || text(returned, "name").starts_with("System.Threading.Tasks.ValueTask")
            || returned["isByRef"] == true
            || returned["isPointer"] == true
            || returned["isTask"] == true
            || returned["isEnumerator"] == true
            || m["parameters"].as_array().unwrap().iter().any(|a| {
                a["isOut"] == true
                    || a["type"]["isByRef"] == true
                    || a["type"]["isPointer"] == true
                    || a["type"]["isDelegate"] == true
            })
        {
            return Err(error(
                "notSupported",
                "Asynchronous, iterator, pointer, by-reference and delegate method signatures are unavailable.",
            ));
        }
        Ok(m.clone())
    }
    fn get(&self, field: &Value, target: &Value, broker: &mut dyn Broker) -> Result<Value> {
        broker.call(json!({"op":if field["kind"]=="property"{"property.get"}else{"field.get"},"field":id(field),"target":object_arg(target)}))
    }
    fn set(
        &self,
        field: &Value,
        target: &Value,
        value: &Value,
        broker: &mut dyn Broker,
    ) -> Result<()> {
        broker.call(json!({"op":if field["kind"]=="property"{"property.set"}else{"field.set"},"field":id(field),"target":object_arg(target),"value":object_arg(value)})).map(|_|())
    }
    fn execute(&mut self, lease: &str, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
        check(broker)?;
        studio_runtime::validate_runtime_request(request).map_err(|e| argument(e.message))?;
        let catalog = self.catalog(text(request, "bindingId"))?;
        self.expire(broker)?;
        let operation = text(request, "operation");
        if catalog["runtime"] == "UnityIl2Cpp"
            && matches!(
                operation,
                "ClearAfterMethod" | "ClearAfterMethods" | "RefreshAfterMethods"
            )
        {
            return Ok(self.success(Value::Null));
        }
        if operation == "ReleaseHandles" {
            self.release(lease);
            return Ok(self.success(Value::Null));
        }
        if matches!(operation, "RefreshAfterMethods" | "ClearAfterMethods") {
            return self.rule_lifetime(lease, request, &catalog, broker);
        }
        if operation == "ClearAfterMethod" {
            return self.clear_rule(request, &catalog, broker);
        }
        self.game_context(request, broker)?;
        if operation == "Describe" {
            let mut result = self.success(Value::Null);
            result["message"] = json!("Runtime ready.");
            return Ok(result);
        }
        let target = self.target(&catalog, lease, &request["target"], broker)?;
        if operation == "ResolveObject" {
            let type_id = ty(&target);
            let value = self.encode(&target, type_id, lease, broker)?;
            return Ok(self.success(value));
        }
        if matches!(operation, "BrowseCollection" | "WriteCollectionItem") {
            let collection = self.collection(&target, broker)?;
            let count = self.count(&collection, &target, broker)?;
            let offset = request["offset"].as_u64().unwrap_or(0) as usize;
            if operation == "BrowseCollection" {
                let mut items = Vec::new();
                for index in
                    offset..count.min(offset + request["count"].as_u64().unwrap_or(64) as usize)
                {
                    check(broker)?;
                    let object = self.item(&collection, &target, index, broker)?;
                    items.push(self.encode(&object, ty(&object), lease, broker)?);
                }
                let mut result = self.success(Value::Null);
                result["hasMore"] = json!(offset + items.len() < count);
                result["items"] = json!(items);
                result["total"] = json!(count);
                return Ok(result);
            }
            if request["arguments"].as_array().is_none_or(|a| a.len() != 1) {
                return Err(argument("A collection write requires exactly one value."));
            }
            if offset >= count {
                return Err(error(
                    "index",
                    "The collection index is outside its current bounds.",
                ));
            }
            let value = self.decode(
                &request["arguments"][0],
                collection["elementType"].as_u64().unwrap(),
                lease,
                broker,
            )?;
            check(broker)?;
            broker.call(json!({"op":"collection.set","mode":collection["mode"],"property":collection["item"],"target":id(&target),"index":offset,"value":object_arg(&value)}))?;
            let readback = self.item(&collection, &target, offset, broker)?;
            let value = self.encode(&readback, ty(&readback), lease, broker)?;
            return Ok(self.success(value));
        }
        let descriptor = self.member(&catalog, text(request, "memberId"))?;
        let owner = self.find_type(&descriptor, broker)?;
        if descriptor["isStatic"] != true && !self.instance(id(&owner), &target, broker)? {
            return Err(argument(
                "The selected target is not an instance of this member's declaring type.",
            ));
        }
        if descriptor["isStatic"] == true && !target.is_null() && operation != "SetAfterMethod" {
            return Err(argument("Static members do not accept an instance target."));
        }
        check(broker)?;
        if operation == "SetAfterMethod" {
            return self.set_rule(
                lease,
                request,
                &catalog,
                &descriptor,
                &owner,
                &target,
                broker,
            );
        }
        if matches!(operation, "ReadField" | "WriteField") {
            if descriptor["kind"] != "Field" {
                return Err(argument("This operation requires a catalogued field."));
            }
            let field = self.resolve_field(&catalog, &descriptor, broker)?;
            if operation == "WriteField" {
                if descriptor["isReadOnly"] == true || field["isReadOnly"] == true {
                    return Err(invalid("The selected field is read-only."));
                }
                if !target.is_null() && self.type_info(ty(&target), broker)?["isValueType"] == true
                {
                    return Err(invalid(
                        "Mutating a boxed value-type target would not update its owner.",
                    ));
                }
                if request["arguments"].as_array().is_none_or(|a| a.len() != 1) {
                    return Err(argument("A field write requires exactly one value."));
                }
                let value =
                    self.decode(&request["arguments"][0], id(&field["type"]), lease, broker)?;
                check(broker)?;
                self.set(&field, &target, &value, broker)?;
            }
            let object = self.get(&field, &target, broker)?;
            let value = self.encode(&object, id(&field["type"]), lease, broker)?;
            return Ok(self.success(value));
        }
        if operation != "InvokeMethod" || descriptor["kind"] != "Method" {
            return Err(argument("This operation requires a catalogued method."));
        }
        let method = self.resolve_method(&catalog, &descriptor, broker)?;
        let parameters = method["parameters"].as_array().unwrap();
        let args = request["arguments"].as_array().unwrap();
        if args.len() != parameters.len() {
            return Err(argument(
                "The method argument count does not match its exact signature.",
            ));
        }
        let mut values = Vec::new();
        for (value, parameter) in args.iter().zip(parameters) {
            values.push(object_arg(&self.decode(
                value,
                id(&parameter["type"]),
                lease,
                broker,
            )?));
        }
        check(broker)?;
        let object=broker.call(json!({"op":"method.invoke","method":id(&method),"target":object_arg(&target),"arguments":values})).map_err(|e|if e.kind=="invocation"{invalid(format!("{} The method may have partially changed the game; no retry or rollback was attempted.",e.message))}else{e})?;
        let value = self.encode(&object, id(&method["returnType"]), lease, broker)?;
        Ok(self.success(value))
    }

    fn target(
        &mut self,
        catalog: &Value,
        lease: &str,
        target: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        if target.is_null() {
            return Ok(Value::Null);
        }
        let handle = text(target, "handle");
        let mut current = if handle.is_empty() {
            Value::Null
        } else {
            self.handle(handle, lease)?
        };
        for (position, step) in target["path"]
            .as_array()
            .ok_or_else(|| argument("A target requires a bounded path."))?
            .iter()
            .enumerate()
        {
            check(broker)?;
            if !text(step, "indexMemberId").is_empty() {
                let collection = self.collection(&current, broker)?;
                let descriptor = self.member(catalog, text(step, "indexMemberId"))?;
                if descriptor["kind"] != "Field"
                    || descriptor["isStatic"] != true
                    || descriptor["valueType"] != "System.Int32"
                {
                    return Err(argument(
                        "Dynamic collection slots require a catalogued static Int32 field.",
                    ));
                }
                let field = self.resolve_field(catalog, &descriptor, broker)?;
                let value = self.get(&field, &Value::Null, broker)?;
                let index = self
                    .scalar_value(&value, broker)?
                    .parse::<usize>()
                    .map_err(|_| error("index", "The dynamic collection slot is invalid."))?;
                if index >= self.count(&collection, &current, broker)? {
                    return Err(error(
                        "index",
                        "The dynamic collection slot is outside its current bounds.",
                    ));
                }
                current = self.item(&collection, &current, index, broker)?;
            } else if !text(step, "keyMemberId").is_empty() {
                let collection = self.collection(&current, broker)?;
                let count = self.count(&collection, &current, broker)?;
                if count > 1024 {
                    return Err(invalid(
                        "Key lookup is limited to 1024 current collection items.",
                    ));
                }
                let descriptor = self.member(catalog, text(step, "keyMemberId"))?;
                if descriptor["kind"] != "Field" || descriptor["isStatic"] == true {
                    return Err(argument("Collection keys require an instance field."));
                }
                let field = self.resolve_field(catalog, &descriptor, broker)?;
                let key_type = self.type_info(id(&field["type"]), broker)?;
                let name = text(&key_type, "name");
                if key_type["isEnum"] != true
                    && name != "System.String"
                    && (!scalar(name)
                        || matches!(name, "System.Boolean" | "System.Single" | "System.Double"))
                {
                    return Err(argument(
                        "Collection keys must be integer, enum, or string fields.",
                    ));
                }
                let wanted = self.decode(&step["keyValue"], id(&key_type), lease, broker)?;
                let owner = self.find_type(&descriptor, broker)?;
                let mut selected = Vec::new();
                for index in 0..count {
                    check(broker)?;
                    let item = self.item(&collection, &current, index, broker)?;
                    if !self.instance(id(&owner), &item, broker)? {
                        continue;
                    }
                    let key = self.get(&field, &item, broker)?;
                    if broker.call(json!({"op":"object.equals","left":object_arg(&key),"right":object_arg(&wanted)}))?==true{selected.push(item)}
                }
                if selected.len() != 1 {
                    return Err(invalid("The collection key is missing or not unique."));
                }
                current = selected.pop().unwrap();
            } else if let Some(index) = step["index"].as_u64() {
                let collection = self.collection(&current, broker)?;
                if index as usize >= self.count(&collection, &current, broker)? {
                    return Err(error(
                        "index",
                        "The collection index is outside its current bounds.",
                    ));
                }
                current = self.item(&collection, &current, index as usize, broker)?;
            } else {
                let descriptor = self.member(catalog, text(step, "memberId"))?;
                if descriptor["kind"] != "Field" {
                    return Err(argument("Runtime paths contain only fields."));
                }
                if descriptor["isStatic"] == true {
                    if position != 0 || !handle.is_empty() {
                        return Err(argument(
                            "A static field may only start a path without a handle.",
                        ));
                    }
                } else {
                    let owner = self.find_type(&descriptor, broker)?;
                    if !self.instance(id(&owner), &current, broker)? {
                        return Err(argument(
                            "A runtime path field has no compatible current object.",
                        ));
                    }
                }
                let field = self.resolve_field(catalog, &descriptor, broker)?;
                current = self.get(&field, &current, broker)?;
            }
        }
        Ok(current)
    }
    fn collection(&mut self, object: &Value, broker: &mut dyn Broker) -> Result<Value> {
        if object.is_null() {
            return Err(invalid("The selected collection is null."));
        }
        let info = self.type_info(ty(object), broker)?;
        if info["isArray"] == true && info["rank"] == 1 {
            return Ok(
                json!({"mode":"array","elementType":info["elementType"],"item":null,"count":null}),
            );
        }
        if info["genericDefinition"] == "System.Collections.Generic.List`1" {
            return Ok(
                json!({"mode":"list","elementType":info["genericArguments"][0],"item":null,"count":null}),
            );
        }
        if info["baseNames"].as_array().is_some_and(|names| {
            names.iter().any(|name| {
                name.as_str().is_some_and(|s| {
                    s.starts_with("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase`1")
                })
            })
        }) {
            let props = info["properties"].as_array().unwrap();
            let item = props
                .iter()
                .find(|p| p["name"] == "Item" && p["indexCount"] == 1 && p["canRead"] == true)
                .ok_or_else(|| {
                    error(
                        "notSupported",
                        "The projected collection has no item accessor.",
                    )
                })?;
            let count = props
                .iter()
                .find(|p| {
                    matches!(text(p, "name"), "Count" | "Length")
                        && p["indexCount"] == 0
                        && p["canRead"] == true
                })
                .ok_or_else(|| {
                    error(
                        "notSupported",
                        "The projected collection has no count accessor.",
                    )
                })?;
            return Ok(
                json!({"mode":"property","elementType":item["type"]["id"],"item":id(item),"count":id(count)}),
            );
        }
        Err(error(
            "notSupported",
            "Only one-dimensional arrays, List<T>, and projected IL2CPP arrays are supported collections.",
        ))
    }
    fn count(&self, collection: &Value, object: &Value, broker: &mut dyn Broker) -> Result<usize> {
        broker.call(json!({"op":"collection.count","mode":collection["mode"],"property":collection["count"],"target":id(object)}))?.as_u64().map(|v|v as usize).ok_or_else(||invalid("The collection returned an invalid count."))
    }
    fn item(
        &self,
        collection: &Value,
        object: &Value,
        index: usize,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        broker.call(json!({"op":"collection.get","mode":collection["mode"],"property":collection["item"],"target":id(object),"index":index}))
    }
    fn scalar_value(&self, object: &Value, broker: &mut dyn Broker) -> Result<String> {
        broker
            .call(json!({"op":"object.scalar","object":id(object)}))?
            .as_str()
            .map(str::to_owned)
            .ok_or_else(|| invalid("CLR scalar conversion returned no text."))
    }
    fn component_fields(&self, info: &Value) -> Result<Vec<Value>> {
        let expected: Option<&[&str]> = match text(info, "name") {
            "UnityEngine.Vector2" => Some(&["x", "y"]),
            "UnityEngine.Vector3" => Some(&["x", "y", "z"]),
            "UnityEngine.Vector4" | "UnityEngine.Quaternion" => Some(&["x", "y", "z", "w"]),
            "UnityEngine.Color" => Some(&["r", "g", "b", "a"]),
            "Microsoft.Xna.Framework.Vector2" => Some(&["X", "Y"]),
            "Microsoft.Xna.Framework.Vector3" => Some(&["X", "Y", "Z"]),
            _ => None,
        };
        let fields = info["fields"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|f| f["isStatic"] != true)
            .cloned()
            .collect::<Vec<_>>();
        if let Some(names) = expected {
            if fields.len() != names.len()
                || names.iter().any(|name| {
                    !fields.iter().any(|f| {
                        f["name"] == *name
                            && f["type"]["name"] == "System.Single"
                            && f["isPublic"] == true
                    })
                })
            {
                return Err(error(
                    "notSupported",
                    "The known vector layout differs from its exact scalar fields.",
                ));
            }
        } else if fields.is_empty()
            || fields.len() > 4
            || fields.iter().any(|f| {
                text(f, "name").encode_utf16().count() > 32 || !scalar(text(&f["type"], "name"))
            })
        {
            return Err(error(
                "notSupported",
                "Only bounded scalar value structs are supported.",
            ));
        }
        Ok(fields)
    }
    fn encode(
        &mut self,
        object: &Value,
        type_id: u64,
        lease: &str,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        let info = if type_id == 0 {
            json!({"name":"System.Object","isValueType":false})
        } else {
            self.type_info(type_id, broker)?
        };
        let name = text(&info, "name");
        let mut result = json!({"typeName":name,"text":"","handle":"","isNull":object.is_null(),"components":{}});
        if object.is_null() {
            return Ok(result);
        }
        if name == "System.String" {
            let value = self.scalar_value(object, broker)?;
            if value.encode_utf16().count() > 4096 {
                return Err(invalid("Runtime strings are limited to 4096 characters."));
            }
            result["text"] = json!(value)
        } else if info["isEnum"] == true || scalar(name) {
            let value = self.scalar_value(object, broker)?;
            let scalar_name = if info["isEnum"] == true {
                text(&info["enumType"], "name")
            } else {
                name
            };
            result["text"] = json!(scalar_text(scalar_name, &value)?)
        } else if info["isValueType"] == true {
            let mut components = serde_json::Map::new();
            for field in self.component_fields(&info)? {
                let value = self.get(&field, object, broker)?;
                let value = self.scalar_value(&value, broker)?;
                components.insert(
                    text(&field, "name").into(),
                    json!(scalar_text(text(&field["type"], "name"), &value)?),
                );
            }
            result["components"] = Value::Object(components)
        } else {
            if self.handles.len() >= 4096 {
                return Err(invalid(
                    "This runtime has reached its 4096 live-object handle limit.",
                ));
            }
            let handle = format!("{}:{}", self.session, uuid::Uuid::new_v4().simple());
            self.handles.insert(
                handle.clone(),
                Handle {
                    lease: lease.into(),
                    object: object.clone(),
                    expires: Instant::now() + Duration::from_secs(120),
                },
            );
            result["handle"] = json!(handle)
        }
        Ok(result)
    }
    fn decode(
        &mut self,
        value: &Value,
        type_id: u64,
        lease: &str,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        studio_runtime::validate_runtime_value(value)?;
        let info = self.type_info(type_id, broker)?;
        let name = text(&info, "name");
        if value["isNull"] == true {
            if info["isValueType"] == true {
                return Err(argument("A value type cannot receive null."));
            }
            return Ok(Value::Null);
        }
        if !text(value, "handle").is_empty() {
            let object = self.handle(text(value, "handle"), lease)?;
            if !self.instance(type_id, &object, broker)? {
                return Err(argument(
                    "The leased object is not compatible with the parameter type.",
                ));
            }
            return Ok(object);
        }
        if !text(value, "typeName").is_empty() && value["typeName"] != name {
            return Err(argument(
                "The argument type does not exactly match the catalogued signature.",
            ));
        }
        if name == "System.String" {
            return broker.call(
                json!({"op":"object.createScalar","type":type_id,"text":text(value,"text")}),
            );
        }
        if scalar(name) || info["isEnum"] == true {
            let scalar_name = if info["isEnum"] == true {
                text(&info["enumType"], "name")
            } else {
                name
            };
            let normalized = scalar_text(scalar_name, text(value, "text"))?;
            return broker
                .call(json!({"op":"object.createScalar","type":type_id,"text":normalized}));
        }
        if info["isValueType"] == true {
            let fields = self.component_fields(&info)?;
            let components = value["components"].as_object().unwrap();
            if components.len() != fields.len()
                || fields
                    .iter()
                    .any(|f| !components.contains_key(text(f, "name")))
            {
                return Err(argument(
                    "Value structs require exactly their named scalar components.",
                ));
            }
            let mut values = Vec::new();
            for field in fields {
                let value = json!({"typeName":field["type"]["name"],"text":components[text(&field,"name")],"handle":"","isNull":false,"components":{}});
                let object = self.decode(&value, id(&field["type"]), lease, broker)?;
                values.push(json!({"field":id(&field),"value":object_arg(&object)}));
            }
            return broker.call(json!({"op":"object.createStruct","type":type_id,"fields":values}));
        }
        Err(argument(
            "Arbitrary reference objects cannot be constructed from runtime arguments.",
        ))
    }
    fn handle(&mut self, key: &str, lease: &str) -> Result<Value> {
        let handle = self
            .handles
            .get_mut(key)
            .filter(|h| h.lease == lease && h.expires > Instant::now())
            .ok_or_else(|| {
                invalid(
                    "The runtime object handle is expired, unknown, or belongs to another lease.",
                )
            })?;
        handle.expires = Instant::now() + Duration::from_secs(120);
        Ok(handle.object.clone())
    }
    fn release(&mut self, lease: &str) {
        self.handles.retain(|_, h| h.lease != lease)
    }
    pub fn abandon(&mut self, lease: &str, broker: &mut dyn Broker) -> Result<()> {
        self.release(lease);
        let keys = self
            .rules
            .iter()
            .filter(|(_, r)| r.lease == lease)
            .map(|(key, _)| key.clone())
            .collect::<Vec<_>>();
        for key in keys {
            broker.call(json!({"op":"hook.remove","key":key}))?;
            self.rules.remove(&key);
        }
        Ok(())
    }
    fn expire(&mut self, broker: &mut dyn Broker) -> Result<()> {
        let now = Instant::now();
        self.handles.retain(|_, h| h.expires > now);
        let keys = self
            .rules
            .iter()
            .filter(|(_, r)| r.expires <= now)
            .map(|(key, _)| key.clone())
            .collect::<Vec<_>>();
        for key in keys {
            broker.call(json!({"op":"hook.remove","key":key}))?;
            self.rules.remove(&key);
        }
        Ok(())
    }
    pub fn clear_hooks(&mut self, broker: &mut dyn Broker) -> Result<()> {
        let keys = self.rules.keys().cloned().collect::<Vec<_>>();
        for key in keys {
            broker.call(json!({"op":"hook.remove","key":key}))?;
            self.rules.remove(&key);
        }
        Ok(())
    }
    fn require_hooks(&self, catalog: &Value) -> Result<()> {
        if catalog["runtime"] != "ClrFramework" || !self.hooks {
            Err(error(
                "notSupported",
                "Persistent field rules require the verified CLR Framework method-hook provider.",
            ))
        } else {
            Ok(())
        }
    }
    fn rule_key(request: &Value) -> String {
        format!(
            "{:X}",
            Sha256::digest(
                format!(
                    "{}:{}:{}:{}",
                    text(request, "bindingId").to_ascii_uppercase(),
                    text(request, "hookMemberId").to_ascii_uppercase(),
                    text(request, "memberId").to_ascii_uppercase(),
                    request["target"]
                )
                .as_bytes()
            )
        )
    }
    fn rule_descriptors(
        &mut self,
        request: &Value,
        catalog: &Value,
        broker: &mut dyn Broker,
    ) -> Result<(Value, Value)> {
        let field = self.member(catalog, text(request, "memberId"))?;
        let hook = self.member(catalog, text(request, "hookMemberId"))?;
        if field["kind"] != "Field"
            || hook["kind"] != "Method"
            || hook["isStatic"] == true
            || hook["valueType"] != "System.Void"
            || hook["parameterTypes"]
                .as_array()
                .is_none_or(|a| !a.is_empty())
        {
            return Err(argument(
                "Persistent rules require a field and an instance void method without arguments.",
            ));
        }
        if field["isStatic"] == true && field["declaringType"] != hook["declaringType"] {
            return Err(argument(
                "Static persistent fields must belong to the hooked instance type.",
            ));
        }
        let method = self.resolve_method(catalog, &hook, broker)?;
        Ok((field, method))
    }
    #[allow(clippy::too_many_arguments)]
    fn set_rule(
        &mut self,
        lease: &str,
        request: &Value,
        catalog: &Value,
        descriptor: &Value,
        owner: &Value,
        target: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        self.require_hooks(catalog)?;
        let (_, method) = self.rule_descriptors(request, catalog, broker)?;
        let field = self.resolve_field(catalog, descriptor, broker)?;
        let field_type = self.type_info(id(&field["type"]), broker)?;
        if descriptor["isReadOnly"] == true
            || field["isReadOnly"] == true
            || owner["isValueType"] == true
            || !(scalar(text(&field_type, "name")) || field_type["isEnum"] == true)
        {
            return Err(invalid(
                "Persistent rules require a writable scalar field on a reference type.",
            ));
        }
        let hook_type = self.type_info(method["declaringType"].as_u64().unwrap_or(0), broker)?;
        if !self.instance(id(&hook_type), target, broker)?
            || method["isAbstract"] == true
            || method["hasBody"] != true
        {
            return Err(argument(
                "The persistent hook needs a concrete method on the selected target.",
            ));
        }
        let value = self.decode(&request["arguments"][0], id(&field["type"]), lease, broker)?;
        let key = Self::rule_key(request);
        let previous = self.rules.get(&key).cloned();
        if previous.is_none() && self.rules.len() >= 64 {
            return Err(invalid("At most 64 persistent rules may be active."));
        }
        let rule = Rule {
            lease: lease.into(),
            request: request.clone(),
            field,
            method: method.clone(),
            value,
            expires: Instant::now() + Duration::from_secs(5),
            enabled: true,
        };
        check(broker)?;
        broker.call(json!({"op":"hook.register","key":key,"method":id(&method)}))?;
        self.rules.insert(key.clone(), rule);
        if let Err(failure) = check(broker) {
            if let Some(previous) = previous {
                broker
                    .call(json!({"op":"hook.register","key":key,"method":id(&previous.method)}))?;
                self.rules.insert(key, previous);
            } else {
                broker.call(json!({"op":"hook.remove","key":key}))?;
                self.rules.remove(&key);
            }
            return Err(failure);
        }
        Ok(self.success(Value::Null))
    }
    fn clear_rule(
        &mut self,
        request: &Value,
        catalog: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        self.require_hooks(catalog)?;
        self.rule_descriptors(request, catalog, broker)?;
        check(broker)?;
        let key = Self::rule_key(request);
        broker.call(json!({"op":"hook.remove","key":key}))?;
        self.rules.remove(&key);
        Ok(self.success(Value::Null))
    }
    fn rule_lifetime(
        &mut self,
        lease: &str,
        request: &Value,
        catalog: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        self.require_hooks(catalog)?;
        check(broker)?;
        if request["operation"] == "ClearAfterMethods" {
            self.abandon(lease, broker)?
        } else {
            let value = &request["arguments"][0];
            if !text(value, "typeName").is_empty() && value["typeName"] != "System.Boolean" {
                return Err(argument("Persistent lifetime requires a Boolean."));
            }
            let enabled = scalar_text("System.Boolean", text(value, "text"))? == "true";
            for rule in self.rules.values_mut().filter(|r| r.lease == lease) {
                rule.enabled = enabled;
                rule.expires = Instant::now() + Duration::from_secs(5);
            }
        }
        let mut result = self.success(Value::Null);
        result["total"] = json!(self.rules.values().filter(|r| r.lease == lease).count());
        Ok(result)
    }
    fn hook(&mut self, key: &str, instance: &Value, broker: &mut dyn Broker) -> Result<()> {
        let Some(rule) = self
            .rules
            .get(key)
            .cloned()
            .filter(|r| r.enabled && r.expires > Instant::now())
        else {
            return Ok(());
        };
        self.game_context(&rule.request, broker)?;
        let catalog = self.catalog(text(&rule.request, "bindingId"))?;
        let selected = self.target(&catalog, "", &rule.request["target"], broker)?;
        if !selected.is_null()&&broker.call(json!({"op":"object.referenceEquals","left":object_arg(&selected),"right":object_arg(instance)}))?==true{let target=if rule.field["isStatic"]==true{Value::Null}else{selected};self.set(&rule.field,&target,&rule.value,broker)?;}
        Ok(())
    }
    fn named_get(
        &mut self,
        module: &str,
        owner: &str,
        name: &str,
        target: &Value,
        broker: &mut dyn Broker,
    ) -> Result<Value> {
        let info = self.find_type(&json!({"module":module,"declaringType":owner}), broker)?;
        let member = info["fields"]
            .as_array()
            .unwrap()
            .iter()
            .find(|f| f["name"] == name)
            .or_else(|| {
                info["properties"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .find(|p| p["name"] == name && p["indexCount"] == 0)
            })
            .cloned()
            .ok_or_else(|| {
                error(
                    "missingField",
                    format!("The verified game context member {owner}.{name} is unavailable."),
                )
            })?;
        self.get(&member, target, broker)
    }
    fn game_context(&mut self, request: &Value, broker: &mut dyn Broker) -> Result<()> {
        let operation = text(request, "operation");
        match text(&self.provider, "runtime") {
            "ClrFramework"
                if matches!(
                    operation,
                    "WriteField" | "WriteCollectionItem" | "InvokeMethod" | "SetAfterMethod"
                ) =>
            {
                let menu = self.named_get(
                    "Terraria.exe",
                    "Terraria.Main",
                    "gameMenu",
                    &Value::Null,
                    broker,
                )?;
                let network = self.named_get(
                    "Terraria.exe",
                    "Terraria.Main",
                    "netMode",
                    &Value::Null,
                    broker,
                )?;
                if self.scalar_value(&menu, broker)? != "false"
                    || self.scalar_value(&network, broker)? != "0"
                {
                    return Err(invalid(
                        "Terraria writes and hooks require a loaded single-player world.",
                    ));
                }
                let players = self.named_get(
                    "Terraria.exe",
                    "Terraria.Main",
                    "player",
                    &Value::Null,
                    broker,
                )?;
                let index = self.named_get(
                    "Terraria.exe",
                    "Terraria.Main",
                    "myPlayer",
                    &Value::Null,
                    broker,
                )?;
                let index = self
                    .scalar_value(&index, broker)?
                    .parse::<usize>()
                    .map_err(|_| invalid("Terraria's local player is not active."))?;
                let collection = self.collection(&players, broker)?;
                if index >= self.count(&collection, &players, broker)? {
                    return Err(invalid("Terraria's local player is not active."));
                }
                let player = self.item(&collection, &players, index, broker)?;
                let active =
                    self.named_get("Terraria.exe", "Terraria.Player", "active", &player, broker)?;
                if self.scalar_value(&active, broker)? != "true" {
                    return Err(invalid("Terraria's local player is not active."));
                }
            }
            "Barotrauma" => {
                let thread = self.named_get(
                    "Barotrauma.dll",
                    "Barotrauma.GameMain",
                    "MainThread",
                    &Value::Null,
                    broker,
                )?;
                let current = broker.call(json!({"op":"thread.current"}))?;
                if broker.call(json!({"op":"object.referenceEquals","left":object_arg(&thread),"right":object_arg(&current)}))?!=true{return Err(invalid("Barotrauma calls require its game thread."))}
                if matches!(
                    operation,
                    "WriteField" | "InvokeMethod" | "WriteCollectionItem"
                ) && !(self.provider["allowPure"] == true
                    && operation == "InvokeMethod"
                    && crate::provider::pure_conversion(text(request, "memberId")))
                {
                    let network = self.named_get(
                        "Barotrauma.dll",
                        "Barotrauma.GameMain",
                        "NetworkMember",
                        &Value::Null,
                        broker,
                    )?;
                    let session = self.named_get(
                        "Barotrauma.dll",
                        "Barotrauma.GameMain",
                        "GameSession",
                        &Value::Null,
                        broker,
                    )?;
                    if !network.is_null() || session.is_null() {
                        return Err(invalid(
                            "Barotrauma writes and methods require a loaded local single-player session.",
                        ));
                    }
                    let selected = self.named_get(
                        "Barotrauma.dll",
                        "Barotrauma.Screen",
                        "Selected",
                        &Value::Null,
                        broker,
                    )?;
                    let game = self.named_get(
                        "Barotrauma.dll",
                        "Barotrauma.GameMain",
                        "GameScreen",
                        &Value::Null,
                        broker,
                    )?;
                    if broker.call(json!({"op":"object.referenceEquals","left":object_arg(&selected),"right":object_arg(&game)}))?!=true{return Err(invalid("Enter the single-player game screen before invoking a method."))}
                }
            }
            _ => {}
        }
        broker
            .call(json!({"op":"context","request":request}))
            .map(|_| ())
    }
    pub fn reload(&mut self, catalogs: &[Value], broker: &mut dyn Broker) -> Result<()> {
        let mut replacement = Self::new(catalogs, self.hooks)?;
        replacement.provider = self.provider.clone();
        replacement.thread = self.thread;
        self.clear_hooks(broker)?;
        *self = replacement;
        broker.call(json!({"op":"scope.end","keep":[]}))?;
        Ok(())
    }
    pub fn add_catalogs(&mut self, catalogs: &[Value]) -> Result<()> {
        let checked = Self::new(catalogs, self.hooks)?;
        fn ordered(mut value: Value) -> Value {
            for field in ["modules", "members"] {
                if let Some(items) = value[field].as_array_mut() {
                    items.sort_by(|a, b| {
                        text(
                            a,
                            if field == "modules" {
                                "relativePath"
                            } else {
                                "id"
                            },
                        )
                        .cmp(text(
                            b,
                            if field == "modules" {
                                "relativePath"
                            } else {
                                "id"
                            },
                        ))
                    });
                }
            }
            value
        }
        for (identity, catalog) in &checked.catalogs {
            if let Some(existing) = self.catalogs.get(identity)
                && ordered(existing.clone()) != ordered(catalog.clone())
            {
                return Err(argument(
                    "An installed runtime binding cannot change while its leases are active.",
                ));
            }
        }
        self.catalogs.extend(checked.catalogs);
        self.members.extend(checked.members);
        Ok(())
    }
}
