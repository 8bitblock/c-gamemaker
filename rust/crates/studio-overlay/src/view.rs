use super::{Appearance, OverlayState};
use egui::{
    Align2, Color32, FontId, Rect, Response, RichText, Sense, Stroke, StrokeKind, Ui, Vec2,
    ViewportCommand, ViewportId,
};
use studio_core::Bridge;
use studio_trainer::TrainerState;
use studio_ui::{Icon, paint_icon, tint};

#[derive(Clone, Copy)]
pub(super) struct Palette {
    pub background: Color32,
    surface: Color32,
    alternate: Color32,
    pub border: Color32,
    text: Color32,
    muted: Color32,
    primary: Color32,
    mint: Color32,
    light: bool,
}

impl Appearance {
    pub(super) fn palette(self) -> Palette {
        match self {
            Self::Graphite => Palette {
                background: studio_ui::BG,
                surface: studio_ui::SURFACE,
                alternate: studio_ui::SURFACE_ALT,
                border: studio_ui::BORDER,
                text: studio_ui::TEXT,
                muted: studio_ui::MUTED,
                primary: studio_ui::PRIMARY,
                mint: studio_ui::MINT,
                light: false,
            },
            Self::Midnight => Palette {
                background: Color32::from_rgb(18, 16, 34),
                surface: Color32::from_rgb(27, 23, 48),
                alternate: Color32::from_rgb(37, 32, 60),
                border: Color32::from_rgb(55, 48, 79),
                text: Color32::from_rgb(241, 237, 249),
                muted: Color32::from_rgb(167, 158, 187),
                primary: Color32::from_rgb(196, 164, 248),
                mint: Color32::from_rgb(140, 222, 202),
                light: false,
            },
            Self::Paper => Palette {
                background: Color32::from_rgb(245, 245, 248),
                surface: Color32::WHITE,
                alternate: Color32::from_rgb(235, 237, 244),
                border: Color32::from_rgb(213, 218, 230),
                text: Color32::from_rgb(37, 42, 58),
                muted: Color32::from_rgb(100, 108, 128),
                primary: Color32::from_rgb(100, 84, 178),
                mint: Color32::from_rgb(23, 119, 99),
                light: true,
            },
        }
    }
}

impl Palette {
    fn apply(self, ui: &mut Ui) {
        let visuals = ui.visuals_mut();
        *visuals = if self.light {
            egui::Visuals::light()
        } else {
            egui::Visuals::dark()
        };
        visuals.override_text_color = Some(self.text);
        visuals.weak_text_color = Some(self.muted);
        visuals.panel_fill = self.background;
        visuals.window_fill = self.surface;
        visuals.faint_bg_color = self.surface;
        visuals.extreme_bg_color = self.alternate;
        visuals.hyperlink_color = self.primary;
        visuals.selection.bg_fill = tint(self.primary, if self.light { 38 } else { 65 });
        visuals.selection.stroke = Stroke::new(1.0_f32, self.primary);
        visuals.window_stroke = Stroke::new(1.0_f32, self.border);
        visuals.window_corner_radius = 12.into();
        visuals.menu_corner_radius = 10.into();
        visuals.slider_trailing_fill = true;
        for widget in [
            &mut visuals.widgets.noninteractive,
            &mut visuals.widgets.inactive,
            &mut visuals.widgets.hovered,
            &mut visuals.widgets.active,
            &mut visuals.widgets.open,
        ] {
            widget.bg_fill = self.alternate;
            widget.weak_bg_fill = self.alternate;
            widget.bg_stroke = Stroke::new(1.0_f32, self.border);
            widget.fg_stroke = Stroke::new(1.0_f32, self.text);
            widget.corner_radius = 8.into();
        }
        visuals.widgets.noninteractive.fg_stroke.color = self.muted;
        visuals.widgets.hovered.bg_stroke.color = tint(self.primary, 160);
        visuals.widgets.active.bg_fill = tint(self.primary, if self.light { 40 } else { 70 });
        visuals.widgets.active.weak_bg_fill = visuals.widgets.active.bg_fill;
        visuals.widgets.active.bg_stroke.color = self.primary;
        visuals.widgets.open.bg_stroke.color = self.primary;
        ui.spacing_mut().button_padding = Vec2::new(10.0, 6.0);
        ui.spacing_mut().interact_size.y = 30.0;
        ui.spacing_mut().item_spacing = Vec2::new(8.0, 8.0);
        ui.spacing_mut().scroll.bar_width = 4.0;
    }
}

impl OverlayState {
    pub(super) fn content(&mut self, ui: &mut Ui, trainer: &mut TrainerState, bridge: &mut Bridge) {
        let palette = self.preferences.appearance.palette();
        palette.apply(ui);
        let panel_rect = ui.max_rect();
        let compact_height = self.preferences.collapsed || ui.available_height() < 360.0;
        ui.spacing_mut().item_spacing.y = 0.0;
        self.titlebar(ui, trainer, palette);
        self.game_header(ui, trainer, palette, compact_height);
        if self.preferences.collapsed {
            return;
        }

        egui::TopBottomPanel::bottom("native-overlay-footer")
            .exact_height(if compact_height { 34.0 } else { 44.0 })
            .frame(egui::Frame::new().inner_margin(egui::Margin::symmetric(
                12,
                if compact_height { 3 } else { 8 },
            )))
            .show_inside(ui, |ui| {
                ui.painter().hline(
                    ui.max_rect().x_range(),
                    ui.max_rect().top() - if compact_height { 3.0 } else { 8.0 },
                    Stroke::new(1.0_f32, palette.border),
                );
                ui.spacing_mut().item_spacing.x = 6.0;
                ui.horizontal(|ui| {
                    shortcut_hint(ui, palette);
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if action_button(ui, "Open Studio", Icon::ArrowRight, palette).clicked() {
                            ui.ctx().send_viewport_cmd_to(
                                ViewportId::ROOT,
                                ViewportCommand::Minimized(false),
                            );
                            ui.ctx().send_viewport_cmd_to(
                                ViewportId::ROOT,
                                ViewportCommand::Visible(true),
                            );
                            ui.ctx()
                                .send_viewport_cmd_to(ViewportId::ROOT, ViewportCommand::Focus);
                        }
                        if trainer.status["script"]["running"].as_bool() == Some(true)
                            && chrome_button(
                                ui,
                                ChromeIcon::Stop,
                                "Stop running script",
                                false,
                                palette,
                            )
                            .clicked()
                        {
                            trainer.pause(bridge);
                        }
                    });
                });
            });

        egui::Frame::new()
            .inner_margin(if compact_height { 10 } else { 14 })
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing.y = 10.0;
                if let Some(error) = &self.settings_error {
                    egui::Frame::new()
                        .fill(tint(palette.primary, 18))
                        .stroke(Stroke::new(1.0_f32, tint(palette.primary, 75)))
                        .corner_radius(8)
                        .inner_margin(10)
                        .show(ui, |ui| {
                            ui.label(RichText::new(error).size(11.0).color(palette.text));
                        });
                }
                if self.settings_open {
                    egui::ScrollArea::vertical()
                        .id_salt("native-overlay-settings")
                        .auto_shrink([false, false])
                        .show(ui, |ui| self.settings(ui, palette));
                } else {
                    trainer.show_controls(ui, bridge, true);
                }
            });
        self.resize_grip(ui, palette, panel_rect);
    }

    fn titlebar(&mut self, ui: &mut Ui, trainer: &mut TrainerState, palette: Palette) {
        egui::Frame::new()
            .inner_margin(egui::Margin {
                left: 14,
                right: 10,
                top: 7,
                bottom: 7,
            })
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing.x = 4.0;
                ui.horizontal(|ui| {
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if chrome_button(
                            ui,
                            ChromeIcon::Icon(Icon::Close),
                            "Hide overlay · Ctrl+Shift+Space to reopen",
                            false,
                            palette,
                        )
                        .clicked()
                        {
                            trainer.overlay_open = false;
                        }
                        let icon = if self.preferences.collapsed {
                            ChromeIcon::Expand
                        } else {
                            ChromeIcon::Collapse
                        };
                        let title = if self.preferences.collapsed {
                            "Expand controls"
                        } else {
                            "Collapse controls"
                        };
                        if chrome_button(ui, icon, title, false, palette).clicked() {
                            self.preferences.collapsed = !self.preferences.collapsed;
                            ui.ctx().send_viewport_cmd(ViewportCommand::InnerSize(
                                self.preferences.window_size(),
                            ));
                            self.mark_dirty();
                        }
                        if chrome_button(
                            ui,
                            ChromeIcon::Icon(Icon::Settings),
                            "Customize overlay",
                            self.settings_open,
                            palette,
                        )
                        .clicked()
                        {
                            self.settings_open = !self.settings_open;
                            if self.settings_open && self.preferences.collapsed {
                                self.preferences.collapsed = false;
                                ui.ctx().send_viewport_cmd(ViewportCommand::InnerSize(
                                    self.preferences.window_size(),
                                ));
                                self.mark_dirty();
                            }
                        }
                        let title = ui.allocate_ui_with_layout(
                            Vec2::new(ui.available_width(), 30.0),
                            egui::Layout::left_to_right(egui::Align::Center),
                            |ui| {
                                let (rect, _) =
                                    ui.allocate_exact_size(Vec2::splat(24.0), Sense::hover());
                                ui.painter().rect_filled(
                                    rect,
                                    7,
                                    tint(palette.primary, if palette.light { 28 } else { 35 }),
                                );
                                paint_icon(
                                    ui.painter(),
                                    rect.shrink(4.5),
                                    Icon::Trainer,
                                    palette.primary,
                                );
                                ui.add_space(5.0);
                                ui.add(
                                    egui::Label::new(
                                        RichText::new("QUICK CONTROLS")
                                            .size(9.0)
                                            .strong()
                                            .extra_letter_spacing(1.25)
                                            .color(palette.muted),
                                    )
                                    .truncate(),
                                );
                            },
                        );
                        let drag = ui.interact(
                            title.response.rect,
                            ui.id().with("drag-overlay-title"),
                            Sense::drag(),
                        );
                        if drag.drag_started() {
                            ui.ctx().send_viewport_cmd(ViewportCommand::StartDrag);
                        }
                        drag.on_hover_cursor(egui::CursorIcon::Grab)
                            .on_hover_text("Drag to move the overlay");
                    });
                });
            });
    }

    fn game_header(&self, ui: &mut Ui, trainer: &TrainerState, palette: Palette, compact: bool) {
        egui::Frame::new()
            .fill(tint(
                palette.surface,
                (self.preferences.opacity * 255.0).round() as u8,
            ))
            .inner_margin(egui::Margin::symmetric(16, if compact { 8 } else { 14 }))
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing = Vec2::new(12.0, 5.0);
                ui.horizontal(|ui| {
                    let name = trainer.selected_name();
                    studio_ui::avatar(
                        ui,
                        &name,
                        if compact { 32.0 } else { 42.0 },
                        trainer.attached(),
                    );
                    ui.vertical(|ui| {
                        ui.set_width(ui.available_width());
                        ui.add(
                            egui::Label::new(
                                RichText::new(&name)
                                    .strong()
                                    .size(if compact { 15.0 } else { 19.0 })
                                    .color(palette.text),
                            )
                            .truncate(),
                        );
                        ui.horizontal(|ui| {
                            status_pill(
                                ui,
                                if trainer.attached() {
                                    "Connected"
                                } else {
                                    "Preview"
                                },
                                if trainer.attached() {
                                    palette.mint
                                } else {
                                    palette.muted
                                },
                            );
                            if let Some(controls) = trainer
                                .trainer
                                .as_ref()
                                .and_then(|trainer| trainer["controls"].as_array())
                            {
                                ui.label(
                                    RichText::new(format!("{} controls", controls.len()))
                                        .size(10.0)
                                        .color(palette.muted),
                                );
                            }
                        });
                    });
                });
            });
    }

    fn settings(&mut self, ui: &mut Ui, palette: Palette) {
        let before = self.preferences.clone();
        ui.label(
            RichText::new("Make it yours")
                .size(20.0)
                .strong()
                .color(palette.text),
        );
        ui.label(
            RichText::new("A little space for your favorite controls.")
                .size(12.0)
                .color(palette.muted),
        );
        ui.add_space(12.0);
        ui.label(
            RichText::new("THEME")
                .size(9.0)
                .strong()
                .extra_letter_spacing(1.2)
                .color(palette.muted),
        );
        let width = ((ui.available_width() - 16.0) / 3.0).max(60.0);
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 8.0;
            for appearance in [
                Appearance::Graphite,
                Appearance::Midnight,
                Appearance::Paper,
            ] {
                if theme_option(
                    ui,
                    appearance,
                    self.preferences.appearance == appearance,
                    width,
                    palette,
                )
                .clicked()
                {
                    self.preferences.appearance = appearance;
                }
            }
        });
        ui.add_space(16.0);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("Background opacity")
                    .size(13.0)
                    .strong()
                    .color(palette.text),
            );
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.label(
                    RichText::new(format!("{:.0}%", self.preferences.opacity * 100.0))
                        .size(12.0)
                        .color(palette.primary),
                );
            });
        });
        ui.spacing_mut().slider_width = ui.available_width();
        let slider = ui.add(
            egui::Slider::new(&mut self.preferences.opacity, 0.65..=1.0)
                .show_value(false)
                .trailing_fill(true),
        );
        slider.widget_info(|| {
            egui::WidgetInfo::slider(
                true,
                f64::from(self.preferences.opacity),
                "Background opacity",
            )
        });
        ui.add_space(14.0);
        toggle_row(
            ui,
            "Always on top",
            "Keep your panel above other windows.",
            &mut self.preferences.always_on_top,
            palette,
        );
        ui.add_space(6.0);
        toggle_row(
            ui,
            "Follow game focus",
            "Hide while another app is focused.",
            &mut self.preferences.follow_game_focus,
            palette,
        );
        if self.preferences.follow_game_focus {
            ui.label(
                RichText::new("Reopening gives you a 5-second preview.")
                    .size(11.0)
                    .color(palette.muted),
            );
        }
        ui.add_space(14.0);
        if action_button(ui, "Reset position & size", Icon::Refresh, palette)
            .on_hover_text("Bring the overlay back beside the Studio window")
            .clicked()
        {
            self.reset_position(ui.ctx());
        }
        ui.add_space(4.0);
        ui.label(
            RichText::new(if self.writes_blocked {
                "Settings file preserved. See the message above."
            } else {
                "Changes are saved automatically."
            })
            .size(10.0)
            .color(palette.muted),
        );
        if self.preferences != before {
            self.mark_dirty();
        }
    }

    fn resize_grip(&self, ui: &mut Ui, palette: Palette, panel_rect: Rect) {
        if ui.ctx().viewport_id() != Self::viewport_id() {
            return;
        }
        let corner = panel_rect.right_bottom() - Vec2::splat(4.0);
        let rect = Rect::from_min_max(corner - Vec2::splat(14.0), corner + Vec2::splat(3.0));
        let response = ui.interact(rect, ui.id().with("resize-overlay"), Sense::drag());
        for inset in [0.0, 4.0] {
            ui.painter().line_segment(
                [
                    corner - Vec2::new(10.0 - inset, 0.0),
                    corner - Vec2::new(0.0, 10.0 - inset),
                ],
                Stroke::new(
                    1.0_f32,
                    if response.hovered() {
                        palette.primary
                    } else {
                        palette.border
                    },
                ),
            );
        }
        if response.drag_started() {
            ui.ctx().send_viewport_cmd(ViewportCommand::BeginResize(
                egui::ResizeDirection::SouthEast,
            ));
        }
        response
            .on_hover_cursor(egui::CursorIcon::ResizeNwSe)
            .on_hover_text("Resize overlay");
    }
}

enum ChromeIcon {
    Icon(Icon),
    Collapse,
    Expand,
    Stop,
}

fn chrome_button(
    ui: &mut Ui,
    icon: ChromeIcon,
    label: &str,
    selected: bool,
    palette: Palette,
) -> Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(30.0), Sense::click());
    let active = response.hovered() || response.has_focus();
    let fill = if selected {
        tint(palette.primary, if palette.light { 30 } else { 45 })
    } else if active {
        palette.alternate
    } else {
        Color32::TRANSPARENT
    };
    ui.painter().rect_filled(rect, 8, fill);
    if response.has_focus() {
        ui.painter().rect_stroke(
            rect,
            8,
            Stroke::new(1.0_f32, palette.primary),
            StrokeKind::Inside,
        );
    }
    let color = if selected {
        palette.primary
    } else if active {
        palette.text
    } else {
        palette.muted
    };
    let image = rect.shrink(7.0);
    match icon {
        ChromeIcon::Icon(icon) => paint_icon(ui.painter(), image, icon, color),
        ChromeIcon::Collapse => {
            ui.painter().line_segment(
                [
                    image.left_center() + Vec2::new(2.0, 0.0),
                    image.right_center() - Vec2::new(2.0, 0.0),
                ],
                Stroke::new(1.6_f32, color),
            );
        }
        ChromeIcon::Expand => paint_icon(ui.painter(), image, Icon::Plus, color),
        ChromeIcon::Stop => {
            ui.painter().rect_filled(
                image.shrink(2.0),
                2,
                if palette.light {
                    Color32::from_rgb(171, 57, 76)
                } else {
                    studio_ui::ERROR
                },
            );
        }
    }
    response.widget_info(|| {
        egui::WidgetInfo::labeled(egui::WidgetType::Button, ui.is_enabled(), label)
    });
    response
        .on_hover_text(label)
        .on_hover_cursor(egui::CursorIcon::PointingHand)
}

fn status_pill(ui: &mut Ui, label: &str, color: Color32) {
    egui::Frame::new()
        .fill(tint(color, 15))
        .stroke(Stroke::new(1.0_f32, tint(color, 38)))
        .corner_radius(20)
        .inner_margin(egui::Margin::symmetric(7, 3))
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing.x = 5.0;
            ui.horizontal(|ui| {
                let (dot, _) = ui.allocate_exact_size(Vec2::splat(5.0), Sense::hover());
                ui.painter().circle_filled(dot.center(), 2.2, color);
                ui.label(RichText::new(label).size(10.0).color(color));
            });
        });
}

fn action_button(ui: &mut Ui, label: &str, icon: Icon, palette: Palette) -> Response {
    let galley =
        ui.painter()
            .layout_no_wrap(label.to_owned(), FontId::proportional(11.0), palette.text);
    let (rect, response) =
        ui.allocate_exact_size(Vec2::new(galley.size().x + 37.0, 28.0), Sense::click());
    let active = response.hovered() || response.has_focus();
    ui.painter().rect_filled(
        rect,
        7,
        if active {
            palette.alternate
        } else {
            tint(palette.surface, 0)
        },
    );
    ui.painter().rect_stroke(
        rect,
        7,
        Stroke::new(
            1.0_f32,
            if response.has_focus() {
                palette.primary
            } else {
                palette.border
            },
        ),
        StrokeKind::Inside,
    );
    ui.painter().galley(
        rect.left_center() + Vec2::new(10.0, -galley.size().y / 2.0),
        galley,
        palette.text,
    );
    let icon_rect = Rect::from_center_size(
        rect.right_center() - Vec2::new(14.0, 0.0),
        Vec2::splat(13.0),
    );
    paint_icon(
        ui.painter(),
        icon_rect,
        icon,
        if active {
            palette.primary
        } else {
            palette.muted
        },
    );
    response.widget_info(|| {
        egui::WidgetInfo::labeled(egui::WidgetType::Button, ui.is_enabled(), label)
    });
    response.on_hover_cursor(egui::CursorIcon::PointingHand)
}

fn shortcut_hint(ui: &mut Ui, palette: Palette) {
    let response = ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 3.0;
        for (text, width) in [("Ctrl", 25.0), ("Shift", 31.0), ("Space", 34.0)] {
            let (rect, _) = ui.allocate_exact_size(Vec2::new(width, 19.0), Sense::hover());
            ui.painter().rect_filled(rect, 4, palette.alternate);
            ui.painter().rect_stroke(
                rect,
                4,
                Stroke::new(1.0_f32, palette.border),
                StrokeKind::Inside,
            );
            ui.painter().text(
                rect.center(),
                Align2::CENTER_CENTER,
                text,
                FontId::proportional(9.0),
                palette.muted,
            );
        }
    });
    response
        .response
        .on_hover_text("Ctrl+Shift+Space · show or hide the overlay");
}

fn theme_option(
    ui: &mut Ui,
    appearance: Appearance,
    selected: bool,
    width: f32,
    palette: Palette,
) -> Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(width, 84.0), Sense::click());
    let sample = appearance.palette();
    ui.painter().rect_filled(
        rect,
        10,
        if selected {
            tint(palette.primary, if palette.light { 15 } else { 22 })
        } else {
            palette.surface
        },
    );
    ui.painter().rect_stroke(
        rect,
        10,
        Stroke::new(
            if selected { 1.5_f32 } else { 1.0_f32 },
            if selected || response.has_focus() {
                palette.primary
            } else if response.hovered() {
                palette.muted
            } else {
                palette.border
            },
        ),
        StrokeKind::Inside,
    );
    let preview = Rect::from_min_max(rect.min + Vec2::splat(8.0), rect.max - Vec2::new(8.0, 30.0));
    ui.painter().rect_filled(preview, 5, sample.background);
    let card = Rect::from_min_max(
        preview.min + Vec2::new(6.0, 13.0),
        preview.max - Vec2::splat(5.0),
    );
    ui.painter().rect_filled(card, 3, sample.surface);
    ui.painter().line_segment(
        [
            card.left_top() + Vec2::new(5.0, 7.0),
            card.left_top() + Vec2::new((card.width() - 7.0).min(25.0), 7.0),
        ],
        Stroke::new(2.0_f32, sample.muted),
    );
    let tiny_button = Rect::from_min_size(
        card.right_bottom() - Vec2::new(21.0, 10.0),
        Vec2::new(16.0, 5.0),
    );
    ui.painter().rect_filled(tiny_button, 2, sample.primary);
    ui.painter().text(
        egui::pos2(rect.center().x, rect.bottom() - 16.0),
        Align2::CENTER_CENTER,
        appearance.label(),
        FontId::proportional(11.0),
        if selected {
            palette.primary
        } else {
            palette.text
        },
    );
    if selected {
        let check = Rect::from_center_size(
            preview.right_top() + Vec2::new(-2.0, 2.0),
            Vec2::splat(14.0),
        );
        ui.painter()
            .circle_filled(check.center(), 7.0, palette.primary);
        paint_icon(
            ui.painter(),
            check.shrink(3.0),
            Icon::Check,
            if palette.light {
                Color32::WHITE
            } else {
                palette.background
            },
        );
    }
    response.widget_info(|| {
        egui::WidgetInfo::selected(
            egui::WidgetType::RadioButton,
            ui.is_enabled(),
            selected,
            appearance.label(),
        )
    });
    response.on_hover_cursor(egui::CursorIcon::PointingHand)
}

fn toggle_row(ui: &mut Ui, title: &str, description: &str, value: &mut bool, palette: Palette) {
    let (rect, mut response) =
        ui.allocate_exact_size(Vec2::new(ui.available_width(), 54.0), Sense::click());
    if response.clicked() {
        *value = !*value;
        response.mark_changed();
    }
    if response.hovered() || response.has_focus() {
        ui.painter().rect_filled(
            rect,
            8,
            tint(palette.primary, if palette.light { 10 } else { 13 }),
        );
    }
    ui.painter().text(
        rect.left_top() + Vec2::new(1.0, 11.0),
        Align2::LEFT_CENTER,
        title,
        FontId::proportional(13.0),
        palette.text,
    );
    ui.painter().text(
        rect.left_top() + Vec2::new(1.0, 32.0),
        Align2::LEFT_CENTER,
        description,
        FontId::proportional(10.0),
        palette.muted,
    );
    let track = Rect::from_center_size(
        rect.right_center() - Vec2::new(21.0, 0.0),
        Vec2::new(36.0, 20.0),
    );
    ui.painter().rect_filled(
        track,
        12,
        if *value {
            palette.primary
        } else {
            palette.alternate
        },
    );
    ui.painter().rect_stroke(
        track,
        12,
        Stroke::new(
            1.0_f32,
            if *value || response.has_focus() {
                palette.primary
            } else {
                palette.border
            },
        ),
        StrokeKind::Inside,
    );
    let knob_x = if *value {
        track.right() - 10.0
    } else {
        track.left() + 10.0
    };
    ui.painter().circle_filled(
        egui::pos2(knob_x, track.center().y),
        6.5,
        if *value {
            if palette.light {
                Color32::WHITE
            } else {
                palette.background
            }
        } else {
            palette.muted
        },
    );
    response.widget_info(|| {
        egui::WidgetInfo::selected(egui::WidgetType::Checkbox, ui.is_enabled(), *value, title)
    });
    response
        .on_hover_text(description)
        .on_hover_cursor(egui::CursorIcon::PointingHand);
}
