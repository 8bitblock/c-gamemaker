//! Shared native visual language for the desktop, Maker and floating controls.
use egui::{
    Align2, Color32, CornerRadius, FontId, Painter, Rect, Response, RichText, Sense, Stroke,
    StrokeKind, Ui, Vec2,
};

pub const BG: Color32 = Color32::from_rgb(12, 16, 24);
pub const SURFACE: Color32 = Color32::from_rgb(21, 28, 42);
pub const SURFACE_ALT: Color32 = Color32::from_rgb(27, 36, 51);
pub const BORDER: Color32 = Color32::from_rgb(42, 53, 71);
pub const TEXT: Color32 = Color32::from_rgb(237, 241, 247);
pub const MUTED: Color32 = Color32::from_rgb(149, 163, 184);
pub const PRIMARY: Color32 = Color32::from_rgb(169, 155, 255);
pub const MINT: Color32 = Color32::from_rgb(87, 214, 189);
pub const WARNING: Color32 = Color32::from_rgb(238, 192, 117);
pub const ERROR: Color32 = Color32::from_rgb(255, 155, 166);

pub fn tint(color: Color32, alpha: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(color.r(), color.g(), color.b(), alpha)
}

pub fn install_theme(ctx: &egui::Context) {
    let mut fonts = egui::FontDefinitions::default();
    if let Some(windows) = std::env::var_os("WINDIR") {
        let directory = std::path::PathBuf::from(windows).join("Fonts");
        for (name, file, family, primary) in [
            (
                "Segoe UI",
                "segoeui.ttf",
                egui::FontFamily::Proportional,
                true,
            ),
            (
                "Segoe UI Symbol",
                "seguisym.ttf",
                egui::FontFamily::Proportional,
                false,
            ),
            ("Consolas", "consola.ttf", egui::FontFamily::Monospace, true),
        ] {
            if let Ok(bytes) = std::fs::read(directory.join(file)) {
                fonts
                    .font_data
                    .insert(name.into(), egui::FontData::from_owned(bytes).into());
                let family = fonts.families.entry(family).or_default();
                if primary {
                    family.insert(0, name.into());
                } else {
                    family.push(name.into());
                }
            }
        }
    }
    ctx.set_fonts(fonts);
    let mut style = egui::Style {
        visuals: egui::Visuals::dark(),
        ..Default::default()
    };
    style.visuals.override_text_color = Some(TEXT);
    style.visuals.weak_text_color = Some(MUTED);
    style.visuals.panel_fill = BG;
    style.visuals.window_fill = SURFACE;
    style.visuals.extreme_bg_color = Color32::from_rgb(16, 23, 35);
    style.visuals.faint_bg_color = SURFACE_ALT;
    style.visuals.hyperlink_color = PRIMARY;
    style.visuals.window_stroke = Stroke::new(1.0_f32, BORDER);
    style.visuals.window_corner_radius = CornerRadius::same(16);
    style.visuals.menu_corner_radius = CornerRadius::same(10);
    style.visuals.selection.bg_fill = Color32::from_rgb(69, 61, 106);
    style.visuals.selection.stroke = Stroke::new(1.0_f32, TEXT);
    for widget in [
        &mut style.visuals.widgets.noninteractive,
        &mut style.visuals.widgets.inactive,
        &mut style.visuals.widgets.hovered,
        &mut style.visuals.widgets.active,
        &mut style.visuals.widgets.open,
    ] {
        widget.bg_fill = SURFACE_ALT;
        widget.weak_bg_fill = SURFACE_ALT;
        widget.bg_stroke = Stroke::new(1.0_f32, BORDER);
        widget.corner_radius = CornerRadius::same(9);
        widget.fg_stroke = Stroke::new(1.2_f32, TEXT);
    }
    style.visuals.widgets.noninteractive.fg_stroke = Stroke::new(1.0_f32, MUTED);
    style.visuals.widgets.hovered.bg_fill = Color32::from_rgb(38, 48, 67);
    style.visuals.widgets.hovered.weak_bg_fill = Color32::from_rgb(38, 48, 67);
    style.visuals.widgets.hovered.bg_stroke = Stroke::new(1.0_f32, tint(PRIMARY, 130));
    style.visuals.widgets.active.bg_fill = Color32::from_rgb(58, 53, 87);
    style.visuals.widgets.active.weak_bg_fill = Color32::from_rgb(58, 53, 87);
    style.visuals.widgets.active.bg_stroke = Stroke::new(1.0_f32, PRIMARY);
    style.visuals.widgets.open.bg_fill = Color32::from_rgb(40, 42, 64);
    style.visuals.widgets.open.weak_bg_fill = Color32::from_rgb(40, 42, 64);
    style.spacing.item_spacing = egui::vec2(10.0, 10.0);
    style.spacing.button_padding = egui::vec2(14.0, 9.0);
    style.spacing.interact_size = egui::vec2(40.0, 36.0);
    style.spacing.text_edit_width = 220.0;
    style.spacing.slider_width = 180.0;
    style.spacing.indent = 18.0;
    style.spacing.scroll.bar_width = 6.0;
    style
        .text_styles
        .insert(egui::TextStyle::Body, FontId::proportional(14.0));
    style
        .text_styles
        .insert(egui::TextStyle::Button, FontId::proportional(14.0));
    style
        .text_styles
        .insert(egui::TextStyle::Small, FontId::proportional(12.0));
    style
        .text_styles
        .insert(egui::TextStyle::Heading, FontId::proportional(24.0));
    style
        .text_styles
        .insert(egui::TextStyle::Monospace, FontId::monospace(13.0));
    ctx.set_style(style);
}

pub fn card() -> egui::Frame {
    egui::Frame::new()
        .fill(SURFACE)
        .stroke(Stroke::new(1.0_f32, BORDER))
        .corner_radius(16)
        .inner_margin(20)
}
pub fn inset_card() -> egui::Frame {
    egui::Frame::new()
        .fill(SURFACE_ALT)
        .stroke(Stroke::new(1.0_f32, BORDER))
        .corner_radius(12)
        .inner_margin(14)
}
pub fn primary_button(text: &str) -> egui::Button<'static> {
    egui::Button::new(RichText::new(text).strong().color(BG))
        .fill(PRIMARY)
        .stroke(Stroke::NONE)
        .corner_radius(9)
        .min_size(egui::vec2(96.0, 38.0))
}
pub fn secondary_button(text: &str) -> egui::Button<'static> {
    egui::Button::new(RichText::new(text).color(TEXT))
        .fill(SURFACE_ALT)
        .stroke(Stroke::new(1.0_f32, BORDER))
        .corner_radius(9)
        .min_size(egui::vec2(80.0, 38.0))
}
pub fn eyebrow(ui: &mut Ui, text: &str) {
    ui.label(
        RichText::new(text)
            .color(MUTED)
            .size(10.0)
            .strong()
            .extra_letter_spacing(1.4),
    );
}
pub fn section_heading(ui: &mut Ui, title: &str, description: &str) {
    ui.label(RichText::new(title).size(24.0).strong());
    if !description.is_empty() {
        ui.label(RichText::new(description).size(14.0).color(MUTED));
    }
}
pub fn badge(ui: &mut Ui, text: &str, color: Color32) -> Response {
    let galley = ui
        .painter()
        .layout_no_wrap(text.to_owned(), FontId::proportional(11.0), color);
    let (rect, response) =
        ui.allocate_exact_size(Vec2::new(galley.size().x + 28.0, 24.0), Sense::hover());
    ui.painter().rect_filled(rect, 100, tint(color, 18));
    ui.painter().rect_stroke(
        rect,
        100,
        Stroke::new(1.0_f32, tint(color, 45)),
        StrokeKind::Inside,
    );
    ui.painter()
        .circle_filled(egui::pos2(rect.left() + 10.0, rect.center().y), 2.5, color);
    ui.painter().galley(
        egui::pos2(rect.left() + 18.0, rect.center().y - galley.size().y / 2.0),
        galley,
        color,
    );
    response
        .widget_info(|| egui::WidgetInfo::labeled(egui::WidgetType::Label, ui.is_enabled(), text));
    response
}

#[derive(Clone, Copy, Debug)]
pub enum Icon {
    Maker,
    Trainer,
    Settings,
    Overlay,
    Play,
    Refresh,
    Plug,
    Close,
    Search,
    ChevronRight,
    Code,
    Folder,
    Check,
    Plus,
    Activity,
    Import,
    Save,
    Sliders,
    Shield,
    Zap,
    ArrowRight,
}
pub fn icon(ui: &mut Ui, icon: Icon, size: f32, color: Color32) -> Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(size), Sense::hover());
    paint_icon(ui.painter(), rect, icon, color);
    response
}
pub fn icon_button(ui: &mut Ui, icon: Icon, tooltip: &str) -> Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(34.0), Sense::click());
    let fill = if response.hovered() {
        SURFACE_ALT
    } else {
        Color32::TRANSPARENT
    };
    ui.painter().rect_filled(rect, 9, fill);
    if response.has_focus() {
        ui.painter()
            .rect_stroke(rect, 9, Stroke::new(1.5_f32, PRIMARY), StrokeKind::Inside);
    }
    paint_icon(
        ui.painter(),
        rect.shrink(8.0),
        icon,
        if response.hovered() { TEXT } else { MUTED },
    );
    response.widget_info(|| {
        egui::WidgetInfo::labeled(egui::WidgetType::Button, ui.is_enabled(), tooltip)
    });
    response.on_hover_text(tooltip)
}
pub fn paint_icon(painter: &Painter, rect: Rect, icon: Icon, color: Color32) {
    let p = |x: f32, y: f32| {
        egui::pos2(
            rect.left() + x * rect.width(),
            rect.top() + y * rect.height(),
        )
    };
    let stroke = Stroke::new((rect.width() / 13.0).clamp(1.2, 2.1), color);
    let line = |points: &[(f32, f32)]| {
        painter.add(egui::Shape::line(
            points.iter().map(|&(x, y)| p(x, y)).collect(),
            stroke,
        ));
    };
    let frame = |left: f32, top: f32, right: f32, bottom: f32| {
        painter.rect_stroke(
            Rect::from_min_max(p(left, top), p(right, bottom)),
            2,
            stroke,
            StrokeKind::Inside,
        );
    };
    match icon {
        Icon::Maker | Icon::Code => {
            line(&[(0.34, 0.23), (0.1, 0.5), (0.34, 0.77)]);
            line(&[(0.66, 0.23), (0.9, 0.5), (0.66, 0.77)]);
            line(&[(0.58, 0.12), (0.43, 0.88)]);
        }
        Icon::Trainer => {
            line(&[
                (0.24, 0.27),
                (0.76, 0.27),
                (0.9, 0.73),
                (0.77, 0.8),
                (0.63, 0.64),
                (0.37, 0.64),
                (0.23, 0.8),
                (0.1, 0.73),
                (0.24, 0.27),
            ]);
            line(&[(0.26, 0.39), (0.26, 0.59)]);
            line(&[(0.17, 0.49), (0.35, 0.49)]);
            painter.circle_filled(p(0.73, 0.44), rect.width() * 0.045, color);
            painter.circle_filled(p(0.63, 0.54), rect.width() * 0.045, color);
        }
        Icon::Settings => {
            painter.circle_stroke(rect.center(), rect.width() * 0.23, stroke);
            painter.circle_stroke(rect.center(), rect.width() * 0.075, stroke);
            for n in 0..8 {
                let angle = n as f32 * std::f32::consts::TAU / 8.0;
                let dir = egui::vec2(angle.cos(), angle.sin());
                painter.line_segment(
                    [
                        rect.center() + dir * rect.width() * 0.25,
                        rect.center() + dir * rect.width() * 0.39,
                    ],
                    stroke,
                );
            }
        }
        Icon::Overlay => {
            frame(0.1, 0.13, 0.77, 0.68);
            painter.rect_filled(Rect::from_min_max(p(0.43, 0.46), p(0.9, 0.86)), 2, SURFACE);
            frame(0.43, 0.46, 0.9, 0.86);
        }
        Icon::Play => {
            painter.add(egui::Shape::convex_polygon(
                vec![p(0.27, 0.15), p(0.84, 0.5), p(0.27, 0.85)],
                Color32::TRANSPARENT,
                stroke,
            ));
        }
        Icon::Refresh => {
            let points = (0..=22)
                .map(|n| {
                    let a = 0.5 + n as f32 * std::f32::consts::TAU * 0.8 / 22.0;
                    p(0.5 + a.cos() * 0.32, 0.5 + a.sin() * 0.32)
                })
                .collect();
            painter.add(egui::Shape::line(points, stroke));
            line(&[(0.82, 0.13), (0.82, 0.38), (0.57, 0.38)]);
        }
        Icon::Plug => {
            line(&[(0.32, 0.12), (0.32, 0.36)]);
            line(&[(0.68, 0.12), (0.68, 0.36)]);
            line(&[
                (0.22, 0.35),
                (0.78, 0.35),
                (0.74, 0.62),
                (0.5, 0.77),
                (0.26, 0.62),
                (0.22, 0.35),
            ]);
            line(&[(0.5, 0.77), (0.5, 0.94)]);
        }
        Icon::Close => {
            line(&[(0.23, 0.23), (0.77, 0.77)]);
            line(&[(0.77, 0.23), (0.23, 0.77)]);
        }
        Icon::Search => {
            painter.circle_stroke(p(0.42, 0.42), rect.width() * 0.27, stroke);
            line(&[(0.62, 0.62), (0.88, 0.88)]);
        }
        Icon::ChevronRight => line(&[(0.37, 0.2), (0.67, 0.5), (0.37, 0.8)]),
        Icon::Folder => line(&[
            (0.12, 0.22),
            (0.4, 0.22),
            (0.5, 0.34),
            (0.88, 0.34),
            (0.88, 0.8),
            (0.12, 0.8),
            (0.12, 0.22),
        ]),
        Icon::Check => line(&[(0.17, 0.52), (0.39, 0.74), (0.85, 0.24)]),
        Icon::Plus => {
            line(&[(0.5, 0.18), (0.5, 0.82)]);
            line(&[(0.18, 0.5), (0.82, 0.5)]);
        }
        Icon::Activity => line(&[
            (0.05, 0.55),
            (0.26, 0.55),
            (0.4, 0.18),
            (0.58, 0.85),
            (0.73, 0.44),
            (0.95, 0.44),
        ]),
        Icon::Import => {
            line(&[(0.5, 0.12), (0.5, 0.63)]);
            line(&[(0.28, 0.43), (0.5, 0.65), (0.72, 0.43)]);
            line(&[(0.15, 0.65), (0.15, 0.87), (0.85, 0.87), (0.85, 0.65)]);
        }
        Icon::Save => {
            line(&[
                (0.15, 0.12),
                (0.72, 0.12),
                (0.88, 0.28),
                (0.88, 0.88),
                (0.15, 0.88),
                (0.15, 0.12),
            ]);
            frame(0.31, 0.12, 0.65, 0.39);
            frame(0.3, 0.58, 0.73, 0.88);
        }
        Icon::Sliders => {
            for (x, y) in [(0.23, 0.32), (0.5, 0.67), (0.77, 0.43)] {
                line(&[(x, 0.13), (x, y - 0.1)]);
                line(&[(x, y + 0.1), (x, 0.87)]);
                painter.circle_stroke(p(x, y), rect.width() * 0.09, stroke);
            }
        }
        Icon::Shield => line(&[
            (0.5, 0.1),
            (0.85, 0.24),
            (0.8, 0.62),
            (0.65, 0.8),
            (0.5, 0.9),
            (0.35, 0.8),
            (0.2, 0.62),
            (0.15, 0.24),
            (0.5, 0.1),
        ]),
        Icon::Zap => line(&[
            (0.59, 0.08),
            (0.18, 0.57),
            (0.47, 0.57),
            (0.4, 0.94),
            (0.85, 0.4),
            (0.56, 0.4),
            (0.59, 0.08),
        ]),
        Icon::ArrowRight => {
            line(&[(0.12, 0.5), (0.85, 0.5)]);
            line(&[(0.61, 0.25), (0.87, 0.5), (0.61, 0.75)]);
        }
    }
}

pub fn avatar(ui: &mut Ui, title: &str, size: f32, selected: bool) -> Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(size), Sense::hover());
    paint_avatar(ui.painter(), rect, title, selected);
    response
}
pub fn paint_avatar(painter: &Painter, rect: Rect, title: &str, selected: bool) {
    let accents = [
        PRIMARY,
        MINT,
        Color32::from_rgb(246, 179, 139),
        Color32::from_rgb(130, 179, 245),
        Color32::from_rgb(225, 150, 201),
    ];
    let index = title
        .bytes()
        .fold(0usize, |a, b| a.wrapping_add(b as usize))
        % accents.len();
    let accent = accents[index];
    painter.rect_filled(
        rect,
        CornerRadius::same((rect.width() * 0.23).min(20.0) as u8),
        Color32::from_rgb(
            (accent.r() as f32 * 0.22) as u8,
            (accent.g() as f32 * 0.22) as u8,
            (accent.b() as f32 * 0.22) as u8,
        ),
    );
    painter.circle_filled(
        rect.center() + egui::vec2(rect.width() * 0.2, -rect.height() * 0.15),
        rect.width() * 0.28,
        tint(accent, 30),
    );
    painter.circle_stroke(
        rect.center(),
        rect.width() * 0.34,
        Stroke::new(1.0_f32, tint(accent, 55)),
    );
    if selected {
        painter.rect_stroke(
            rect,
            CornerRadius::same((rect.width() * 0.23).min(20.0) as u8),
            Stroke::new(1.0_f32, tint(accent, 145)),
            StrokeKind::Inside,
        );
    }
    let initials = title
        .split_whitespace()
        .filter(|word| !matches!(word.to_lowercase().as_str(), "of" | "the" | "a" | "and"))
        .filter_map(|word| word.chars().next())
        .take(2)
        .collect::<String>()
        .to_uppercase();
    painter.text(
        rect.center(),
        Align2::CENTER_CENTER,
        if initials.is_empty() { "TS" } else { &initials },
        FontId::proportional(rect.width() * 0.32),
        accent,
    );
}

pub fn search_field(ui: &mut Ui, value: &mut String, hint: &str) -> Response {
    egui::Frame::new()
        .fill(ui.visuals().extreme_bg_color)
        .stroke(Stroke::new(
            1.0_f32,
            ui.visuals().widgets.inactive.bg_stroke.color,
        ))
        .corner_radius(10)
        .inner_margin(egui::Margin::symmetric(11, 7))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                icon(ui, Icon::Search, 17.0, ui.visuals().weak_text_color());
                ui.add(
                    egui::TextEdit::singleline(value)
                        .frame(false)
                        .hint_text(hint)
                        .desired_width(ui.available_width()),
                )
            })
            .inner
        })
        .inner
}
