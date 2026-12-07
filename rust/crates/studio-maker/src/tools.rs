use crate::contracts::{array, debug_params, memory_params, text};
use crate::{ACCENT, MUTED, MakerState, ResultKind, card, choice, field, result_ui};
use egui::{RichText, Ui};
use serde_json::{Value, json};
use studio_core::Bridge;

pub(crate) struct MemoryTool {
    value_kind: String,
    comparison: String,
    value: String,
    start: String,
    end: String,
    module: String,
    address: String,
    selected_session: String,
    writable: bool,
    aligned: bool,
    pub offset: usize,
    pub results: Value,
    pub detail: Value,
    pub progress: Value,
    pub needs_results: bool,
    pub search_id: String,
    pub pointer_result: Value,
    pub recipe: Value,
    depth: i32,
    max_offset: i32,
    budget: i32,
}
impl Default for MemoryTool {
    fn default() -> Self {
        Self {
            value_kind: "Int32".into(),
            comparison: "Exact".into(),
            value: "100".into(),
            start: String::new(),
            end: String::new(),
            module: String::new(),
            address: String::new(),
            selected_session: String::new(),
            writable: true,
            aligned: true,
            offset: 0,
            results: Value::Null,
            detail: Value::Null,
            progress: Value::Null,
            needs_results: false,
            search_id: String::new(),
            pointer_result: Value::Null,
            recipe: Value::Null,
            depth: 3,
            max_offset: 2048,
            budget: 128,
        }
    }
}
impl MemoryTool {
    pub fn invalidate(&mut self) {
        self.results = Value::Null;
        self.detail = Value::Null;
        self.progress = Value::Null;
        self.needs_results = false;
        self.search_id.clear();
        self.pointer_result = Value::Null;
        self.address.clear();
        self.selected_session.clear();
        self.recipe = Value::Null;
    }
    pub fn accepts(&self, status: &Value, result: &Value) -> bool {
        result["sessionId"].is_null() || result["sessionId"] == status["memory"]["sessionId"]
    }
}

pub(crate) struct DebuggerTool {
    pub status: Value,
    pub frame_id: i64,
    thread_id: i64,
    expression: String,
    path: String,
    line: i32,
    source_checksum: Value,
    method_filter: String,
}
impl Default for DebuggerTool {
    fn default() -> Self {
        Self {
            status: Value::Null,
            frame_id: 0,
            thread_id: 0,
            expression: String::new(),
            path: String::new(),
            line: 1,
            source_checksum: Value::Null,
            method_filter: String::new(),
        }
    }
}

pub(crate) struct DiscoveryTool {
    pub snapshot: String,
    pub result: Value,
    query: String,
    category: String,
    offset: usize,
}
impl Default for DiscoveryTool {
    fn default() -> Self {
        Self {
            snapshot: String::new(),
            result: Value::Null,
            query: String::new(),
            category: "values".into(),
            offset: 0,
        }
    }
}
pub(crate) struct RecoveryTool {
    pub snapshot: String,
    pub result: Value,
    pub document_id: String,
    path: String,
    metadata: String,
    unity: String,
    kind: String,
    query: String,
    category: String,
    offset: usize,
    language: String,
    rva: String,
    token: i64,
}
impl Default for RecoveryTool {
    fn default() -> Self {
        Self {
            snapshot: String::new(),
            result: Value::Null,
            document_id: String::new(),
            path: String::new(),
            metadata: String::new(),
            unity: String::new(),
            kind: "Managed".into(),
            query: String::new(),
            category: "functions".into(),
            offset: 0,
            language: "CSharp".into(),
            rva: "0x0".into(),
            token: 0,
        }
    }
}

impl MakerState {
    pub(crate) fn memory_request(
        &mut self,
        bridge: &mut Bridge,
        method: &str,
        extra: Value,
        kind: ResultKind,
    ) {
        match memory_params(&self.project_id, &self.status, extra) {
            Ok(params) => self.send(bridge, method, params, kind),
            Err(error) => self.fail(error),
        }
    }
    pub(crate) fn memory_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.label(
            RichText::new(
                "Find values, refine changes, and promote verified addresses into controls.",
            )
            .color(MUTED),
        );
        if !self.attached() {
            ui.label(
                RichText::new("Attach this project's game using the header to scan memory.")
                    .color(ACCENT),
            );
        }
        card(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                choice(
                    ui,
                    "Type",
                    &mut self.memory.value_kind,
                    &[
                        "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
                        "Float32", "Float64",
                    ],
                );
                choice(
                    ui,
                    "Comparison",
                    &mut self.memory.comparison,
                    &[
                        "Exact",
                        "Unknown",
                        "Changed",
                        "Unchanged",
                        "Increased",
                        "Decreased",
                        "GreaterThan",
                        "LessThan",
                    ],
                );
                ui.label("Value");
                ui.add(crate::input(&mut self.memory.value).desired_width(160.0));
            });
            egui::CollapsingHeader::new("Scan range & filters").show(ui, |ui| {
                field(ui, "Start address", &mut self.memory.start);
                field(ui, "End address", &mut self.memory.end);
                field(ui, "Module path", &mut self.memory.module);
                ui.horizontal(|ui| {
                    ui.checkbox(&mut self.memory.aligned, "Aligned");
                    ui.checkbox(&mut self.memory.writable, "Writable memory only");
                    if ui
                        .add_enabled(self.attached(), egui::Button::new("List modules"))
                        .clicked()
                    {
                        self.memory_request(
                            bridge,
                            "maker.memory.modules",
                            json!({}),
                            ResultKind::Memory,
                        );
                    }
                });
            });
            ui.horizontal_wrapped(|ui| {
                if ui.add_enabled(self.attached(),egui::Button::new("First scan")).clicked() {
                    self.memory.offset=0;
                    self.memory_request(bridge,"maker.memory.scan",json!({"valueKind":self.memory.value_kind,"comparison":self.memory.comparison,"value":self.memory.value,"startAddress":self.memory.start,"endAddress":self.memory.end,"aligned":self.memory.aligned,"writableOnly":self.memory.writable,"modulePath":self.memory.module}),ResultKind::Memory);
                }
                if ui.add_enabled(self.attached() && self.memory.results["scanId"].is_string(),egui::Button::new("Refine scan")).clicked() {self.memory.offset=0;self.memory_request(bridge,"maker.memory.refine",json!({"comparison":self.memory.comparison,"value":self.memory.value}),ResultKind::Memory);}
                if ui.add_enabled(self.attached(),egui::Button::new("Cancel scan")).clicked() {self.memory_request(bridge,"maker.memory.cancel",json!({}),ResultKind::Memory);}
                if ui.add_enabled(self.attached(),egui::Button::new("Refresh results")).clicked() {self.memory_request(bridge,"maker.memory.results",json!({"offset":self.memory.offset}),ResultKind::Memory);}
            });
            if !self.memory.progress.is_null() {
                ui.label(format!(
                    "{} · {} matches · {} bytes scanned",
                    text(&self.memory.progress, "state"),
                    text(&self.memory.progress, "resultCount"),
                    text(&self.memory.progress, "bytesScanned")
                ));
            }
        });
        ui.add_space(12.0);
        card(ui, |ui| {
            ui.horizontal(|ui| {
                ui.strong(format!("Results · {}", text(&self.memory.results, "total")));
                if self.memory.results["truncated"] == true {
                    ui.label("Result limit reached");
                }
                if self.memory.results["running"] == true {
                    ui.spinner();
                }
                if ui
                    .add_enabled(self.memory.offset > 0, egui::Button::new("Previous"))
                    .clicked()
                {
                    self.memory.offset = self.memory.offset.saturating_sub(100);
                    self.memory.needs_results = true;
                }
                if ui
                    .add_enabled(
                        self.memory.results["total"].as_u64().unwrap_or(0)
                            > (self.memory.offset + 100) as u64,
                        egui::Button::new("Next"),
                    )
                    .clicked()
                {
                    self.memory.offset += 100;
                    self.memory.needs_results = true;
                }
            });
            egui::ScrollArea::vertical()
                .id_salt("memory_results")
                .max_height(260.0)
                .show(ui, |ui| {
                    egui::Grid::new("memory_grid")
                        .striped(true)
                        .min_col_width(120.0)
                        .show(ui, |ui| {
                            ui.strong("Address");
                            ui.strong("Value");
                            ui.strong("Type");
                            ui.end_row();
                            for item in array(&self.memory.results["items"]) {
                                let address = text(&item, "address");
                                if ui
                                    .selectable_label(
                                        self.memory.address == address,
                                        RichText::new(&address).monospace(),
                                    )
                                    .clicked()
                                {
                                    self.memory.address = address;
                                    self.memory.value = text(&item, "value");
                                    self.memory.value_kind = text(&item, "valueKind");
                                    self.memory.selected_session =
                                        text(&self.memory.results, "sessionId");
                                    self.memory.recipe = Value::Null;
                                }
                                ui.label(text(&item, "value"));
                                ui.label(text(&item, "valueKind"));
                                ui.end_row();
                            }
                        });
                });
            ui.separator();
            if field(ui, "Selected address", &mut self.memory.address) {
                self.memory.selected_session = text(&self.status["memory"], "sessionId");
                self.memory.recipe = Value::Null;
            }
            let current = self.attached()
                && !self.memory.address.trim().is_empty()
                && self.memory.selected_session == text(&self.status["memory"], "sessionId");
            ui.horizontal_wrapped(|ui| {
                for (label,method) in [("Read value","maker.memory.read"),("Write value","maker.memory.write"),("Verify module recipe","maker.memory.moduleRecipe")] {
                    if ui.add_enabled(current,egui::Button::new(label)).clicked() {self.memory_request(bridge,method,json!({"address":self.memory.address,"value":self.memory.value,"valueKind":self.memory.value_kind}),ResultKind::Memory);}
                }
                if ui.add_enabled(current && !self.control_dirty,egui::Button::new("Create control draft")).clicked() {
                    let mut p=json!({"address":self.memory.address,"valueKind":self.memory.value_kind});
                    if self.memory.recipe.is_object() {p["recipe"]=self.memory.recipe.clone();}
                    self.memory_request(bridge,"maker.memory.promote",p,ResultKind::MemoryPromote);
                }
            });
            ui.label(RichText::new("Writes use the value at the top of this page. Attachment changes clear all selected addresses.").small().color(MUTED));
            result_ui(ui, &self.memory.detail);
        });
        ui.add_space(12.0);
        egui::CollapsingHeader::new("Pointer search").show(ui,|ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label("Depth");ui.add(egui::DragValue::new(&mut self.memory.depth).range(1..=8));
                ui.label("Max offset");ui.add(egui::DragValue::new(&mut self.memory.max_offset).range(1..=65536));
                ui.label("Budget");ui.add(egui::DragValue::new(&mut self.memory.budget).range(1..=512).suffix(" MiB"));
            });
            ui.horizontal_wrapped(|ui| {
                for (label,method) in [("Search paths","maker.memory.pointerSearch"),("Rescan saved paths","maker.memory.pointerRescan"),("Refresh paths","maker.memory.pointerResults"),("Save candidates","maker.memory.savePointers"),("Cancel","maker.memory.pointerCancel")] {
                    if ui.add_enabled(self.attached() && !self.memory.address.is_empty(),egui::Button::new(label)).clicked() {
                        let mut p=json!({"address":self.memory.address,"maximumDepth":self.memory.depth,"maximumOffset":self.memory.max_offset,"budgetMiB":self.memory.budget});
                        if !self.memory.search_id.is_empty() {p["searchId"]=json!(self.memory.search_id);}
                        self.memory_request(bridge,method,p,ResultKind::Memory);
                    }
                }
            });
            for item in array(&self.memory.pointer_result["candidates"]) {
                if ui.selectable_label(self.memory.recipe==item["recipe"],text(&item,"description")).clicked() {self.memory.recipe=item["recipe"].clone();}
            }
            result_ui(ui,&self.memory.pointer_result);
        });
    }

    fn debug_request(&mut self, bridge: &mut Bridge, method: &str, extra: Value, kind: ResultKind) {
        self.send(
            bridge,
            method,
            debug_params(&self.project_id, &self.debugger.status, extra),
            kind,
        );
    }
    pub(crate) fn debugger_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.label(RichText::new("Inspect managed threads, paused frames and values using the project's CLR or Mono backend.").color(MUTED));
        card(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.strong(format!(
                    "{} {}",
                    text(&self.debugger.status["state"], "status"),
                    text(&self.debugger.status["state"], "reason")
                ));
                for (label, method) in [
                    ("Attach debugger", "maker.debug.attach"),
                    ("Launch in debugger", "maker.debug.launch"),
                    ("Refresh state", "maker.debug.status"),
                ] {
                    if ui.button(label).clicked() {
                        self.debug_request(bridge, method, json!({}), ResultKind::DebugStatus);
                    }
                }
            });
            ui.horizontal_wrapped(|ui| {
                for (label, method) in [
                    ("Pause", "maker.debug.pause"),
                    ("Continue", "maker.debug.continue"),
                    ("Detach debugger", "maker.debug.detach"),
                ] {
                    if ui.button(label).clicked() {
                        self.debug_request(
                            bridge,
                            method,
                            json!({}),
                            ResultKind::Debug("debug_action"),
                        );
                    }
                }
                for (label, kind) in [
                    ("Step over", "over"),
                    ("Step into", "into"),
                    ("Step out", "out"),
                ] {
                    if ui
                        .add_enabled(
                            self.debugger.status["state"]["status"] == "Stopped",
                            egui::Button::new(label),
                        )
                        .clicked()
                    {
                        self.debug_request(
                            bridge,
                            "maker.debug.step",
                            json!({"kind":kind,"threadId":self.debugger.thread_id}),
                            ResultKind::Debug("debug_action"),
                        );
                    }
                }
            });
            if let Some(v) = self.outputs.get("debug_action") {
                result_ui(ui, v);
            }
        });
        ui.add_space(12.0);
        ui.columns(2, |columns| {
            card(&mut columns[0], |ui| {
                ui.horizontal(|ui| {
                    ui.heading("Threads");
                    if ui.button("Refresh").clicked() {
                        self.debug_request(
                            bridge,
                            "maker.debug.threads",
                            json!({}),
                            ResultKind::Debug("threads"),
                        );
                    }
                });
                for thread in self.outputs.get("threads").map(array).unwrap_or_default() {
                    let id = thread["id"].as_i64().unwrap_or(0);
                    if ui
                        .selectable_label(
                            self.debugger.thread_id == id,
                            format!(
                                "{} · {} · {}",
                                id,
                                text(&thread, "name"),
                                text(&thread, "state")
                            ),
                        )
                        .clicked()
                    {
                        self.debugger.thread_id = id;
                        self.debugger.frame_id = 0;
                        self.debug_request(
                            bridge,
                            "maker.debug.stack",
                            json!({"threadId":id}),
                            ResultKind::Debug("stack"),
                        );
                    }
                }
            });
            card(&mut columns[1], |ui| {
                ui.heading("Call stack");
                for frame in self.outputs.get("stack").map(array).unwrap_or_default() {
                    let id = frame["id"].as_i64().unwrap_or(0);
                    if ui
                        .selectable_label(
                            self.debugger.frame_id == id,
                            format!("{} · {}", text(&frame, "method"), text(&frame, "line")),
                        )
                        .clicked()
                    {
                        self.debugger.frame_id = id;
                        self.debugger.path = text(&frame, "sourcePath");
                        self.debugger.line = frame["line"].as_i64().unwrap_or(1) as i32;
                        self.debugger.source_checksum = frame["sourceChecksum"].clone();
                        self.debug_request(
                            bridge,
                            "maker.debug.locals",
                            json!({"frameId":id}),
                            ResultKind::Debug("locals"),
                        );
                    }
                }
            });
        });
        ui.add_space(12.0);
        card(ui, |ui| {
            ui.heading("Locals & evaluation");
            for item in self.outputs.get("locals").map(array).unwrap_or_default() {
                ui.horizontal_wrapped(|ui| {
                    ui.label(
                        RichText::new(format!(
                            "{}  {} = {}",
                            text(&item, "type"),
                            text(&item, "name"),
                            text(&item, "value")
                        ))
                        .monospace(),
                    );
                    if item["childCount"].as_i64().unwrap_or(0) > 0
                        && ui.small_button("Expand").clicked()
                    {
                        self.debug_request(
                            bridge,
                            "maker.debug.children",
                            json!({"reference":item["reference"]}),
                            ResultKind::Debug("children"),
                        );
                    }
                });
            }
            ui.horizontal(|ui| {
                ui.add(crate::input(&mut self.debugger.expression).hint_text("Expression in selected frame…").desired_width(400.0));
                if ui.add_enabled(self.debugger.frame_id!=0,egui::Button::new("Evaluate")).clicked() {self.debug_request(bridge,"maker.debug.evaluate",json!({"frameId":self.debugger.frame_id,"expression":self.debugger.expression}),ResultKind::Debug("evaluation"));}
            });
            for key in ["evaluation", "children"] {
                if let Some(value) = self.outputs.get(key) {
                    result_ui(ui, value);
                }
            }
        });
        ui.add_space(12.0);
        egui::CollapsingHeader::new("Source & breakpoints").default_open(true).show(ui,|ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label("Source");ui.add(crate::input(&mut self.debugger.path).desired_width((ui.available_width()-210.0).clamp(160.0,440.0)));
                if ui.button("Browse…").clicked()&& let Some(p)=rfd::FileDialog::new().pick_file() {self.debugger.path=p.display().to_string();self.debugger.source_checksum=Value::Null;}
                ui.label("Line");ui.add(egui::DragValue::new(&mut self.debugger.line).range(1..=1_000_000));
            });
            ui.horizontal_wrapped(|ui| {
                if ui.button("Open source").clicked() {self.debug_request(bridge,"maker.debug.source",json!({"path":self.debugger.path,"sourceChecksum":self.debugger.source_checksum}),ResultKind::Debug("source"));}
                if ui.button("Set breakpoint").clicked() {self.debug_request(bridge,"maker.debug.setBreakpoint",json!({"path":self.debugger.path,"line":self.debugger.line}),ResultKind::Debug("breakpoint_action"));}
                if ui.button("Refresh breakpoints").clicked() {self.debug_request(bridge,"maker.debug.breakpoints",json!({}),ResultKind::Debug("breakpoints"));}
                if ui.button("Loaded modules").clicked() {self.debug_request(bridge,"maker.debug.modules",json!({}),ResultKind::Debug("modules"));}
            });
            for item in self.outputs.get("breakpoints").map(array).unwrap_or_default() {
                ui.horizontal_wrapped(|ui| {ui.label(format!("{}:{}  {}",text(&item,"path"),text(&item,"line"),text(&item,"message")));if ui.small_button("Remove").clicked() {self.debug_request(bridge,"maker.debug.removeBreakpoint",json!({"breakpointId":item["id"]}),ResultKind::Debug("breakpoint_action"));}});
            }
            if let Some(value)=self.outputs.get("source") {
                let mut source=text(value,"text");if source.is_empty() {source=text(value,"content");}
                if !source.is_empty() {egui::ScrollArea::both().id_salt("debug_source").max_height(320.0).show(ui,|ui| {ui.add(egui::TextEdit::multiline(&mut source).code_editor().desired_width(f32::INFINITY).interactive(false));});}
                else {result_ui(ui,value);}
            }
            for key in ["breakpoint_action","modules"] {if let Some(value)=self.outputs.get(key) {result_ui(ui,value);}}
        });
        egui::CollapsingHeader::new("Method browser").show(ui, |ui| {
            field(ui, "Loaded module path", &mut self.debugger.path);
            field(ui, "Method filter", &mut self.debugger.method_filter);
            if ui.button("Search methods").clicked() {
                self.debug_request(
                    bridge,
                    "maker.debug.methods",
                    json!({"path":self.debugger.path,"filter":self.debugger.method_filter}),
                    ResultKind::Debug("methods"),
                );
            }
            if let Some(value) = self.outputs.get("methods") {
                result_ui(ui, value);
            }
        });
    }

    pub(crate) fn discovery_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.label(
            RichText::new(
                "Browse compiled game metadata and declared IDs. Live reads require attachment.",
            )
            .color(MUTED),
        );
        card(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui.button("Discover game API").clicked() {
                    self.discovery.snapshot.clear();
                    self.discovery.offset = 0;
                    self.discovery_request(bridge, "maker.discovery.scan", json!({}));
                }
                if ui.button("Cancel discovery").clicked() {
                    self.discovery_request(bridge, "maker.discovery.cancel", json!({}));
                }
                choice(
                    ui,
                    "Category",
                    &mut self.discovery.category,
                    &["values", "types", "methods", "collections", "ids"],
                );
                ui.add(
                    crate::input(&mut self.discovery.query)
                        .hint_text("Search names or IDs…")
                        .desired_width(260.0),
                );
                if ui
                    .add_enabled(
                        !self.discovery.snapshot.is_empty(),
                        egui::Button::new("Search"),
                    )
                    .clicked()
                {
                    self.discovery.offset = 0;
                    self.search_discovery(bridge);
                }
            });
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(self.discovery.offset > 0, egui::Button::new("Previous"))
                    .clicked()
                {
                    self.discovery.offset = self.discovery.offset.saturating_sub(100);
                    self.search_discovery(bridge);
                }
                if ui
                    .add_enabled(
                        self.discovery.result["total"].as_u64().unwrap_or(0)
                            > (self.discovery.offset + 100) as u64,
                        egui::Button::new("Next"),
                    )
                    .clicked()
                {
                    self.discovery.offset += 100;
                    self.search_discovery(bridge);
                }
                ui.label(format!("{} results", text(&self.discovery.result, "total")));
            });
        });
        ui.add_space(12.0);
        for (index, item) in array(&self.discovery.result["items"])
            .into_iter()
            .enumerate()
        {
            ui.push_id(index, |ui| {
                let title = row_title(&item);
                egui::CollapsingHeader::new(&title).show(ui, |ui| {
                    ui.horizontal_wrapped(|ui| {
                        if ui.button("Copy").clicked() {
                            ui.ctx()
                                .copy_text(serde_json::to_string_pretty(&item).unwrap_or_default());
                        }
                        if item["id"].is_string()
                            && ui
                                .add_enabled(self.attached(), egui::Button::new("Read live value"))
                                .clicked()
                        {
                            self.discovery_request(
                                bridge,
                                "maker.discovery.read",
                                json!({"candidateId":item["id"]}),
                            );
                        }
                        if item["index"].is_number()
                            && self.discovery.category == "types"
                            && ui.button("Inspect type").clicked()
                        {
                            self.discovery_request(
                                bridge,
                                "maker.discovery.type",
                                json!({"index":item["index"]}),
                            );
                        }
                    });
                    json_view(ui, &item, 5);
                });
            });
        }
        if !self.discovery.result["items"].is_array() {
            result_ui(ui, &self.discovery.result);
        }
    }

    fn discovery_request(&mut self, bridge: &mut Bridge, method: &str, mut extra: Value) {
        if !self.discovery.snapshot.is_empty() {
            extra["snapshotId"] = json!(self.discovery.snapshot);
        }
        self.send(bridge, method, self.params(extra), ResultKind::Discovery);
    }
    fn search_discovery(&mut self, bridge: &mut Bridge) {
        self.discovery_request(bridge,"maker.discovery.search",json!({"query":self.discovery.query,"category":self.discovery.category,"offset":self.discovery.offset}));
    }

    pub(crate) fn recovery_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.label(
            RichText::new(
                "Inspect managed source, native sections and disassembly, or IL2CPP metadata.",
            )
            .color(MUTED),
        );
        card(ui, |ui| {
            choice(
                ui,
                "Binary kind",
                &mut self.recovery.kind,
                &["Managed", "Native", "IL2CPP"],
            );
            ui.horizontal(|ui| {
                ui.label("Binary");
                ui.add(crate::input(&mut self.recovery.path).desired_width(440.0));
                if ui.button("Browse…").clicked()
                    && let Some(p) = rfd::FileDialog::new()
                        .add_filter("Binaries", &["dll", "exe"])
                        .pick_file()
                {
                    self.recovery.path = p.display().to_string();
                }
            });
            if self.recovery.kind == "IL2CPP" {
                field(ui, "Metadata path", &mut self.recovery.metadata);
                field(ui, "Unity version", &mut self.recovery.unity);
            }
            ui.horizontal_wrapped(|ui| {
                if ui.add_enabled(!self.recovery.path.is_empty(),egui::Button::new("Open catalog")).clicked() {
                    self.recovery.snapshot.clear();self.recovery.document_id.clear();self.recovery.offset=0;
                    let method=match self.recovery.kind.as_str(){"Native"=>"maker.recovery.openNative","IL2CPP"=>"maker.recovery.openIl2Cpp",_=>"maker.recovery.openManaged"};
                    self.recovery_request(bridge,method,json!({"path":self.recovery.path,"metadataPath":self.recovery.metadata,"unityVersion":self.recovery.unity}));
                }
                if ui.button("Cancel").clicked() {self.recovery_request(bridge,"maker.recovery.cancel",json!({}));}
            });
        });
        ui.add_space(12.0);
        card(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.add(
                    crate::input(&mut self.recovery.query)
                        .hint_text("Search catalog…")
                        .desired_width(280.0),
                );
                if self.recovery.kind == "Native" {
                    choice(
                        ui,
                        "Section",
                        &mut self.recovery.category,
                        &["functions", "sections", "imports", "exports", "strings"],
                    );
                }
                if ui
                    .add_enabled(
                        !self.recovery.snapshot.is_empty(),
                        egui::Button::new("Search"),
                    )
                    .clicked()
                {
                    self.recovery.offset = 0;
                    self.search_recovery(bridge);
                }
                if ui
                    .add_enabled(self.recovery.offset > 0, egui::Button::new("Previous"))
                    .clicked()
                {
                    self.recovery.offset = self.recovery.offset.saturating_sub(100);
                    self.search_recovery(bridge);
                }
                if ui
                    .add_enabled(
                        self.recovery.result["total"].as_u64().unwrap_or(0)
                            > (self.recovery.offset + 100) as u64,
                        egui::Button::new("Next"),
                    )
                    .clicked()
                {
                    self.recovery.offset += 100;
                    self.search_recovery(bridge);
                }
            });
            if self.recovery.kind == "Native" {
                field(ui, "Relative address", &mut self.recovery.rva);
                if ui.button("Disassemble 512 bytes").clicked() {
                    self.recovery_request(
                        bridge,
                        "maker.recovery.disassemble",
                        json!({"rva":self.recovery.rva,"byteCount":512}),
                    );
                }
            } else {
                choice(
                    ui,
                    "Language",
                    &mut self.recovery.language,
                    &["CSharp", "IL"],
                );
            }
            for (i, item) in array(&self.recovery.result["items"])
                .into_iter()
                .enumerate()
            {
                ui.push_id(i,|ui| {
                    ui.horizontal_wrapped(|ui| {
                        ui.label(row_title(&item));
                        let action=match self.recovery.kind.as_str(){"Native"=>"Disassemble","IL2CPP"=>"Recover type",_=>"Recover source"};
                        if ui.button(action).clicked() {
                            match self.recovery.kind.as_str() {
                                "Native"=>{self.recovery.rva=text(&item,"rva");self.recovery_request(bridge,"maker.recovery.disassemble",json!({"rva":self.recovery.rva}));}
                                "IL2CPP"=>self.recovery_request(bridge,"maker.recovery.il2CppType",json!({"index":item["index"]})),
                                _=>{self.recovery.token=item["metadataToken"].as_i64().unwrap_or(0);self.recovery_request(bridge,"maker.recovery.document",json!({"metadataToken":self.recovery.token,"language":self.recovery.language}));}
                            }
                        }
                    });
                });
            }
            let mut document = text(&self.recovery.result, "text");
            if !document.is_empty() {
                ui.separator();
                ui.horizontal(|ui| {
                    if ui.button("Copy document").clicked() {ui.ctx().copy_text(document.clone());}
                    if ui.button("Export document…").clicked()&& let Some(path)=rfd::FileDialog::new().set_file_name("recovered.txt").save_file() {self.recovery_request(bridge,"maker.recovery.export",json!({"path":path.display().to_string(),"documentId":self.recovery.document_id}));}
                });
                egui::ScrollArea::both()
                    .id_salt("recovered_document")
                    .max_height(500.0)
                    .show(ui, |ui| {
                        ui.add(
                            egui::TextEdit::multiline(&mut document)
                                .code_editor()
                                .desired_width(f32::INFINITY)
                                .desired_rows(20)
                                .interactive(false),
                        );
                    });
            } else if !self.recovery.result["items"].is_array() {
                result_ui(ui, &self.recovery.result);
            }
        });
    }
    fn recovery_request(&mut self, bridge: &mut Bridge, method: &str, mut extra: Value) {
        if !self.recovery.snapshot.is_empty() {
            extra["snapshotId"] = json!(self.recovery.snapshot);
        }
        self.send(bridge, method, self.params(extra), ResultKind::Recovery);
    }
    fn search_recovery(&mut self, bridge: &mut Bridge) {
        let method = match self.recovery.kind.as_str() {
            "Native" => "maker.recovery.nativeItems",
            "IL2CPP" => "maker.recovery.il2CppTypes",
            _ => "maker.recovery.managedTypes",
        };
        self.recovery_request(bridge,method,json!({"query":self.recovery.query,"category":self.recovery.category,"offset":self.recovery.offset}));
    }

    pub(crate) fn files_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        card(ui, |ui| {
            ui.heading("Project files");
            ui.label(
                RichText::new(
                    "Project-owned copies keep DLLs, scripts and data with your trainer.",
                )
                .color(MUTED),
            );
            ui.horizontal_wrapped(|ui| {
                if ui.button("Import file…").clicked()
                    && let Some(path) = rfd::FileDialog::new().pick_file()
                {
                    self.send(
                        bridge,
                        "maker.files.import",
                        self.params(json!({"path":path.display().to_string()})),
                        ResultKind::Project { select: false },
                    );
                }
                if ui.button("Refresh files").clicked() {
                    self.send(
                        bridge,
                        "maker.files.list",
                        self.params(json!({})),
                        ResultKind::Files,
                    );
                }
            });
            for file in self.files.clone() {
                ui.horizontal_wrapped(|ui| {
                    let mut included = file["includeInNextBuild"] == true;
                    if ui
                        .add_enabled(
                            file["builderOnly"] != true,
                            egui::Checkbox::new(&mut included, text(&file, "relativePath")),
                        )
                        .changed()
                    {
                        self.send(
                            bridge,
                            "maker.files.include",
                            self.params(json!({"fileId":file["id"],"included":included})),
                            ResultKind::Project { select: false },
                        );
                    }
                    ui.label(
                        RichText::new(if file["builderOnly"] == true {
                            "Builder source / symbols".into()
                        } else {
                            format!("{} bytes", text(&file, "size"))
                        })
                        .small()
                        .color(MUTED),
                    );
                });
            }
        });
        ui.add_space(12.0);
        card(ui, |ui| {
            ui.heading("Standalone trainer export");
            ui.label("Export this trainer as a Windows app, with the player and runtime included.");
            ui.add_space(8.0);
            ui.horizontal(|ui| {
                ui.label("Output");
                ui.add(crate::input(&mut self.build_path).desired_width(420.0));
                if ui.button("Choose…").clicked()
                    && let Some(p) = rfd::FileDialog::new()
                        .set_file_name("My Trainer.exe")
                        .add_filter("Executable", &["exe"])
                        .save_file()
                {
                    self.build_path = p.display().to_string();
                }
            });
            ui.label(RichText::new("Builds this project's saved controls and included files. The full runtime must include builder resources.").small().color(MUTED));
            ui.horizontal_wrapped(|ui| {
                for (label,method) in [("Validate build","maker.build.validate"),("Build EXE","maker.build.create")] {
                    if ui.add_enabled(!self.build_path.is_empty() && !self.control_dirty && !self.project_dirty,egui::Button::new(label)).clicked() {
                        self.send(bridge,method,json!({"bundleId":self.bundle_id,"projectIds":[self.project_id],"outputPath":self.build_path}),ResultKind::Output("build"));
                    }
                }
                if ui.button("Cancel build").clicked() {self.send(bridge,"maker.build.cancel",json!({}),ResultKind::Output("build_cancel"));}
                if ui.button("Read saved build settings").clicked() {self.send(bridge,"maker.build.settings",json!({}),ResultKind::Output("build_settings"));}
            });
            if let Some(result) = self.outputs.get("build") {
                result_ui(ui, result);
            }
            if let Some(result) = self.outputs.get("build_settings") {
                result_ui(ui, result);
            }
        });
    }

    pub(crate) fn advanced_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.label(
            RichText::new(
                "Direct worker tools for less common authoring, adapter and debugger workflows.",
            )
            .color(MUTED),
        );
        ui.label("These workflows use editable JSON requests. The visual action composer, adapter source editor and Unity setup wizard have not been recreated as native forms.");
        ui.add_space(12.0);
        card(ui, |ui| {
            let previous = self.advanced_preset;
            egui::ComboBox::from_id_salt("advanced_preset")
                .selected_text(PRESETS[self.advanced_preset].0)
                .width(420.0)
                .show_ui(ui, |ui| {
                    for (i, (name, _, _)) in PRESETS.iter().enumerate() {
                        ui.selectable_value(&mut self.advanced_preset, i, *name);
                    }
                });
            if previous != self.advanced_preset {
                let (_, method, params) = PRESETS[self.advanced_preset];
                self.advanced_method = method.into();
                self.advanced_params = params.into();
            }
            field(ui, "Method", &mut self.advanced_method);
            ui.label(RichText::new("The selected projectId is added automatically. Other IDs come from the previous response.").small().color(MUTED));
            ui.add(
                egui::TextEdit::multiline(&mut self.advanced_params)
                    .code_editor()
                    .desired_width(f32::INFINITY)
                    .desired_rows(14),
            );
            let parsed = serde_json::from_str::<Value>(&self.advanced_params);
            if let Err(error) = &parsed {
                ui.colored_label(egui::Color32::from_rgb(246, 150, 154), error.to_string());
            }
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(
                        parsed.as_ref().is_ok_and(Value::is_object)
                            && self.advanced_method.starts_with("maker."),
                        egui::Button::new("Execute request"),
                    )
                    .clicked()
                    && let Ok(mut p) = parsed
                {
                    p["projectId"] = json!(self.project_id);
                    let method = self.advanced_method.clone();
                    self.send(bridge, &method, p, ResultKind::Output("advanced"));
                }
                if ui.button("Copy response").clicked()
                    && let Some(v) = self.outputs.get("advanced")
                {
                    ui.ctx()
                        .copy_text(serde_json::to_string_pretty(v).unwrap_or_default());
                }
            });
            if let Some(result) = self.outputs.get("advanced") {
                json_view(ui, result, 14);
            }
        });
    }
}

fn json_view(ui: &mut Ui, value: &Value, rows: usize) {
    let mut output = serde_json::to_string_pretty(value).unwrap_or_default();
    ui.add(
        egui::TextEdit::multiline(&mut output)
            .code_editor()
            .desired_width(f32::INFINITY)
            .desired_rows(rows)
            .interactive(false),
    );
}
fn row_title(item: &Value) -> String {
    for key in [
        "displayName",
        "fullName",
        "signature",
        "name",
        "label",
        "description",
        "text",
    ] {
        let title = text(item, key);
        if !title.is_empty() {
            return title;
        }
    }
    serde_json::to_string(item)
        .unwrap_or_default()
        .chars()
        .take(180)
        .collect()
}

const PRESETS: &[(&str, &str, &str)] = &[
    (
        "Authoring context & templates",
        "maker.authoring.context",
        "{}",
    ),
    (
        "Generate action from visual definition",
        "maker.authoring.generate",
        "{\n  \"name\": \"New action\",\n  \"definition\": {}\n}",
    ),
    (
        "Save action template",
        "maker.authoring.saveTemplate",
        "{\n  \"name\": \"My template\",\n  \"definition\": {}\n}",
    ),
    (
        "Save custom helper recipe definition",
        "maker.authoring.helper.save",
        "{\n  \"helper\": {}\n}",
    ),
    (
        "Build custom helper recipes",
        "maker.authoring.helper.build",
        "{\n  \"helper\": {}\n}",
    ),
    (
        "Create adapter starter",
        "maker.adapter.starter",
        "{\n  \"runtime\": \"CoreClr\"\n}",
    ),
    (
        "Save adapter manifest",
        "maker.adapter.save",
        "{\n  \"adapter\": {}\n}",
    ),
    (
        "Build adapter",
        "maker.adapter.build",
        "{\n  \"adapter\": {}\n}",
    ),
    (
        "Inspect adapter catalog",
        "maker.adapter.inspect",
        "{\n  \"adapterId\": \"00000000-0000-0000-0000-000000000000\",\n  \"commandId\": \"$describe\"\n}",
    ),
    (
        "Inspect Unity compatibility",
        "maker.authoring.unity.inspect",
        "{}",
    ),
    (
        "Prepare Unity debugger",
        "maker.authoring.unity.prepare",
        "{\n  \"port\": 10000,\n  \"waitForDebugger\": false\n}",
    ),
    (
        "Restore Unity debugger settings",
        "maker.authoring.unity.restore",
        "{}",
    ),
    ("Read debugger preferences", "maker.debug.preferences", "{}"),
    (
        "Save debugger watches / exception policy",
        "maker.debug.savePreferences",
        "{\n  \"preferences\": {\n    \"breakOnThrown\": false,\n    \"watches\": []\n  }\n}",
    ),
    ("List preserved editor drafts", "maker.draft.list", "{}"),
    (
        "Load preserved editor draft",
        "maker.draft.load",
        "{\n  \"snapshotId\": \"00000000-0000-0000-0000-000000000000\"\n}",
    ),
    (
        "Read discovery collection",
        "maker.discovery.collection",
        "{\n  \"index\": 0\n}",
    ),
    (
        "Browse discovery type members",
        "maker.discovery.members",
        "{\n  \"index\": 0\n}",
    ),
    (
        "Capture library backup",
        "maker.project.captureBackup",
        "{}",
    ),
];

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn attachment_change_retires_every_memory_selection() {
        let mut state = MemoryTool {
            address: "0x1234".into(),
            selected_session: "previous".into(),
            recipe: json!({"address":4660}),
            results: json!({"items":[1]}),
            search_id: "old-search".into(),
            needs_results: true,
            ..Default::default()
        };
        state.invalidate();
        assert!(state.address.is_empty());
        assert!(state.search_id.is_empty());
        assert!(state.results.is_null());
        assert!(state.recipe.is_null());
        assert!(!state.needs_results);
    }
    #[test]
    fn stale_memory_results_are_not_presented_as_current() {
        let state = MemoryTool::default();
        let status = json!({"memory":{"sessionId":"new"}});
        assert!(!state.accepts(&status, &json!({"sessionId":"old","items":[]})));
        assert!(state.accepts(&status, &json!({"sessionId":"new","items":[]})));
    }
    #[test]
    fn advanced_presets_are_valid_json_objects() {
        for (_, method, params) in PRESETS {
            assert!(method.starts_with("maker."));
            assert!(serde_json::from_str::<Value>(params).unwrap().is_object());
        }
    }
}
