use crate::{
    Result, enfusion_game_data::GameData, managed_recovery, native_recovery,
    value_lookup::ValueLookup,
};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, VecDeque},
    path::Path,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::Instant,
};
use uuid::Uuid;
type Invoke<'a> = dyn FnMut(&str, Value) -> Result<Value> + 'a;
#[derive(Clone, Default)]
pub struct DiscoveryCancellation {
    flags: Arc<Mutex<HashMap<String, Arc<AtomicBool>>>>,
}
impl DiscoveryCancellation {
    pub fn cancel(&self, project: &str) {
        if let Ok(flags) = self.flags.lock()
            && let Some(flag) = flags.get(project)
        {
            flag.store(true, Ordering::Release);
        }
    }
    pub fn cancel_all(&self) {
        if let Ok(flags) = self.flags.lock() {
            for flag in flags.values() {
                flag.store(true, Ordering::Release);
            }
        }
    }
}
#[derive(Clone)]
struct Workspace {
    id: String,
    target: String,
    catalog: Option<Value>,
    lookup: ValueLookup,
    game_data: Option<(String, Arc<GameData>)>,
    assembly: Option<Value>,
    native: Option<Value>,
    il2cpp: Option<Value>,
    document: Option<(String, String)>,
    bound: Vec<Value>,
}
impl Workspace {
    fn new(target: &str) -> Self {
        Self {
            id: id(),
            target: target.into(),
            catalog: None,
            lookup: ValueLookup::default(),
            game_data: None,
            assembly: None,
            native: None,
            il2cpp: None,
            document: None,
            bound: Vec::new(),
        }
    }
    fn set_catalog(&mut self, catalog: Value) {
        self.lookup = ValueLookup::new(&catalog);
        self.catalog = Some(catalog);
        self.bound.clear();
        self.id = id();
    }
}
#[derive(Default)]
pub struct DiscoverySession {
    workspaces: HashMap<String, Workspace>,
    order: VecDeque<String>,
    cancellation: DiscoveryCancellation,
}
impl DiscoverySession {
    pub fn cancellation_handle(&self) -> DiscoveryCancellation {
        self.cancellation.clone()
    }
    pub fn dispatch(
        &mut self,
        method: &str,
        parameters: &Value,
        profile: &Value,
        invoke: &mut Invoke<'_>,
    ) -> Result<Value> {
        let project = s(parameters, "projectId");
        if project.is_empty() || Uuid::parse_str(project).is_err() {
            return Err("Select a valid project for inspection.".into());
        }
        if s(profile, "id") != project {
            return Err("The inspection project no longer matches the selected profile.".into());
        }
        if matches!(method, "maker.discovery.cancel" | "maker.recovery.cancel") {
            self.cancellation.cancel(project);
            return Ok(json!({"success":true,"message":"Inspection cancellation requested."}));
        }
        let target = s(profile, "executablePath");
        if self
            .workspaces
            .get(project)
            .is_some_and(|w| !w.target.eq_ignore_ascii_case(target))
        {
            self.workspaces.remove(project);
            self.cancellation.cancel(project);
            if parameters.get("snapshotId").is_some_and(|v| !v.is_null()) {
                return Err(
                    "The project's executable changed. Open the inspection catalog again.".into(),
                );
            }
        }
        let create = matches!(
            method,
            "maker.discovery.scan"
                | "maker.discovery.ids"
                | "maker.discovery.gameData"
                | "maker.recovery.openManaged"
                | "maker.recovery.openNative"
                | "maker.recovery.openIl2Cpp"
                | "maker.discovery.saveHelper"
        );
        if !self.workspaces.contains_key(project) {
            if parameters.get("snapshotId").is_some_and(|v| !v.is_null()) {
                return Err(
                    "The inspection catalog changed. Refresh this view before using its selection."
                        .into(),
                );
            }
            if !create {
                return Err("Open this project's discovery or recovery catalog first.".into());
            }
            while self.workspaces.len() >= 4 {
                if let Some(old) = self.order.pop_front() {
                    self.workspaces.remove(&old);
                    self.cancellation.cancel(&old);
                } else {
                    break;
                }
            }
            self.workspaces
                .insert(project.into(), Workspace::new(target));
            self.order.push_back(project.into());
        }
        let mut workspace = self
            .workspaces
            .remove(project)
            .ok_or("Inspection workspace disappeared")?;
        let current_snapshot = if method == "maker.discovery.gameData" {
            workspace.game_data.as_ref().map(|(id, _)| id.as_str())
        } else {
            Some(workspace.id.as_str())
        };
        if !parameters["snapshotId"].is_null()
            && (parameters["snapshotId"].as_str().is_none()
                || current_snapshot != parameters["snapshotId"].as_str())
        {
            self.workspaces.insert(project.into(), workspace);
            return Err(
                "The inspection catalog changed. Refresh this view before using its selection."
                    .into(),
            );
        }
        let flag = Arc::new(AtomicBool::new(false));
        if let Ok(mut flags) = self.cancellation.flags.lock()
            && let Some(previous) = flags.insert(project.into(), flag.clone())
        {
            previous.store(true, Ordering::Release);
        }
        let started = Instant::now();
        let _scope = crate::operation::Scope::new(flag.clone(), started);
        let restore = (matches!(
            method,
            "maker.discovery.scan"
                | "maker.discovery.ids"
                | "maker.discovery.bindCollection"
                | "maker.recovery.openManaged"
                | "maker.recovery.openNative"
                | "maker.recovery.openIl2Cpp"
                | "maker.recovery.document"
                | "maker.recovery.exploreType"
                | "maker.recovery.disassemble"
                | "maker.recovery.il2CppType"
        ) || method == "maker.discovery.gameData"
            && parameters["snapshotId"].is_null())
        .then(|| workspace.clone());
        let mut checked = |action: &str, params: Value| {
            check(&flag, started)?;
            let result = invoke(action, params)?;
            check(&flag, started)?;
            Ok(result)
        };
        let result = dispatch_workspace(&mut workspace, method, parameters, profile, &mut checked)
            .and_then(|result| {
                check(&flag, started)?;
                Ok(result)
            });
        if result.is_err()
            && let Some(before) = restore
        {
            workspace = before;
        }
        self.workspaces.insert(project.into(), workspace);
        result
    }
}
fn check(flag: &AtomicBool, started: Instant) -> Result<()> {
    if flag.load(Ordering::Acquire) {
        return Err("Inspection was cancelled.".into());
    }
    if started.elapsed().as_secs() >= 180 {
        return Err("Inspection exceeded its three-minute deadline.".into());
    }
    Ok(())
}
fn dispatch_workspace(
    w: &mut Workspace,
    method: &str,
    p: &Value,
    profile: &Value,
    invoke: &mut Invoke<'_>,
) -> Result<Value> {
    let query = s(p, "query");
    let category = p["category"].as_str().unwrap_or("values");
    let words: Vec<_> = query.split_whitespace().map(str::to_lowercase).collect();
    let matches = |text: &str| words.iter().all(|word| text.to_lowercase().contains(word));
    let index = number(p, "index", 0) as usize;
    let offset = number(p, "offset", 0) as usize;
    match method {
        "maker.discovery.gameData" => {
            let category = p["category"].as_str().unwrap_or("all");
            if p["snapshotId"].is_null() {
                let index = GameData::open(Path::new(&w.target))?;
                w.game_data = Some((id(), Arc::new(index)));
            }
            let (snapshot, index) = w
                .game_data
                .as_ref()
                .ok_or("Open the Arma game data catalog first.")?;
            index.search(snapshot, query, category, offset)
        }
        "maker.discovery.scan" => {
            let options = if category == "target" {
                let selected = types(w)?.get(index).ok_or("Select a type first.")?;
                json!({"targetTypeFilter":selected["fullName"],"targetModuleFilter":selected["module"]})
            } else {
                json!({})
            };
            let catalog = crate::discover(Path::new(&w.target), &options)?;
            w.set_catalog(catalog);
            Ok(summary(w))
        }
        "maker.discovery.ids" => {
            if w.catalog.is_none() {
                let catalog =
                    crate::discover(Path::new(&w.target), &json!({"planFieldPaths":false}))?;
                w.set_catalog(catalog);
            }
            Ok(lookup_page(w, query, offset))
        }
        "maker.discovery.search" => {
            if category == "ids" {
                require_catalog(w)?;
                return Ok(lookup_page(w, query, offset));
            }
            let catalog = require_catalog(w)?;
            let rows=match category{"types"=>array(catalog,"types").iter().enumerate().filter(|(_,t)|matches(&format!("{} {}",s(t,"fullName"),s(t,"module")))).map(|(index,t)|json!({"index":index,"fullName":t["fullName"],"module":t["module"],"fields":array(t,"fields").len(),"methods":array(t,"methodSignatures").len()})).collect(),"methods"=>array(catalog,"types").iter().enumerate().flat_map(|(index,t)|array(t,"methodSignatures").iter().map(move|m|(index,t,m))).filter(|(_,t,m)|matches(&format!("{} {} {} {}",s(t,"fullName"),s(t,"module"),signature(m),s(m,"limitation")))).map(|(index,t,m)|json!({"index":index,"fullName":t["fullName"],"module":t["module"],"name":m["name"],"signature":signature(m),"limitation":m["limitation"]})).collect(),"collections"=>collections(catalog).into_iter().enumerate().filter(|(_,c)|matches(s(c,"displayPath"))).map(|(index,c)|json!({"index":index,"displayPath":c["displayPath"],"keys":c["keys"],"valueKind":c["template"]["valueKind"],"objectsOnly":c.get("template").is_none()})).collect(),_=>array(catalog,"candidates").iter().chain(w.bound.iter()).filter(|c|matches(&format!("{} {}",s(c,"displayPath"),s(c,"name")))).cloned().collect()};
            Ok(page(&w.id, rows, offset))
        }
        "maker.discovery.type" => {
            let ty = types(w)?.get(index).ok_or("Select a discovered type.")?;
            Ok(
                json!({"fullName":ty["fullName"],"module":ty["module"],"baseType":ty["baseType"],"fields":array(ty,"fields").len(),"methods":array(ty,"methodSignatures").len(),"properties":array(ty,"properties").len()}),
            )
        }
        "maker.discovery.members" => {
            let ty = types(w)?.get(index).ok_or("Select a discovered type.")?;
            let rows = match category {
                "methods" => array(ty, "methodSignatures")
                    .iter()
                    .map(|m| {
                        let mut text = signature(m);
                        if !s(m, "limitation").is_empty() {
                            text.push_str(&format!(" — {}", s(m, "limitation")));
                        }
                        text
                    })
                    .filter(|t| matches(t))
                    .map(Value::String)
                    .collect(),
                "properties" => array(ty, "properties")
                    .iter()
                    .filter(|v| matches(v.as_str().unwrap_or_default()))
                    .cloned()
                    .collect(),
                _ => array(ty, "fields")
                    .iter()
                    .filter(|f| matches(&format!("{} {}", s(f, "name"), s(f, "fieldType"))))
                    .cloned()
                    .collect(),
            };
            Ok(page(&w.id, rows, offset))
        }
        "maker.discovery.read" => {
            let c = candidate(w, s(p, "candidateId"))?;
            require_attachment(invoke, p)?;
            let read = invoke(
                "managed.read",
                json!({"recipe":c["recipe"],"projectId":p["projectId"]}),
            )?;
            Ok(named_read(&w.lookup, &c["recipe"], read))
        }
        "maker.discovery.collection" => {
            let (collection, key) = select_collection(w, p)?;
            require_attachment(invoke, p)?;
            let recipe = collection_recipe(&collection);
            let response = invoke(
                "managed.collection",
                json!({"projectId":p["projectId"],"recipe":recipe,"offset":offset,"count":if p["fieldOffset"].is_number(){1}else{64},"key":key,"sessionId":p["expectedSessionId"],"fieldOffset":p["fieldOffset"],"expectedKey":p["expectedKey"]}),
            )?;
            if p["fieldOffset"].is_number() {
                if response["sessionId"] != p["expectedSessionId"]
                    || s(&response, "sessionId").is_empty()
                {
                    return Err("The attachment changed. Browse the collection again.".into());
                }
                let item = array(&response, "items")
                    .iter()
                    .find(|i| i["index"].as_u64() == Some(offset as u64))
                    .ok_or("The selected slot is unavailable. Browse the collection again.")?;
                let fields = &item["fields"];
                if fields.is_null() {
                    return Err(item["error"]
                        .as_str()
                        .unwrap_or("The selected slot is empty or unavailable.")
                        .into());
                }
                return Ok(
                    json!({"count":fields["count"],"offset":fields["offset"],"runtimeType":item["runtimeType"],"items":array(fields,"items").iter().map(|f|json!({"name":f["field"]["name"],"declaringType":f["field"]["declaringType"],"fieldType":f["field"]["fieldType"],"enumModule":f["enumModule"],"value":f["value"],"error":f["error"],"meaning":w.lookup.meaning(f,&f["value"])})).collect::<Vec<_>>()}),
                );
            }
            let mut result = response;
            for item in result["items"]
                .as_array_mut()
                .ok_or("The managed collection returned no items.")?
            {
                item["valueMeaning"] = if item["isNull"] == true || !item["error"].is_null() {
                    Value::Null
                } else {
                    w.lookup.meaning(&recipe, &item["value"])
                };
                item["keyMeaning"] = if item["isNull"] == true
                    || !item["error"].is_null()
                    || key.is_null()
                    || key["isString"] == true
                {
                    Value::Null
                } else {
                    w.lookup.meaning(&key["field"], &item["keyValue"])
                };
            }
            Ok(result)
        }
        "maker.discovery.bindCollection" => bind_collection(w, p, invoke),
        "maker.discovery.helper" => {
            let ids = array(p, "candidateIds");
            if ids.is_empty() || ids.len() > 32 {
                return Err("Choose 1–32 distinct reachable values.".into());
            }
            let mut seen = std::collections::HashSet::new();
            let mut selected = Vec::new();
            for value in ids {
                let id = value.as_str().ok_or("Select valid candidate IDs.")?;
                if !seen.insert(id) {
                    return Err("Choose 1–32 distinct reachable values.".into());
                }
                selected.push(candidate(w, id)?.clone());
            }
            invoke(
                "inspection.helper.build",
                json!({"projectId":p["projectId"],"candidates":selected,"className":p["className"]}),
            )
        }
        "maker.discovery.saveHelper" => {
            if p["definition"].is_null() {
                return Err("Provide a helper definition.".into());
            }
            invoke(
                "inspection.helper.build",
                json!({"projectId":p["projectId"],"definition":p["definition"]}),
            )
        }
        "maker.discovery.library" => invoke(
            "inspection.helper.library",
            json!({"projectId":p["projectId"],"catalog":require_catalog(w)?,"displayName":profile["displayName"]}),
        ),
        "maker.recovery.openManaged" => {
            let assembly = managed_recovery::load(Path::new(s(p, "path")))?;
            w.id = id();
            w.document = None;
            let result = json!({"snapshotId":w.id,"module":assembly["module"],"assemblyName":assembly["assemblyName"],"sha256":assembly["sha256"],"types":array(&assembly,"types").len(),"warnings":assembly["warnings"]});
            w.assembly = Some(assembly);
            Ok(result)
        }
        "maker.recovery.managedTypes" => {
            let assembly = w
                .assembly
                .as_ref()
                .ok_or("Open a managed assembly first.")?;
            Ok(page(&w.id,array(assembly,"types").iter().filter(|t|matches(s(t,"fullName"))).map(|t|json!({"metadataToken":t["metadataToken"],"fullName":t["fullName"],"methodCount":array(t,"methods").len()})).collect(),offset))
        }
        "maker.recovery.managedMethods" => {
            let assembly = w
                .assembly
                .as_ref()
                .ok_or("Open a managed assembly first.")?;
            let rows = if category == "allMethods" {
                array(assembly,"types").iter().flat_map(|t|array(t,"methods").iter().map(move|m|(t,m))).filter(|(t,m)|method_matches(s(t,"fullName"),s(m,"displayName"),&words)).map(|(t,m)|json!({"fullName":t["fullName"],"metadataToken":m["metadataToken"],"displayName":m["displayName"],"hasBody":m["hasBody"]})).collect()
            } else {
                let ty = array(assembly, "types")
                    .iter()
                    .find(|t| t["metadataToken"] == p["metadataToken"])
                    .ok_or("Select a recovered type.")?;
                array(ty, "methods")
                    .iter()
                    .filter(|m| matches(s(m, "displayName")))
                    .cloned()
                    .collect()
            };
            Ok(page(&w.id, rows, offset))
        }
        "maker.recovery.document" => {
            let assembly = w
                .assembly
                .as_ref()
                .ok_or("Open a managed assembly first.")?;
            let token = u32::try_from(number(p, "metadataToken", 0))
                .map_err(|_| "Invalid metadata token")?;
            let mut document = managed_recovery::recover(
                assembly,
                token,
                p["language"].as_str().unwrap_or("CSharp"),
                invoke,
            )?;
            store_document(w, &mut document)?;
            Ok(document)
        }
        "maker.recovery.exploreType" => explore_type(w, p),
        "maker.recovery.openNative" => {
            let binary = crate::native_load(Path::new(s(p, "path")))?;
            w.id = id();
            w.document = None;
            let result = json!({"snapshotId":w.id,"module":binary["module"],"sha256":binary["sha256"],"architecture":binary["architecture"],"imageBase":format!("0x{:X}",number(&binary,"imageBase",0)),"entryPointRva":binary["entryPointRva"],"sections":array(&binary,"sections").len(),"functions":array(&binary,"functions").len(),"imports":array(&binary,"imports").len(),"exports":array(&binary,"exports").len(),"strings":array(&binary,"strings").len(),"warnings":binary["warnings"],"unityVersion":detect_unity(Path::new(s(&binary,"path")))});
            w.native = Some(binary);
            Ok(result)
        }
        "maker.recovery.nativeItems" => {
            let binary = w.native.as_ref().ok_or("Open a native binary first.")?;
            let field = match category {
                "sections" | "imports" | "exports" | "strings" => category,
                _ => "functions",
            };
            let rows = array(binary, field)
                .iter()
                .filter(|row| native_matches(row, field, &words))
                .cloned()
                .collect();
            Ok(page(&w.id, rows, offset))
        }
        "maker.recovery.disassemble" => {
            let binary = w.native.as_ref().ok_or("Open a native binary first.")?;
            let mut document = native_recovery::disassemble(
                binary,
                rva(p)?,
                u32::try_from(number(p, "byteCount", 512)).map_err(|_| "Invalid byte count")?,
            )?;
            store_document(w, &mut document)?;
            Ok(document)
        }
        "maker.recovery.nativeDraft" => native_draft(w, p),
        "maker.recovery.openIl2Cpp" => {
            let snapshot = crate::il2cpp::load(
                Path::new(s(p, "path")),
                Path::new(s(p, "metadataPath")),
                s(p, "unityVersion"),
                invoke,
            )?;
            w.id = id();
            w.document = None;
            let result = json!({"snapshotId":w.id,"unityVersion":snapshot["catalog"]["unityVersion"],"metadataVersion":snapshot["catalog"]["metadataVersion"],"types":array(&snapshot["catalog"],"types").len(),"warnings":snapshot["catalog"]["warnings"]});
            w.il2cpp = Some(snapshot);
            Ok(result)
        }
        "maker.recovery.il2CppTypes" => {
            let snapshot = w.il2cpp.as_ref().ok_or("Open IL2CPP metadata first.")?;
            let rows=array(&snapshot["catalog"],"types").iter().filter(|t|matches(s(t,"fullName"))).map(|t|{let image=array(&snapshot["catalog"],"images").iter().find(|i|i["index"]==t["imageIndex"]);json!({"index":t["index"],"fullName":t["fullName"],"imageName":image.map(|i|s(i,"name")).unwrap_or_default()})}).collect();
            Ok(page(&w.id, rows, offset))
        }
        "maker.recovery.il2CppType" => {
            let snapshot = w.il2cpp.as_ref().ok_or("Open IL2CPP metadata first.")?;
            let ty = crate::il2cpp::recover_type(snapshot, index, invoke)?;
            let text = crate::il2cpp::format_type(snapshot, &ty);
            let mut document = json!({"text":text,"type":ty});
            store_document(w, &mut document)?;
            Ok(document)
        }
        "maker.recovery.export" => {
            let (document_id, text) = w
                .document
                .as_ref()
                .ok_or("Recover a document before exporting.")?;
            if p["documentId"].as_str() != Some(document_id) {
                return Err(
                    "The recovered document changed. Recover and review it again before exporting."
                        .into(),
                );
            }
            let path = Path::new(s(p, "path"));
            if !matches!(
                path.extension()
                    .and_then(|s| s.to_str())
                    .map(str::to_ascii_lowercase)
                    .as_deref(),
                Some("cs" | "il" | "asm" | "txt")
            ) {
                return Err("Export recovered documents as .cs, .il, .asm or .txt.".into());
            }
            std::fs::write(path, text).map_err(|e| e.to_string())?;
            Ok(
                json!({"success":true,"message":format!("Exported the selected recovered document to {}",path.display())}),
            )
        }
        _ => Err(format!("Unknown discovery/recovery action: {method}")),
    }
}
fn bind_collection(w: &mut Workspace, p: &Value, invoke: &mut Invoke<'_>) -> Result<Value> {
    let (collection, key) = select_collection(w, p)?;
    if collection.get("template").is_none() {
        return Err(
            "This collection is for object inspection. Select a scalar field to bind a value."
                .into(),
        );
    }
    let index = p["itemIndex"]
        .as_u64()
        .ok_or("Select a current collection item.")?;
    let session = s(p, "expectedSessionId");
    if session.is_empty() || session == "00000000-0000-0000-0000-000000000000" {
        return Err("Browse this collection before binding an item.".into());
    }
    require_attachment(invoke, p)?;
    let page = invoke(
        "managed.collection",
        json!({"projectId":p["projectId"],"recipe":collection["template"]["recipe"],"offset":index,"count":1,"key":key,"sessionId":session}),
    )?;
    if page["sessionId"] != session {
        return Err("The attachment changed. Browse again.".into());
    }
    let item = array(&page, "items")
        .iter()
        .find(|i| i["index"].as_u64() == Some(index))
        .ok_or("That item is no longer available.")?;
    if item["isNull"] == true || !item["error"].is_null() {
        return Err(item["error"]
            .as_str()
            .unwrap_or("The selected item is null.")
            .into());
    }
    if !key.is_null() && p["expectedKey"] != item["keyValue"] {
        return Err("The item at this slot changed. Browse again before binding it.".into());
    }
    let selector = if key.is_null() {
        json!({"kind":"Index","index":index,"key":null,"staticIndex":null})
    } else {
        if item["keyValue"].is_null() {
            return Err("The item key is null.".into());
        }
        let mut key = key;
        key["value"] = item["keyValue"].clone();
        json!({"kind":"Key","index":0,"key":key,"staticIndex":null})
    };
    let mut candidate = collection["template"].clone();
    let recipe = &mut candidate["recipe"];
    let step = recipe["fieldPath"]
        .as_array_mut()
        .ok_or("Invalid collection path")?
        .iter_mut()
        .find(|s| s.get("kind").is_some_and(|k| k != "Field"))
        .ok_or("The collection has no selector")?;
    step["selector"] = selector;
    let read = invoke(
        "managed.read",
        json!({"projectId":p["projectId"],"recipe":recipe}),
    )?;
    if read["sessionId"] != page["sessionId"] {
        return Err("The attachment changed. Browse again.".into());
    }
    let display = path_name(recipe);
    let value = named_read(&w.lookup, recipe, read);
    candidate["id"] = json!(id());
    candidate["displayPath"] = json!(display);
    let name = s(&candidate, "name").chars().take(48).collect::<String>();
    candidate["name"] = json!(format!("{name}_{index}"));
    w.bound.push(candidate.clone());
    Ok(json!({"candidate":candidate,"value":value}))
}
fn explore_type(w: &mut Workspace, p: &Value) -> Result<Value> {
    let assembly = w
        .assembly
        .as_ref()
        .ok_or("Open a managed assembly first.")?;
    let selected = array(assembly, "types")
        .iter()
        .find(|t| t["metadataToken"] == p["metadataToken"])
        .ok_or("Select a recovered type.")?;
    let image = crate::pe::Image::read(Path::new(s(assembly, "path")), crate::native::MAX_FILE)?;
    if image.hash() != s(assembly, "sha256")
        || image.path.file_name().unwrap_or_default().to_string_lossy() != s(assembly, "module")
    {
        return Err(
            "The recovered assembly changed. Open it again before creating a helper.".into(),
        );
    }
    let catalog = crate::discover(Path::new(&w.target), &json!({}))?;
    let modules: Vec<_> = array(&catalog, "assemblies")
        .iter()
        .filter(|a| s(a, "module").eq_ignore_ascii_case(s(assembly, "module")))
        .collect();
    if modules.len() != 1 {
        return Err("A unique identical game module is required before creating a helper.".into());
    }
    let module = modules[0];
    if crate::pe::Image::read(Path::new(s(module, "path")), crate::native::MAX_FILE)?.hash()
        != s(assembly, "sha256")
    {
        return Err("The selected game's module differs from the recovered assembly.".into());
    }
    let catalog = crate::discover(
        Path::new(&w.target),
        &json!({"targetTypeFilter":selected["fullName"],"targetModuleFilter":module["module"]}),
    )?;
    w.set_catalog(catalog);
    Ok(summary(w))
}
fn native_draft(w: &Workspace, p: &Value) -> Result<Value> {
    let binary = w.native.as_ref().ok_or("Open a native binary first.")?;
    crate::native_recovery::resolve_module(Path::new(&w.target), binary)?;
    let kind = p["valueKind"].as_str().unwrap_or("Int32");
    let width = match kind {
        "Int8" | "UInt8" => 1,
        "Int16" | "UInt16" => 2,
        "Int32" | "UInt32" | "Float32" => 4,
        "Int64" | "UInt64" | "Float64" => 8,
        _ => return Err("Select a numeric value type.".into()),
    };
    let name = p["name"].as_str().unwrap_or("Recovered value");
    if name.trim().is_empty()
        || name.encode_utf16().count() > 100
        || name.chars().any(char::is_control)
    {
        return Err("Choose a named Watch or Set-value control with a numeric type.".into());
    }
    let writable = p["writable"].as_bool().unwrap_or(false);
    let rva = rva(p)?;
    native_recovery::data(binary, rva, width, writable)?;
    let value = p["value"].as_str().unwrap_or("0");
    if writable {
        validate_value(kind, value)?;
    }
    Ok(
        json!({"id":id(),"name":name,"kind":if writable{"Button"}else{"Watch"},"valueKind":kind,"value":value,"recipe":{"kind":"ModuleOffset","module":binary["module"],"offset":rva,"address":0,"pointerOffsets":[],"sessionId":null},"script":"","offScript":"","enabled":true,"description":"","hotkey":""}),
    )
}
fn validate_value(kind: &str, value: &str) -> Result<()> {
    let valid = match kind {
        "Int8" => value.parse::<i8>().is_ok(),
        "UInt8" => value.parse::<u8>().is_ok(),
        "Int16" => value.parse::<i16>().is_ok(),
        "UInt16" => value.parse::<u16>().is_ok(),
        "Int32" => value.parse::<i32>().is_ok(),
        "UInt32" => value.parse::<u32>().is_ok(),
        "Int64" => value.parse::<i64>().is_ok(),
        "UInt64" => value.parse::<u64>().is_ok(),
        "Float32" => value.parse::<f32>().is_ok_and(f32::is_finite),
        "Float64" => value.parse::<f64>().is_ok_and(f64::is_finite),
        _ => false,
    };
    if valid {
        Ok(())
    } else {
        Err("The value is outside its selected numeric type.".into())
    }
}
fn select_collection(w: &Workspace, p: &Value) -> Result<(Value, Value)> {
    let collection = collections(require_catalog(w)?)
        .get(number(p, "index", 0) as usize)
        .cloned()
        .cloned()
        .ok_or("Select a collection.")?;
    let key = if let Some(index) = p["keyIndex"].as_u64() {
        array(&collection, "keys")
            .get(index as usize)
            .cloned()
            .ok_or("Select an available key.")?
    } else {
        Value::Null
    };
    Ok((collection, key))
}
fn collection_recipe(c: &Value) -> Value {
    if c.get("template").is_some() {
        c["template"]["recipe"].clone()
    } else {
        c["recipe"].clone()
    }
}
fn require_attachment(invoke: &mut Invoke<'_>, p: &Value) -> Result<()> {
    let status = invoke(
        "inspection.requireAttachment",
        json!({"projectId":p["projectId"]}),
    )?;
    if status.get("success").is_some_and(|s| s == false) {
        return Err(
            "Attach this project to its current game process before inspecting live values.".into(),
        );
    }
    Ok(())
}
fn named_read(lookup: &ValueLookup, recipe: &Value, mut read: Value) -> Value {
    read["meaning"] = lookup.meaning(recipe, &read["value"]);
    read
}
fn path_name(recipe: &Value) -> String {
    let mut text = format!("{}.{}", s(recipe, "typeName"), s(recipe, "staticField"));
    for step in array(recipe, "fieldPath") {
        if step.get("kind").is_none() || step["kind"] == "Field" {
            text.push_str(&format!(".{}", s(step, "name")));
        } else if step["selector"].is_null() {
            text.push_str("[choose item]");
        } else if step["selector"]["kind"] == "Key" {
            text.push_str(&format!(
                "[{}={}]",
                s(&step["selector"]["key"]["field"], "name"),
                crate::dotnet_json(&step["selector"]["key"]["value"])
            ));
        } else {
            text.push_str(&format!("[{}]", step["selector"]["index"]));
        }
    }
    text
}
fn candidate<'a>(w: &'a Workspace, id: &str) -> Result<&'a Value> {
    array(require_catalog(w)?, "candidates")
        .iter()
        .chain(w.bound.iter())
        .find(|c| s(c, "id") == id)
        .ok_or_else(|| "Select a discovered reachable value.".into())
}
fn require_catalog(w: &Workspace) -> Result<&Value> {
    w.catalog
        .as_ref()
        .ok_or_else(|| "Discover game API first.".into())
}
fn types(w: &Workspace) -> Result<&[Value]> {
    Ok(array(require_catalog(w)?, "types"))
}
fn collections(c: &Value) -> Vec<&Value> {
    array(c, "collections")
        .iter()
        .chain(array(c, "objectCollections"))
        .collect()
}
fn summary(w: &Workspace) -> Value {
    let c = w.catalog.as_ref().unwrap_or(&Value::Null);
    json!({"snapshotId":w.id,"assemblies":c["assemblies"],"types":array(c,"types").len(),"values":array(c,"candidates").len(),"collections":array(c,"collections").len()+array(c,"objectCollections").len(),"warnings":c["warnings"],"truncated":c["truncated"]})
}
fn lookup_page(w: &Workspace, query: &str, offset: usize) -> Value {
    let entries = w.lookup.search(query);
    let offset = if offset >= entries.len() {
        entries.len().saturating_sub(1) / 100 * 100
    } else {
        offset
    };
    let c = w.catalog.as_ref().unwrap_or(&Value::Null);
    json!({"snapshotId":w.id,"offset":offset,"total":entries.len(),"items":entries.into_iter().skip(offset).take(100).collect::<Vec<_>>(),"warnings":c["warnings"],"truncated":c["truncated"]})
}
fn page(id: &str, rows: Vec<Value>, offset: usize) -> Value {
    let offset = offset.min(rows.len().saturating_sub(1));
    json!({"snapshotId":id,"offset":offset,"total":rows.len(),"items":rows.into_iter().skip(offset).take(100).collect::<Vec<_>>()})
}
fn store_document(w: &mut Workspace, document: &mut Value) -> Result<()> {
    let text = document["text"]
        .as_str()
        .ok_or("Recovery produced no document.")?;
    let document_id = id();
    w.document = Some((document_id.clone(), text.into()));
    document["documentId"] = json!(document_id);
    Ok(())
}
fn signature(m: &Value) -> String {
    let args = array(m, "parameterTypes")
        .iter()
        .enumerate()
        .map(|(i, t)| {
            let name = array(m, "parameterNames")
                .get(i)
                .and_then(Value::as_str)
                .unwrap_or_default();
            format!(
                "{}{}{}",
                t.as_str().unwrap_or_default(),
                if name.is_empty() { "" } else { " " },
                name
            )
        })
        .collect::<Vec<_>>()
        .join(", ");
    format!(
        "{}{} {}({args})",
        if m["isStatic"] == true { "static " } else { "" },
        s(m, "returnType"),
        s(m, "name")
    )
}
fn method_matches(owner: &str, signature: &str, words: &[String]) -> bool {
    let owner = owner.to_lowercase();
    let signature = signature.to_lowercase();
    words.iter().all(|word| {
        owner.contains(word)
            || signature.contains(word)
            || word.match_indices('.').any(|(i, _)| {
                i > 0 && owner.ends_with(&word[..i]) && signature.starts_with(&word[i + 1..])
            })
    })
}
fn native_matches(row: &Value, category: &str, words: &[String]) -> bool {
    let rva = number(
        row,
        if category == "imports" {
            "iatRva"
        } else {
            "rva"
        },
        0,
    );
    let description = match category {
        "sections" => format!(
            "{} {} {} {} readable:{} writable:{} executable:{}",
            s(row, "name"),
            row["virtualSize"],
            row["rawOffset"],
            row["rawSize"],
            row["readable"],
            row["writable"],
            row["executable"]
        ),
        "imports" => format!("{} {}", s(row, "module"), s(row, "name")),
        "exports" => format!(
            "{} #{} {}",
            s(row, "name"),
            row["ordinal"],
            s(row, "forwarder")
        ),
        "strings" => format!("{} {}", s(row, "encoding"), s(row, "text")),
        _ => format!("{} {} {}", s(row, "name"), s(row, "source"), row["size"]),
    };
    let text = format!("{rva} {description}").to_lowercase();
    words.iter().all(|word| {
        if let Some(hex) = word
            .strip_prefix("0x")
            .and_then(|v| u32::from_str_radix(v, 16).ok())
        {
            if u64::from(hex) == rva {
                return true;
            }
            if category != "strings" {
                return false;
            }
        }
        text.contains(word)
    })
}
fn detect_unity(path: &Path) -> String {
    let Some(parent) = path.parent() else {
        return String::new();
    };
    let Ok(entries) = std::fs::read_dir(parent) else {
        return String::new();
    };
    for e in entries
        .filter_map(std::result::Result::ok)
        .filter(|e| e.file_name().to_string_lossy().ends_with("_Data"))
        .take(128)
    {
        let file = e.path().join("globalgamemanagers");
        if let Ok(mut file) = std::fs::File::open(file) {
            use std::io::Read;
            let mut b = [0u8; 256];
            if let Ok(count) = file.read(&mut b) {
                for start in [0x14, 0x30] {
                    if start >= count {
                        continue;
                    }
                    if let Some(end) = b[start..count].iter().position(|b| *b == 0)
                        && let Ok(value) = std::str::from_utf8(&b[start..start + end])
                        && crate::il2cpp::valid_version(value)
                    {
                        return value.into();
                    }
                }
            }
        }
    }
    String::new()
}
fn rva(p: &Value) -> Result<u32> {
    let value = s(p, "rva").trim();
    let value = if let Some(value) = value
        .strip_prefix("0x")
        .or_else(|| value.strip_prefix("0X"))
    {
        u32::from_str_radix(value, 16)
    } else {
        value.parse()
    };
    value.map_err(|_| "Enter an RVA in decimal or 0x hexadecimal.".into())
}
fn id() -> String {
    Uuid::new_v4().to_string()
}
fn number(v: &Value, k: &str, default: u64) -> u64 {
    v[k].as_u64().unwrap_or(default)
}
fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v[k].as_str().unwrap_or_default()
}
fn array<'a>(v: &'a Value, k: &str) -> &'a [Value] {
    v[k].as_array().map(Vec::as_slice).unwrap_or_default()
}
