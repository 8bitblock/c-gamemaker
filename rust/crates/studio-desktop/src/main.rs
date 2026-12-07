#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod helper_smoke;
mod smoke;
mod ui;

use serde_json::json;
use std::{
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver},
    time::Duration,
};
use studio_core::{
    Bridge, RuntimePaths, default_data_root, import_library,
    shortcuts::{ShortcutEvent, Shortcuts},
};
use studio_maker::MakerState;
use studio_overlay::OverlayState;
use studio_trainer::TrainerState;

#[derive(Clone, Copy, PartialEq)]
enum Page {
    Maker,
    Trainer,
    Settings,
}
struct Options {
    page: Page,
    overlay: bool,
    runtime: Option<PathBuf>,
    data_root: PathBuf,
    import: Option<PathBuf>,
    smoke: bool,
    helper_smoke: bool,
    helper_fixture: Option<PathBuf>,
}
fn options() -> Result<Options, String> {
    let mut result = Options {
        page: Page::Maker,
        overlay: false,
        runtime: None,
        data_root: default_data_root(),
        import: None,
        smoke: false,
        helper_smoke: false,
        helper_fixture: None,
    };
    let mut explicit_data_root = false;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--maker" => result.page = Page::Maker,
            "--trainer" => result.page = Page::Trainer,
            "--overlay" => {
                result.page = Page::Trainer;
                result.overlay = true;
            }
            "--runtime" => {
                result.runtime = Some(args.next().ok_or("--runtime requires a folder")?.into())
            }
            "--data-root" => {
                result.data_root = args.next().ok_or("--data-root requires a folder")?.into();
                explicit_data_root = true;
            }
            "--import-library" => {
                result.import = Some(
                    args.next()
                        .ok_or("--import-library requires the source data folder")?
                        .into(),
                )
            }
            "--smoke-test" => result.smoke = true,
            "--helper-smoke-test" => result.helper_smoke = true,
            "--helper-fixture" => {
                result.helper_fixture = Some(
                    args.next()
                        .ok_or("--helper-fixture requires the MemoryFixture executable")?
                        .into(),
                );
            }
            "--help" | "-h" => {
                println!(
                    "Trainer Studio Rust\n  --maker | --trainer | --overlay\n  --runtime PATH          Existing portable runtime folder (auto-discovered)\n  --data-root PATH        Isolated library (default: LocalAppData/TrainerStudioRust)\n  --import-library PATH   Copy existing library into an empty data root\n  --smoke-test            Check both real hosts and compile a C# script; JSON result\n  --helper-smoke-test     Generate, compile and exercise a helper; requires a new explicit --data-root\n  --helper-fixture PATH   Release TrainerStudio.MemoryFixture.exe (with adjacent .dll/runtimeconfig)\n  --fixture               Owned memory fixture for development validation"
                );
                std::process::exit(0);
            }
            _ => return Err(format!("Unknown option: {arg}")),
        }
    }
    if result.helper_smoke && (!explicit_data_root || result.helper_fixture.is_none()) {
        return Err("--helper-smoke-test requires --helper-fixture PATH and an explicit new --data-root PATH".into());
    }
    if result.helper_smoke && (result.smoke || result.import.is_some()) {
        return Err(
            "--helper-smoke-test cannot be combined with --smoke-test or --import-library".into(),
        );
    }
    if result.helper_fixture.is_some() && !result.helper_smoke {
        return Err("--helper-fixture is only used with --helper-smoke-test".into());
    }
    if !result.data_root.is_absolute() {
        result.data_root = std::env::current_dir()
            .map_err(|e| e.to_string())?
            .join(result.data_root);
    }
    if portable_mode() {
        result.page = Page::Trainer;
        result.import = None;
    }
    Ok(result)
}
fn portable_mode() -> bool {
    std::env::var("TRAINER_STUDIO_PORTABLE").is_ok_and(|v| v == "1")
}
fn main() {
    if std::env::args().any(|arg| arg == "--fixture") {
        fixture();
        return;
    }
    if let Err(error) = run() {
        eprintln!("{}", json!({"success":false,"error":error}));
        std::process::exit(1);
    }
}
fn run() -> Result<(), String> {
    let options = options()?;
    if options.helper_smoke {
        let runtime = RuntimePaths::discover(options.runtime.as_deref())?;
        println!(
            "{}",
            helper_smoke::run(
                &runtime,
                &options.data_root,
                options
                    .helper_fixture
                    .as_deref()
                    .ok_or("Missing helper fixture")?
            )?
        );
        return Ok(());
    }
    if let Some(source) = &options.import {
        let files = import_library(source, &options.data_root)?;
        eprintln!(
            "Copied {files} library files into {}",
            options.data_root.display()
        );
    }
    if options.smoke {
        let runtime = RuntimePaths::discover(options.runtime.as_deref())?;
        println!("{}", smoke::run(&runtime, &options.data_root)?);
        return Ok(());
    }
    let native = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title("Trainer Studio · Rust")
            .with_inner_size([1240.0, 820.0])
            .with_min_inner_size([940.0, 620.0])
            .with_app_id("TrainerStudioRust"),
        ..Default::default()
    };
    eframe::run_native(
        "Trainer Studio Rust",
        native,
        Box::new(move |cc| {
            studio_ui::install_theme(&cc.egui_ctx);
            Ok(Box::new(Desktop::new(options)))
        }),
    )
    .map_err(|e| e.to_string())
}
struct ConnectionResult {
    runtime: Option<RuntimePaths>,
    maker: Bridge,
    launcher: Bridge,
    message: String,
}
struct Desktop {
    page: Page,
    maker: MakerState,
    trainer: TrainerState,
    overlay: OverlayState,
    maker_bridge: Bridge,
    launcher_bridge: Bridge,
    runtime: Option<RuntimePaths>,
    runtime_input: String,
    data_root: PathBuf,
    shortcuts: Shortcuts,
    shortcut_signature: Vec<(String, String)>,
    shortcut_session: String,
    shortcut_map: Vec<(u32, String)>,
    next_shortcut: u32,
    notification: Option<String>,
    importing: Option<Receiver<ConnectionResult>>,
    confirm_close: bool,
    allow_close: bool,
}
impl Desktop {
    fn new(options: Options) -> Self {
        let runtime = RuntimePaths::discover(options.runtime.as_deref());
        let error = runtime.as_ref().err().cloned();
        let runtime = runtime.ok();
        let (maker_bridge, launcher_bridge) =
            spawn_bridges(runtime.as_ref(), &options.data_root, error.as_deref());
        let mut trainer = TrainerState::default();
        trainer.overlay_open = options.overlay;
        let shortcuts = Shortcuts::new();
        shortcuts.replace(vec![(1, "Ctrl+Shift+Space".into())]);
        Self {
            page: options.page,
            maker: MakerState::default(),
            trainer,
            overlay: OverlayState::load(if portable_mode() {
                std::env::var_os("TRAINER_STUDIO_STATE_ROOT")
                    .map(PathBuf::from)
                    .unwrap_or_else(|| options.data_root.clone())
                    .join("rust-overlay.json")
            } else {
                options.data_root.join("rust-overlay.json")
            }),
            maker_bridge,
            launcher_bridge,
            runtime_input: runtime
                .as_ref()
                .map(|r| r.root.to_string_lossy().into_owned())
                .unwrap_or_default(),
            runtime,
            data_root: options.data_root,
            shortcuts,
            shortcut_signature: vec![],
            shortcut_session: String::new(),
            shortcut_map: vec![],
            next_shortcut: 100,
            notification: error,
            importing: None,
            confirm_close: false,
            allow_close: false,
        }
    }
    fn reconnect(&mut self) {
        if self.maker.has_unsaved_changes() || self.maker.has_pending_mutations() {
            self.notification =
                Some("Save or discard your Maker edits before reconnecting.".into());
            return;
        }
        self.transition(None);
    }
    fn import(&mut self, source: PathBuf) {
        if portable_mode() {
            self.notification = Some("Open Maker to import a project into your library.".into());
            return;
        }
        if self.maker.has_unsaved_changes() || self.maker.has_pending_mutations() {
            self.notification =
                Some("Finish active Maker work and save or discard edits before importing.".into());
            return;
        }
        self.transition(Some(source));
    }
    fn transition(&mut self, source: Option<PathBuf>) {
        if self.importing.is_some() {
            return;
        }
        let maker = std::mem::replace(
            &mut self.maker_bridge,
            Bridge::disconnected("Library import in progress."),
        );
        let launcher = std::mem::replace(
            &mut self.launcher_bridge,
            Bridge::disconnected("Library import in progress."),
        );
        self.trainer = TrainerState::default();
        self.shortcut_signature.clear();
        let destination = self.data_root.clone();
        let runtime_path = (!self.runtime_input.trim().is_empty())
            .then(|| PathBuf::from(self.runtime_input.trim()));
        let (tx, rx) = mpsc::channel();
        self.importing = Some(rx);
        std::thread::spawn(move || {
            drop(maker);
            drop(launcher);
            let imported = source.map(|source| import_library(&source, &destination));
            let runtime = RuntimePaths::discover(runtime_path.as_deref());
            let error = runtime.as_ref().err().cloned();
            let runtime = runtime.ok();
            let (maker, launcher) = spawn_bridges(runtime.as_ref(), &destination, error.as_deref());
            let message = match imported {
                Some(Ok(files)) => format!(
                    "Imported {files} files. {}",
                    error.unwrap_or_else(|| "Your copied library is ready.".into())
                ),
                Some(Err(error)) => format!("Import did not complete: {error}"),
                None => error.unwrap_or_else(|| "Runtime sessions reconnected.".into()),
            };
            let _ = tx.send(ConnectionResult {
                runtime,
                maker,
                launcher,
                message,
            });
        });
    }
    fn handle_shortcuts(&mut self) {
        let maker_active = self.page == Page::Maker;
        let (bindings, session) = if maker_active && self.maker_bridge.is_connected() {
            (
                self.maker.hotkey_bindings(),
                format!("maker:{}", self.maker.attachment_key()),
            )
        } else if !maker_active && self.launcher_bridge.is_connected() {
            (
                self.trainer.hotkey_bindings(),
                format!(
                    "trainer:{}:{}",
                    self.trainer.status["trainerId"], self.trainer.status["memory"]["sessionId"]
                ),
            )
        } else {
            (vec![], String::new())
        };
        if self.shortcut_signature != bindings || self.shortcut_session != session {
            self.shortcut_signature = bindings.clone();
            self.shortcut_session = session;
            self.shortcut_map.clear();
            let mut registrations = vec![(1, "Ctrl+Shift+Space".into())];
            for (control, hotkey) in bindings {
                if self.next_shortcut >= 0xBFFF {
                    self.notification =
                        Some("Restart the app to refresh the shortcut registry.".into());
                    break;
                }
                let id = self.next_shortcut;
                self.next_shortcut += 1;
                self.shortcut_map.push((id, control));
                registrations.push((id, hotkey));
            }
            self.shortcuts.replace(registrations);
        }
        for event in self.shortcuts.drain() {
            match event {
                ShortcutEvent::Pressed(1) => self.trainer.overlay_open = !self.trainer.overlay_open,
                ShortcutEvent::Pressed(id) => {
                    if let Some((_, control)) = self
                        .shortcut_map
                        .iter()
                        .find(|(registered, _)| *registered == id)
                    {
                        if maker_active {
                            self.maker.activate_hotkey(&mut self.maker_bridge, control);
                        } else {
                            self.trainer
                                .activate_hotkey(&mut self.launcher_bridge, control);
                        }
                    }
                }
                ShortcutEvent::Unavailable(message) => self.notification = Some(message),
            }
        }
    }
}
impl eframe::App for Desktop {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        self.maker_bridge.poll();
        self.maker.poll(&mut self.maker_bridge);
        self.launcher_bridge.poll();
        self.trainer.poll(&mut self.launcher_bridge);
        self.handle_shortcuts();
        if let Some(receiver) = &self.importing
            && let Ok(result) = receiver.try_recv()
        {
            self.importing = None;
            self.runtime = result.runtime;
            self.maker_bridge = result.maker;
            self.launcher_bridge = result.launcher;
            self.maker = MakerState::default();
            self.trainer = TrainerState::default();
            self.shortcut_signature.clear();
            self.notification = Some(result.message);
        }
        if ctx.input(|input| input.viewport().close_requested())
            && !self.allow_close
            && self.maker.has_unsaved_changes()
        {
            ctx.send_viewport_cmd(egui::ViewportCommand::CancelClose);
            self.confirm_close = true;
        }
        self.navigation(ctx);
        self.footer(ctx);
        egui::CentralPanel::default()
            .frame(egui::Frame::new().fill(studio_ui::BG))
            .show(ctx, |ui| {
                if self.importing.is_some() {
                    ui.centered_and_justified(|ui| {
                        ui.label("Updating the runtime and library. This may take a moment…");
                    });
                } else {
                    match self.page {
                        Page::Maker => self.maker.show(ui, &mut self.maker_bridge),
                        Page::Trainer => self.trainer.show(ui, &mut self.launcher_bridge),
                        Page::Settings => {
                            egui::Frame::new()
                                .inner_margin(28)
                                .show(ui, |ui| self.settings(ui));
                        }
                    }
                }
            });
        self.overlay
            .show(ctx, &mut self.trainer, &mut self.launcher_bridge);
        if self.confirm_close {
            egui::Window::new("Unsaved Maker edits")
                .collapsible(false)
                .resizable(false)
                .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
                .show(ctx, |ui| {
                    ui.label("Your Maker changes have not been saved.");
                    ui.horizontal(|ui| {
                        if ui.button("Keep editing").clicked() {
                            self.confirm_close = false;
                            self.page = Page::Maker;
                        }
                        if ui.button("Discard and close").clicked() {
                            self.allow_close = true;
                            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
                        }
                    });
                });
        }
        ctx.request_repaint_after(Duration::from_millis(
            if self.maker_bridge.pending_count() + self.launcher_bridge.pending_count() > 0
                || self.importing.is_some()
            {
                40
            } else {
                150
            },
        ));
    }
    fn clear_color(&self, _visuals: &egui::Visuals) -> [f32; 4] {
        [0.0; 4]
    }
}
fn spawn_bridges(
    runtime: Option<&RuntimePaths>,
    root: &Path,
    error: Option<&str>,
) -> (Bridge, Bridge) {
    if let Some(runtime) = runtime {
        (
            if portable_mode() {
                Bridge::disconnected("Portable trainer")
            } else {
                Bridge::spawn(&runtime.maker, root).unwrap_or_else(Bridge::disconnected)
            },
            Bridge::spawn(&runtime.launcher, root).unwrap_or_else(Bridge::disconnected),
        )
    } else {
        let error = error.unwrap_or("Runtime not configured. Open Settings.");
        (Bridge::disconnected(error), Bridge::disconnected(error))
    }
}
fn fixture() {
    use std::io::{BufRead, Write};
    use std::sync::atomic::{AtomicI32, Ordering};
    static VALUE: AtomicI32 = AtomicI32::new(1234);
    println!(
        "{}",
        json!({"pid":std::process::id(),"address":VALUE.as_ptr() as usize,"value":1234})
    );
    let _ = std::io::stdout().flush();
    for line in std::io::stdin().lock().lines().map_while(Result::ok) {
        if line == "exit" {
            break;
        }
        if let Some(next) = line
            .strip_prefix("set ")
            .and_then(|value| value.parse::<i32>().ok())
        {
            VALUE.store(next, Ordering::SeqCst);
        }
        let current = VALUE.load(Ordering::SeqCst);
        println!("{}", json!({"value":current}));
        let _ = std::io::stdout().flush();
    }
}
