mod views;
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    time::{Duration, Instant},
};
use studio_core::{Bridge, label};

#[derive(Clone)]
enum Request {
    Library,
    Open(String),
    Status,
    GameWindow,
    Attach,
    Detach(Option<String>),
    Action(String),
    Stop,
    Launch,
}
struct Pending {
    id: u64,
    request: Request,
    epoch: u64,
}

pub struct TrainerState {
    pub trainer: Option<Value>,
    pub status: Value,
    pub overlay_open: bool,
    pub game_window: Value,
    pub game_window_updated: Option<Instant>,
    library: Vec<Value>,
    warnings: Vec<String>,
    search: String,
    control_search: String,
    inputs: HashMap<String, HashMap<String, String>>,
    values: HashMap<String, String>,
    pending: Vec<Pending>,
    epoch: u64,
    initialized: bool,
    last_status: Instant,
    process_index: usize,
    error: Option<String>,
    notice: Option<String>,
    logs: VecDeque<String>,
    busy_controls: HashSet<String>,
    running_only: bool,
    seen_logs: HashSet<(String, u64)>,
}
impl Default for TrainerState {
    fn default() -> Self {
        Self {
            trainer: None,
            status: Value::Null,
            overlay_open: false,
            game_window: Value::Null,
            game_window_updated: None,
            library: vec![],
            warnings: vec![],
            search: String::new(),
            control_search: String::new(),
            inputs: HashMap::new(),
            values: HashMap::new(),
            pending: vec![],
            epoch: 0,
            initialized: false,
            last_status: Instant::now() - Duration::from_secs(3),
            process_index: 0,
            error: None,
            notice: None,
            logs: VecDeque::new(),
            busy_controls: HashSet::new(),
            running_only: false,
            seen_logs: HashSet::new(),
        }
    }
}
impl TrainerState {
    fn request(&mut self, bridge: &mut Bridge, method: &str, params: Value, request: Request) {
        let id = bridge.request(method, params);
        self.pending.push(Pending {
            id,
            request,
            epoch: self.epoch,
        });
    }
    pub fn refresh(&mut self, bridge: &mut Bridge) {
        if !self
            .pending
            .iter()
            .any(|p| matches!(p.request, Request::Library))
        {
            self.request(bridge, "launcher.library", json!({}), Request::Library);
        }
    }
    pub fn selected_name(&self) -> String {
        self.trainer
            .as_ref()
            .map(|t| label(t, "name"))
            .unwrap_or_else(|| "Choose a trainer".into())
    }
    pub fn attached(&self) -> bool {
        self.status["memory"]["attached"].as_bool() == Some(true)
            && self
                .trainer
                .as_ref()
                .is_some_and(|t| t["id"] == self.status["trainerId"])
    }
    pub fn busy(&self) -> bool {
        self.pending.iter().any(|p| {
            !matches!(
                p.request,
                Request::Library | Request::Status | Request::GameWindow
            )
        })
    }
    fn log(&mut self, text: String) {
        if self.logs.back() != Some(&text) {
            self.logs.push_back(text);
        }
        while self.logs.len() > 160 {
            self.logs.pop_front();
        }
    }
    fn script_log(&mut self, entry: &Value) {
        if self
            .trainer
            .as_ref()
            .is_none_or(|trainer| trainer["id"] != entry["trainerId"])
        {
            return;
        }
        let generation = entry["generation"].as_u64().unwrap_or(0);
        if generation < self.status["scriptGeneration"].as_u64().unwrap_or(0) {
            return;
        }
        if self.seen_logs.insert((
            label(entry, "runId"),
            entry["sequence"].as_u64().unwrap_or(0),
        )) {
            self.log(label(entry, "message"));
        }
    }
    fn transitioning(&self) -> bool {
        self.pending
            .iter()
            .any(|pending| matches!(pending.request, Request::Attach | Request::Detach(_)))
    }
    pub fn poll(&mut self, bridge: &mut Bridge) {
        if !self.initialized && bridge.is_connected() {
            self.initialized = true;
            self.refresh(bridge);
        }
        for event in bridge.events() {
            match event.name.as_str() {
                "disconnected" | "launcher.detached" | "session.exited" => {
                    if !self.transitioning() {
                        self.epoch += 1;
                    }
                    self.status = Value::Null;
                    self.game_window = Value::Null;
                    self.game_window_updated = None;
                    self.busy_controls.clear();
                    if event.name == "disconnected" {
                        self.error =
                            Some(event.data.as_str().unwrap_or("Runtime disconnected").into());
                    }
                }
                "launcher.scriptLog" => self.script_log(&event.data),
                "launcher.log" | "launcher.notice" => {
                    let message = label(&event.data, "message");
                    if !message.is_empty() {
                        self.log(message);
                    }
                }
                "diagnostic" => self.log(event.data.as_str().unwrap_or_default().to_owned()),
                _ => {}
            }
        }
        let pending = std::mem::take(&mut self.pending);
        for item in pending {
            let Some(reply) = bridge.take_reply(item.id) else {
                self.pending.push(item);
                continue;
            };
            if !matches!(item.request, Request::Library) && item.epoch != self.epoch {
                continue;
            }
            if let Request::Action(control) = &item.request {
                self.busy_controls.remove(control);
            }
            match reply {
                Err(error) => {
                    self.error = Some(error.clone());
                    self.log(error);
                }
                Ok(value) => match item.request {
                    Request::Library => {
                        self.library = value["trainers"].as_array().cloned().unwrap_or_default();
                        self.warnings = value["warnings"]
                            .as_array()
                            .map(|list| {
                                list.iter()
                                    .filter_map(Value::as_str)
                                    .map(str::to_owned)
                                    .collect()
                            })
                            .unwrap_or_default();
                    }
                    Request::Open(id) => {
                        if value["id"].as_str() == Some(&id) {
                            let changed = self.trainer.as_ref().is_none_or(|trainer| {
                                trainer["id"] != value["id"]
                                    || trainer["controls"] != value["controls"]
                            });
                            self.trainer = Some(value);
                            if changed {
                                self.process_index = 0;
                                self.control_search.clear();
                                self.inputs.clear();
                                self.values.clear();
                                self.seen_logs.clear();
                                self.logs.clear();
                            }
                            self.error = None;
                        }
                    }
                    Request::Status | Request::Attach => {
                        self.status = value;
                        if let Some(logs) = self.status["scriptLogs"].as_array().cloned() {
                            for log in logs {
                                self.script_log(&log);
                            }
                        }
                    }
                    Request::GameWindow => {
                        self.game_window = value;
                        self.game_window_updated = Some(Instant::now());
                    }
                    Request::Detach(next) => {
                        self.status = Value::Null;
                        self.game_window = Value::Null;
                        self.notice=Some("Detached. Repeating controls stopped; earlier one-shot changes may remain.".into());
                        if let Some(id) = next {
                            self.request(
                                bridge,
                                "launcher.open",
                                json!({"id":id}),
                                Request::Open(id),
                            );
                        }
                    }
                    Request::Action(_) => {
                        self.last_status = Instant::now() - Duration::from_secs(2);
                        self.notice = Some("Action sent. Status comes from the runtime.".into());
                    }
                    Request::Stop => {
                        self.notice = Some("Script stop requested.".into());
                        self.last_status = Instant::now() - Duration::from_secs(2);
                    }
                    Request::Launch => {
                        self.notice =
                            Some("Game launch requested. Attach when it is ready.".into());
                        self.refresh(bridge);
                        if let Some(trainer) = &self.trainer {
                            let id = label(trainer, "id");
                            self.request(
                                bridge,
                                "launcher.open",
                                json!({"id":id}),
                                Request::Open(id),
                            );
                        }
                    }
                },
            }
        }
        if bridge.is_connected()
            && self.trainer.is_some()
            && !self.transitioning()
            && self.last_status.elapsed() > Duration::from_millis(650)
        {
            self.last_status = Instant::now();
            if !self
                .pending
                .iter()
                .any(|p| matches!(p.request, Request::Status))
            {
                self.request(bridge, "launcher.status", json!({}), Request::Status);
            }
            if self.overlay_open
                && self.attached()
                && !self
                    .pending
                    .iter()
                    .any(|p| matches!(p.request, Request::GameWindow))
            {
                self.request(
                    bridge,
                    "launcher.gameWindow",
                    json!({}),
                    Request::GameWindow,
                );
            }
        }
    }
    pub fn open(&mut self, bridge: &mut Bridge, id: String) {
        if self.busy() {
            return;
        }
        let attached = self.attached();
        self.epoch += 1;
        self.error = None;
        self.notice = None;
        self.trainer = None;
        self.status = Value::Null;
        self.game_window = Value::Null;
        self.game_window_updated = None;
        self.busy_controls.clear();
        if attached {
            self.request(
                bridge,
                "launcher.detach",
                json!({}),
                Request::Detach(Some(id)),
            );
        } else {
            self.request(bridge, "launcher.open", json!({"id":id}), Request::Open(id));
        }
    }
    pub fn detach(&mut self, bridge: &mut Bridge) {
        if !self.transitioning() {
            self.epoch += 1;
            self.status = Value::Null;
            self.game_window = Value::Null;
            self.game_window_updated = None;
            self.request(bridge, "launcher.detach", json!({}), Request::Detach(None));
        }
    }
    pub fn pause(&mut self, bridge: &mut Bridge) {
        self.request(bridge, "launcher.stopScript", json!({}), Request::Stop);
    }
    pub fn hotkey_bindings(&self) -> Vec<(String, String)> {
        if !self.attached() {
            return vec![];
        }
        self.trainer
            .as_ref()
            .and_then(|t| t["controls"].as_array())
            .map(|list| {
                list.iter()
                    .filter_map(|control| {
                        let hotkey = label(control, "hotkey");
                        (!hotkey.trim().is_empty()).then(|| (label(control, "id"), hotkey))
                    })
                    .collect()
            })
            .unwrap_or_default()
    }
    pub fn activate_hotkey(&mut self, bridge: &mut Bridge, control_id: &str) {
        if let Some(control) = self
            .trainer
            .as_ref()
            .and_then(|t| t["controls"].as_array())
            .and_then(|controls| {
                controls
                    .iter()
                    .find(|c| c["id"].as_str() == Some(control_id))
            })
            .cloned()
        {
            self.activate(bridge, &control);
        }
    }
    fn control_state(&self, id: &str) -> Value {
        self.status["controls"]
            .as_array()
            .and_then(|states| {
                states
                    .iter()
                    .find(|state| state["controlId"].as_str() == Some(id))
            })
            .cloned()
            .unwrap_or(Value::Null)
    }
    fn compatible(&self, control: &Value) -> bool {
        self.trainer.as_ref().is_some_and(|trainer| {
            trainer["buildMatches"].as_bool() == Some(true)
                || trainer["compatibleControlIds"]
                    .as_array()
                    .is_some_and(|ids| ids.contains(&control["id"]))
        })
    }
    fn activate(&mut self, bridge: &mut Bridge, control: &Value) {
        let id = label(control, "id");
        if !self.attached() || self.busy_controls.contains(&id) || !self.compatible(control) {
            return;
        }
        let state = self.control_state(&id);
        let enabled = state["enabled"].as_bool().unwrap_or(false);
        let trainer_id = label(self.trainer.as_ref().unwrap(), "id");
        let (method, parameters) = activation_request(
            &trainer_id,
            control,
            enabled,
            self.inputs.get(&id).cloned().unwrap_or_default(),
            self.values.get(&id).map(String::as_str),
        );
        self.busy_controls.insert(id.clone());
        self.error = None;
        self.request(bridge, method, parameters, Request::Action(id));
    }
}

/// The same typed payload construction is used by the UI, shortcuts and fixture smoke test.
pub fn activation_request(
    trainer_id: &str,
    control: &Value,
    enabled: bool,
    mut inputs: HashMap<String, String>,
    slider_value: Option<&str>,
) -> (&'static str, Value) {
    let kind = label(control, "kind");
    let mut parameters = json!({"id":trainer_id,"controlId":control["id"]});
    if matches!(kind.as_str(), "Toggle" | "Watch") && enabled {
        return ("launcher.disable", parameters);
    }
    if kind == "Slider" {
        parameters["value"] = json!(
            slider_value
                .map(str::to_owned)
                .unwrap_or_else(|| label(control, "value"))
        );
    }
    if matches!(kind.as_str(), "Script" | "ScriptToggle") {
        if let Some(definitions) = control["parameters"].as_array() {
            for input in definitions {
                inputs
                    .entry(label(input, "key"))
                    .or_insert_with(|| label(input, "defaultValue"));
            }
        }
        parameters["inputs"] = json!(inputs);
    }
    if kind == "ScriptToggle" {
        parameters["enabled"] = json!(!enabled);
    }
    ("launcher.activate", parameters)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn attached_requires_matching_trainer_identity() {
        let mut state = TrainerState {
            trainer: Some(json!({"id":"A"})),
            status: json!({"trainerId":"B","memory":{"attached":true}}),
            ..Default::default()
        };
        assert!(!state.attached());
        state.status["trainerId"] = json!("A");
        assert!(state.attached());
    }
    #[test]
    fn changed_build_only_enables_revalidatable_controls() {
        let state = TrainerState {
            trainer: Some(json!({"buildMatches":false,"compatibleControlIds":["safe"]})),
            ..Default::default()
        };
        assert!(state.compatible(&json!({"id":"safe"})));
        assert!(!state.compatible(&json!({"id":"unknown"})));
    }
    #[test]
    fn activation_payload_obeys_launcher_contract() {
        for kind in [
            "Button",
            "Toggle",
            "Watch",
            "Slider",
            "Script",
            "ScriptToggle",
        ] {
            let control = json!({"id":"control","kind":kind,"value":"25","parameters":[{"key":"amount","defaultValue":"8"}]});
            let (method, params) =
                activation_request("trainer", &control, false, HashMap::new(), Some("42"));
            assert_eq!(method, "launcher.activate");
            assert_eq!(params.get("value").is_some(), kind == "Slider");
            assert_eq!(params.get("enabled").is_some(), kind == "ScriptToggle");
            assert_eq!(
                params.get("inputs").is_some(),
                matches!(kind, "Script" | "ScriptToggle")
            );
            if kind == "Slider" {
                assert_eq!(params["value"], "42");
            }
            if kind == "Script" {
                assert_eq!(params["inputs"]["amount"], "8");
            }
        }
        let (method, params) = activation_request(
            "trainer",
            &json!({"id":"control","kind":"Toggle"}),
            true,
            HashMap::new(),
            None,
        );
        assert_eq!(method, "launcher.disable");
        assert_eq!(params.as_object().unwrap().len(), 2);
    }
}
