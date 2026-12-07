mod contracts;
mod game_data;
mod tools;
mod visual;
mod workshop;

use contracts::{array, profile_save, scoped, search_matches, text};
use egui::{Color32, RichText, Ui};
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, VecDeque},
    time::{Duration, Instant},
};
use studio_core::Bridge;

use studio_ui::{BG, Icon, MINT, PRIMARY, SURFACE, TEXT};
const ACCENT: Color32 = PRIMARY;
const MUTED: Color32 = studio_ui::MUTED;

#[derive(Clone, Copy, Default, PartialEq, Eq)]
enum Page {
    #[default]
    Projects,
    Overview,
    Workshop,
    Memory,
    Debugger,
    Discovery,
    GameData,
    Recovery,
    Files,
    Advanced,
}

impl Page {
    fn title(self) -> &'static str {
        match self {
            Self::Projects => "Projects",
            Self::Overview => "Overview",
            Self::Workshop => "Trainer workshop",
            Self::Memory => "Memory scanner",
            Self::Debugger => "C# debugger",
            Self::Discovery => "Game API",
            Self::GameData => "Find Arma data",
            Self::Recovery => "Code recovery",
            Self::Files => "Files & export",
            Self::Advanced => "Advanced tools",
        }
    }
}

#[derive(Clone)]
enum ResultKind {
    Library,
    Status,
    Processes,
    Project { select: bool },
    ControlSaved,
    Helper,
    Output(&'static str),
    Memory,
    MemoryPromote,
    DebugStatus,
    Debug(&'static str),
    GameData(uuid::Uuid),
    Discovery,
    Recovery,
    Files,
    InputPreview,
    Completion { source: String, off: bool },
}

struct Pending {
    id: u64,
    method: String,
    kind: ResultKind,
    project: String,
    control_id: Value,
    params: Value,
}

/// Native Maker presentation. The host owns and polls the bridge once per frame.
pub struct MakerState {
    initialized: bool,
    last_status: Instant,
    last_results: Instant,
    page: Page,
    projects: Vec<Value>,
    project_id: String,
    project_edit: Value,
    project_dirty: bool,
    search: String,
    show_archived: bool,
    new_name: String,
    new_path: String,
    new_project_open: bool,
    activity_open: bool,
    status: Value,
    processes: Vec<Value>,
    selected_process: Value,
    pending: Vec<Pending>,
    notice: Option<(bool, String)>,
    activity: VecDeque<String>,
    outputs: BTreeMap<String, Value>,
    pub(crate) control: Value,
    pub(crate) control_original: Value,
    pub(crate) control_dirty: bool,
    pub(crate) control_filter: String,
    pub(crate) edit_off: bool,
    pub(crate) caret: usize,
    pub(crate) completion: Value,
    pub(crate) completion_source: String,
    pub(crate) completion_off: bool,
    pub(crate) input_values: BTreeMap<String, String>,
    pub(crate) helper_operation: String,
    pub(crate) helper_query: String,
    pub(crate) helper_offset: usize,
    pub(crate) recipe_text: String,
    pub(crate) memory: tools::MemoryTool,
    pub(crate) debugger: tools::DebuggerTool,
    pub(crate) discovery: tools::DiscoveryTool,
    game_data: game_data::GameDataView,
    pub(crate) recovery: tools::RecoveryTool,
    pub(crate) files: Vec<Value>,
    pub(crate) build_path: String,
    pub(crate) bundle_id: String,
    pub(crate) advanced_method: String,
    pub(crate) advanced_params: String,
    pub(crate) advanced_preset: usize,
}

impl Default for MakerState {
    fn default() -> Self {
        Self {
            initialized: false,
            last_status: Instant::now(),
            last_results: Instant::now(),
            page: Page::Projects,
            projects: vec![],
            project_id: String::new(),
            project_edit: Value::Null,
            project_dirty: false,
            search: String::new(),
            show_archived: false,
            new_name: String::new(),
            new_path: String::new(),
            new_project_open: false,
            activity_open: false,
            status: Value::Null,
            processes: vec![],
            selected_process: Value::Null,
            pending: vec![],
            notice: None,
            activity: VecDeque::new(),
            outputs: BTreeMap::new(),
            control: Value::Null,
            control_original: Value::Null,
            control_dirty: false,
            control_filter: String::new(),
            edit_off: false,
            caret: 0,
            completion: Value::Null,
            completion_source: String::new(),
            completion_off: false,
            input_values: BTreeMap::new(),
            helper_operation: String::new(),
            helper_query: String::new(),
            helper_offset: 0,
            recipe_text: String::new(),
            memory: Default::default(),
            debugger: Default::default(),
            discovery: Default::default(),
            game_data: Default::default(),
            recovery: Default::default(),
            files: vec![],
            build_path: String::new(),
            bundle_id: uuid::Uuid::new_v4().to_string(),
            advanced_method: "maker.authoring.context".into(),
            advanced_params: "{}".into(),
            advanced_preset: 0,
        }
    }
}

impl MakerState {
    pub fn has_unsaved_changes(&self) -> bool {
        self.project_dirty || self.control_dirty
    }

    pub fn has_pending_mutations(&self) -> bool {
        self.pending
            .iter()
            .any(|operation| !read_only_method(&operation.method))
    }

    /// Used by the desktop to retire registered callbacks after selection or attachment changes.
    pub fn attachment_key(&self) -> String {
        if !self.attached() {
            return String::new();
        }
        format!(
            "{}:{}",
            self.project_id,
            text(&self.status["memory"], "sessionId")
        )
    }

    pub fn hotkey_bindings(&self) -> Vec<(String, String)> {
        if !self.attached() {
            return vec![];
        }
        self.projects
            .iter()
            .find(|p| text(p, "id") == self.project_id)
            .map(|p| {
                array(&p["controls"])
                    .into_iter()
                    .filter_map(|control| {
                        let shortcut = text(&control, "hotkey");
                        (!shortcut.trim().is_empty()).then(|| (text(&control, "id"), shortcut))
                    })
                    .collect()
            })
            .unwrap_or_default()
    }

    pub fn activate_hotkey(&mut self, bridge: &mut Bridge, control_id: &str) {
        if !bridge.is_connected() || !self.attached() || self.busy("maker.control.hotkey") {
            return;
        }
        let Some(control) = self
            .projects
            .iter()
            .find(|p| text(p, "id") == self.project_id)
            .and_then(|p| {
                array(&p["controls"])
                    .into_iter()
                    .find(|c| text(c, "id") == control_id)
            })
        else {
            return;
        };
        if array(&self.status["controls"])
            .iter()
            .any(|s| text(s, "controlId") == control_id && s["busy"] == true)
        {
            return;
        }
        if self.control_dirty && self.control["id"] == control["id"] {
            self.fail("Save or discard this control's edits before using its shortcut.".into());
            return;
        }
        let mut inputs = BTreeMap::new();
        for parameter in array(&control["parameters"]) {
            let key = text(&parameter, "key");
            let selected = (self.control["id"] == control["id"])
                .then(|| self.input_values.get(&key).cloned())
                .flatten();
            inputs.insert(
                key,
                selected.unwrap_or_else(|| text(&parameter, "defaultValue")),
            );
        }
        self.send(
            bridge,
            "maker.control.hotkey",
            self.params(json!({"controlId":control_id,"inputs":inputs})),
            ResultKind::Output("hotkey"),
        );
    }

    /// Call once each frame, even while the Maker page is hidden.
    pub fn poll(&mut self, bridge: &mut Bridge) {
        self.tick(bridge);
    }

    pub fn show(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        egui::TopBottomPanel::bottom("maker_activity_v2")
            .resizable(self.activity_open)
            .default_height(if self.activity_open { 150.0 } else { 38.0 })
            .min_height(if self.activity_open { 110.0 } else { 38.0 })
            .max_height(if self.activity_open { 250.0 } else { 38.0 })
            .frame(
                egui::Frame::new()
                    .fill(BG)
                    .inner_margin(egui::Margin::symmetric(16, 8)),
            )
            .show_inside(ui, |ui| {
                ui.horizontal(|ui| {
                    studio_ui::icon(ui, Icon::Activity, 15.0, MUTED);
                    if ui
                        .selectable_label(self.activity_open, RichText::new("Activity").size(11.5))
                        .clicked()
                    {
                        self.activity_open = !self.activity_open;
                    }
                    if !self.pending.is_empty() {
                        ui.spinner();
                        ui.label(
                            RichText::new(format!("{} running", self.pending.len()))
                                .size(11.0)
                                .color(MINT),
                        );
                    }
                    if !self.activity_open
                        && let Some(message) = self.activity.back()
                    {
                        ui.add(
                            egui::Label::new(RichText::new(message).size(11.0).color(MUTED))
                                .truncate(),
                        );
                    }
                    if self.activity_open && ui.small_button("Clear").clicked() {
                        self.activity.clear();
                    }
                });
                if self.activity_open {
                    egui::ScrollArea::vertical()
                        .id_salt("activity_log")
                        .stick_to_bottom(true)
                        .show(ui, |ui| {
                            for line in &self.activity {
                                ui.label(RichText::new(line).small().monospace().color(MUTED));
                            }
                        });
                }
            });
        egui::SidePanel::left("maker_navigation_v2")
            .resizable(false)
            .default_width(196.0)
            .frame(
                egui::Frame::new()
                    .fill(BG)
                    .inner_margin(egui::Margin::symmetric(13, 22)),
            )
            .show_inside(ui, |ui| {
                egui::ScrollArea::vertical()
                    .id_salt("maker_navigation_scroll")
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        ui.horizontal(|ui| {
                            studio_ui::icon(ui, Icon::Maker, 20.0, PRIMARY);
                            ui.label(
                                RichText::new("Maker workspace")
                                    .size(13.0)
                                    .strong()
                                    .color(TEXT),
                            );
                        });
                        ui.add_space(24.0);
                        studio_ui::eyebrow(ui, "LIBRARY");
                        ui.add_space(7.0);
                        self.nav(ui, Page::Projects, bridge);
                        ui.add_space(22.0);
                        studio_ui::eyebrow(ui, "CREATE");
                        ui.add_space(7.0);
                        self.nav(ui, Page::Overview, bridge);
                        self.nav(ui, Page::Workshop, bridge);
                        ui.add_space(22.0);
                        studio_ui::eyebrow(ui, "INSPECT");
                        ui.add_space(7.0);
                        if self.is_arma_project() {
                            self.nav(ui, Page::GameData, bridge);
                        }
                        for page in [
                            Page::Memory,
                            Page::Debugger,
                            Page::Discovery,
                            Page::Recovery,
                        ] {
                            self.nav(ui, page, bridge);
                        }
                        ui.add_space(22.0);
                        studio_ui::eyebrow(ui, "DELIVER");
                        ui.add_space(7.0);
                        self.nav(ui, Page::Files, bridge);
                        self.nav(ui, Page::Advanced, bridge);
                        ui.add_space(25.0);
                        egui::Frame::new()
                            .fill(SURFACE)
                            .corner_radius(12)
                            .inner_margin(12)
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.horizontal(|ui| {
                                    studio_ui::icon(
                                        ui,
                                        Icon::Plug,
                                        14.0,
                                        if bridge.is_connected() { MINT } else { MUTED },
                                    );
                                    ui.label(
                                        RichText::new(if bridge.is_connected() {
                                            "Runtime ready"
                                        } else {
                                            "Runtime offline"
                                        })
                                        .size(11.5)
                                        .color(if bridge.is_connected() { MINT } else { MUTED }),
                                    );
                                });
                                ui.label(RichText::new("Local workspace").size(10.5).color(MUTED));
                            });
                    });
            });
        egui::CentralPanel::default()
            .frame(egui::Frame::new().fill(BG).inner_margin(24))
            .show_inside(ui, |ui| {
                if self.page != Page::Projects {
                    self.header(ui, bridge);
                    ui.add_space(20.0);
                }
                if let Some((error, message)) = self.notice.clone() {
                    egui::Frame::new()
                        .fill(if error {
                            Color32::from_rgb(65, 35, 42)
                        } else {
                            Color32::from_rgb(29, 55, 51)
                        })
                        .corner_radius(12)
                        .inner_margin(14)
                        .show(ui, |ui| {
                            ui.horizontal_wrapped(|ui| {
                                ui.label(message);
                                if ui.small_button("Dismiss").clicked() {
                                    self.notice = None;
                                }
                            });
                        });
                    ui.add_space(8.0);
                }
                if self.page != Page::Projects && self.project_id.is_empty() {
                    empty(
                        ui,
                        "Choose a project",
                        "Open a project from your library to start building.",
                    );
                } else {
                    egui::ScrollArea::vertical()
                        .id_salt(("maker_content", self.page as u8))
                        .auto_shrink([false, false])
                        .show(ui, |ui| match self.page {
                            Page::Projects => self.projects_ui(ui, bridge),
                            Page::Overview => self.overview_ui(ui, bridge),
                            Page::Workshop => self.workshop_ui(ui, bridge),
                            Page::Memory => self.memory_ui(ui, bridge),
                            Page::Debugger => self.debugger_ui(ui, bridge),
                            Page::Discovery => self.discovery_ui(ui, bridge),
                            Page::GameData => self.game_data_ui(ui, bridge),
                            Page::Recovery => self.recovery_ui(ui, bridge),
                            Page::Files => self.files_ui(ui, bridge),
                            Page::Advanced => self.advanced_ui(ui, bridge),
                        });
                }
            });
        if !self.pending.is_empty() || bridge.is_connected() {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
    }

    fn nav(&mut self, ui: &mut Ui, page: Page, bridge: &mut Bridge) {
        let icon = match page {
            Page::Projects => Icon::Folder,
            Page::Overview => Icon::Sliders,
            Page::Workshop => Icon::Code,
            Page::Memory => Icon::Activity,
            Page::Debugger => Icon::Shield,
            Page::Discovery | Page::GameData => Icon::Search,
            Page::Recovery => Icon::Refresh,
            Page::Files => Icon::Import,
            Page::Advanced => Icon::Settings,
        };
        if visual::nav(
            ui,
            page.title(),
            icon,
            self.page == page,
            page == Page::Projects || !self.project_id.is_empty(),
        )
        .clicked()
        {
            self.page = page;
            match page {
                Page::GameData => self.game_data = Default::default(),
                Page::Files => self.send(
                    bridge,
                    "maker.files.list",
                    self.params(json!({})),
                    ResultKind::Files,
                ),
                Page::Debugger => self.send(
                    bridge,
                    "maker.debug.status",
                    self.params(json!({})),
                    ResultKind::DebugStatus,
                ),
                _ => {}
            }
        }
    }

    fn header(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.horizontal(|ui| {
            ui.vertical(|ui| {
                studio_ui::eyebrow(ui, &text(&self.project_edit, "displayName").to_uppercase());
                ui.add_space(5.0);
                ui.label(
                    RichText::new(self.page.title())
                        .size(27.0)
                        .strong()
                        .color(TEXT),
                );
            });
            if !self.project_id.is_empty() && self.page != Page::Projects {
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let attached = self.attached();
                    if attached {
                        if ui.add(studio_ui::secondary_button("Detach")).clicked() {
                            self.send(bridge, "maker.detach", json!({}), ResultKind::Status);
                        }
                    } else if ui
                        .add_enabled(
                            bridge.is_connected(),
                            studio_ui::primary_button("Attach game"),
                        )
                        .clicked()
                    {
                        let mut params = self.params(json!({}));
                        if self.selected_process["processId"].is_number() {
                            params["processId"] = self.selected_process["processId"].clone();
                            params["startTimeUtcTicks"] =
                                json!(text(&self.selected_process, "startTimeUtcTicks"));
                        }
                        self.send(bridge, "maker.attach", params, ResultKind::Status);
                    }
                    if ui
                        .add_enabled(
                            bridge.is_connected(),
                            studio_ui::secondary_button("Launch game"),
                        )
                        .clicked()
                    {
                        self.send(
                            bridge,
                            "maker.launch",
                            self.params(json!({})),
                            ResultKind::Output("launch"),
                        );
                    }
                    studio_ui::badge(
                        ui,
                        if attached { "Attached" } else { "Detached" },
                        if attached { MINT } else { MUTED },
                    );
                });
            }
        });
    }

    fn projects_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        let active: Vec<_> = self
            .projects
            .iter()
            .filter(|p| p["archived"] != true)
            .collect();
        let control_count: usize = active.iter().map(|p| array(&p["controls"]).len()).sum();
        let hero = studio_ui::card()
            .fill(Color32::from_rgb(22, 26, 42))
            .inner_margin(26)
            .show(ui, |ui| {
                let width = ui.available_width();
                ui.set_min_height(143.0);
                ui.allocate_ui(egui::vec2((width - 210.0).max(330.0), 143.0), |ui| {
                    studio_ui::eyebrow(ui, "YOUR CREATIVE WORKSPACE");
                    ui.add_space(8.0);
                    ui.label(
                        RichText::new("Build something powerful.")
                            .size(30.0)
                            .strong()
                            .color(TEXT),
                    );
                    ui.add_space(6.0);
                    ui.label(
                        RichText::new("Your games. Your tools. All in one place.")
                            .size(13.5)
                            .color(MUTED),
                    );
                    ui.add_space(16.0);
                    ui.horizontal(|ui| {
                        studio_ui::badge(ui, &format!("{} projects", active.len()), PRIMARY);
                        studio_ui::badge(ui, &format!("{control_count} controls"), MINT);
                    });
                });
            });
        if hero.response.rect.width() > 650.0 {
            visual::hero_art(
                ui.painter(),
                egui::Rect::from_center_size(
                    egui::pos2(
                        hero.response.rect.right() - 127.0,
                        hero.response.rect.center().y,
                    ),
                    egui::vec2(222.0, 172.0),
                ),
            );
        }
        ui.add_space(23.0);
        ui.horizontal(|ui| {
            ui.label(RichText::new("Project library").size(18.0).strong().color(TEXT));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center),|ui| {
                if ui.add(studio_ui::primary_button("New project")).clicked(){self.new_project_open = !self.new_project_open;}
                if ui.add(studio_ui::secondary_button("Import package")).clicked() && self.can_change_project() && let Some(path)=rfd::FileDialog::new().pick_file() {
                    self.send(bridge,"maker.project.import",json!({"projectId":"00000000-0000-0000-0000-000000000000","path":path.display().to_string(),"executablePath":""}),ResultKind::Project{select:true});
                }
            });
        });
        ui.add_space(13.0);
        if self.new_project_open {
            card(ui, |ui| {
                studio_ui::section_heading(
                    ui,
                    "Start a new project",
                    "Choose a game executable or a running process.",
                );
                ui.add_space(12.0);
                field(ui, "Project name", &mut self.new_name);
                ui.horizontal(|ui| {
                    ui.add_sized(
                        [145.0, 36.0],
                        egui::Label::new(RichText::new("Executable").color(MUTED)),
                    );
                    ui.add(
                        egui::TextEdit::singleline(&mut self.new_path)
                            .desired_width((ui.available_width() - 210.0).max(120.0))
                            .margin(egui::vec2(12.0, 9.0))
                            .hint_text("Path to the game's .exe"),
                    );
                    if ui.add(studio_ui::secondary_button("Browse")).clicked()
                        && let Some(path) = rfd::FileDialog::new()
                            .add_filter("Executable", &["exe"])
                            .pick_file()
                    {
                        self.new_path = path.display().to_string();
                    }
                    if ui.add(studio_ui::secondary_button("Processes")).clicked() {
                        self.send(bridge, "maker.processes", json!({}), ResultKind::Processes);
                    }
                });
                if !self.processes.is_empty() {
                    egui::ComboBox::from_id_salt("new_project_process")
                        .selected_text("Choose a running executable…")
                        .width(400.0)
                        .show_ui(ui, |ui| {
                            for process in self.processes.clone() {
                                let path = text(&process, "executablePath");
                                if !path.is_empty()
                                    && ui
                                        .selectable_label(
                                            false,
                                            format!(
                                                "{} · {}",
                                                text(&process, "name"),
                                                text(&process, "processId")
                                            ),
                                        )
                                        .clicked()
                                {
                                    self.new_path = path;
                                    if self.new_name.is_empty() {
                                        self.new_name = text(&process, "name");
                                    }
                                }
                            }
                        });
                }
                ui.add_space(9.0);
                ui.horizontal(|ui| {
                if ui.add_enabled(!self.new_name.trim().is_empty() && !self.new_path.trim().is_empty() && !self.busy("maker.createProject"), studio_ui::primary_button("Create project")).clicked()
                    && self.can_change_project() {
                        self.send(bridge, "maker.createProject", json!({"displayName":self.new_name.trim(),"executablePath":self.new_path.trim()}), ResultKind::Project { select: true });
                    }
                if ui.add(studio_ui::secondary_button("Cancel")).clicked(){self.new_project_open=false;}
                });
            });
            ui.add_space(15.0);
        }
        ui.horizontal(|ui| {
            studio_ui::icon(ui, Icon::Search, 18.0, MUTED);
            ui.add(
                egui::TextEdit::singleline(&mut self.search)
                    .hint_text("Search projects")
                    .desired_width((ui.available_width() - 260.0).max(180.0))
                    .margin(egui::vec2(12.0, 9.0)),
            );
            ui.checkbox(&mut self.show_archived, "Archived");
            if ui.add(studio_ui::secondary_button("Refresh")).clicked() {
                self.send(bridge, "maker.reload", json!({}), ResultKind::Library);
            }
        });
        ui.add_space(16.0);
        let projects: Vec<_> = self
            .projects
            .iter()
            .filter(|p| search_matches(p, &self.search, self.show_archived))
            .cloned()
            .collect();
        if projects.is_empty() {
            empty(
                ui,
                "Your next project starts here",
                "Create a project from an executable, or import a trainer package below.",
            );
        }
        let columns = ((ui.available_width() / 275.0).floor() as usize).clamp(1, 4);
        for row in projects.chunks(columns) {
            ui.columns(columns, |uis| {
                for (i, profile) in row.iter().enumerate() {
                    let response = visual::project_tile(
                        &mut uis[i],
                        profile,
                        text(profile, "id") == self.project_id,
                    );
                    if response.clicked() {
                        if profile["archived"] == true {
                            self.send(
                                bridge,
                                "maker.project.restore",
                                scoped(&text(profile, "id"), json!({})),
                                ResultKind::Project { select: false },
                            );
                        } else if self.can_change_project() {
                            self.select_project(profile.clone());
                        }
                    }
                }
            });
            ui.add_space(16.0);
        }
    }

    fn overview_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        studio_ui::inset_card().show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                studio_ui::avatar(ui, &text(&self.project_edit, "displayName"), 52.0, true);
                ui.add_space(9.0);
                ui.vertical(|ui| {
                    ui.label(
                        RichText::new(text(&self.project_edit, "displayName"))
                            .size(18.0)
                            .strong()
                            .color(TEXT),
                    );
                    let path = text(&self.project_edit, "executablePath");
                    ui.label(
                        RichText::new(path.rsplit(['\\', '/']).next().unwrap_or(&path))
                            .size(12.0)
                            .color(MUTED),
                    );
                });
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(studio_ui::secondary_button("Open workshop"))
                        .clicked()
                    {
                        self.page = Page::Workshop;
                    }
                    studio_ui::badge(
                        ui,
                        &format!("{} controls", array(&self.project_edit["controls"]).len()),
                        PRIMARY,
                    );
                });
            });
        });
        ui.add_space(18.0);
        card(ui, |ui| {
            studio_ui::section_heading(
                ui,
                "Project settings",
                "Configure how this game launches and connects.",
            );
            ui.add_space(18.0);
            self.project_dirty |= json_field(ui, "Name", &mut self.project_edit, "displayName");
            for (label, key) in [
                ("Game executable", "executablePath"),
                ("Launch executable", "launchExecutablePath"),
                ("Arguments", "launchArguments"),
                ("Working directory", "workingDirectory"),
                ("Icon path", "iconPath"),
            ] {
                self.project_dirty |= json_field(ui, label, &mut self.project_edit, key);
            }
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(
                        self.project_dirty && !self.busy("maker.project.save"),
                        studio_ui::primary_button("Save settings"),
                    )
                    .clicked()
                {
                    self.send(
                        bridge,
                        "maker.project.save",
                        profile_save(&self.project_edit),
                        ResultKind::Project { select: false },
                    );
                }
                if ui
                    .add_enabled(
                        self.project_dirty,
                        studio_ui::secondary_button("Discard changes"),
                    )
                    .clicked()
                    && let Some(p) = self
                        .projects
                        .iter()
                        .find(|p| text(p, "id") == self.project_id)
                {
                    self.project_edit = p.clone();
                    self.project_dirty = false;
                }
                if self.project_dirty {
                    studio_ui::badge(ui, "Unsaved changes", PRIMARY);
                }
            });
            egui::CollapsingHeader::new("Debug & source settings").show(ui, |ui| {
                self.project_dirty |=
                    json_field(ui, "Source root", &mut self.project_edit, "sourceRoot");
                self.project_dirty |= json_choice(
                    ui,
                    "Backend",
                    &mut self.project_edit,
                    "backend",
                    &["Auto", "Clr", "Mono"],
                );
                self.project_dirty |=
                    json_field(ui, "Mono endpoint", &mut self.project_edit, "monoEndpoint");
            });
        });
        ui.add_space(18.0);
        card(ui, |ui| {
            studio_ui::section_heading(
                ui,
                "Ready for your Trainer",
                "Publish a tested snapshot to your Trainer library.",
            );
            ui.add_space(16.0);
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add(studio_ui::secondary_button("Check readiness"))
                    .clicked()
                {
                    self.send(
                        bridge,
                        "maker.project.readiness",
                        self.params(json!({})),
                        ResultKind::Output("readiness"),
                    );
                }
                if ui
                    .add_enabled(
                        !self.project_dirty && !self.control_dirty && !self.busy("maker.publish"),
                        studio_ui::primary_button("Publish to Trainer"),
                    )
                    .clicked()
                {
                    self.send(
                        bridge,
                        "maker.publish",
                        self.params(json!({})),
                        ResultKind::Output("publication"),
                    );
                }
                if ui.button("Accept current executable build").clicked() {
                    self.send(
                        bridge,
                        "maker.acceptBuild",
                        self.params(json!({})),
                        ResultKind::Project { select: false },
                    );
                }
            });
            ui.label(
                RichText::new(if self.status["buildAccepted"] == true && self.attached() {
                    "Attached executable matches the accepted build."
                } else {
                    "Review game updates before accepting a new executable build."
                })
                .small()
                .color(MUTED),
            );
            if let Some(value) = self.outputs.get("readiness") {
                result_ui(ui, value);
            }
            ui.separator();
            ui.horizontal(|ui| {
                if ui.button("Refresh running instances").clicked() {
                    self.send(bridge, "maker.processes", json!({}), ResultKind::Processes);
                }
                egui::ComboBox::from_id_salt("attach_process")
                    .selected_text(if self.selected_process.is_null() {
                        "Automatic matching instance".into()
                    } else {
                        format!("PID {}", text(&self.selected_process, "processId"))
                    })
                    .show_ui(ui, |ui| {
                        if ui
                            .selectable_label(
                                self.selected_process.is_null(),
                                "Automatic matching instance",
                            )
                            .clicked()
                        {
                            self.selected_process = Value::Null;
                        }
                        for p in self.processes.iter().filter(|p| {
                            text(p, "executablePath")
                                .eq_ignore_ascii_case(&text(&self.project_edit, "executablePath"))
                        }) {
                            if ui
                                .selectable_label(
                                    self.selected_process == *p,
                                    format!("{} · PID {}", text(p, "name"), text(p, "processId")),
                                )
                                .clicked()
                            {
                                self.selected_process = p.clone();
                            }
                        }
                    });
            });
        });
        ui.add_space(12.0);
        egui::CollapsingHeader::new("Project management").show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui.button("Duplicate project").clicked() {
                    self.send(
                        bridge,
                        "maker.project.duplicate",
                        self.params(json!({})),
                        ResultKind::Project { select: false },
                    );
                }
                if ui.button("Export package…").clicked()
                    && let Some(path) = rfd::FileDialog::new()
                        .set_file_name(format!(
                            "{}.trainer",
                            text(&self.project_edit, "displayName")
                        ))
                        .save_file()
                {
                    self.send(
                        bridge,
                        "maker.project.export",
                        self.params(json!({"path":path.display().to_string()})),
                        ResultKind::Output("package"),
                    );
                }
                if ui
                    .add_enabled(
                        !self.project_dirty && !self.control_dirty,
                        egui::Button::new("Archive project"),
                    )
                    .clicked()
                {
                    self.send(
                        bridge,
                        "maker.project.archive",
                        self.params(json!({})),
                        ResultKind::Project { select: false },
                    );
                }
                if ui.button("Unpublish").clicked() {
                    self.send(
                        bridge,
                        "maker.project.unpublish",
                        self.params(json!({})),
                        ResultKind::Output("publication"),
                    );
                }
            });
            ui.label(
                RichText::new("Archived projects can be restored from the library.")
                    .small()
                    .color(MUTED),
            );
        });
    }

    fn tick(&mut self, bridge: &mut Bridge) {
        if bridge.is_connected() && !self.initialized {
            self.initialized = true;
            self.send(bridge, "maker.library", json!({}), ResultKind::Library);
            self.send(bridge, "maker.status", json!({}), ResultKind::Status);
        }
        if bridge.is_connected()
            && self.last_status.elapsed() > Duration::from_secs(2)
            && !self.busy("maker.status")
        {
            self.last_status = Instant::now();
            self.send(bridge, "maker.status", json!({}), ResultKind::Status);
        }
        if !bridge.is_connected() {
            self.initialized = false;
        }
        let events: Vec<_> = bridge
            .events()
            .iter()
            .map(|e| (e.name.clone(), e.data.clone()))
            .collect();
        for (name, data) in events {
            match name.as_str() {
                "maker.log" => self.log(data.as_str().unwrap_or("").to_owned()),
                "script.log" => self.log(text(&data, "message")),
                "maker.helper.progress" | "maker.build.progress" => {
                    self.log(text(&data, "message"))
                }
                "debug.state" => {
                    self.debugger.status["state"] = data;
                    self.debugger.frame_id = 0;
                    self.outputs.remove("locals");
                    self.outputs.remove("stack");
                }
                "session.exited" => {
                    self.status = Value::Null;
                    self.memory.invalidate();
                    self.log("Target exited. Memory results retired.".into());
                }
                "worker.disconnected" => {
                    self.status = Value::Null;
                    self.memory.invalidate();
                    self.log(format!("Runtime disconnected: {data}"));
                }
                "scan.progress" => {
                    self.memory.progress = data.clone();
                    if data["state"] != "running" {
                        self.memory.needs_results = true;
                    }
                }
                "script.state" => {
                    self.outputs.insert("script_state".into(), data);
                }
                _ => {}
            }
        }
        let pending = std::mem::take(&mut self.pending);
        for operation in pending {
            if let Some(reply) = bridge.take_reply(operation.id) {
                match reply {
                    Ok(value) => self.completed(bridge, operation, value),
                    Err(error) => {
                        if operation.method == "maker.helper" {
                            self.helper_operation.clear();
                        }
                        self.fail(format!("{}: {error}", operation.method));
                    }
                }
            } else {
                self.pending.push(operation);
            }
        }
        if self.page == Page::Memory
            && self.attached()
            && (self.memory.needs_results || self.memory.results["running"] == true)
            && self.last_results.elapsed() > Duration::from_millis(700)
            && !self.busy("maker.memory.results")
        {
            self.last_results = Instant::now();
            self.memory.needs_results = false;
            self.memory_request(
                bridge,
                "maker.memory.results",
                json!({"offset":self.memory.offset}),
                ResultKind::Memory,
            );
        }
    }

    fn completed(&mut self, bridge: &mut Bridge, op: Pending, value: Value) {
        let current = op.project.is_empty() || op.project == self.project_id;
        // Results from an older memory attachment or paused frame cannot be used
        // by a new session, even when the same project is selected again.
        if op.method.starts_with("maker.memory.")
            && op.params["sessionId"] != self.status["memory"]["sessionId"]
        {
            return;
        }
        if matches!(
            op.method.as_str(),
            "maker.debug.locals"
                | "maker.debug.stack"
                | "maker.debug.children"
                | "maker.debug.evaluate"
        ) && op.params["generation"] != self.debugger.status["state"]["generation"]
        {
            return;
        }
        if value["success"] == false {
            let message = text(&value, "message");
            if !message.is_empty() {
                self.fail(message);
            }
        }
        if !matches!(
            op.kind,
            ResultKind::Status
                | ResultKind::Library
                | ResultKind::Memory
                | ResultKind::Completion { .. }
        ) {
            let message = text(&value, "message");
            self.log(if message.is_empty() {
                format!("{} completed", op.method)
            } else {
                message
            });
        }
        match op.kind {
            ResultKind::Library => {
                self.projects = array(&value["profiles"]);
                if !self.project_id.is_empty()
                    && !self.project_dirty
                    && let Some(project) = self
                        .projects
                        .iter()
                        .find(|p| text(p, "id") == self.project_id)
                {
                    self.project_edit = project.clone();
                }
            }
            ResultKind::Status => {
                if self.status["memory"]["sessionId"] != value["memory"]["sessionId"] {
                    self.memory.invalidate();
                }
                self.status = value;
            }
            ResultKind::Processes => self.processes = array(&value),
            ResultKind::Project { select } => {
                self.upsert_project(&value);
                if select {
                    if self.can_change_project() {
                        self.select_project(value);
                        self.new_name.clear();
                        self.new_path.clear();
                    } else {
                        self.log("The new project is ready in the library. Current edits were preserved.".into());
                    }
                } else if text(&value, "id") == self.project_id {
                    if op.method == "maker.project.save"
                        && profile_save(&self.project_edit) == op.params
                        || !self.project_dirty
                    {
                        self.project_edit = value.clone();
                        self.project_dirty = false;
                    }
                    self.files = array(&value["files"]);
                    if value["archived"] == true {
                        self.project_id.clear();
                        self.project_edit = Value::Null;
                        self.page = Page::Projects;
                        self.control = Value::Null;
                        self.control_dirty = false;
                    }
                }
            }
            ResultKind::ControlSaved => {
                self.upsert_project(&value);
                if current && op.control_id == self.control["id"] {
                    let unchanged = op.method == "maker.saveControl"
                        && op.params["control"] == self.control
                        || op.method == "maker.deleteControl" && !self.control_dirty;
                    if unchanged {
                        if let Some(control) = array(&value["controls"])
                            .into_iter()
                            .find(|c| c["id"] == self.control["id"])
                        {
                            self.load_control(control);
                        } else {
                            self.control = Value::Null;
                            self.control_original = Value::Null;
                            self.control_dirty = false;
                        }
                    }
                    if !self.project_dirty {
                        self.project_edit = value;
                    }
                }
            }
            ResultKind::Helper => {
                self.helper_operation.clear();
                if value["profile"].is_object() {
                    self.upsert_project(&value["profile"]);
                }
                if current && value["cancelled"] != true {
                    if value["profile"].is_object() && !self.project_dirty {
                        self.project_edit = value["profile"].clone();
                    }
                    if value["starter"].is_object() && !self.control_dirty {
                        self.load_control(value["starter"].clone());
                    }
                    self.outputs
                        .insert("helper".into(), value["helper"].clone());
                }
            }
            ResultKind::GameData(epoch) => {
                if current && self.game_data.epoch == epoch {
                    self.game_data.accept(&op.params, value);
                }
            }
            ResultKind::Output(key) => {
                let source_current = match key {
                    "compile" => {
                        op.control_id == self.control["id"]
                            && op.params["code"] == self.control["script"]
                    }
                    "compile_off" => {
                        op.control_id == self.control["id"]
                            && op.params["code"] == self.control["disableScript"]
                    }
                    _ => true,
                };
                if current && source_current {
                    self.outputs.insert(key.into(), value);
                }
            }
            ResultKind::Memory => {
                if current && self.memory.accepts(&self.status, &value) {
                    match op.method.as_str() {
                        "maker.memory.results" => self.memory.results = value,
                        "maker.memory.scan" | "maker.memory.refine" => {
                            self.memory.needs_results = true;
                            self.memory.results = Value::Null;
                        }
                        "maker.memory.pointerSearch" | "maker.memory.pointerRescan" => {
                            self.memory.search_id = text(&value, "searchId");
                            self.memory.pointer_result = value;
                        }
                        "maker.memory.pointerResults" => self.memory.pointer_result = value,
                        "maker.memory.moduleRecipe" => {
                            self.memory.recipe = value["recipe"].clone();
                            self.memory.detail = value;
                        }
                        _ => self.memory.detail = value,
                    }
                }
            }
            ResultKind::MemoryPromote => {
                if current && !self.control_dirty {
                    self.load_control(value);
                    self.control_dirty = true;
                    self.page = Page::Workshop;
                }
            }
            ResultKind::DebugStatus => {
                if current {
                    self.debugger.status = value;
                }
            }
            ResultKind::Debug(key) => {
                if current {
                    self.outputs.insert(key.into(), value);
                    if matches!(
                        op.method.as_str(),
                        "maker.debug.pause"
                            | "maker.debug.continue"
                            | "maker.debug.step"
                            | "maker.debug.detach"
                    ) {
                        self.send(
                            bridge,
                            "maker.debug.status",
                            self.params(json!({})),
                            ResultKind::DebugStatus,
                        );
                    }
                }
            }
            ResultKind::Discovery => {
                if current {
                    if value["snapshotId"].is_string() {
                        self.discovery.snapshot = text(&value, "snapshotId");
                    }
                    self.discovery.result = value;
                }
            }
            ResultKind::Recovery => {
                if current {
                    if value["snapshotId"].is_string() {
                        self.recovery.snapshot = text(&value, "snapshotId");
                    }
                    if value["documentId"].is_string() {
                        self.recovery.document_id = text(&value, "documentId");
                    }
                    self.recovery.result = value;
                }
            }
            ResultKind::Files => {
                if current {
                    self.files = array(&value);
                }
            }
            ResultKind::InputPreview => {
                if current
                    && op.control_id == self.control["id"]
                    && op.params["code"] == self.control["script"]
                    && (self.control["kind"] != "ScriptToggle"
                        || op.params["disableCode"] == self.control["disableScript"])
                    && op.params["parameters"] == self.control["parameters"]
                {
                    self.outputs.insert("inputs".into(), value);
                }
            }
            ResultKind::Completion { source, off } => {
                if current {
                    let key = if off { "disableScript" } else { "script" };
                    if op.control_id == self.control["id"] && text(&self.control, key) == source {
                        self.completion = value;
                        self.completion_source = source;
                        self.completion_off = off;
                    }
                }
            }
        }
    }

    fn send(&mut self, bridge: &mut Bridge, method: &str, params: Value, kind: ResultKind) {
        if !bridge.is_connected() {
            self.fail(
                "Runtime is offline. Choose a valid runtime folder in application settings.".into(),
            );
            return;
        }
        if self.busy(method) {
            return;
        }
        let id = bridge.request(method, params.clone());
        self.pending.push(Pending {
            id,
            method: method.into(),
            kind,
            project: self.project_id.clone(),
            control_id: self.control["id"].clone(),
            params,
        });
    }

    fn busy(&self, method: &str) -> bool {
        self.pending.iter().any(|p| p.method == method)
    }
    fn params(&self, extra: Value) -> Value {
        scoped(&self.project_id, extra)
    }
    fn attached(&self) -> bool {
        text(&self.status, "projectId") == self.project_id
            && self.status["memory"]["attached"] == true
    }
    fn log(&mut self, text: String) {
        if !text.is_empty() {
            self.activity.push_back(text);
            while self.activity.len() > 200 {
                self.activity.pop_front();
            }
        }
    }
    fn fail(&mut self, text: String) {
        self.log(text.clone());
        self.notice = Some((true, text));
    }
    fn upsert_project(&mut self, value: &Value) {
        if !value["id"].is_string() {
            return;
        }
        if let Some(p) = self.projects.iter_mut().find(|p| p["id"] == value["id"]) {
            *p = value.clone();
        } else {
            self.projects.push(value.clone());
        }
    }
    fn can_change_project(&mut self) -> bool {
        if self.project_dirty || self.control_dirty {
            self.fail("Save or discard your project settings and control edits before switching projects.".into());
            false
        } else if !self.helper_operation.is_empty()
            || self.busy("maker.saveControl")
            || self.busy("maker.project.save")
        {
            self.fail(
                "Wait for the current save or helper generation before switching projects.".into(),
            );
            false
        } else {
            true
        }
    }
    fn select_project(&mut self, value: Value) {
        self.new_project_open = false;
        self.project_id = text(&value, "id");
        self.project_edit = value;
        self.project_dirty = false;
        self.page = Page::Overview;
        self.control = Value::Null;
        self.control_original = Value::Null;
        self.control_dirty = false;
        self.completion = Value::Null;
        self.selected_process = Value::Null;
        self.memory = Default::default();
        self.debugger = Default::default();
        self.discovery = Default::default();
        self.game_data = Default::default();
        self.recovery = Default::default();
        self.files.clear();
        self.outputs.clear();
        self.notice = None;
    }
    fn load_control(&mut self, value: Value) {
        self.recipe_text = serde_json::to_string_pretty(&value["recipe"]).unwrap_or_default();
        self.control_original = value.clone();
        self.control = value;
        self.control_dirty = false;
        self.edit_off = false;
        self.completion = Value::Null;
        self.input_values.clear();
        self.outputs.remove("compile");
        self.outputs.remove("inputs");
    }
}

fn card(ui: &mut Ui, contents: impl FnOnce(&mut Ui)) {
    studio_ui::card().show(ui, |ui| {
        ui.set_width(ui.available_width());
        contents(ui);
    });
}
fn empty(ui: &mut Ui, title: &str, description: &str) {
    studio_ui::card().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.add_space(22.0);
        ui.vertical_centered(|ui| {
            let (rect, _) = ui.allocate_exact_size(egui::vec2(58.0, 58.0), egui::Sense::hover());
            ui.painter()
                .rect_filled(rect, 17, Color32::from_rgb(40, 37, 63));
            studio_ui::paint_icon(ui.painter(), rect.shrink(16.0), Icon::Folder, PRIMARY);
            ui.add_space(16.0);
            ui.label(RichText::new(title).size(21.0).strong().color(TEXT));
            ui.add_space(6.0);
            ui.label(RichText::new(description).size(13.0).color(MUTED));
        });
        ui.add_space(22.0);
    });
}
fn field(ui: &mut Ui, label: &str, value: &mut String) -> bool {
    ui.horizontal(|ui| {
        ui.add_sized(
            [145.0, 36.0],
            egui::Label::new(RichText::new(label).size(12.5).color(MUTED)),
        );
        ui.add(
            egui::TextEdit::singleline(value)
                .desired_width(ui.available_width().min(700.0))
                .margin(egui::vec2(12.0, 9.0))
                .min_size(egui::vec2(0.0, 36.0)),
        )
        .changed()
    })
    .inner
}
fn input(value: &mut String) -> egui::TextEdit<'_> {
    egui::TextEdit::singleline(value)
        .margin(egui::vec2(12.0, 9.0))
        .min_size(egui::vec2(0.0, 36.0))
}
fn json_field(ui: &mut Ui, label: &str, value: &mut Value, key: &str) -> bool {
    let mut s = text(value, key);
    let changed = field(ui, label, &mut s);
    if changed {
        value[key] = json!(s);
    }
    changed
}
fn choice(ui: &mut Ui, label: &str, value: &mut String, choices: &[&str]) -> bool {
    let previous = value.clone();
    ui.horizontal(|ui| {
        ui.label(label);
        egui::ComboBox::from_id_salt(label)
            .selected_text(value.as_str())
            .show_ui(ui, |ui| {
                for option in choices {
                    ui.selectable_value(value, (*option).into(), *option);
                }
            });
    });
    *value != previous
}
fn json_choice(ui: &mut Ui, label: &str, value: &mut Value, key: &str, choices: &[&str]) -> bool {
    let mut s = text(value, key);
    let changed = choice(ui, label, &mut s, choices);
    if changed {
        value[key] = json!(s);
    }
    changed
}
fn result_ui(ui: &mut Ui, value: &Value) {
    if value.is_null() {
        return;
    }
    if let Some(text) = value.as_str() {
        ui.label(text);
        return;
    }
    if let Some(message) = value.get("message").and_then(Value::as_str)
        && !message.is_empty()
    {
        ui.label(message);
    }
    if let Some(items) = value.get("diagnostics").and_then(Value::as_array) {
        for d in items {
            if d.is_string() {
                ui.label(d.as_str().unwrap_or_default());
            } else {
                ui.label(format!(
                    "{} · line {}:{}  {}",
                    text(d, "severity"),
                    text(d, "line"),
                    text(d, "column"),
                    text(d, "message")
                ));
            }
        }
    }
    egui::CollapsingHeader::new("Details")
        .id_salt(ui.next_auto_id())
        .show(ui, |ui| {
            let mut output = serde_json::to_string_pretty(value).unwrap_or_default();
            ui.add(
                egui::TextEdit::multiline(&mut output)
                    .code_editor()
                    .desired_width(f32::INFINITY)
                    .desired_rows(8)
                    .interactive(false),
            );
        });
}

fn read_only_method(method: &str) -> bool {
    matches!(
        method,
        "maker.library"
            | "maker.reload"
            | "maker.status"
            | "maker.processes"
            | "maker.complete"
            | "maker.complete.description"
            | "maker.inputs.preview"
            | "maker.compile"
            | "maker.project.readiness"
            | "maker.helper.current"
            | "maker.helper.members"
            | "maker.helper.runtime.inspect"
            | "maker.files.list"
            | "maker.build.settings"
            | "maker.memory.modules"
            | "maker.memory.results"
            | "maker.memory.read"
            | "maker.memory.resolve"
            | "maker.memory.moduleRecipe"
            | "maker.memory.pointerResults"
            | "maker.debug.status"
            | "maker.debug.preferences"
            | "maker.debug.source"
            | "maker.debug.breakpoints"
            | "maker.debug.threads"
            | "maker.debug.stack"
            | "maker.debug.locals"
            | "maker.debug.evaluate"
            | "maker.debug.children"
            | "maker.debug.modules"
            | "maker.debug.methods"
            | "maker.discovery.search"
            | game_data::METHOD
            | "maker.discovery.ids"
            | "maker.discovery.type"
            | "maker.discovery.members"
            | "maker.discovery.read"
            | "maker.discovery.collection"
            | "maker.recovery.managedTypes"
            | "maker.recovery.managedMethods"
            | "maker.recovery.nativeItems"
            | "maker.recovery.il2CppTypes"
            | "maker.authoring.context"
            | "maker.authoring.unity.inspect"
            | "maker.draft.list"
            | "maker.draft.load"
    )
}

#[cfg(test)]
mod state_tests {
    use super::*;

    fn operation(state: &MakerState, method: &str, kind: ResultKind, params: Value) -> Pending {
        Pending {
            id: 1,
            method: method.into(),
            kind,
            project: state.project_id.clone(),
            control_id: state.control["id"].clone(),
            params,
        }
    }

    fn editing() -> MakerState {
        let mut state = MakerState::default();
        let control = contracts::fresh_control();
        let profile = json!({"id":"p","displayName":"Fixture","controls":[control],"files":[]});
        state.upsert_project(&profile);
        state.select_project(profile);
        state.load_control(control);
        state
    }

    #[test]
    fn async_save_preserves_newer_control_edits_and_unknown_fields() {
        let mut state = editing();
        state.control["futureVersionMetadata"] = json!({"retained":true});
        state.control_dirty = true;
        let saved = state.control.clone();
        let op = operation(
            &state,
            "maker.saveControl",
            ResultKind::ControlSaved,
            state.params(json!({"control":saved})),
        );
        state.control["script"] = json!("Log(\"newer edits\");");
        let response = json!({"id":"p","controls":[saved],"files":[]});
        state.completed(&mut Bridge::disconnected("test"), op, response);
        assert_eq!(state.control["script"], "Log(\"newer edits\");");
        assert_eq!(state.control["futureVersionMetadata"]["retained"], true);
        assert!(state.has_unsaved_changes());
    }

    #[test]
    fn async_project_save_preserves_newer_settings() {
        let mut state = editing();
        state.project_dirty = true;
        let op = operation(
            &state,
            "maker.project.save",
            ResultKind::Project { select: false },
            profile_save(&state.project_edit),
        );
        let response = state.project_edit.clone();
        state.project_edit["displayName"] = json!("Newer title");
        state.completed(&mut Bridge::disconnected("test"), op, response);
        assert_eq!(state.project_edit["displayName"], "Newer title");
        assert!(state.has_unsaved_changes());
    }

    #[test]
    fn input_preview_for_previous_control_is_discarded() {
        let mut state = editing();
        let op = operation(
            &state,
            "maker.inputs.preview",
            ResultKind::InputPreview,
            json!({"code":state.control["script"],"parameters":state.control["parameters"]}),
        );
        state.load_control(contracts::fresh_control());
        state.completed(
            &mut Bridge::disconnected("test"),
            op,
            json!({"parameters":[{"key":"old"}]}),
        );
        assert!(!state.outputs.contains_key("inputs"));
    }

    #[test]
    fn delayed_results_cannot_revive_previous_memory_attachment() {
        let mut state = editing();
        let op = operation(
            &state,
            "maker.memory.results",
            ResultKind::Memory,
            json!({"sessionId":"old"}),
        );
        state.status = json!({"projectId":"p","memory":{"attached":true,"sessionId":"new"}});
        state.completed(
            &mut Bridge::disconnected("test"),
            op,
            json!({"sessionId":"old","items":[{"address":"0x1234"}]}),
        );
        assert!(state.memory.results.is_null());
    }

    #[test]
    fn dirty_control_survives_navigation_to_library_and_blocks_project_switch() {
        let mut state = editing();
        state.control["script"] = json!("unfinished(");
        state.control_dirty = true;
        state.page = Page::Projects;
        assert!(!state.can_change_project());
        assert_eq!(state.control["script"], "unfinished(");
        assert!(state.has_unsaved_changes());
    }

    #[test]
    fn shortcut_registry_identity_changes_with_exact_attachment() {
        let mut state = editing();
        state.projects[0]["controls"][0]["hotkey"] = json!("Ctrl+F5");
        assert!(state.hotkey_bindings().is_empty());
        state.status = json!({"projectId":"p","memory":{"attached":true,"sessionId":"a"}});
        assert_eq!(state.hotkey_bindings().len(), 1);
        let first = state.attachment_key();
        state.status["memory"]["sessionId"] = json!("b");
        assert_ne!(state.attachment_key(), first);
        state.status["projectId"] = json!("different");
        assert!(state.hotkey_bindings().is_empty());
        assert!(state.attachment_key().is_empty());
    }

    #[test]
    fn reconnect_guard_distinguishes_queries_from_writes() {
        let mut state = editing();
        state.pending.push(operation(
            &state,
            "maker.status",
            ResultKind::Status,
            json!({}),
        ));
        assert!(!state.has_pending_mutations());
        state.pending.push(operation(
            &state,
            "maker.saveControl",
            ResultKind::ControlSaved,
            state.params(json!({"control":state.control})),
        ));
        assert!(state.has_pending_mutations());
        for method in [
            "maker.helper",
            "maker.publish",
            "maker.build.create",
            "maker.control.activate",
            "maker.memory.write",
            "maker.project.archive",
        ] {
            assert!(!read_only_method(method));
        }
    }
}
