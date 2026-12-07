use crate::{MakerState, ResultKind};
use egui::Ui;
use serde_json::{Value, json};
use std::time::{Duration, Instant};
use studio_core::Bridge;
use uuid::Uuid;

pub(crate) const METHOD: &str = "maker.discovery.gameData";
pub(crate) struct GameDataView {
    pub epoch: Uuid,
    snapshot: Value,
    page: Value,
    query: String,
    category: &'static str,
    offset: usize,
    next_search: Option<Instant>,
}

impl Default for GameDataView {
    fn default() -> Self {
        Self {
            epoch: Uuid::new_v4(),
            snapshot: Value::Null,
            page: Value::Null,
            query: String::new(),
            category: "all",
            offset: 0,
            next_search: Some(Instant::now()),
        }
    }
}

impl GameDataView {
    pub fn accept(&mut self, request: &Value, page: Value) {
        self.snapshot = page["snapshotId"].clone();
        if request["query"] == self.query
            && request["category"] == self.category
            && request["offset"] == self.offset
        {
            self.page = page;
        }
    }
    fn queue(&mut self, offset: usize, debounce: bool) {
        self.page = Value::Null;
        self.offset = offset;
        self.next_search = Some(
            Instant::now()
                + if debounce {
                    Duration::from_millis(180)
                } else {
                    Duration::ZERO
                },
        );
    }
}

impl MakerState {
    pub(crate) fn is_arma_project(&self) -> bool {
        self.projects
            .iter()
            .find(|p| p["id"] == self.project_id)
            .and_then(|p| p["executablePath"].as_str())
            .and_then(|path| path.rsplit(['/', '\\']).next())
            .is_some_and(|name| name.eq_ignore_ascii_case("ArmaReforgerSteam.exe"))
    }
    pub(crate) fn game_data_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        let busy = self.busy(METHOD);
        let view = &mut self.game_data;
        ui.horizontal_wrapped(|ui| {
            if ui
                .add(
                    crate::input(&mut view.query)
                        .char_limit(256)
                        .hint_text("Search by name, ID, path or player array")
                        .desired_width(340.0),
                )
                .changed()
            {
                view.queue(0, true);
            }
            if ui
                .add_enabled(!busy, egui::Button::new("Reindex"))
                .clicked()
            {
                view.epoch = Uuid::new_v4();
                view.snapshot = Value::Null;
                view.queue(0, false);
            }
        });
        ui.horizontal_wrapped(|ui| {
            for (key, label) in [
                ("all", "All"),
                ("items", "Items"),
                ("players", "Player arrays"),
                ("resources", "Other resources"),
                ("bindings", "Bindings"),
                ("types", "Types"),
            ] {
                if ui.selectable_label(view.category == key, label).clicked()
                    && view.category != key
                {
                    view.category = key;
                    view.queue(0, false);
                }
            }
        });
        if !busy && view.next_search.is_some_and(|at| Instant::now() >= at) {
            view.next_search = None;
            let params = json!({"snapshotId":view.snapshot,"query":view.query,"category":view.category,"offset":view.offset});
            let kind = ResultKind::GameData(view.epoch);
            self.send(bridge, METHOD, self.params(params), kind);
            return;
        }
        if busy || view.next_search.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label(if view.snapshot.is_null() {
                    "Reading installed game data…"
                } else {
                    "Searching…"
                });
            });
        }
        let Some(rows) = view.page["items"].as_array() else {
            return;
        };
        let total = view.page["total"].as_u64().unwrap_or_default() as usize;
        ui.label(if total == 0 {
            "No matches".into()
        } else {
            format!(
                "{}–{} of {total}",
                view.offset + 1,
                view.offset + rows.len()
            )
        });
        if let Some(warnings) = view.page["warnings"].as_array() {
            for warning in warnings.iter().filter_map(Value::as_str) {
                ui.label(warning);
            }
        }
        let mut new_offset = None;
        ui.horizontal(|ui| {
            if ui
                .add_enabled(view.offset > 0, egui::Button::new("Previous"))
                .clicked()
            {
                new_offset = Some(view.offset.saturating_sub(100));
            }
            if ui
                .add_enabled(view.offset + rows.len() < total, egui::Button::new("Next"))
                .clicked()
            {
                new_offset = Some(view.offset + 100);
            }
        });
        for row in rows {
            let field = |key: &str| row[key].as_str().unwrap_or_default();
            let resource = matches!(field("kind"), "item" | "resource");
            ui.separator();
            ui.horizontal_wrapped(|ui| {
                ui.strong(field("name"));
                ui.weak(field("source"));
                if ui
                    .small_button(if resource { "Copy ID" } else { "Copy symbol" })
                    .clicked()
                {
                    ui.ctx().copy_text(field("value").into());
                }
                if resource && ui.small_button("Copy resource name").clicked() {
                    ui.ctx().copy_text(field("detail").into());
                }
            });
            if resource {
                ui.monospace(format!("{}  {}", field("value"), field("path")));
            } else {
                ui.monospace(field("value"));
                ui.label(field("detail"));
            }
        }
        if let Some(offset) = new_offset {
            view.queue(offset, false);
        }
    }
}
