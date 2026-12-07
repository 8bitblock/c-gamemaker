use super::*;
use egui::{Color32, FontId, RichText, Sense, Stroke, StrokeKind, Vec2};
use studio_ui::{self as design, Icon};

impl TrainerState {
    pub fn show(&mut self, ui: &mut egui::Ui, bridge: &mut Bridge) {
        egui::SidePanel::left("trainer-library").resizable(false).exact_width(282.0)
            .frame(egui::Frame::new().fill(design::SURFACE).inner_margin(20))
            .show_inside(ui,|ui|{
                ui.horizontal(|ui|{design::eyebrow(ui,"COLLECTION");ui.with_layout(egui::Layout::right_to_left(egui::Align::Center),|ui|{if design::icon_button(ui,Icon::Refresh,"Refresh games").clicked(){self.refresh(bridge);}});});
                ui.horizontal(|ui|{ui.label(RichText::new("Your games").size(24.0).strong());ui.label(RichText::new(self.library.len().to_string()).size(13.0).color(design::MUTED));});
                ui.add_space(14.0);design::search_field(ui,&mut self.search,"Search collection");
                ui.add_space(6.0);ui.checkbox(&mut self.running_only,"Running now");ui.add_space(12.0);
                egui::ScrollArea::vertical().id_salt("game-list").show(ui,|ui|{
                    let query=self.search.to_lowercase();let mut shown=0;
                    for tile in self.library.clone(){
                        let name=label(&tile,"name");let running=tile["running"].as_array().is_some_and(|items|!items.is_empty());
                        if !name.to_lowercase().contains(&query)||(self.running_only&&!running){continue;}
                        shown+=1;let selected=self.trainer.as_ref().is_some_and(|trainer|trainer["id"]==tile["id"]);
                        let response=game_tile(ui,&tile,selected,running,!self.busy());
                        if response.clicked()&&!self.busy(){self.open(bridge,label(&tile,"id"));}ui.add_space(8.0);
                    }
                    if shown==0{
                        ui.add_space(22.0);design::icon(ui,Icon::Folder,30.0,design::MUTED);ui.add_space(8.0);
                        ui.label(RichText::new(if self.library.is_empty(){"Your collection starts here"}else{"No matches found"}).strong());
                        ui.label(RichText::new(if self.library.is_empty(){"Import your existing library in Settings, or publish a project from Maker."}else{"Try another search or turn off Running now."}).size(12.0).color(design::MUTED));
                    }
                });
            });
        egui::CentralPanel::default().frame(egui::Frame::new().fill(design::BG).inner_margin(28)).show_inside(ui,|ui|{
            if let Some(trainer)=self.trainer.clone(){
                self.hero(ui,bridge,&trainer);ui.add_space(22.0);self.show_feedback(ui);self.show_controls(ui,bridge,false);
            }else{
                ui.add_space(48.0);
                design::card().inner_margin(32).show(ui,|ui|{
                    ui.set_min_width((ui.available_width()-2.0).max(0.0));
                    ui.horizontal(|ui|{design::avatar(ui,"Trainer Studio",72.0,true);ui.add_space(14.0);ui.vertical(|ui|{design::eyebrow(ui,"PLAY YOUR WAY");ui.label(RichText::new("Your next session, upgraded.").size(30.0).strong());});});
                    ui.add_space(20.0);ui.label(RichText::new("Pick a game from your collection to bring its controls into focus.").size(15.0).color(design::MUTED));
                    ui.add_space(26.0);
                    for(number,title,description)in[("01","Launch your game","Start a game from its trainer or open it as usual."),("02","Connect your controls","Attach to the running game when you are ready."),("03","Keep it close","Use the floating overlay without leaving your session.")]{
                        ui.horizontal(|ui|{ui.label(RichText::new(number).size(12.0).color(design::PRIMARY));ui.add_space(10.0);ui.vertical(|ui|{ui.strong(title);ui.label(RichText::new(description).size(13.0).color(design::MUTED));});});ui.add_space(12.0);
                    }
                });
                ui.add_space(18.0);self.show_feedback(ui);
            }
        });
    }

    fn hero(&mut self, ui: &mut egui::Ui, bridge: &mut Bridge, trainer: &Value) {
        design::card().fill(Color32::from_rgb(24,29,46)).show(ui,|ui|{
            ui.set_min_width((ui.available_width()-2.0).max(0.0));
            ui.horizontal(|ui|{
                design::avatar(ui,&label(trainer,"name"),68.0,true);ui.add_space(10.0);
                let width=(ui.available_width()-4.0).max(80.0);
                ui.allocate_ui_with_layout(Vec2::new(width,0.0),egui::Layout::top_down(egui::Align::Min),|ui|{
                    design::eyebrow(ui,"YOUR TRAINER");
                    ui.add(egui::Label::new(RichText::new(label(trainer,"name")).size(30.0).strong()).wrap()).on_hover_text(label(trainer,"executablePath"));
                    ui.horizontal_wrapped(|ui|{let attached=self.attached();design::badge(ui,if attached{"Connected"}else{"Not attached"},if attached{design::MINT}else{design::MUTED});ui.label(RichText::new(format!("{} controls",trainer["controls"].as_array().map_or(0,Vec::len))).size(12.0).color(design::MUTED));});
                });
            });
            ui.add_space(20.0);
            ui.horizontal_wrapped(|ui|{
                if self.attached(){
                    if ui.add(design::primary_button("Open overlay")).clicked(){self.overlay_open=true;}
                    if ui.add_enabled(!self.busy(),design::secondary_button("Detach")).clicked(){self.detach(bridge);}
                }else{
                    let matches=trainer["matches"].as_array().cloned().unwrap_or_default();
                    if matches.len()>1{self.process_index=self.process_index.min(matches.len()-1);egui::ComboBox::from_id_salt("attach-process").selected_text(format!("Process {}",matches[self.process_index]["processId"])).show_ui(ui,|ui|{for(index,process)in matches.iter().enumerate(){ui.selectable_value(&mut self.process_index,index,format!("{} · PID {}",label(process,"name"),process["processId"]));}});}
                    let can_attach=trainer["published"].as_bool()!=Some(false)&&(trainer["buildMatches"].as_bool()==Some(true)||trainer["canAttachAfterUpdate"].as_bool()==Some(true));
                    if ui.add_enabled(!self.busy()&&can_attach,design::primary_button("Attach game")).clicked(){
                        let mut params=json!({"id":trainer["id"]});if let Some(process)=matches.get(self.process_index){params["processId"]=process["processId"].clone();params["startTimeUtcTicks"]=process["startTimeUtcTicks"].clone();}
                        self.epoch+=1;self.status=Value::Null;self.request(bridge,"launcher.attach",params,Request::Attach);
                    }
                    if ui.add_enabled(!self.busy(),design::secondary_button("Launch game")).clicked(){self.request(bridge,"launcher.launch",json!({"id":trainer["id"]}),Request::Launch);}
                    if ui.add(design::secondary_button("Open overlay")).clicked(){self.overlay_open=true;}
                }
                ui.add_enabled_ui(!self.busy(),|ui|{if design::icon_button(ui,Icon::Refresh,"Refresh running processes").clicked(){let id=label(trainer,"id");self.request(bridge,"launcher.open",json!({"id":id}),Request::Open(id));}});
                if self.status["script"]["running"].as_bool()==Some(true)&&ui.add(design::secondary_button("Stop script")).clicked(){self.pause(bridge);}
            });
            if trainer["buildMatches"].as_bool()==Some(false){ui.add_space(12.0);ui.label(RichText::new("This game has updated. Controls that can check the new build remain available.").size(12.0).color(design::WARNING));}
        });
    }

    fn show_feedback(&mut self, ui: &mut egui::Ui) {
        let error_color = if ui.visuals().dark_mode {
            design::ERROR
        } else {
            Color32::from_rgb(171, 57, 76)
        };
        let warning_color = if ui.visuals().dark_mode {
            design::WARNING
        } else {
            Color32::from_rgb(144, 96, 24)
        };
        if let Some(error) = &self.error {
            egui::Frame::new()
                .fill(design::tint(error_color, 14))
                .stroke(Stroke::new(1.0_f32, design::tint(error_color, 45)))
                .inner_margin(12)
                .corner_radius(10)
                .show(ui, |ui| {
                    ui.label(RichText::new(error).size(13.0).color(error_color));
                });
            ui.add_space(10.0);
        }
        if let Some(notice) = &self.notice {
            ui.label(
                RichText::new(notice)
                    .size(12.0)
                    .color(ui.visuals().weak_text_color()),
            );
            ui.add_space(8.0);
        }
        for warning in &self.warnings {
            ui.label(RichText::new(warning).size(12.0).color(warning_color));
        }
    }

    pub fn show_controls(&mut self, ui: &mut egui::Ui, bridge: &mut Bridge, compact: bool) {
        let Some(trainer) = self.trainer.clone() else {
            ui.label(
                RichText::new("Select a trainer in the main window.")
                    .color(ui.visuals().weak_text_color()),
            );
            return;
        };
        ui.push_id(
            if compact {
                "overlay-controls"
            } else {
                "trainer-controls"
            },
            |ui| {
                if compact {
                    self.show_feedback(ui);
                    design::search_field(ui, &mut self.control_search, "Find a control");
                } else {
                    ui.horizontal(|ui| {
                        ui.label(RichText::new("Controls").size(20.0).strong());
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            ui.allocate_ui_with_layout(
                                Vec2::new(220.0, 0.0),
                                egui::Layout::left_to_right(egui::Align::Center),
                                |ui| {
                                    design::search_field(
                                        ui,
                                        &mut self.control_search,
                                        "Find a control",
                                    );
                                },
                            );
                        });
                    });
                }
                ui.add_space(12.0);
                if !self.attached() {
                    ui.horizontal_wrapped(|ui| {
                        design::icon(ui, Icon::Plug, 15.0, ui.visuals().weak_text_color());
                        ui.label(
                            RichText::new("Attach your game to enable controls.")
                                .size(12.0)
                                .color(ui.visuals().weak_text_color()),
                        );
                    });
                    ui.add_space(10.0);
                }
                egui::ScrollArea::vertical()
                    .id_salt("controls-scroll")
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        let query = self.control_search.to_lowercase();
                        let mut shown = 0;
                        for control in trainer["controls"].as_array().cloned().unwrap_or_default() {
                            if !label(&control, "name").to_lowercase().contains(&query) {
                                continue;
                            }
                            shown += 1;
                            self.control_card(ui, bridge, &control, compact);
                            ui.add_space(if compact { 8.0 } else { 10.0 });
                        }
                        if shown == 0 {
                            ui.add_space(20.0);
                            ui.label(
                                RichText::new(if trainer["published"].as_bool() == Some(false) {
                                    "Publish this project from Maker to use its controls."
                                } else {
                                    "No controls match your search."
                                })
                                .color(ui.visuals().weak_text_color()),
                            );
                        }
                        if let Some(observations) = self.status["scriptObservations"].as_array()
                            && !observations.is_empty()
                        {
                            ui.add_space(12.0);
                            let fill = if compact {
                                ui.visuals().faint_bg_color
                            } else {
                                design::SURFACE
                            };
                            egui::Frame::new()
                                .fill(fill)
                                .corner_radius(12)
                                .inner_margin(14)
                                .show(ui, |ui| {
                                    ui.set_min_width((ui.available_width() - 2.0).max(0.0));
                                    egui::CollapsingHeader::new(
                                        RichText::new("Live results").strong(),
                                    )
                                    .default_open(true)
                                    .show(ui, |ui| {
                                        for observation in observations
                                            .iter()
                                            .filter(|item| item["trainerId"] == trainer["id"])
                                        {
                                            ui.horizontal_wrapped(|ui| {
                                                ui.label(
                                                    RichText::new(label(observation, "label"))
                                                        .size(12.0)
                                                        .color(ui.visuals().weak_text_color()),
                                                );
                                                ui.label(
                                                    RichText::new(label(observation, "value"))
                                                        .size(14.0)
                                                        .strong(),
                                                );
                                            });
                                        }
                                    });
                                });
                        }
                        ui.add_space(10.0);
                        egui::CollapsingHeader::new(
                            RichText::new("Session activity")
                                .size(13.0)
                                .color(ui.visuals().weak_text_color()),
                        )
                        .default_open(false)
                        .show(ui, |ui| {
                            if self.logs.is_empty() {
                                ui.weak("Your session output will appear here.");
                            }
                            for line in self.logs.iter().rev().take(if compact { 8 } else { 40 }) {
                                ui.add(
                                    egui::Label::new(RichText::new(line).monospace().size(12.0))
                                        .wrap(),
                                );
                            }
                        });
                        ui.add_space(12.0);
                    });
            },
        );
    }

    fn control_card(
        &mut self,
        ui: &mut egui::Ui,
        bridge: &mut Bridge,
        control: &Value,
        compact: bool,
    ) {
        let id = label(control, "id");
        let kind = label(control, "kind");
        let state = self.control_state(&id);
        let enabled = state["enabled"].as_bool().unwrap_or(false);
        let busy = self.busy_controls.contains(&id) || state["busy"].as_bool() == Some(true);
        let can_run = self.attached() && self.compatible(control) && !busy && bridge.is_connected();
        let switch = matches!(kind.as_str(), "Toggle" | "ScriptToggle" | "Watch");
        let accent = if compact {
            ui.visuals().hyperlink_color
        } else {
            design::PRIMARY
        };
        let fill = if compact {
            ui.visuals().faint_bg_color
        } else {
            design::SURFACE
        };
        let border = if enabled {
            design::tint(accent, 85)
        } else {
            ui.visuals().widgets.inactive.bg_stroke.color
        };
        ui.push_id(&id, |ui| {
            egui::Frame::new()
                .fill(fill)
                .stroke(Stroke::new(1.0_f32, border))
                .corner_radius(12)
                .inner_margin(if compact { 13 } else { 18 })
                .show(ui, |ui| {
                    ui.set_min_width((ui.available_width() - 2.0).max(0.0));
                    ui.horizontal(|ui| {
                        let action_width = if switch { 84.0 } else { 72.0 };
                        let title_width = (ui.available_width() - action_width - 12.0).max(60.0);
                        ui.allocate_ui_with_layout(
                            Vec2::new(title_width, 38.0),
                            egui::Layout::top_down(egui::Align::Min),
                            |ui| {
                                ui.set_min_width(title_width);
                                ui.set_max_width(title_width);
                                ui.spacing_mut().item_spacing.y = 4.0;
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(label(control, "name"))
                                            .strong()
                                            .size(if compact { 14.0 } else { 16.0 }),
                                    )
                                    .wrap(),
                                );
                                ui.horizontal_wrapped(|ui| {
                                    ui.spacing_mut().item_spacing.x = 7.0;
                                    ui.label(
                                        RichText::new(kind_label(&kind))
                                            .size(11.0)
                                            .color(ui.visuals().weak_text_color()),
                                    );
                                    let hotkey = label(control, "hotkey");
                                    if !hotkey.is_empty() {
                                        ui.label(
                                            RichText::new(hotkey)
                                                .monospace()
                                                .size(10.0)
                                                .color(ui.visuals().weak_text_color()),
                                        );
                                    }
                                });
                            },
                        );
                        ui.allocate_ui_with_layout(
                            Vec2::new(action_width, 38.0),
                            egui::Layout::right_to_left(egui::Align::Center),
                            |ui| {
                                if busy {
                                    ui.label(
                                        RichText::new("Working")
                                            .size(11.0)
                                            .color(ui.visuals().weak_text_color()),
                                    );
                                    ui.spinner();
                                } else if switch {
                                    let response = ui
                                        .add_enabled_ui(can_run, |ui| {
                                            toggle(ui, enabled, accent, &label(control, "name"))
                                        })
                                        .inner;
                                    if response.clicked() {
                                        self.activate(bridge, control);
                                    }
                                } else {
                                    let button = egui::Button::new(
                                        RichText::new("Run").strong().color(accent),
                                    )
                                    .fill(design::tint(accent, 15))
                                    .stroke(Stroke::new(1.0_f32, design::tint(accent, 55)))
                                    .corner_radius(8)
                                    .min_size(Vec2::new(68.0, 34.0));
                                    if ui.add_enabled(can_run, button).clicked() {
                                        self.activate(bridge, control);
                                    }
                                }
                            },
                        );
                    });
                    if let Some(parameters) = control["parameters"].as_array()
                        && !parameters.is_empty()
                    {
                        ui.add_space(10.0);
                        ui.separator();
                        ui.add_space(6.0);
                        for parameter in parameters {
                            let entry = self
                                .inputs
                                .entry(id.clone())
                                .or_default()
                                .entry(label(parameter, "key"))
                                .or_insert_with(|| label(parameter, "defaultValue"));
                            parameter_ui(ui, parameter, entry, compact);
                        }
                    }
                    if kind == "Slider" {
                        ui.add_space(12.0);
                        let entry = self
                            .values
                            .entry(id.clone())
                            .or_insert_with(|| label(control, "value"));
                        let mut value = entry.parse::<f64>().unwrap_or(0.0);
                        ui.style_mut().spacing.slider_width =
                            (ui.available_width() - 76.0).max(90.0);
                        if ui
                            .add(
                                egui::Slider::new(
                                    &mut value,
                                    control["minimum"].as_f64().unwrap_or(0.0)
                                        ..=control["maximum"].as_f64().unwrap_or(100.0),
                                )
                                .step_by(control["step"].as_f64().unwrap_or(1.0)),
                            )
                            .changed()
                        {
                            *entry = value.to_string();
                        }
                    }
                    if let Some(value) = state["value"].as_str() {
                        ui.add_space(7.0);
                        ui.label(RichText::new(value).monospace().size(13.0).color(accent));
                    }
                    if let Some(error) = state["error"].as_str() {
                        ui.add_space(7.0);
                        let color = if ui.visuals().dark_mode {
                            design::ERROR
                        } else {
                            Color32::from_rgb(171, 57, 76)
                        };
                        ui.label(RichText::new(error).size(12.0).color(color));
                    }
                });
        });
    }
}

fn kind_label(kind: &str) -> &str {
    match kind {
        "Script" | "Button" => "Action",
        "ScriptToggle" | "Toggle" => "Switch",
        "Slider" => "Adjustable value",
        "Watch" => "Live watch",
        _ => kind,
    }
}

fn toggle(ui: &mut egui::Ui, enabled: bool, accent: Color32, name: &str) -> egui::Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(82.0, 34.0), Sense::click());
    response.widget_info(|| {
        egui::WidgetInfo::selected(egui::WidgetType::Checkbox, ui.is_enabled(), enabled, name)
    });
    let painter = ui.painter();
    let track = egui::Rect::from_center_size(
        egui::pos2(rect.right() - 22.0, rect.center().y),
        Vec2::new(42.0, 24.0),
    );
    let color = if ui.is_enabled() {
        accent
    } else {
        ui.visuals().weak_text_color()
    };
    painter.rect_filled(
        track,
        100,
        if enabled {
            color
        } else {
            ui.visuals().extreme_bg_color
        },
    );
    painter.rect_stroke(
        track,
        100,
        Stroke::new(
            1.0_f32,
            if enabled {
                color
            } else {
                ui.visuals().widgets.inactive.bg_stroke.color
            },
        ),
        StrokeKind::Inside,
    );
    if response.has_focus() {
        painter.rect_stroke(
            track.expand(3.0),
            100,
            Stroke::new(1.5_f32, accent),
            StrokeKind::Outside,
        );
    }
    painter.circle_filled(
        egui::pos2(
            if enabled {
                track.right() - 12.0
            } else {
                track.left() + 12.0
            },
            track.center().y,
        ),
        8.0,
        if enabled {
            Color32::WHITE
        } else {
            ui.visuals().weak_text_color()
        },
    );
    painter.text(
        egui::pos2(rect.left(), rect.center().y),
        egui::Align2::LEFT_CENTER,
        if enabled { "On" } else { "Off" },
        FontId::proportional(11.0),
        if enabled {
            color
        } else {
            ui.visuals().weak_text_color()
        },
    );
    response
}

fn game_tile(
    ui: &mut egui::Ui,
    tile: &Value,
    selected: bool,
    running: bool,
    enabled: bool,
) -> egui::Response {
    let (rect, response) =
        ui.allocate_exact_size(Vec2::new(ui.available_width(), 84.0), Sense::click());
    let painter = ui.painter();
    let fill = if selected {
        Color32::from_rgb(41, 37, 64)
    } else if response.hovered() {
        design::SURFACE_ALT
    } else {
        design::SURFACE
    };
    painter.rect_filled(rect, 12, fill);
    painter.rect_stroke(
        rect,
        12,
        Stroke::new(
            1.0_f32,
            if response.has_focus() {
                design::PRIMARY
            } else if selected {
                design::tint(design::PRIMARY, 100)
            } else if response.hovered() {
                design::BORDER
            } else {
                Color32::TRANSPARENT
            },
        ),
        StrokeKind::Inside,
    );
    let name = label(tile, "name");
    let avatar = egui::Rect::from_min_size(rect.min + egui::vec2(12.0, 18.0), Vec2::splat(46.0));
    design::paint_avatar(painter, avatar, &name, selected);
    let text_pos = rect.min + egui::vec2(70.0, 15.0);
    let width = (rect.width() - 84.0).max(50.0);
    let mut job = egui::text::LayoutJob::simple(
        name.clone(),
        FontId::proportional(14.0),
        if enabled { design::TEXT } else { design::MUTED },
        width,
    );
    job.wrap.max_rows = 2;
    painter.galley(text_pos, painter.layout_job(job), design::TEXT);
    let detail = format!("{} controls", tile["controlCount"].as_u64().unwrap_or(0));
    painter.text(
        rect.min + egui::vec2(70.0, 64.0),
        egui::Align2::LEFT_CENTER,
        detail,
        FontId::proportional(11.0),
        design::MUTED,
    );
    if running {
        painter.circle_filled(
            egui::pos2(rect.right() - 12.0, rect.bottom() - 14.0),
            3.0,
            design::MINT,
        );
    }
    response.widget_info(|| {
        egui::WidgetInfo::selected(
            egui::WidgetType::Button,
            enabled,
            selected,
            format!("Open {name}"),
        )
    });
    response.on_hover_text(format!(
        "{name}\n{}",
        if running {
            "Game running"
        } else if tile["published"].as_bool() == Some(false) {
            "Draft project"
        } else {
            "Published trainer"
        }
    ))
}

fn parameter_ui(ui: &mut egui::Ui, parameter: &Value, value: &mut String, compact: bool) {
    ui.push_id(label(parameter, "key"), |ui| {
        let caption = label(parameter, "label");
        let kind = label(parameter, "kind");
        if kind == "Boolean" {
            let mut checked = value.eq_ignore_ascii_case("true");
            if ui.checkbox(&mut checked, &caption).changed() {
                *value = checked.to_string();
            }
            return;
        }
        let stacked = compact || ui.available_width() < 390.0;
        let content = |ui: &mut egui::Ui, value: &mut String| {
            if kind == "Choice" {
                egui::ComboBox::from_id_salt("choice")
                    .width(ui.available_width().min(280.0))
                    .selected_text(
                        parameter["choices"]
                            .as_array()
                            .and_then(|choices| {
                                choices
                                    .iter()
                                    .find(|choice| choice["value"].as_str() == Some(value))
                            })
                            .map(|choice| label(choice, "label"))
                            .unwrap_or_else(|| value.clone()),
                    )
                    .show_ui(ui, |ui| {
                        if let Some(choices) = parameter["choices"].as_array() {
                            for choice in choices {
                                ui.selectable_value(
                                    value,
                                    label(choice, "value"),
                                    label(choice, "label"),
                                );
                            }
                        }
                    });
            } else if parameter["useSlider"].as_bool() == Some(true) {
                let min = label(parameter, "minimum").parse::<f64>().unwrap_or(0.0);
                let max = label(parameter, "maximum").parse::<f64>().unwrap_or(100.0);
                let step = label(parameter, "step").parse::<f64>().unwrap_or(1.0);
                let mut number = value.parse::<f64>().unwrap_or(min);
                ui.style_mut().spacing.slider_width = (ui.available_width() - 76.0).max(90.0);
                if ui
                    .add(egui::Slider::new(&mut number, min..=max).step_by(step))
                    .changed()
                {
                    *value = number.to_string();
                }
            } else {
                ui.add(
                    egui::TextEdit::singleline(value)
                        .desired_width(ui.available_width().min(280.0))
                        .margin(egui::vec2(10.0, 7.0)),
                );
            }
        };
        if stacked {
            ui.label(
                RichText::new(&caption)
                    .size(12.0)
                    .color(ui.visuals().weak_text_color()),
            );
            content(ui, value);
        } else {
            ui.horizontal(|ui| {
                ui.add_sized(
                    [136.0, 32.0],
                    egui::Label::new(
                        RichText::new(&caption)
                            .size(12.0)
                            .color(ui.visuals().weak_text_color()),
                    )
                    .wrap(),
                );
                content(ui, value);
            });
        }
    });
}
