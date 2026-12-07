use super::*;
use egui::{Align2, Color32, FontId, RichText, Sense, Stroke, StrokeKind, Vec2};
use studio_ui::{self as design, Icon};

impl Desktop {
    pub(super) fn navigation(&mut self, ctx: &egui::Context) {
        egui::TopBottomPanel::top("app-navigation")
            .frame(
                egui::Frame::new()
                    .fill(design::SURFACE)
                    .inner_margin(egui::Margin::symmetric(24, 14)),
            )
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    let (rect, _) = ui.allocate_exact_size(Vec2::splat(38.0), Sense::hover());
                    ui.painter().rect_filled(rect, 11, design::PRIMARY);
                    design::paint_icon(ui.painter(), rect.shrink(9.0), Icon::Trainer, design::BG);
                    ui.add_space(2.0);
                    ui.vertical(|ui| {
                        ui.spacing_mut().item_spacing.y = 0.0;
                        ui.label(RichText::new("Trainer Studio").size(18.0).strong());
                        ui.label(
                            RichText::new("RUST EDITION")
                                .color(design::MUTED)
                                .size(9.0)
                                .extra_letter_spacing(1.8),
                        );
                    });
                    ui.add_space(32.0);
                    egui::Frame::new()
                        .fill(design::BG)
                        .corner_radius(12)
                        .inner_margin(4)
                        .show(ui, |ui| {
                            ui.set_width(if portable_mode() { 116.0 } else { 236.0 });
                            ui.spacing_mut().item_spacing.x = 4.0;
                            ui.horizontal(|ui| {
                                if !portable_mode()
                                    && navigation_tab(
                                        ui,
                                        "Maker",
                                        Icon::Maker,
                                        self.page == Page::Maker,
                                    )
                                    .clicked()
                                {
                                    self.page = Page::Maker;
                                }
                                if navigation_tab(
                                    ui,
                                    "Trainer",
                                    Icon::Trainer,
                                    self.page == Page::Trainer,
                                )
                                .clicked()
                                {
                                    self.page = Page::Trainer;
                                }
                            });
                        });
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if design::icon_button(ui, Icon::Settings, "Open settings").clicked() {
                            self.page = Page::Settings;
                        }
                        if ui
                            .add(
                                design::secondary_button("Overlay").min_size(Vec2::new(90.0, 36.0)),
                            )
                            .on_hover_text("Toggle floating controls · Ctrl + Shift + Space")
                            .clicked()
                        {
                            self.trainer.overlay_open = !self.trainer.overlay_open;
                        }
                        if self.maker.has_pending_mutations() || self.trainer.busy() {
                            ui.spinner();
                        }
                    });
                });
            });
    }

    pub(super) fn footer(&mut self, ctx: &egui::Context) {
        egui::TopBottomPanel::bottom("status-footer")
            .frame(
                egui::Frame::new()
                    .fill(design::BG)
                    .inner_margin(egui::Margin::symmetric(24, 6)),
            )
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 8.0;
                    let connected =
                        self.maker_bridge.is_connected() && self.launcher_bridge.is_connected();
                    let color = if connected {
                        design::MINT
                    } else {
                        design::WARNING
                    };
                    let (rect, _) = ui.allocate_exact_size(Vec2::new(7.0, 14.0), Sense::hover());
                    ui.painter().circle_filled(rect.center(), 2.5, color);
                    ui.label(
                        RichText::new(if connected {
                            "Ready"
                        } else {
                            "Runtime offline"
                        })
                        .size(11.0)
                        .color(color),
                    );
                    if self.importing.is_some() {
                        ui.add_space(8.0);
                        ui.spinner();
                        ui.label(
                            RichText::new("Updating library...")
                                .size(11.0)
                                .color(design::MUTED),
                        );
                    }
                    if let Some(message) = self.notification.clone() {
                        ui.add_space(8.0);
                        let width = (ui.available_width() - 60.0).max(40.0);
                        ui.add_sized(
                            [width, 20.0],
                            egui::Label::new(
                                RichText::new(&message).size(11.0).color(design::MUTED),
                            )
                            .truncate(),
                        )
                        .on_hover_text(&message);
                        if ui.small_button("Dismiss").clicked() {
                            self.notification = None;
                        }
                    } else {
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            ui.label(
                                RichText::new("Ctrl  Shift  Space")
                                    .monospace()
                                    .size(10.0)
                                    .color(design::MUTED),
                            );
                            ui.label(
                                RichText::new("Toggle overlay")
                                    .size(11.0)
                                    .color(design::MUTED),
                            );
                        });
                    }
                });
            });
    }

    pub(super) fn settings(&mut self, ui: &mut egui::Ui) {
        egui::ScrollArea::vertical().show(ui,|ui|{
            ui.add_space(8.0);design::eyebrow(ui,"PREFERENCES");ui.add_space(5.0);ui.label(RichText::new("Your studio, your way.").size(32.0).strong());ui.label(RichText::new("Manage your collection, connection and floating workspace.").color(design::MUTED));ui.add_space(26.0);
            settings_section(ui,Icon::Plug,"Runtime connection","Connect the tools behind your workspace.",|ui|{
                ui.label(RichText::new("Portable build folder").size(12.0).color(design::MUTED));
                ui.horizontal(|ui|{
                    ui.add(egui::TextEdit::singleline(&mut self.runtime_input).desired_width((ui.available_width()-94.0).max(120.0)).margin(egui::vec2(10.0,8.0)).hint_text("Choose your Trainer Studio folder"));
                    if ui.add(design::secondary_button("Browse")).clicked()&& let Some(path)=rfd::FileDialog::new().pick_folder(){self.runtime_input=path.to_string_lossy().into_owned();}
                });
                ui.add_space(5.0);ui.horizontal_wrapped(|ui|{
                    if ui.add_enabled(self.can_change_connection(),design::secondary_button("Reconnect runtime")).clicked(){self.reconnect();}
                    ui.label(RichText::new("Save your edits first. Reconnecting stops active sessions.").size(12.0).color(design::MUTED));
                });
            });
            ui.add_space(16.0);
            settings_section(ui,Icon::Folder,"Your collection","A dedicated home for your Rust workspace.",|ui|{
                egui::Frame::new().fill(design::BG).corner_radius(8).inner_margin(12).show(ui,|ui|{ui.set_min_width((ui.available_width()-2.0).max(0.0));ui.add(egui::Label::new(RichText::new(self.data_root.display().to_string()).monospace().size(12.0).color(design::MUTED)).wrap());});
                ui.add_space(6.0);ui.label(RichText::new("Bring over projects, published trainers and their files from an existing library.").size(13.0));
                if ui.add_enabled(self.can_change_connection(),design::primary_button("Import existing library")).clicked(){
                    let mut dialog=rfd::FileDialog::new().set_title("Choose the folder containing profiles.json");
                    if let Some(local)=std::env::var_os("LOCALAPPDATA"){dialog=dialog.set_directory(PathBuf::from(local).join("TrainerStudio"));}
                    if let Some(source)=dialog.pick_folder(){self.import(source);}
                }
                ui.label(RichText::new("Import uses an empty destination and preserves your original library. Games and external files keep their existing locations.").size(12.0).color(design::MUTED));
            });
            ui.add_space(16.0);
            settings_section(ui,Icon::Overlay,"Floating workspace","Your favorite controls, always within reach.",|ui|{
                ui.horizontal_wrapped(|ui|{if ui.add(design::secondary_button("Show overlay")).clicked(){self.trainer.overlay_open=true;}
if ui.add(design::secondary_button("Reset position")).clicked(){self.overlay.reset_position(ui.ctx());self.trainer.overlay_open=true;}});
                ui.add_space(6.0);ui.horizontal_wrapped(|ui|{design::badge(ui,"Ctrl + Shift + Space",design::PRIMARY);ui.label(RichText::new("Show or hide the overlay from anywhere.").size(12.0).color(design::MUTED));});
                ui.label(RichText::new("Appearance, opacity and game focus options are inside the overlay. Saved control shortcuts follow the attached workspace you are viewing.").size(12.0).color(design::MUTED));
            });
            ui.add_space(20.0);
            egui::CollapsingHeader::new(RichText::new("About this edition").size(13.0).color(design::MUTED)).show(ui,|ui|{ui.label("The interface, application services, discovery, planning and helper DLL emitter run in Rust. CLR integration supplies C# language tools and managed runtime access.");ui.label("Advanced Maker tools expose structured forms alongside the dedicated editors.");});
            ui.add_space(20.0);
        });
    }
    fn can_change_connection(&self) -> bool {
        !self.maker.has_unsaved_changes()
            && !self.maker.has_pending_mutations()
            && self.importing.is_none()
    }
}

fn settings_section(
    ui: &mut egui::Ui,
    icon: Icon,
    title: &str,
    subtitle: &str,
    contents: impl FnOnce(&mut egui::Ui),
) {
    design::card().show(ui, |ui| {
        ui.set_min_width((ui.available_width() - 2.0).max(0.0));
        ui.horizontal(|ui| {
            let (rect, _) = ui.allocate_exact_size(Vec2::splat(38.0), Sense::hover());
            ui.painter()
                .rect_filled(rect, 10, design::tint(design::PRIMARY, 16));
            design::paint_icon(ui.painter(), rect.shrink(9.0), icon, design::PRIMARY);
            ui.vertical(|ui| {
                ui.spacing_mut().item_spacing.y = 3.0;
                ui.label(RichText::new(title).size(18.0).strong());
                ui.label(RichText::new(subtitle).size(12.0).color(design::MUTED));
            });
        });
        ui.add_space(16.0);
        contents(ui);
    });
}

fn navigation_tab(ui: &mut egui::Ui, label: &str, icon: Icon, selected: bool) -> egui::Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(116.0, 36.0), Sense::click());
    let fill = if selected {
        Color32::from_rgb(43, 38, 68)
    } else if response.hovered() {
        design::SURFACE_ALT
    } else {
        Color32::TRANSPARENT
    };
    ui.painter().rect_filled(rect, 9, fill);
    if selected {
        ui.painter().rect_stroke(
            rect,
            9,
            Stroke::new(1.0_f32, design::tint(design::PRIMARY, 45)),
            StrokeKind::Inside,
        );
    }
    if response.has_focus() {
        ui.painter().rect_stroke(
            rect,
            9,
            Stroke::new(1.5_f32, design::PRIMARY),
            StrokeKind::Inside,
        );
    }
    let color = if selected {
        design::PRIMARY
    } else if response.hovered() {
        design::TEXT
    } else {
        design::MUTED
    };
    design::paint_icon(
        ui.painter(),
        egui::Rect::from_min_size(rect.min + egui::vec2(13.0, 10.0), Vec2::splat(16.0)),
        icon,
        color,
    );
    ui.painter().text(
        egui::pos2(rect.left() + 39.0, rect.center().y),
        Align2::LEFT_CENTER,
        label,
        FontId::proportional(14.0),
        color,
    );
    response.widget_info(|| {
        egui::WidgetInfo::selected(
            egui::WidgetType::SelectableLabel,
            ui.is_enabled(),
            selected,
            label,
        )
    });
    response
}
