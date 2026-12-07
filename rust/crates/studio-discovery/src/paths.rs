use crate::managed::{Field, Options, Type, friendly, safe_name};
use crate::metadata::Identity;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use unicode_normalization::{UnicodeNormalization, char::is_combining_mark};

/// System.Text.Json's default encoder, used by persistent .NET recipe identities.
pub fn dotnet_json(value: &Value) -> String {
    fn string(s: &str, out: &mut String) {
        out.push('"');
        for c in s.chars() {
            match c {
                '\\' => out.push_str("\\\\"),
                '\n' => out.push_str("\\n"),
                '\r' => out.push_str("\\r"),
                '\t' => out.push_str("\\t"),
                '\u{8}' => out.push_str("\\b"),
                '\u{c}' => out.push_str("\\f"),
                c if c.is_ascii()
                    && !c.is_control()
                    && !matches!(c, '"' | '\'' | '<' | '>' | '&' | '+' | '`') =>
                {
                    out.push(c)
                }
                c => {
                    for unit in c.encode_utf16(&mut [0; 2]) {
                        out.push_str(&format!("\\u{unit:04X}"));
                    }
                }
            }
        }
        out.push('"');
    }
    fn write(v: &Value, out: &mut String) {
        match v {
            Value::Null => out.push_str("null"),
            Value::Bool(b) => out.push_str(if *b { "true" } else { "false" }),
            Value::Number(n) => out.push_str(&n.to_string()),
            Value::String(s) => string(s, out),
            Value::Array(a) => {
                out.push('[');
                for (i, v) in a.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    write(v, out);
                }
                out.push(']');
            }
            Value::Object(m) => {
                out.push('{');
                for (i, (k, v)) in m.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    string(k, out);
                    out.push(':');
                    write(v, out);
                }
                out.push('}');
            }
        }
    }
    let mut output = String::new();
    write(value, &mut output);
    output
}
pub fn stable_guid(value: &Value) -> String {
    let hash = Sha256::digest(dotnet_json(value).as_bytes());
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        hash[3],
        hash[2],
        hash[1],
        hash[0],
        hash[5],
        hash[4],
        hash[7],
        hash[6],
        hash[8],
        hash[9],
        hash[10],
        hash[11],
        hash[12],
        hash[13],
        hash[14],
        hash[15]
    )
}
#[derive(Clone)]
struct Node {
    root: Field,
    current: Field,
    path: Vec<Value>,
    ancestry: HashSet<String>,
    requirements: Vec<String>,
    depth: usize,
    readonly: bool,
    selector: Option<usize>,
}
struct Planner<'a> {
    types: &'a [Type],
    options: &'a Options,
    groups: HashMap<String, Vec<usize>>,
    ambiguous: HashSet<String>,
    derived: HashMap<String, Vec<usize>>,
    focused: Option<HashSet<String>>,
    distance: HashMap<String, usize>,
    candidates: Vec<Value>,
    collections: Vec<Value>,
    objects: BTreeMap<usize, (Value, usize)>,
    ids: HashSet<String>,
    next_selector: usize,
    depth_limited: bool,
    variants_limited: bool,
    traversal_limited: bool,
    invalid: usize,
}
impl Planner<'_> {
    fn find(&self, identity: &Identity) -> Option<usize> {
        self.groups
            .get(&identity.key())
            .and_then(|rows| if rows.len() == 1 { Some(rows[0]) } else { None })
    }
    fn accept(&self, f: &Field) -> bool {
        self.focused.as_ref().is_none_or(|set| {
            set.contains(&format!("{}\0{}", f.assembly, f.declaring))
                || self
                    .distance
                    .contains_key(&f.ty.element.as_deref().unwrap_or(&f.ty).key())
        })
    }
    fn rank(&self, n: &Node) -> usize {
        n.depth
            + self
                .distance
                .get(
                    &n.current
                        .ty
                        .element
                        .as_deref()
                        .unwrap_or(&n.current.ty)
                        .key(),
                )
                .copied()
                .unwrap_or(0)
    }
    fn scalar(&self, ty: &Identity) -> Option<(&'static str, bool, String)> {
        let target = self.find(ty).map(|n| &self.types[n]);
        if let Some(t) = target.filter(|t| t.enumeration) {
            let underlying: Vec<_> = t
                .fields
                .iter()
                .filter(|f| !f.is_static && f.name == "value__")
                .collect();
            if underlying.len() != 1 {
                return None;
            }
            let (kind, boolean, _) = primitive(&underlying[0].ty)?;
            return if !boolean && !kind.starts_with("Float") {
                Some((kind, false, t.name.clone()))
            } else {
                None
            };
        }
        primitive(ty)
    }
    fn instance_fields(&self, index: usize) -> Vec<Field> {
        let mut result = Vec::new();
        let mut seen = HashSet::new();
        let mut current = Some(index);
        while let Some(index) = current {
            let t = &self.types[index];
            if !seen.insert(t.key()) {
                break;
            }
            result.extend(
                t.fields
                    .iter()
                    .filter(|f| !f.is_static && !f.literal && !f.thread_static)
                    .cloned(),
            );
            current = self.find(&t.base).filter(|i| !self.types[*i].generic);
        }
        result
    }
    fn keys(&self, index: usize) -> Vec<Value> {
        if self.types[index].enumeration {
            return Vec::new();
        }
        let mut keys = Vec::new();
        for f in self.instance_fields(index) {
            let string = f.ty.primitive && f.ty.name == "System.String";
            let scalar = self.scalar(&f.ty);
            if !string
                && scalar
                    .as_ref()
                    .is_none_or(|(kind, boolean, _)| *boolean || kind.starts_with("Float"))
            {
                continue;
            }
            let (kind, _, enumeration) = scalar.unwrap_or(("Int32", false, String::new()));
            keys.push(json!({"field":field_step(&f),"valueKind":kind,"isString":string,"enumTypeName":enumeration,"value":""}));
        }
        keys.sort_by_key(|k| {
            let name = k["field"]["name"].as_str().unwrap_or_default();
            let lower = name.to_lowercase();
            (
                if lower.contains("id") || lower.contains("key") {
                    0
                } else {
                    1
                },
                name.to_string(),
            )
        });
        keys.truncate(64);
        keys
    }
    fn selector_keys(&self, path: &[Value]) -> Vec<Value> {
        let Some(s) = path.iter().find(|s| s.get("kind").is_some()) else {
            return Vec::new();
        };
        let Some(module) = s["elementModule"].as_str() else {
            return Vec::new();
        };
        let name = s["elementType"].as_str().unwrap_or_default();
        let found: Vec<_> = self
            .types
            .iter()
            .enumerate()
            .filter(|(_, t)| t.module == module && t.name == name)
            .map(|(i, _)| i)
            .collect();
        if found.len() == 1 {
            self.keys(found[0])
        } else {
            Vec::new()
        }
    }
    fn walk(&mut self, mut node: Node) -> Vec<Node> {
        if crate::operation::checkpoint().is_err() {
            return Vec::new();
        }
        let mut children = Vec::new();
        let f = &node.current;
        if f.literal || f.thread_static {
            return children;
        }
        if let Some(element) = &f.ty.element {
            if node.selector.is_some() {
                return children;
            }
            if node.depth >= self.options.depth {
                self.depth_limited = true;
                return children;
            }
            let target = self.find(element);
            if element.element.is_some() || target.is_some_and(|i| self.types[i].generic) {
                return children;
            }
            let mut step = json!({"kind":f.ty.collection,"elementType":element.name});
            if let Some(target) = target {
                step["elementModule"] = json!(self.types[target].module);
            }
            for key in ["declaringModule", "declaringType", "name", "fieldType"] {
                step[key] = json!("");
            }
            node.path.push(step);
            node.current.ty = (**element).clone();
            node.current.readonly = false;
            node.readonly = false;
            node.depth += 1;
            node.selector = Some(self.next_selector);
            self.next_selector += 1;
            children.push(node);
            return children;
        }
        if !f.ty.limitation.is_empty() {
            return children;
        }
        let target = self.find(&f.ty);
        if let Some((kind, boolean, enumeration)) = self.scalar(&f.ty) {
            if self.focused.as_ref().is_some_and(|set| {
                !set.contains(&format!("{}\0{}", f.assembly, f.declaring))
                    && !set.contains(&f.ty.key())
            }) {
                return children;
            }
            let recipe = recipe(&node, kind, boolean, &enumeration, false);
            if !valid_recipe(&recipe) {
                self.invalid += 1;
                return children;
            }
            let id = stable_guid(&recipe);
            if let Some(selector) = node.selector {
                self.objects.remove(&selector);
            }
            if !self.ids.insert(id.clone()) {
                return children;
            }
            let display = display(&node, true);
            let short = node
                .root
                .declaring
                .rsplit(['.', '+'])
                .next()
                .unwrap_or(&node.root.declaring);
            let suffix = id.replace('-', "")[..8].to_string();
            let mut raw = format!("{short}_{}", node.root.display);
            if !node.path.is_empty() {
                raw.push('_');
                raw.push_str(
                    &node
                        .path
                        .iter()
                        .map(|s| friendly(s["name"].as_str().unwrap_or_default()))
                        .collect::<Vec<_>>()
                        .join("_"),
                );
            }
            let name = candidate_name(&raw, &suffix, true);
            let readonly = recipe["isReadOnly"] == true;
            let mut note=if readonly{"Read only: the field or a containing value type is readonly."}else{"Discovered from compiled field names. Verify its meaning and current value before writing."}.to_string();
            if !enumeration.is_empty() {
                note.push_str(&format!(" Enum: {enumeration}."));
            }
            if !node.requirements.is_empty() {
                let mut seen = HashSet::new();
                let names: Vec<_> = node
                    .requirements
                    .iter()
                    .filter(|r| seen.insert(*r))
                    .cloned()
                    .collect();
                note.push_str(&format!(
                    " Requires live object type: {}.",
                    names.join(", ")
                ));
            }
            let candidate = json!({"id":id,"name":name,"displayPath":display,"valueKind":kind,"isBoolean":boolean,"isEnum":!enumeration.is_empty(),"canWrite":!readonly,"recipe":recipe,"note":note});
            if node.selector.is_some() {
                let keys = self.selector_keys(&node.path);
                self.collections
                    .push(json!({"template":candidate,"keys":keys,"displayPath":display}));
            } else {
                self.candidates.push(candidate);
            }
            return children;
        }
        let Some(index) = target else { return children };
        let target = &self.types[index];
        if target.generic
            || target.enumeration
            || self.ambiguous.contains(&target.module.to_lowercase())
        {
            return children;
        }
        let identity = target.key();
        if self.focused.is_some() && !self.distance.contains_key(&identity) {
            return children;
        }
        if node.path.last().is_some_and(|s| s.get("kind").is_some())
            && self.focused.as_ref().is_none_or(|s| s.contains(&identity))
        {
            if self.objects.len() < self.options.candidates {
                let mut object_recipe = recipe(&node, "Int8", false, "", true);
                object_recipe["isReadOnly"] = json!(true);
                self.objects
                    .insert(node.selector.unwrap_or_default(), (object_recipe, index));
            } else {
                self.traversal_limited = true;
            }
        }
        if node.depth >= self.options.depth || !node.ancestry.insert(identity.clone()) {
            self.depth_limited = true;
            return children;
        }
        let readonly = target.value && (node.readonly || node.current.readonly);
        for field in self.instance_fields(index) {
            let mut child = node.clone();
            child.path.push(field_step(&field));
            child.current = field;
            child.depth += 1;
            child.readonly = readonly;
            children.push(child);
        }
        if !target.value
            && let Some(variants) = self.derived.get(&identity)
        {
            if variants.len() > 16 {
                self.variants_limited = true;
            }
            for index in variants.iter().take(16) {
                let variant = &self.types[*index];
                if self
                    .groups
                    .get(&variant.key())
                    .is_some_and(|v| v.len() != 1)
                    || self.ambiguous.contains(&variant.module.to_lowercase())
                {
                    continue;
                }
                for field in variant
                    .fields
                    .iter()
                    .filter(|f| !f.is_static && !f.literal && !f.thread_static)
                {
                    let mut child = node.clone();
                    child.path.push(field_step(field));
                    child.current = field.clone();
                    child.depth += 1;
                    child.readonly = false;
                    child.requirements.push(variant.name.clone());
                    children.push(child);
                }
            }
        }
        children
    }
}
pub fn plan(
    types: &[Type],
    options: &Options,
    warnings: &mut Vec<String>,
    truncated: &mut bool,
) -> (Vec<Value>, Vec<Value>, Vec<Value>) {
    let mut p = Planner {
        types,
        options,
        groups: HashMap::new(),
        ambiguous: HashSet::new(),
        derived: HashMap::new(),
        focused: None,
        distance: HashMap::new(),
        candidates: Vec::new(),
        collections: Vec::new(),
        objects: BTreeMap::new(),
        ids: HashSet::new(),
        next_selector: 0,
        depth_limited: false,
        variants_limited: false,
        traversal_limited: false,
        invalid: 0,
    };
    let mut modules: HashMap<String, HashSet<&str>> = HashMap::new();
    let mut module_order = HashMap::new();
    for (i, t) in types.iter().enumerate() {
        p.groups.entry(t.key()).or_default().push(i);
        modules
            .entry(t.module.to_lowercase())
            .or_default()
            .insert(&t.assembly);
        let order = module_order.len();
        module_order.entry(t.module.to_lowercase()).or_insert(order);
    }
    p.ambiguous = modules
        .into_iter()
        .filter(|(_, a)| a.len() > 1)
        .map(|(m, _)| m)
        .collect();
    let duplicate = p.groups.values().filter(|v| v.len() != 1).count();
    if duplicate > 0 {
        warnings.push(format!("{duplicate} duplicate assembly/type identities were found. Their paths are omitted because module selection would be ambiguous."));
    }
    for (i, t) in types
        .iter()
        .enumerate()
        .filter(|(_, t)| !t.generic && !t.value)
    {
        let mut parent = p.find(&t.base);
        let mut seen = HashSet::new();
        while let Some(index) = parent {
            let key = types[index].key();
            if !seen.insert(key.clone()) {
                break;
            }
            p.derived.entry(key).or_default().push(i);
            parent = p.find(&types[index].base);
        }
    }
    for variants in p.derived.values_mut() {
        variants.sort_by_key(|i| types[*i].name.clone());
    }
    if !options.target_type.is_empty() {
        let focused: HashSet<_> = types
            .iter()
            .filter(|t| {
                t.name == options.target_type
                    && (options.target_module.is_empty()
                        || t.module.eq_ignore_ascii_case(&options.target_module))
            })
            .map(Type::key)
            .collect();
        let mut reverse: HashMap<String, HashMap<String, usize>> = HashMap::new();
        let mut edge = |source: String, target: String, cost: usize| {
            let parents = reverse.entry(target).or_default();
            let value = parents.entry(source).or_insert(cost);
            *value = (*value).min(cost);
        };
        for t in types.iter().filter(|t| !t.generic) {
            if let Some(parent) = p.find(&t.base) {
                edge(t.key(), types[parent].key(), 0);
            }
            for f in t.fields.iter().filter(|f| {
                !f.is_static
                    && !f.literal
                    && !f.thread_static
                    && (f.ty.limitation.is_empty() || f.ty.element.is_some())
            }) {
                if let Some(target) = p
                    .find(f.ty.element.as_deref().unwrap_or(&f.ty))
                    .filter(|i| !types[*i].generic)
                {
                    edge(t.key(), types[target].key(), 1);
                }
            }
        }
        for (key, variants) in &p.derived {
            for variant in variants.iter().take(16) {
                edge(key.clone(), types[*variant].key(), 0);
            }
        }
        let mut frontier = VecDeque::new();
        for key in &focused {
            p.distance.insert(key.clone(), 0);
            frontier.push_back(key.clone());
        }
        while let Some(key) = frontier.pop_front() {
            let distance = p.distance[&key];
            if let Some(parents) = reverse.get(&key) {
                for (parent, cost) in parents {
                    let next = distance + cost;
                    if p.distance.get(parent).is_none_or(|old| *old > next) {
                        p.distance.insert(parent.clone(), next);
                        frontier.push_back(parent.clone());
                    }
                }
            }
        }
        p.focused = Some(focused);
    }
    let cap = 10000.max(options.candidates * 20);
    let mut queues = VecDeque::new();
    let mut focused_queue = BTreeMap::new();
    let mut sequence = 0usize;
    let mut pending = 0;
    let mut order: Vec<_> = (0..types.len()).collect();
    order.sort_by_key(|i| {
        (
            module_order[&types[*i].module.to_lowercase()],
            types[*i].name.clone(),
        )
    });
    for index in order {
        let t = &types[index];
        if t.generic
            || t.enumeration
            || p.groups[&t.key()].len() != 1
            || p.ambiguous.contains(&t.module.to_lowercase())
        {
            continue;
        }
        if !options.root_type.is_empty() && options.root_type != t.name {
            continue;
        }
        if !options.root_module.is_empty() && !options.root_module.eq_ignore_ascii_case(&t.module) {
            continue;
        }
        for root in t
            .fields
            .iter()
            .filter(|f| f.is_static && !f.literal && !f.thread_static)
        {
            if !p.accept(root) {
                continue;
            }
            if pending >= cap {
                p.traversal_limited = true;
                break;
            }
            let node = Node {
                root: root.clone(),
                current: root.clone(),
                path: Vec::new(),
                ancestry: HashSet::new(),
                requirements: Vec::new(),
                depth: 0,
                readonly: false,
                selector: None,
            };
            if p.focused.is_some() {
                focused_queue.insert((p.rank(&node), sequence), node);
                sequence += 1;
            } else {
                queues.push_back(VecDeque::from([node]));
            }
            pending += 1;
        }
    }
    let mut traversed = 0;
    let mut capped = false;
    loop {
        let mut active = VecDeque::new();
        let node = if p.focused.is_some() {
            focused_queue.pop_first().map(|(_, n)| n)
        } else {
            queues.pop_front().and_then(|q| {
                active = q;
                active.pop_front()
            })
        };
        let Some(node) = node else { break };
        if p.candidates.len() + p.collections.len() >= options.candidates {
            capped = true;
            break;
        }
        traversed += 1;
        if crate::operation::checkpoint().is_err() {
            break;
        }
        if traversed > cap {
            p.traversal_limited = true;
            break;
        }
        pending -= 1;
        for child in p.walk(node) {
            if !p.accept(&child.current) {
                continue;
            }
            if pending >= cap {
                p.traversal_limited = true;
                continue;
            }
            if p.focused.is_some() {
                focused_queue.insert((p.rank(&child), sequence), child);
                sequence += 1;
            } else {
                active.push_back(child);
            }
            pending += 1;
        }
        if p.focused.is_none() && !active.is_empty() {
            queues.push_back(active);
        }
    }
    let mut objects = Vec::new();
    for (recipe, index) in p.objects.values() {
        if p.candidates.len() + p.collections.len() + objects.len() >= options.candidates {
            capped = true;
            break;
        }
        if !valid_recipe(recipe) {
            p.invalid += 1;
            continue;
        }
        let path = recipe["fieldPath"].as_array().cloned().unwrap_or_default();
        let end = path
            .iter()
            .position(|s| s.get("kind").is_some())
            .map_or(path.len(), |i| i + 1);
        let route = json!({"module":recipe["module"],"typeName":recipe["typeName"],"staticField":recipe["staticField"],"staticFieldType":recipe["staticFieldType"],"steps":path[..end]});
        let id = stable_guid(&route);
        if p.ids.insert(id.clone()) {
            let mut display = format!(
                "{}.{}",
                recipe["typeName"].as_str().unwrap_or_default(),
                recipe["staticField"].as_str().unwrap_or_default()
            );
            for step in &path {
                if step.get("kind").is_some() {
                    display.push_str("[choose item]");
                } else {
                    display.push('.');
                    display.push_str(step["name"].as_str().unwrap_or_default());
                }
            }
            objects
                .push(json!({"id":id,"recipe":recipe,"keys":p.keys(*index),"displayPath":display}));
        }
    }
    if capped {
        *truncated = true;
        warnings.push(format!("The {} reachable-field limit was reached. Search the complete type catalog for additional fields; automatic paths are partial.",options.candidates));
    }
    if p.depth_limited {
        warnings.push(format!("Some reference paths exceeded the depth-{} limit or contained cycles; they are shown in the type catalog without an automatic path.",options.depth));
    }
    if p.variants_limited {
        *truncated = true;
        warnings.push("Some polymorphic references have more than 16 derived-type variants. Automatic paths include only the first 16; all discovered types remain searchable.".into());
    }
    if p.traversal_limited {
        *truncated = true;
        warnings.push("The reference-graph traversal limit was reached. The metadata catalog remains available; automatic paths are partial.".into());
    }
    if p.invalid > 0 {
        warnings.push(format!("{} field paths contained unsupported metadata names and were omitted from automatic actions.",p.invalid));
    }
    if !options.root_type.is_empty() {
        warnings.push(format!("Automatic paths are scoped to static roots on {}. The full type catalog is still available.",options.root_type));
    }
    if !options.target_type.is_empty() {
        warnings.push(format!("Automatic paths target fields declared on {}. Other fields remain in the searchable type catalog.",options.target_type));
    }
    let mut names = HashMap::new();
    for c in &p.candidates {
        *names
            .entry(c["name"].as_str().unwrap_or_default().to_lowercase())
            .or_insert(0) += 1;
    }
    for c in &mut p.candidates {
        let name = c["name"].as_str().unwrap_or_default();
        if names[&name.to_lowercase()] > 1 {
            c["name"] = json!(candidate_name(
                name,
                &c["id"].as_str().unwrap_or_default().replace('-', "")[..8],
                false
            ));
        }
    }
    p.candidates
        .sort_by_key(|c| c["displayPath"].as_str().unwrap_or_default().to_lowercase());
    (p.candidates, p.collections, objects)
}
fn primitive(ty: &Identity) -> Option<(&'static str, bool, String)> {
    if !ty.primitive {
        return None;
    }
    let (kind, boolean) = match ty.name.as_str() {
        "System.Boolean" => ("UInt8", true),
        "System.SByte" => ("Int8", false),
        "System.Byte" => ("UInt8", false),
        "System.Int16" => ("Int16", false),
        "System.UInt16" => ("UInt16", false),
        "System.Int32" => ("Int32", false),
        "System.UInt32" => ("UInt32", false),
        "System.Int64" => ("Int64", false),
        "System.UInt64" => ("UInt64", false),
        "System.Single" => ("Float32", false),
        "System.Double" => ("Float64", false),
        _ => return None,
    };
    Some((kind, boolean, String::new()))
}
fn recipe(n: &Node, kind: &str, boolean: bool, enumeration: &str, objects: bool) -> Value {
    let mut value = json!({"module":n.root.module,"typeName":n.root.declaring,"staticField":n.root.name,"staticFieldType":n.root.ty.name,"fieldPath":n.path,"valueKind":kind,"isBoolean":boolean,"enumTypeName":enumeration,"isReadOnly":n.current.readonly||n.readonly});
    if objects {
        value["inspectObjectsOnly"] = json!(true);
    }
    value
}
fn field_step(f: &Field) -> Value {
    json!({"declaringModule":f.module,"declaringType":f.declaring,"name":f.name,"fieldType":f.ty.name})
}
fn valid_recipe(r: &Value) -> bool {
    for (key, module) in [
        ("module", true),
        ("typeName", false),
        ("staticField", false),
        ("staticFieldType", false),
    ] {
        if !safe_name(r[key].as_str().unwrap_or_default(), module) {
            return false;
        }
    }
    let Some(path) = r["fieldPath"].as_array() else {
        return false;
    };
    if path.len() > 12 {
        return false;
    }
    let mut collection = false;
    for step in path {
        if step.get("kind").is_some() {
            if collection || !safe_name(step["elementType"].as_str().unwrap_or_default(), false) {
                return false;
            }
            collection = true;
            if let Some(module) = step["elementModule"].as_str()
                && !safe_name(module, true)
            {
                return false;
            }
        } else {
            for (key, module) in [
                ("declaringModule", true),
                ("declaringType", false),
                ("name", false),
                ("fieldType", false),
            ] {
                if !safe_name(step[key].as_str().unwrap_or_default(), module) {
                    return false;
                }
            }
        }
    }
    true
}
fn display(n: &Node, friendly_names: bool) -> String {
    let mut value = format!(
        "{}.{}",
        n.root.declaring,
        if friendly_names {
            &n.root.display
        } else {
            &n.root.name
        }
    );
    for step in &n.path {
        if step.get("kind").is_some() {
            value.push_str("[choose item]");
        } else {
            value.push('.');
            let name = step["name"].as_str().unwrap_or_default();
            value.push_str(&if friendly_names {
                friendly(name)
            } else {
                name.into()
            });
        }
    }
    value
}
fn candidate_name(text: &str, suffix: &str, shorten: bool) -> String {
    let mut value = String::new();
    for c in text.nfd() {
        if c.is_ascii_alphanumeric() || c == '_' {
            value.push(c);
        } else if !is_combining_mark(c) && !value.ends_with('_') {
            value.push('_');
        }
    }
    if value.is_empty() || !value.as_bytes()[0].is_ascii_alphabetic() && !value.starts_with('_') {
        value.insert_str(0, "Field_");
    }
    if shorten && value.len() <= 60 {
        return value;
    }
    value.truncate(51);
    format!("{value}_{suffix}")
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn json_matches_default_dotnet_encoder() {
        assert_eq!(
            dotnet_json(&json!("\" <>&+`'é中\n")),
            "\"\\u0022 \\u003C\\u003E\\u0026\\u002B\\u0060\\u0027\\u00E9\\u4E2D\\n\""
        );
    }
    #[test]
    fn stable_guid_has_dotnet_byte_order() {
        assert_eq!(
            stable_guid(&json!(null)),
            "984e2374-e7af-8f49-b5da-f1f36ac2d78a"
        );
    }
}
