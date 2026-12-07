use crate::util::*;
use serde_json::{Value, json};
use std::collections::HashMap;

pub struct Builder {
    pub root: Value,
    type_ids: HashMap<String, String>,
    method_ids: HashMap<String, String>,
    field_ids: HashMap<String, String>,
    sequence: usize,
}
impl Builder {
    pub fn new(name: &str) -> Self {
        Self {
            root: json!({"schemaVersion":1,"assemblyName":name,"assemblyVersion":[1,0,0,0],"assemblyRefs":[{"name":"TrainerStudio.Core","version":[1,0,0,0]},{"name":"System.Runtime","version":[10,0,0,0],"publicKeyToken":"b03f5f7f11d50a3a"}],"typeRefs":[],"methodRefs":[],"fieldRefs":[],"types":[],"resources":[]}),
            type_ids: HashMap::new(),
            method_ids: HashMap::new(),
            field_ids: HashMap::new(),
            sequence: 0,
        }
    }
    pub fn external(&mut self, name: &str, value_type: bool) -> Value {
        if let Some(id) = self.type_ids.get(name) {
            return json!(id);
        }
        let id = format!("abi.{name}");
        let full = if name.starts_with("System.") || name.starts_with("TrainerStudio.") {
            name.to_string()
        } else {
            format!("TrainerStudio.Core.{name}")
        };
        let (namespace, short) = full.rsplit_once('.').unwrap_or(("", &full));
        let assembly = if full.starts_with("System.") {
            "System.Runtime"
        } else {
            "TrainerStudio.Core"
        };
        self.root["typeRefs"].as_array_mut().unwrap().push(json!({"id":id,"assembly":assembly,"namespace":namespace,"name":short,"valueType":value_type}));
        self.type_ids.insert(name.into(), id.clone());
        json!(id)
    }
    pub fn method_ref(
        &mut self,
        parent: Value,
        name: &str,
        result: Value,
        parameters: Vec<Value>,
        has_this: bool,
        generic_arity: usize,
    ) -> String {
        let key = format!(
            "{parent}|{name}|{result}|{:?}|{has_this}|{generic_arity}",
            parameters
        );
        if let Some(id) = self.method_ids.get(&key) {
            return id.clone();
        }
        let id = format!("abi.method.{}", self.method_ids.len());
        self.root["methodRefs"].as_array_mut().unwrap().push(json!({"id":id,"parent":parent,"name":name,"returnType":result,"parameters":parameters,"hasThis":has_this,"genericArity":generic_arity}));
        self.method_ids.insert(key, id.clone());
        id
    }
    pub fn core_method(
        &mut self,
        owner: &str,
        name: &str,
        result: Value,
        parameters: Vec<Value>,
        instance: bool,
        arity: usize,
    ) -> String {
        let owner = self.external(owner, false);
        self.method_ref(owner, name, result, parameters, instance, arity)
    }
    pub fn field_ref(&mut self, parent: Value, name: &str, ty: Value) -> String {
        let key = format!("{parent}|{name}|{ty}");
        if let Some(id) = self.field_ids.get(&key) {
            return id.clone();
        }
        let id = format!("abi.field.{}", self.field_ids.len());
        self.root["fieldRefs"]
            .as_array_mut()
            .unwrap()
            .push(json!({"id":id,"parent":parent,"name":name,"type":ty}));
        self.field_ids.insert(key, id.clone());
        id
    }
    pub fn class(&mut self, name: &str, base: Value, sealed: bool) -> usize {
        let list = self.root["types"].as_array_mut().unwrap();
        let index = list.len();
        list.push(json!({"id":name,"name":name,"namespace":"","kind":"class","visibility":"public","sealed":sealed,"base":base,"fields":[],"methods":[],"properties":[],"interfaces":[],"genericParameters":[]}));
        index
    }
    pub fn owner(&mut self, index: usize) -> &mut Value {
        &mut self.root["types"][index]
    }
    pub fn name(&self, index: usize) -> String {
        s(&self.root["types"][index], "id").into()
    }
    pub fn field(&mut self, owner: usize, name: &str, ty: Value, visibility: &str) -> String {
        let id = format!("{}.{}", self.name(owner), name.trim_start_matches('@'));
        self.owner(owner)["fields"].as_array_mut().unwrap().push(
            json!({"id":id,"name":name.trim_start_matches('@'),"type":ty,"visibility":visibility}),
        );
        id
    }
    pub fn method(
        &mut self,
        owner: usize,
        name: &str,
        result: Value,
        parameters: Vec<Value>,
        body: Vec<Value>,
        id: Option<String>,
    ) -> String {
        let id = id.unwrap_or_else(|| {
            let id = format!("{}.m{}", self.name(owner), self.sequence);
            self.sequence += 1;
            id
        });
        self.owner(owner)["methods"].as_array_mut().unwrap().push(json!({"id":id,"name":name.trim_start_matches('@'),"returnType":result,"parameters":parameters,"body":body,"visibility":"public"}));
        id
    }
    pub fn last_method(&mut self, owner: usize) -> &mut Value {
        self.owner(owner)["methods"]
            .as_array_mut()
            .unwrap()
            .last_mut()
            .unwrap()
    }
    pub fn property(
        &mut self,
        owner: usize,
        name: &str,
        ty: Value,
        get: Vec<Value>,
        set: Option<Vec<Value>>,
    ) {
        let name = name.trim_start_matches('@');
        let get = self.method(owner, &format!("get_{name}"), ty.clone(), vec![], get, None);
        let mut property = json!({"name":name,"type":ty,"get":get});
        if let Some(body) = set {
            property["set"] = json!(self.method(
                owner,
                &format!("set_{name}"),
                json!("void"),
                vec![param("value", ty)],
                body,
                None
            ));
        }
        self.owner(owner)["properties"]
            .as_array_mut()
            .unwrap()
            .push(property);
    }
}
pub fn op(name: &str) -> Value {
    json!({"op":name})
}
pub fn arg(index: usize) -> Value {
    json!({"op":"ldarg","index":index})
}
pub fn int(value: i64) -> Value {
    json!({"op":"ldc.i4","value":value})
}
pub fn text(value: &str) -> Value {
    json!({"op":"ldstr","value":value})
}
pub fn call(target: &str, args: Vec<Value>) -> Value {
    json!({"op":"call","target":target,"typeArguments":args})
}
pub fn new(target: &str) -> Value {
    json!({"op":"newobj","target":target})
}
pub fn typed(op: &str, ty: Value) -> Value {
    json!({"op":op,"type":ty})
}
pub fn field(op: &str, target: &str) -> Value {
    json!({"op":op,"target":target})
}
pub fn param(name: &str, ty: Value) -> Value {
    json!({"name":name.trim_start_matches('@'),"type":ty})
}
pub fn generic(name: Value, args: Vec<Value>) -> Value {
    json!({"generic":name,"args":args})
}
pub fn struct_parameter(builder: &mut Builder) -> Value {
    let constraint = builder.external("System.ValueType", false);
    json!({"name":"T","flags":24,"constraints":[constraint]})
}
