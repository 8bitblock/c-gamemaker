use crate::contracts::{apply_completion, array, char_to_utf16, fresh_control, text};
use crate::{MUTED, MakerState, ResultKind, card, empty, json_choice, json_field, result_ui};
use egui::{Color32, RichText, Ui};
use serde_json::{Value, json};
use studio_core::Bridge;
use studio_ui::{BORDER, Icon, MINT, PRIMARY, TEXT};

impl MakerState {
    pub(crate) fn workshop_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.horizontal(|ui| {
            studio_ui::icon(ui,Icon::Code,19.0,PRIMARY);
            ui.label(RichText::new("Build, test, refine.").size(14.0).color(MUTED));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center),|ui| {
            if ui.add_enabled(!self.control_dirty && self.helper_operation.is_empty(),studio_ui::primary_button("New control")).clicked() {
                self.load_control(fresh_control()); self.control_dirty=true;
            }
            if ui.add_enabled(!self.control_dirty && !self.project_dirty && self.helper_operation.is_empty(),studio_ui::secondary_button("Create helper DLL")).clicked() {
                self.helper_operation=uuid::Uuid::new_v4().to_string();
                self.send(bridge,"maker.helper",self.params(json!({"operationId":self.helper_operation,"protectedControlId":self.control["id"]})),ResultKind::Helper);
            }
            if studio_ui::icon_button(ui,Icon::Search,"Helper inspector").clicked() { self.send(bridge,"maker.helper.current",self.params(json!({})),ResultKind::Output("helper")); }
            });
        });
        if !self.helper_operation.is_empty() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Preparing game helper…");
                if ui.button("Cancel helper").clicked() {
                    self.send(
                        bridge,
                        "maker.helper.cancel",
                        self.params(json!({"operationId":self.helper_operation})),
                        ResultKind::Output("helper_cancel"),
                    );
                }
            });
        }
        ui.add_space(18.0);
        let controls = self.current_controls();
        if ui.available_width() > 720.0 {
            ui.horizontal_top(|ui| {
                ui.allocate_ui_with_layout(
                    egui::vec2(221.0, 0.0),
                    egui::Layout::top_down(egui::Align::Min),
                    |ui| {
                        studio_ui::card().inner_margin(12).show(ui, |ui| {
                            ui.set_width(197.0);
                            ui.horizontal(|ui| {
                                ui.label(RichText::new("Controls").size(14.0).strong().color(TEXT));
                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        studio_ui::badge(ui, &controls.len().to_string(), MUTED);
                                    },
                                );
                            });
                            ui.add_space(9.0);
                            ui.add(
                                crate::input(&mut self.control_filter)
                                    .hint_text("Find a control")
                                    .desired_width(ui.available_width())
                                    .margin(egui::vec2(10.0, 8.0))
                                    .min_size(egui::vec2(0.0, 34.0)),
                            );
                            ui.add_space(9.0);
                            egui::ScrollArea::vertical()
                                .id_salt("workshop_controls_v2")
                                .max_height(535.0)
                                .show(ui, |ui| {
                                    let query = self.control_filter.to_lowercase();
                                    for c in controls
                                        .iter()
                                        .filter(|c| text(c, "name").to_lowercase().contains(&query))
                                    {
                                        if crate::visual::control_row(
                                            ui,
                                            c,
                                            self.control["id"] == c["id"],
                                        )
                                        .clicked()
                                            && self.control["id"] != c["id"]
                                        {
                                            if self.control_dirty {
                                                self.fail(
                                    "Save or discard the current control before opening another."
                                        .into(),
                                );
                                            } else if !self.busy("maker.saveControl")
                                                && self.helper_operation.is_empty()
                                            {
                                                self.load_control(c.clone());
                                            }
                                        }
                                    }
                                });
                            if controls.is_empty() {
                                ui.add_space(12.0);
                                ui.label(
                                    RichText::new("Your saved controls will appear here.")
                                        .size(11.5)
                                        .color(MUTED),
                                );
                                ui.add_space(12.0);
                            }
                        });
                    },
                );
                ui.add_space(7.0);
                ui.allocate_ui_with_layout(
                    egui::vec2(ui.available_width(), 0.0),
                    egui::Layout::top_down(egui::Align::Min),
                    |ui| self.control_editor_ui(ui, bridge),
                );
            });
        } else {
            egui::ComboBox::from_id_salt("compact_control_selector")
                .selected_text(if self.control.is_null() {
                    "Select a saved control".into()
                } else {
                    text(&self.control, "name")
                })
                .width(ui.available_width())
                .show_ui(ui, |ui| {
                    for c in &controls {
                        if ui
                            .selectable_label(self.control["id"] == c["id"], text(c, "name"))
                            .clicked()
                            && self.control["id"] != c["id"]
                        {
                            if self.control_dirty {
                                self.fail(
                                    "Save or discard the current control before opening another."
                                        .into(),
                                );
                            } else if !self.busy("maker.saveControl")
                                && self.helper_operation.is_empty()
                            {
                                self.load_control(c.clone());
                            }
                        }
                    }
                });
            ui.add_space(12.0);
            self.control_editor_ui(ui, bridge);
        }
        ui.add_space(18.0);
        self.helper_ui(ui, bridge);
    }

    fn control_editor_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        if self.control.is_null() {
            empty(
                ui,
                "Your next great action",
                "Choose a saved control, or create your first one above.",
            );
            return;
        }
        if self.control.is_object() {
            let saving = self.busy("maker.saveControl");
            card(ui, |ui| {
                self.save_toolbar(ui, bridge, saving);
                ui.add_space(15.0);
                ui.add_enabled_ui(!saving, |ui| {
                    self.control_dirty |= json_field(ui, "Control name", &mut self.control, "name");
                    self.control_dirty |= json_choice(
                        ui,
                        "Action type",
                        &mut self.control,
                        "kind",
                        &[
                            "Script",
                            "ScriptToggle",
                            "Button",
                            "Toggle",
                            "Slider",
                            "Watch",
                        ],
                    );
                    self.control_dirty |= json_field(ui, "Shortcut", &mut self.control, "hotkey");
                });
                let kind = text(&self.control, "kind");
                if kind == "Script" || kind == "ScriptToggle" {
                    self.script_editor(ui, bridge, saving);
                } else {
                    self.recipe_editor(ui, saving);
                }
                ui.add_space(12.0);
                if kind.starts_with("Script") {
                    self.input_preview_ui(ui, bridge);
                }
                if let Some(value) = self.outputs.get("compile") {
                    result_ui(ui, value);
                }
                if let Some(value) = self.outputs.get("compile_off") {
                    ui.label("Off script:");
                    result_ui(ui, value);
                }
            });
            ui.add_space(12.0);
            self.test_control_ui(ui, bridge);
            egui::CollapsingHeader::new("Control management").show(ui,|ui| {
                ui.horizontal_wrapped(|ui| {
                    for (label,direction) in [("Move up",-1),("Move down",1)] {
                        if ui.add_enabled(!self.control_dirty,egui::Button::new(label)).clicked() {self.send(bridge,"maker.control.move",self.params(json!({"controlId":self.control["id"],"direction":direction})),ResultKind::Project{select:false});}
                    }
                    if ui.add_enabled(!self.control_dirty,egui::Button::new("Delete saved control")).clicked() {self.send(bridge,"maker.deleteControl",self.params(json!({"controlId":self.control["id"]})),ResultKind::ControlSaved);}
                    if ui.button("Save recovery snapshot").clicked() {
                        self.send(bridge,"maker.draft.snapshot",json!({"profileId":self.project_id,"identity":self.control,"fields":{"ScriptEditor":text(&self.control,"script"),"DisableScriptEditor":text(&self.control,"disableScript")}}),ResultKind::Output("draft_snapshot"));
                    }
                });
            });
        }
    }

    fn save_toolbar(&mut self, ui: &mut Ui, bridge: &mut Bridge, saving: bool) {
        ui.horizontal(|ui| {
            studio_ui::eyebrow(ui, "CONTROL EDITOR");
            if saving {
                ui.spinner();
            }
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                let valid_recipe = text(&self.control, "kind").starts_with("Script")
                    || serde_json::from_str::<Value>(&self.recipe_text)
                        .is_ok_and(|value| value.is_object());
                if ui
                    .add_enabled(
                        self.control_dirty
                            && valid_recipe
                            && !saving
                            && self.helper_operation.is_empty()
                            && !text(&self.control, "name").trim().is_empty(),
                        studio_ui::primary_button("Save control"),
                    )
                    .clicked()
                {
                    self.send(
                        bridge,
                        "maker.saveControl",
                        self.params(json!({"control":self.control})),
                        ResultKind::ControlSaved,
                    );
                }
                if self.control_dirty
                    && ui
                        .add_enabled(!saving, studio_ui::secondary_button("Discard"))
                        .clicked()
                {
                    self.load_control(self.control_original.clone());
                }
                if !self.control_dirty {
                    studio_ui::badge(ui, "Saved", MINT);
                }
            });
        });
    }

    fn current_controls(&self) -> Vec<Value> {
        self.projects
            .iter()
            .find(|p| text(p, "id") == self.project_id)
            .map(|p| array(&p["controls"]))
            .unwrap_or_default()
    }

    fn script_editor(&mut self, ui: &mut Ui, bridge: &mut Bridge, saving: bool) {
        ui.add_space(8.0);
        let toggle = self.control["kind"] == "ScriptToggle";
        if !toggle {
            self.edit_off = false;
        }
        ui.horizontal_wrapped(|ui| {
            studio_ui::badge(ui,"C#",PRIMARY);
            ui.selectable_value(&mut self.edit_off,false,if toggle {"On script"} else {"Action script"});
            if toggle {ui.selectable_value(&mut self.edit_off,true,"Off script");}
            ui.add_space(8.0);
            ui.menu_button("Insert input",|ui| {
            for (label,declaration) in [
                ("Text input","var text = Inputs.Text(\"text\", \"hello\", label: \"Text\");\n"),
                ("Number input","var amount = Inputs.Number<int>(\"amount\", 100, label: \"Amount\");\n"),
                ("Slider","var speed = Inputs.Slider<float>(\"speed\", 1f, 0f, 10f, 0.1f, label: \"Speed\");\n")
            ] {
                if ui.add_enabled(!saving,egui::Button::new(label).small()).clicked() {
                    let key=if self.edit_off {"disableScript"} else {"script"};
                    self.control[key]=json!(format!("{declaration}{}",text(&self.control,key))); self.control_dirty=true;
                    ui.close();
                }
            }
            });
            if ui.add(studio_ui::secondary_button(if self.edit_off{"Compile Off"}else{"Compile action"})).clicked() {
                let key=if self.edit_off{"disableScript"}else{"script"};
                self.send(bridge,"maker.compile",self.params(json!({"code":self.control[key]})),ResultKind::Output(if self.edit_off{"compile_off"}else{"compile"}));
            }
        });
        ui.add_space(9.0);
        let key = if self.edit_off {
            "disableScript"
        } else {
            "script"
        };
        let mut code = text(&self.control, key);
        let mut layouter = |ui: &Ui, buffer: &dyn egui::TextBuffer, wrap_width: f32| {
            let mut job = highlight(buffer.as_str());
            job.wrap.max_width = wrap_width;
            ui.fonts(|f| f.layout_job(job))
        };
        let output = egui::Frame::new()
            .fill(Color32::from_rgb(16, 22, 34))
            .stroke(egui::Stroke::new(1.0_f32, BORDER))
            .corner_radius(12)
            .inner_margin(12)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    studio_ui::icon(ui, Icon::Code, 13.0, MUTED);
                    ui.label(
                        RichText::new(if self.edit_off {
                            "disable.csx"
                        } else {
                            "action.csx"
                        })
                        .size(11.0)
                        .color(MUTED),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.label(
                            RichText::new(format!("{} lines", code.lines().count()))
                                .size(10.0)
                                .color(MUTED),
                        );
                    });
                });
                ui.add_space(8.0);
                egui::ScrollArea::vertical()
                    .id_salt(("code_scroll", text(&self.control, "id"), self.edit_off))
                    .max_height(290.0)
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        egui::TextEdit::multiline(&mut code)
                            .code_editor()
                            .frame(false)
                            .margin(egui::vec2(5.0, 5.0))
                            .id_salt(("script_editor", text(&self.control, "id"), self.edit_off))
                            .desired_rows(14)
                            .desired_width(f32::INFINITY)
                            .interactive(!saving)
                            .layouter(&mut layouter)
                            .show(ui)
                    })
                    .inner
            })
            .inner;
        if let Some(range) = output.cursor_range {
            self.caret = range.primary.index;
        }
        if output.response.changed() {
            self.control[key] = json!(code.clone());
            self.control_dirty = true;
            self.completion = Value::Null;
            self.outputs.remove(if self.edit_off {
                "compile_off"
            } else {
                "compile"
            });
            self.outputs.remove("inputs");
        }
        let ctrl_space = output.response.has_focus()
            && ui.input_mut(|i| i.consume_key(egui::Modifiers::CTRL, egui::Key::Space));
        ui.horizontal_wrapped(|ui| {
            if ui
                .add(studio_ui::secondary_button("Complete at caret"))
                .clicked()
                || ctrl_space
            {
                let position = char_to_utf16(&code, self.caret);
                self.send(
                    bridge,
                    "maker.complete",
                    self.params(json!({"code":code,"position":position})),
                    ResultKind::Completion {
                        source: code.clone(),
                        off: self.edit_off,
                    },
                );
            }
            ui.label(
                RichText::new("Ctrl+Space · C# / Roslyn")
                    .small()
                    .color(MUTED),
            );
            let mut timeout = self.control["timeoutSeconds"].as_i64().unwrap_or(30);
            ui.label("Timeout");
            if ui
                .add_enabled(
                    !saving,
                    egui::DragValue::new(&mut timeout)
                        .range(1..=3600)
                        .suffix(" s"),
                )
                .changed()
            {
                self.control["timeoutSeconds"] = json!(timeout);
                self.control_dirty = true;
            }
        });
        if self.completion["items"].is_array()
            && self.completion_off == self.edit_off
            && self.completion_source == code
        {
            let items = array(&self.completion["items"]);
            if !items.is_empty() {
                egui::ScrollArea::vertical()
                    .id_salt("code_completions")
                    .max_height(160.0)
                    .show(ui, |ui| {
                        for item in items.iter().take(100) {
                            if ui
                                .selectable_label(false, text(item, "displayText"))
                                .on_hover_text(text(item, "description"))
                                .clicked()
                            {
                                let start = self.completion["start"].as_u64().unwrap_or(0) as usize;
                                let len = self.completion["length"].as_u64().unwrap_or(0) as usize;
                                if apply_completion(
                                    &mut code,
                                    start,
                                    len,
                                    &text(item, "insertionText"),
                                ) {
                                    self.control[key] = json!(code.clone());
                                    self.control_dirty = true;
                                }
                                self.completion = Value::Null;
                            }
                        }
                    });
            }
        }
    }

    fn recipe_editor(&mut self, ui: &mut Ui, saving: bool) {
        ui.add_enabled_ui(!saving,|ui| {
            self.control_dirty |= json_choice(ui,"Value type",&mut self.control,"valueKind",&["Int8","UInt8","Int16","UInt16","Int32","UInt32","Int64","UInt64","Float32","Float64"]);
            self.control_dirty |= json_field(ui,"Value",&mut self.control,"value");
            ui.horizontal_wrapped(|ui| {
                for (label,key,default) in [("Minimum","minimum",0.0),("Maximum","maximum",100.0),("Step","step",1.0)] {
                    let mut number=self.control[key].as_f64().unwrap_or(default);ui.label(label);
                    if ui.add(egui::DragValue::new(&mut number)).changed() {self.control[key]=json!(number);self.control_dirty=true;}
                }
                let mut interval=self.control["intervalMs"].as_i64().unwrap_or(100);ui.label("Interval");
                if ui.add(egui::DragValue::new(&mut interval).range(10..=60000).suffix(" ms")).changed() {self.control["intervalMs"]=json!(interval);self.control_dirty=true;}
            });
            ui.label("Address recipe");
            ui.label(RichText::new("Scanner promotions create verified recipes. JSON editing preserves pointer chains and patterns.").small().color(MUTED));
            let changed=ui.add(egui::TextEdit::multiline(&mut self.recipe_text).code_editor().desired_rows(9).desired_width(f32::INFINITY)).changed();
            if changed {self.control_dirty=true;}
            match serde_json::from_str::<Value>(&self.recipe_text) {
                Ok(recipe) if recipe.is_object() => self.control["recipe"]=recipe,
                _ => {ui.colored_label(Color32::from_rgb(246,150,154),"Recipe JSON is incomplete. Fix it before saving.");}
            }
        });
    }

    fn input_preview_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        ui.add_space(8.0);
        egui::CollapsingHeader::new("Inputs & preview").default_open(true).show(ui,|ui| {
            if ui.button("Refresh inputs from script").clicked() {
                self.send(bridge,"maker.inputs.preview",json!({"code":self.control["script"],"disableCode":if self.control["kind"]=="ScriptToggle" {self.control["disableScript"].clone()} else {Value::Null},"parameters":self.control["parameters"],"scriptDefinesInputs":self.control["scriptDefinesInputs"]}),ResultKind::InputPreview);
            }
            let parameters=self.outputs.get("inputs").map(|v|array(&v["parameters"])).unwrap_or_else(||array(&self.control["parameters"]));
            if parameters.is_empty() {ui.label(RichText::new("No inputs declared. Use an input button above to add one.").small().color(MUTED));}
            for parameter in parameters {
                let key=text(&parameter,"key");
                let value=self.input_values.entry(key.clone()).or_insert_with(||text(&parameter,"defaultValue"));
                ui.push_id(&key,|ui| {parameter_ui(ui,&parameter,value);});
            }
        });
    }

    fn test_control_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        egui::CollapsingHeader::new("Test saved control").default_open(true).show(ui,|ui| {
            ui.label(RichText::new("Runs the saved control with the inputs above. Save edits before testing.").small().color(MUTED));
            let saved=self.current_controls().into_iter().any(|c|c["id"]==self.control["id"]);
            ui.horizontal_wrapped(|ui| {
                let enabled=self.attached() && saved && !self.control_dirty;
                if ui.add_enabled(enabled,egui::Button::new(if self.control["kind"]=="ScriptToggle" {"Turn On"} else {"Run / Enable"})).clicked() {
                    self.send(bridge,"maker.control.activate",self.params(json!({"controlId":self.control["id"],"inputs":self.input_values,"off":false})),ResultKind::Output("test_control"));
                }
                if self.control["kind"]=="ScriptToggle" {
                    if ui.add_enabled(enabled,egui::Button::new("Turn Off")).clicked() {self.send(bridge,"maker.control.activate",self.params(json!({"controlId":self.control["id"],"inputs":self.input_values,"off":true})),ResultKind::Output("test_control"));}
                } else if matches!(text(&self.control,"kind").as_str(),"Toggle"|"Watch") && ui.add_enabled(enabled,egui::Button::new("Disable")).clicked() {
                    self.send(bridge,"maker.control.disable",self.params(json!({"controlId":self.control["id"]})),ResultKind::Output("test_control"));
                }
                if ui.button("Stop running script").clicked() {self.send(bridge,"maker.stop",json!({}),ResultKind::Output("test_control"));}
                if ui.add_enabled(self.attached(),egui::Button::new("Validate all saved controls")).clicked() {self.send(bridge,"maker.control.validate",self.params(json!({"controlId":"00000000-0000-0000-0000-000000000000"})),ResultKind::Output("validate_controls"));}
            });
            if let Some(value)=self.outputs.get("test_control") {result_ui(ui,value);}
            if let Some(value)=self.outputs.get("validate_controls") {result_ui(ui,value);}
            if let Some(value)=self.outputs.get("script_state") {ui.label(format!("Script: {} {}",text(value,"state"),text(value,"error")));}
        });
    }

    fn helper_ui(&mut self, ui: &mut Ui, bridge: &mut Bridge) {
        egui::CollapsingHeader::new("Helper inspector & runtime")
            .default_open(self.outputs.contains_key("helper"))
            .show(ui, |ui| {
                if let Some(helper) = self.outputs.get("helper") {
                    for key in ["name", "runtime", "accessInstructions"] {
                        let v = text(helper, key);
                        if !v.is_empty() {
                            ui.label(v);
                        }
                    }
                    result_ui(ui, helper);
                }
                ui.horizontal_wrapped(|ui| {
                    ui.add(
                        crate::input(&mut self.helper_query)
                            .hint_text("Search helper API…")
                            .desired_width(280.0),
                    );
                    if ui.button("Search members").clicked() {
                        self.helper_offset = 0;
                        self.search_helper(bridge);
                    }
                    if ui
                        .add_enabled(self.helper_offset > 0, egui::Button::new("Previous"))
                        .clicked()
                    {
                        self.helper_offset = self.helper_offset.saturating_sub(100);
                        self.search_helper(bridge);
                    }
                    if ui.button("Next").clicked() {
                        self.helper_offset += 100;
                        self.search_helper(bridge);
                    }
                    if ui.button("Check runtime").clicked() {
                        self.send(
                            bridge,
                            "maker.helper.runtime.inspect",
                            self.params(json!({})),
                            ResultKind::Output("helper_runtime"),
                        );
                    }
                    if ui.button("Prepare runtime").clicked() {
                        self.send(
                            bridge,
                            "maker.helper.runtime.install",
                            self.params(json!({})),
                            ResultKind::Output("helper_runtime"),
                        );
                    }
                });
                if let Some(result) = self.outputs.get("helper_members") {
                    for member in array(&result["items"]) {
                        ui.horizontal_wrapped(|ui| {
                            let signature = if member["signature"].is_string() {
                                text(&member, "signature")
                            } else {
                                format!(
                                    "{} {}",
                                    text(&member, "name"),
                                    text(&member, "displayName")
                                )
                            };
                            ui.label(RichText::new(signature.clone()).monospace());
                            if ui.small_button("Copy").clicked() {
                                ui.ctx().copy_text(signature);
                            }
                        });
                    }
                    result_ui(ui, result);
                }
                if let Some(result) = self.outputs.get("helper_runtime") {
                    result_ui(ui, result);
                }
            });
    }

    fn search_helper(&mut self, bridge: &mut Bridge) {
        self.send(
            bridge,
            "maker.helper.members",
            self.params(json!({"query":self.helper_query,"offset":self.helper_offset,"limit":100})),
            ResultKind::Output("helper_members"),
        );
    }
}

fn parameter_ui(ui: &mut Ui, p: &Value, value: &mut String) {
    let label = text(p, "label");
    match text(p, "kind").as_str() {
        "Boolean" => {
            let mut checked = value.eq_ignore_ascii_case("true");
            if ui.checkbox(&mut checked, label).changed() {
                *value = checked.to_string();
            }
        }
        "Choice" => {
            ui.horizontal(|ui| {
                ui.label(label);
                egui::ComboBox::from_id_salt("parameter_choice")
                    .selected_text(value.as_str())
                    .show_ui(ui, |ui| {
                        for c in array(&p["choices"]) {
                            ui.selectable_value(value, text(&c, "value"), text(&c, "label"));
                        }
                    });
            });
        }
        _ if p["useSlider"] == true => {
            let lo = text(p, "minimum").parse::<f64>().unwrap_or(0.0);
            let hi = text(p, "maximum").parse::<f64>().unwrap_or(100.0);
            let step = text(p, "step")
                .parse::<f64>()
                .unwrap_or(1.0)
                .max(f64::EPSILON);
            let mut number = value.parse::<f64>().unwrap_or(lo);
            if ui
                .add(
                    egui::Slider::new(&mut number, lo..=hi)
                        .step_by(step)
                        .text(label),
                )
                .changed()
            {
                *value = number.to_string();
            }
        }
        _ => {
            crate::field(ui, &label, value);
        }
    }
}

fn highlight(source: &str) -> egui::text::LayoutJob {
    let mut job = egui::text::LayoutJob::default();
    let normal = Color32::from_rgb(216, 225, 237);
    let keyword = Color32::from_rgb(173, 151, 236);
    let string = Color32::from_rgb(172, 211, 160);
    let comment = Color32::from_rgb(113, 143, 163);
    let mut rest = source;
    while !rest.is_empty() {
        let (len, color) = if rest.starts_with("//") {
            (rest.find('\n').unwrap_or(rest.len()), comment)
        } else if let Some(quoted) = rest.strip_prefix('"') {
            let mut end = 1;
            let mut escaped = false;
            for (i, c) in quoted.char_indices() {
                end = i + 1 + c.len_utf8();
                if c == '"' && !escaped {
                    break;
                }
                escaped = c == '\\' && !escaped;
            }
            (end, string)
        } else if rest
            .chars()
            .next()
            .is_some_and(|c| c.is_alphabetic() || c == '_')
        {
            let len = rest
                .char_indices()
                .take_while(|(_, c)| c.is_alphanumeric() || *c == '_')
                .map(|(i, c)| i + c.len_utf8())
                .last()
                .unwrap_or(1);
            let word = &rest[..len];
            (
                len,
                if [
                    "var", "new", "if", "else", "return", "await", "using", "true", "false",
                    "null", "int", "float", "double", "string", "bool", "foreach", "for", "while",
                    "throw", "try", "catch",
                ]
                .contains(&word)
                {
                    keyword
                } else {
                    normal
                },
            )
        } else {
            (rest.chars().next().unwrap().len_utf8(), normal)
        };
        job.append(
            &rest[..len],
            0.0,
            egui::TextFormat {
                font_id: egui::FontId::monospace(13.5),
                color,
                ..Default::default()
            },
        );
        rest = &rest[len..];
    }
    job
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn highlighting_preserves_unicode_and_unterminated_strings() {
        for source in [
            "var 🌍 = \"héllo\"; // 🦀",
            "Log(\"unfinished",
            "// comment",
            "",
            "\"",
        ] {
            assert_eq!(highlight(source).text, source);
        }
    }
}
