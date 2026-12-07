use crate::contracts::{array, text};
use egui::{Align2, Color32, FontId, Pos2, Rect, Response, Sense, Stroke, StrokeKind, Ui, vec2};
use serde_json::Value;
use studio_ui::{BORDER, Icon, MINT, MUTED, PRIMARY, SURFACE, SURFACE_ALT, TEXT};

pub fn nav(ui: &mut Ui, label: &str, icon: Icon, selected: bool, enabled: bool) -> Response {
    let (rect, response) = ui.allocate_exact_size(
        vec2(ui.available_width(), 42.0),
        if enabled {
            Sense::click()
        } else {
            Sense::hover()
        },
    );
    response.widget_info(|| {
        egui::WidgetInfo::selected(egui::WidgetType::SelectableLabel, enabled, selected, label)
    });
    let painter = ui.painter();
    if selected || (response.hovered() || response.has_focus()) && enabled {
        painter.rect_filled(
            rect,
            10,
            if selected {
                Color32::from_rgb(42, 38, 67)
            } else {
                SURFACE_ALT
            },
        );
    }
    if selected {
        painter.rect_filled(
            Rect::from_center_size(
                Pos2::new(rect.left() + 3.0, rect.center().y),
                vec2(3.0, 21.0),
            ),
            2,
            PRIMARY,
        );
    }
    let color = if !enabled {
        Color32::from_rgb(77, 88, 107)
    } else if selected {
        PRIMARY
    } else {
        MUTED
    };
    studio_ui::paint_icon(
        painter,
        Rect::from_center_size(
            Pos2::new(rect.left() + 23.0, rect.center().y),
            vec2(18.0, 18.0),
        ),
        icon,
        color,
    );
    painter.text(
        Pos2::new(rect.left() + 43.0, rect.center().y),
        Align2::LEFT_CENTER,
        label,
        FontId::proportional(13.0),
        if selected { TEXT } else { color },
    );
    if enabled {
        response.on_hover_cursor(egui::CursorIcon::PointingHand)
    } else {
        response
    }
}

pub fn project_tile(ui: &mut Ui, profile: &Value, selected: bool) -> Response {
    let (rect, response) =
        ui.allocate_exact_size(vec2(ui.available_width(), 232.0), Sense::click());
    let hovered = response.hovered() || response.has_focus();
    let painter = ui.painter();
    painter.rect_filled(rect, 16, if hovered { SURFACE_ALT } else { SURFACE });
    painter.rect_stroke(
        rect,
        16,
        Stroke::new(
            if selected { 1.5_f32 } else { 1.0_f32 },
            if selected || response.has_focus() {
                PRIMARY
            } else if hovered {
                Color32::from_rgb(73, 84, 108)
            } else {
                BORDER
            },
        ),
        StrokeKind::Inside,
    );
    let title = text(profile, "displayName");
    response.widget_info(|| {
        egui::WidgetInfo::selected(egui::WidgetType::Button, true, selected, &title)
    });
    let hash = title.bytes().fold(0usize, |hash, c| {
        hash.wrapping_mul(31).wrapping_add(c as usize)
    });
    let shades = [
        Color32::from_rgb(126, 113, 217),
        Color32::from_rgb(60, 160, 154),
        Color32::from_rgb(98, 140, 211),
        Color32::from_rgb(193, 128, 168),
        Color32::from_rgb(191, 154, 98),
    ];
    let tint = shades[hash % shades.len()];
    let banner = Rect::from_min_size(rect.min + vec2(1.0, 1.0), vec2(rect.width() - 2.0, 84.0));
    painter.rect_filled(
        banner,
        egui::CornerRadius {
            nw: 15,
            ne: 15,
            sw: 0,
            se: 0,
        },
        tint.gamma_multiply(0.12),
    );
    let clipped = painter.with_clip_rect(banner);
    for index in 0..4 {
        let x = banner.right() - 24.0 - index as f32 * 24.0;
        let y = banner.top() + 34.0 + index as f32 * 10.0;
        clipped.circle_stroke(
            Pos2::new(x, y),
            42.0,
            Stroke::new(1.0_f32, tint.gamma_multiply(0.2)),
        );
    }
    let avatar = Rect::from_min_size(rect.min + vec2(20.0, 17.0), vec2(52.0, 52.0));
    painter.rect_filled(avatar, 14, tint.gamma_multiply(0.22));
    painter.rect_stroke(
        avatar,
        14,
        Stroke::new(1.0_f32, tint.gamma_multiply(0.36)),
        StrokeKind::Inside,
    );
    let initials: String = title
        .split_whitespace()
        .take(2)
        .filter_map(|word| word.chars().next())
        .flat_map(char::to_uppercase)
        .collect();
    painter.text(
        avatar.center(),
        Align2::CENTER_CENTER,
        initials,
        FontId::proportional(21.0),
        TEXT,
    );
    let badge = if profile["archived"] == true {
        "ARCHIVED"
    } else if selected {
        "SELECTED"
    } else {
        "PROJECT"
    };
    painter.text(
        Pos2::new(rect.right() - 19.0, rect.top() + 30.0),
        Align2::RIGHT_CENTER,
        badge,
        FontId::proportional(9.5),
        if selected { PRIMARY } else { MUTED },
    );
    let mut job =
        egui::text::LayoutJob::simple(title, FontId::proportional(17.0), TEXT, rect.width() - 38.0);
    job.wrap.max_rows = 2;
    let galley = painter.layout_job(job);
    painter.galley(rect.min + vec2(19.0, 101.0), galley, TEXT);
    let y = rect.top() + 163.0;
    studio_ui::paint_icon(
        painter,
        Rect::from_min_size(Pos2::new(rect.left() + 20.0, y - 7.0), vec2(14.0, 14.0)),
        Icon::Code,
        MUTED,
    );
    painter.text(
        Pos2::new(rect.left() + 41.0, y),
        Align2::LEFT_CENTER,
        format!("{} controls", array(&profile["controls"]).len()),
        FontId::proportional(11.5),
        MUTED,
    );
    let x = rect.left() + rect.width() * 0.57;
    studio_ui::paint_icon(
        painter,
        Rect::from_min_size(Pos2::new(x, y - 7.0), vec2(14.0, 14.0)),
        Icon::Folder,
        MUTED,
    );
    painter.text(
        Pos2::new(x + 21.0, y),
        Align2::LEFT_CENTER,
        format!("{} files", array(&profile["files"]).len()),
        FontId::proportional(11.5),
        MUTED,
    );
    painter.line_segment(
        [
            Pos2::new(rect.left() + 19.0, rect.top() + 187.0),
            Pos2::new(rect.right() - 19.0, rect.top() + 187.0),
        ],
        Stroke::new(1.0_f32, BORDER),
    );
    let action = if profile["archived"] == true {
        "Restore project"
    } else {
        "Open workspace"
    };
    painter.text(
        Pos2::new(rect.left() + 20.0, rect.bottom() - 23.0),
        Align2::LEFT_CENTER,
        action,
        FontId::proportional(12.5),
        if hovered { PRIMARY } else { MINT },
    );
    studio_ui::paint_icon(
        painter,
        Rect::from_center_size(
            Pos2::new(rect.right() - 27.0, rect.bottom() - 23.0),
            vec2(15.0, 15.0),
        ),
        Icon::ArrowRight,
        if hovered { PRIMARY } else { MUTED },
    );
    response
        .on_hover_text(format!(
            "{}\n{}",
            text(profile, "displayName"),
            text(profile, "executablePath")
        ))
        .on_hover_cursor(egui::CursorIcon::PointingHand)
}

pub fn hero_art(painter: &egui::Painter, rect: Rect) {
    let painter = painter.with_clip_rect(rect);
    let center = rect.center();
    painter.circle_stroke(
        center,
        65.0,
        Stroke::new(1.0_f32, PRIMARY.gamma_multiply(0.13)),
    );
    painter.circle_stroke(
        center,
        91.0,
        Stroke::new(1.0_f32, PRIMARY.gamma_multiply(0.08)),
    );
    let back = Rect::from_center_size(center + vec2(14.0, -8.0), vec2(132.0, 88.0));
    painter.rect_filled(back, 12, Color32::from_rgb(28, 32, 51));
    painter.rect_stroke(
        back,
        12,
        Stroke::new(1.0_f32, Color32::from_rgb(65, 64, 97)),
        StrokeKind::Inside,
    );
    let front = Rect::from_center_size(center + vec2(-10.0, 13.0), vec2(132.0, 88.0));
    painter.rect_filled(front, 12, Color32::from_rgb(33, 37, 57));
    painter.rect_stroke(
        front,
        12,
        Stroke::new(1.0_f32, PRIMARY.gamma_multiply(0.35)),
        StrokeKind::Inside,
    );
    for (i, color) in [PRIMARY, MINT, MUTED].iter().enumerate() {
        painter.circle_filled(front.min + vec2(16.0 + i as f32 * 8.0, 15.0), 2.0, *color);
    }
    for (i, width) in [57.0, 83.0, 43.0].iter().enumerate() {
        painter.rect_filled(
            Rect::from_min_size(
                front.min + vec2(17.0, 34.0 + i as f32 * 13.0),
                vec2(*width, 4.0),
            ),
            2,
            if i == 1 {
                MINT.gamma_multiply(0.5)
            } else {
                PRIMARY.gamma_multiply(0.35)
            },
        );
    }
    let chip = Rect::from_center_size(center + vec2(59.0, 44.0), vec2(36.0, 36.0));
    painter.rect_filled(chip, 11, MINT);
    studio_ui::paint_icon(
        &painter,
        chip.shrink(9.0),
        Icon::Zap,
        Color32::from_rgb(15, 57, 48),
    );
}

pub fn control_row(ui: &mut Ui, control: &Value, selected: bool) -> Response {
    let (rect, response) = ui.allocate_exact_size(vec2(ui.available_width(), 57.0), Sense::click());
    response.widget_info(|| {
        egui::WidgetInfo::selected(
            egui::WidgetType::SelectableLabel,
            true,
            selected,
            text(control, "name"),
        )
    });
    let painter = ui.painter();
    if selected || response.hovered() || response.has_focus() {
        painter.rect_filled(
            rect,
            10,
            if selected {
                Color32::from_rgb(43, 39, 65)
            } else {
                SURFACE_ALT
            },
        );
    }
    if selected {
        painter.rect_filled(
            Rect::from_center_size(
                Pos2::new(rect.left() + 2.0, rect.center().y),
                vec2(3.0, 22.0),
            ),
            2,
            PRIMARY,
        );
    }
    let icon = if text(control, "kind").contains("Toggle") {
        Icon::Sliders
    } else {
        Icon::Code
    };
    studio_ui::paint_icon(
        painter,
        Rect::from_min_size(rect.min + vec2(12.0, 13.0), vec2(16.0, 16.0)),
        icon,
        if selected { PRIMARY } else { MUTED },
    );
    let mut job = egui::text::LayoutJob::simple(
        text(control, "name"),
        FontId::proportional(12.0),
        if selected { TEXT } else { MUTED },
        (rect.width() - 50.0).max(30.0),
    );
    job.wrap.max_rows = 1;
    painter.galley(rect.min + vec2(38.0, 10.0), painter.layout_job(job), TEXT);
    let kind = match text(control, "kind").as_str() {
        "Script" => "Run action".into(),
        "ScriptToggle" => "Toggle action".into(),
        kind => kind.to_owned(),
    };
    painter.text(
        rect.min + vec2(38.0, 34.0),
        Align2::LEFT_TOP,
        kind,
        FontId::proportional(10.0),
        MUTED.gamma_multiply(0.75),
    );
    response.on_hover_cursor(egui::CursorIcon::PointingHand)
}
