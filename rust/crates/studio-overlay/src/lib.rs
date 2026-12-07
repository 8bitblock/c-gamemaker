//! Native floating trainer controls. There is one trainer state and one host session:
//! this viewport borrows both from the desktop instead of starting another worker.

mod view;

use egui::{Color32, Stroke, Vec2, ViewportCommand, ViewportId};
use serde::{Deserialize, Serialize};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use studio_core::Bridge;
use studio_trainer::TrainerState;

const MAX_PREFERENCES_BYTES: u64 = 16 * 1024;
const COLLAPSED_HEIGHT: f32 = 112.0;
const PREFERENCE_VERSION: u32 = 1;

#[derive(Clone, Copy, Debug, Default, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Appearance {
    #[default]
    Graphite,
    Midnight,
    Paper,
}

impl Appearance {
    fn label(self) -> &'static str {
        match self {
            Self::Graphite => "Graphite",
            Self::Midnight => "Midnight",
            Self::Paper => "Paper",
        }
    }
}

#[derive(Clone, Debug, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct OverlayPreferences {
    pub schema_version: u32,
    pub appearance: Appearance,
    pub opacity: f32,
    pub always_on_top: bool,
    pub follow_game_focus: bool,
    pub collapsed: bool,
    pub expanded_size: [f32; 2],
    pub position: Option<[f32; 2]>,
}

impl Default for OverlayPreferences {
    fn default() -> Self {
        Self {
            schema_version: PREFERENCE_VERSION,
            appearance: Appearance::default(),
            opacity: 0.97,
            always_on_top: true,
            follow_game_focus: false,
            collapsed: false,
            expanded_size: [400.0, 580.0],
            position: None,
        }
    }
}

impl OverlayPreferences {
    pub fn validate(&self) -> Result<(), String> {
        if self.schema_version != PREFERENCE_VERSION {
            return Err("This overlay settings version is not supported.".into());
        }
        if !self.opacity.is_finite() || !(0.65..=1.0).contains(&self.opacity) {
            return Err("Overlay background opacity must be between 65% and 100%.".into());
        }
        if !valid_size(self.expanded_size) {
            return Err("Overlay dimensions are outside the supported range.".into());
        }
        if self.position.is_some_and(|position| {
            position
                .iter()
                .any(|p| !p.is_finite() || p.abs() > 100_000.0)
        }) {
            return Err("Overlay position is invalid.".into());
        }
        Ok(())
    }

    fn window_size(&self) -> Vec2 {
        Vec2::new(
            self.expanded_size[0],
            if self.collapsed {
                COLLAPSED_HEIGHT
            } else {
                self.expanded_size[1]
            },
        )
    }
}

fn valid_size(size: [f32; 2]) -> bool {
    size[0].is_finite()
        && size[1].is_finite()
        && (300.0..=3840.0).contains(&size[0])
        && (240.0..=2160.0).contains(&size[1])
}

#[derive(Default)]
pub struct OverlayState {
    pub preferences: OverlayPreferences,
    pub settings_error: Option<String>,
    pub hidden_by_focus: bool,
    preferences_path: Option<PathBuf>,
    disk_snapshot: Option<Vec<u8>>,
    writes_blocked: bool,
    settings_open: bool,
    dirty_since: Option<Instant>,
    was_open: bool,
    reveal_until: Option<Instant>,
}

impl OverlayState {
    pub fn load(preferences_path: impl Into<PathBuf>) -> Self {
        let path = preferences_path.into();
        let mut state = Self::default();
        let _ = state.preferences_path.replace(path.clone());
        match read_preferences(&path) {
            Ok(Some((preferences, bytes))) => {
                state.preferences = preferences;
                state.disk_snapshot = Some(bytes);
            }
            Ok(None) => {}
            Err(error) => {
                state.writes_blocked = true;
                state.settings_error =
                    Some(format!("{error} The existing settings file was preserved."));
            }
        }
        state
    }

    pub fn viewport_id() -> ViewportId {
        ViewportId::from_hash_of("trainer-studio-rust-overlay")
    }

    /// Recover a panel after changing monitors. The desktop can also expose this
    /// action, so a saved off-screen panel never needs a file edit to recover.
    pub fn reset_position(&mut self, ctx: &egui::Context) {
        self.preferences.expanded_size = [400.0, 580.0];
        self.preferences.collapsed = false;
        let origin = ctx.input(|input| {
            input
                .raw
                .viewports
                .get(&ViewportId::ROOT)
                .and_then(|viewport| viewport.outer_rect)
                .map(|rect| rect.min + Vec2::new(48.0, 72.0))
                .unwrap_or(egui::pos2(80.0, 80.0))
        });
        self.preferences.position = Some([origin.x, origin.y]);
        ctx.send_viewport_cmd_to(Self::viewport_id(), ViewportCommand::OuterPosition(origin));
        ctx.send_viewport_cmd_to(
            Self::viewport_id(),
            ViewportCommand::InnerSize(self.preferences.window_size()),
        );
        self.reveal_until = Some(Instant::now() + Duration::from_secs(5));
        self.mark_dirty();
    }

    pub fn show(&mut self, ctx: &egui::Context, trainer: &mut TrainerState, bridge: &mut Bridge) {
        if !trainer.overlay_open {
            self.was_open = false;
            self.hidden_by_focus = false;
            self.save_if_ready(true);
            return;
        }
        if !self.was_open {
            self.was_open = true;
            self.reveal_until = Some(Instant::now() + Duration::from_secs(5));
        }
        let focus_grace = self.reveal_until.is_some_and(|time| Instant::now() < time);
        let overlay_focused = ctx.input(|input| {
            input
                .raw
                .viewports
                .get(&Self::viewport_id())
                .and_then(|v| v.focused)
                .unwrap_or(false)
        });
        self.hidden_by_focus = self.preferences.follow_game_focus
            && trainer.attached()
            && !focus_grace
            && !overlay_focused
            && !game_is_foreground(trainer);

        let mut builder = egui::ViewportBuilder::default()
            .with_title(format!("{} — Trainer overlay", trainer.selected_name()))
            .with_decorations(false)
            .with_transparent(true)
            .with_active(false)
            .with_visible(!self.hidden_by_focus)
            .with_taskbar(true)
            .with_resizable(!self.preferences.collapsed)
            .with_clamp_size_to_monitor_size(true)
            .with_inner_size(self.preferences.window_size())
            .with_min_inner_size([
                300.0,
                if self.preferences.collapsed {
                    COLLAPSED_HEIGHT
                } else {
                    240.0
                },
            ])
            .with_window_level(if self.preferences.always_on_top {
                egui::WindowLevel::AlwaysOnTop
            } else {
                egui::WindowLevel::Normal
            });
        if let Some(position) = self.preferences.position {
            builder = builder.with_position(position);
        }

        ctx.show_viewport_immediate(Self::viewport_id(), builder, |context, class| {
            if context.input(|input| input.viewport().close_requested()) {
                trainer.overlay_open = false;
                context.send_viewport_cmd(ViewportCommand::CancelClose);
            }
            if context
                .input_mut(|input| input.consume_key(egui::Modifiers::NONE, egui::Key::Escape))
            {
                trainer.overlay_open = false;
            }
            if class == egui::ViewportClass::Embedded {
                egui::Window::new("Trainer overlay")
                    .id(egui::Id::new("embedded-trainer-overlay"))
                    .default_size(self.preferences.window_size())
                    .show(context, |ui| self.content(ui, trainer, bridge));
            } else {
                let palette = self.preferences.appearance.palette();
                let background = palette.background;
                let frame = egui::Frame::new()
                    .fill(Color32::from_rgba_unmultiplied(
                        background.r(),
                        background.g(),
                        background.b(),
                        (self.preferences.opacity * 255.0).round() as u8,
                    ))
                    .stroke(Stroke::new(1.0_f32, palette.border))
                    .corner_radius(16)
                    .inner_margin(1);
                egui::CentralPanel::default()
                    .frame(frame)
                    .show(context, |ui| {
                        self.content(ui, trainer, bridge);
                    });
                if !context.input(|input| input.pointer.any_down()) {
                    self.remember_geometry(context);
                }
            }
            context.request_repaint_after(Duration::from_millis(250));
        });
        self.save_if_ready(!trainer.overlay_open);
    }

    fn remember_geometry(&mut self, ctx: &egui::Context) {
        let rect = ctx.input(|input| input.viewport().outer_rect);
        if let Some(rect) = rect {
            let position = [rect.min.x.round(), rect.min.y.round()];
            let size = [rect.width().round(), rect.height().round()];
            let before = self.preferences.clone();
            if position
                .iter()
                .all(|value| value.is_finite() && value.abs() <= 100_000.0)
            {
                self.preferences.position = Some(position);
            }
            if !self.preferences.collapsed && valid_size(size) {
                self.preferences.expanded_size = size;
            }
            if self.preferences != before {
                self.mark_dirty();
            }
        }
    }

    fn mark_dirty(&mut self) {
        self.dirty_since = Some(Instant::now());
    }

    fn save_if_ready(&mut self, force: bool) {
        let Some(changed) = self.dirty_since else {
            return;
        };
        if self.writes_blocked || (!force && changed.elapsed() < Duration::from_millis(650)) {
            return;
        }
        let Some(path) = self.preferences_path.as_ref() else {
            self.dirty_since = None;
            return;
        };
        let result = save_preferences(path, &self.preferences, self.disk_snapshot.as_deref());
        match result {
            Ok(bytes) => {
                self.disk_snapshot = Some(bytes);
                self.dirty_since = None;
                self.settings_error = None;
            }
            Err(error) => {
                self.writes_blocked = true;
                self.settings_error = Some(format!("Overlay settings were not saved: {error}"));
            }
        }
    }
}

impl Drop for OverlayState {
    fn drop(&mut self) {
        self.save_if_ready(true);
    }
}

fn game_is_foreground(trainer: &TrainerState) -> bool {
    let Some(updated) = trainer.game_window_updated else {
        return false;
    };
    if updated.elapsed() > Duration::from_secs(2) {
        return false;
    }
    let snapshot = &trainer.game_window;
    let status = &trainer.status;
    matches_current_attachment(snapshot, status)
        && snapshot["available"].as_bool() == Some(true)
        && snapshot["visible"].as_bool() == Some(true)
        && snapshot["minimized"].as_bool() == Some(false)
        && snapshot["foreground"].as_bool() == Some(true)
}

fn matches_current_attachment(snapshot: &serde_json::Value, status: &serde_json::Value) -> bool {
    let memory = &status["memory"];
    status["trainerId"].as_str().is_some()
        && snapshot["trainerId"] == status["trainerId"]
        && memory["sessionId"].as_str().is_some()
        && snapshot["sessionId"] == memory["sessionId"]
        && memory["processId"].as_u64().is_some_and(|id| id > 0)
        && snapshot["processId"] == memory["processId"]
        && snapshot["startTimeUtcTicks"].as_str().is_some_and(|ticks| {
            !ticks.is_empty()
                && ticks.len() <= 19
                && ticks.bytes().all(|character| character.is_ascii_digit())
        })
}

fn read_preferences(path: &Path) -> Result<Option<(OverlayPreferences, Vec<u8>)>, String> {
    let metadata = match fs::metadata(path) {
        Ok(value) => value,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(error.to_string()),
    };
    if !metadata.is_file() || metadata.len() > MAX_PREFERENCES_BYTES {
        return Err("Overlay settings must be a regular file no larger than 16 KiB.".into());
    }
    let bytes = fs::read(path).map_err(|error| error.to_string())?;
    if bytes.len() as u64 > MAX_PREFERENCES_BYTES {
        return Err("Overlay settings exceed 16 KiB.".into());
    }
    let preferences: OverlayPreferences =
        serde_json::from_slice(&bytes).map_err(|error| error.to_string())?;
    preferences.validate()?;
    Ok(Some((preferences, bytes)))
}

fn save_preferences(
    path: &Path,
    preferences: &OverlayPreferences,
    expected: Option<&[u8]>,
) -> Result<Vec<u8>, String> {
    preferences.validate()?;
    let current = match fs::read(path) {
        Ok(bytes) => Some(bytes),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
        Err(error) => return Err(error.to_string()),
    };
    if current.as_deref() != expected {
        return Err("The settings changed in another application. Reopen this app to reload them; the file was preserved.".into());
    }
    let bytes = serde_json::to_vec_pretty(preferences).map_err(|error| error.to_string())?;
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    let suffix = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(|error| error.to_string())?
        .as_nanos();
    let temporary = path.with_extension(format!("{}-{suffix}.tmp", std::process::id()));
    let mut created = false;
    let result = (|| {
        let mut file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)
            .map_err(|error| error.to_string())?;
        created = true;
        file.write_all(&bytes).map_err(|error| error.to_string())?;
        file.sync_all().map_err(|error| error.to_string())?;
        drop(file);
        let current = match fs::read(path) {
            Ok(bytes) => Some(bytes),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
            Err(error) => return Err(error.to_string()),
        };
        if current.as_deref() != expected {
            return Err("The settings changed while saving. Reopen the app to reload them; the file was preserved.".into());
        }
        fs::rename(&temporary, path).map_err(|error| error.to_string())?;
        Ok(bytes)
    })();
    if result.is_err() && created {
        let _ = fs::remove_file(&temporary);
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn rejects_unsupported_preferences_and_nonfinite_geometry() {
        let mut preferences = OverlayPreferences {
            schema_version: 2,
            ..OverlayPreferences::default()
        };
        assert!(preferences.validate().is_err());
        preferences.schema_version = 1;
        preferences.expanded_size[0] = f32::NAN;
        assert!(preferences.validate().is_err());
        preferences.expanded_size = [400.0, 580.0];
        preferences.position = Some([f32::INFINITY, 0.0]);
        assert!(preferences.validate().is_err());
    }

    #[test]
    fn collapse_preserves_expanded_geometry() {
        let mut preferences = OverlayPreferences {
            expanded_size: [460.0, 720.0],
            collapsed: true,
            ..OverlayPreferences::default()
        };
        assert_eq!(
            preferences.window_size(),
            Vec2::new(460.0, COLLAPSED_HEIGHT)
        );
        preferences.collapsed = false;
        assert_eq!(preferences.window_size(), Vec2::new(460.0, 720.0));
    }

    #[test]
    fn focus_snapshot_requires_same_process_and_session() {
        let status =
            json!({"trainerId":"trainer-a", "memory":{"sessionId":"session-a", "processId":25}});
        let snapshot = json!({"trainerId":"trainer-a", "sessionId":"session-a", "processId":25, "startTimeUtcTicks":"638814412346281234"});
        assert!(matches_current_attachment(&snapshot, &status));
        let mut stale = snapshot.clone();
        stale["sessionId"] = json!("session-b");
        assert!(!matches_current_attachment(&stale, &status));
        stale = snapshot.clone();
        stale["processId"] = json!(26);
        assert!(!matches_current_attachment(&stale, &status));
        assert!(!matches_current_attachment(&json!({}), &json!({})));
    }

    #[test]
    fn settings_roundtrip_and_concurrent_edit_preservation() {
        let suffix = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let directory = std::env::temp_dir().join(format!(
            "trainer-rust-overlay-{}-{suffix}",
            std::process::id()
        ));
        fs::create_dir_all(&directory).unwrap();
        let path = directory.join("overlay.json");
        let preferences = OverlayPreferences::default();
        let saved = save_preferences(&path, &preferences, None).unwrap();
        assert_eq!(read_preferences(&path).unwrap().unwrap().0, preferences);
        fs::write(&path, b"{\"manual\":true}").unwrap();
        assert!(save_preferences(&path, &preferences, Some(&saved)).is_err());
        let mut state = OverlayState::load(&path);
        state.preferences.opacity = 0.7;
        state.mark_dirty();
        state.save_if_ready(true);
        assert_eq!(fs::read(&path).unwrap(), b"{\"manual\":true}");
        assert!(state.settings_error.is_some());
        fs::remove_file(&path).unwrap();
        fs::remove_dir(&directory).unwrap();
    }
}
