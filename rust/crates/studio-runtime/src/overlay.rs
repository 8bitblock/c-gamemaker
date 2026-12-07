use crate::{Result, RuntimeError};
use serde_json::{Value, json};
use std::sync::Mutex;

pub fn validate_drawing_frame(frame: &Value) -> Result<()> {
    range(frame, "width", 1.0, 32768.0, None)?;
    range(frame, "height", 1.0, 32768.0, None)?;
    let lifetime = frame["lifetimeMilliseconds"].as_i64().unwrap_or(500);
    if !(50..=2000).contains(&lifetime) {
        return Err(RuntimeError::argument(
            "Drawing lifetime must be between 50 and 2000 milliseconds.",
        ));
    }
    let commands = frame["commands"]
        .as_array()
        .filter(|commands| commands.len() <= 512)
        .ok_or_else(|| {
            RuntimeError::argument("A drawing frame must contain at most 512 commands.")
        })?;
    for command in commands {
        if !matches!(
            command["kind"].as_str(),
            Some("line" | "box" | "circle" | "text")
        ) {
            return Err(RuntimeError::argument(
                "Drawing commands support line, box, circle and text.",
            ));
        }
        for key in ["x", "y", "x2", "y2"] {
            range(command, key, -1_000_000.0, 1_000_000.0, Some(0.0))?;
        }
        for key in ["width", "height", "radius"] {
            range(command, key, 0.0, 1_000_000.0, Some(0.0))?;
        }
        range(command, "thickness", 0.25, 64.0, Some(1.0))?;
        range(command, "fontSize", 6.0, 128.0, Some(16.0))?;
        if command["text"]
            .as_str()
            .unwrap_or("")
            .encode_utf16()
            .count()
            > 256
        {
            return Err(RuntimeError::argument(
                "Drawing text must contain at most 256 characters.",
            ));
        }
        let color = command["color"].as_str().unwrap_or("#FFFFFF");
        if !matches!(color.len(), 7 | 9)
            || !color.starts_with('#')
            || !color[1..].bytes().all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(RuntimeError::argument(
                "Drawing colors must use #RRGGBB or #RRGGBBAA.",
            ));
        }
    }
    Ok(())
}
fn range(value: &Value, key: &str, min: f64, max: f64, default: Option<f64>) -> Result<()> {
    let number = value
        .get(key)
        .and_then(Value::as_f64)
        .or(default)
        .ok_or_else(|| RuntimeError::argument(format!("Drawing {key} is required.")))?;
    if !number.is_finite() || number < min || number > max {
        return Err(RuntimeError::argument(format!(
            "Drawing {key} must be finite and between {min} and {max}."
        )));
    }
    Ok(())
}
#[derive(Default)]
struct DrawingState {
    run: Option<String>,
    session: String,
    pid: u64,
    started: i64,
    path: String,
    sequence: u64,
    visible: bool,
}
#[derive(Default)]
pub struct DrawingGate {
    state: Mutex<DrawingState>,
}
impl DrawingGate {
    pub fn begin(&self, run: &str, target: &Value, memory: &Value) -> Result<()> {
        let mut state = self
            .state
            .lock()
            .map_err(|_| RuntimeError::invalid("The drawing state was interrupted."))?;
        if state.run.is_some() {
            return Err(RuntimeError::invalid(
                "A drawing-capable script is already running. Stop it or wait for completion.",
            ));
        }
        if uuid::Uuid::parse_str(run).is_err()
            || run == uuid::Uuid::nil().to_string()
            || memory["attached"] != true
            || memory["sessionId"].as_str().is_none_or(|id| {
                uuid::Uuid::parse_str(id).is_err() || id == uuid::Uuid::nil().to_string()
            })
            || target["processId"].as_u64().is_none_or(|id| id == 0)
            || target["processId"] != memory["processId"]
        {
            return Err(RuntimeError::invalid(
                "The game attachment changed before the script could start.",
            ));
        }
        *state = DrawingState {
            run: Some(run.into()),
            session: memory["sessionId"].as_str().unwrap().into(),
            pid: target["processId"].as_u64().unwrap(),
            started: ticks(target),
            path: target["executablePath"].as_str().unwrap_or("").into(),
            sequence: 0,
            visible: false,
        };
        Ok(())
    }
    pub fn accept(&self, update: &Value, target: &Value, memory: &Value) -> bool {
        let Ok(mut state) = self.state.lock() else {
            return false;
        };
        let sequence = update["sequence"].as_u64().unwrap_or(0);
        if state.run.as_deref() != update["runId"].as_str()
            || state.run.is_none()
            || update["sessionId"] != state.session
            || update["processId"].as_u64() != Some(state.pid)
            || sequence <= state.sequence
            || sequence >= 9_007_199_254_740_991
            || target["processId"].as_u64() != Some(state.pid)
            || ticks(target) != state.started
            || !target["executablePath"]
                .as_str()
                .unwrap_or("")
                .eq_ignore_ascii_case(&state.path)
            || memory["attached"] != true
            || memory["sessionId"] != state.session
            || memory["processId"].as_u64() != Some(state.pid)
        {
            return false;
        }
        if !update["frame"].is_null() && validate_drawing_frame(&update["frame"]).is_err() {
            return false;
        }
        state.sequence = sequence;
        state.visible = !update["frame"].is_null();
        true
    }
    pub fn end(&self, run: Option<&str>) -> Option<Value> {
        let mut state = self.state.lock().ok()?;
        let current = state.run.as_deref()?;
        if run.is_some_and(|run| run != current) {
            return None;
        }
        let result=state.visible.then(||json!({"runId":current,"sessionId":state.session,"processId":state.pid,"sequence":state.sequence+1,"frame":null}));
        *state = DrawingState::default();
        result
    }
}
fn ticks(value: &Value) -> i64 {
    value["startTimeUtcTicks"]
        .as_i64()
        .or_else(|| {
            value["startTimeUtcTicks"]
                .as_str()
                .and_then(|text| text.parse().ok())
        })
        .unwrap_or(0)
}

#[cfg(windows)]
mod native {
    use super::*;
    use windows_sys::Win32::{
        Foundation::*,
        Graphics::{Dwm::DwmGetWindowAttribute, Gdi::ClientToScreen},
        UI::{HiDpi::*, WindowsAndMessaging::*},
    };
    #[derive(Clone)]
    struct Candidate {
        handle: usize,
        visible: bool,
        minimized: bool,
        foreground: bool,
        rect: Option<Value>,
        area: i64,
    }
    struct Enumeration {
        pid: u32,
        foreground: HWND,
        foreground_root: HWND,
        seen: u32,
        items: Vec<Candidate>,
    }
    unsafe extern "system" fn enumerate(handle: HWND, context: LPARAM) -> i32 {
        let state = unsafe { &mut *(context as *mut Enumeration) };
        state.seen += 1;
        if state.seen > 4096 {
            return 0;
        }
        let mut owner = 0;
        unsafe {
            GetWindowThreadProcessId(handle, &mut owner);
        }
        if owner != state.pid
            || !unsafe { GetWindow(handle, GW_OWNER) }.is_null()
            || (unsafe { GetWindowLongPtrW(handle, GWL_EXSTYLE) } as isize)
                & WS_EX_TOOLWINDOW as isize
                != 0
        {
            return 1;
        }
        let mut cloaked = 0i32;
        let visible = unsafe { IsWindowVisible(handle) } != 0
            && unsafe { DwmGetWindowAttribute(handle, 14, (&mut cloaked as *mut i32).cast(), 4) }
                == 0
            && cloaked == 0;
        let minimized = unsafe { IsIconic(handle) } != 0;
        let mut rect = RECT::default();
        let mut origin = POINT::default();
        let mut area = 0;
        let rectangle = if unsafe { GetClientRect(handle, &mut rect) } != 0
            && unsafe { ClientToScreen(handle, &mut origin) } != 0
        {
            let width = i64::from(rect.right) - i64::from(rect.left);
            let height = i64::from(rect.bottom) - i64::from(rect.top);
            if width > 0 && height > 0 && width <= i32::MAX as i64 && height <= i32::MAX as i64 {
                area = width * height;
                Some(json!({"x":origin.x,"y":origin.y,"width":width,"height":height}))
            } else {
                None
            }
        } else {
            None
        };
        unsafe {
            GetWindowThreadProcessId(handle, &mut owner);
        }
        if owner == state.pid && unsafe { IsWindow(handle) } != 0 {
            state.items.push(Candidate {
                handle: handle as usize,
                visible,
                minimized,
                foreground: handle == state.foreground || handle == state.foreground_root,
                rect: rectangle,
                area,
            });
        }
        1
    }
    fn windows(pid: u32) -> Result<Vec<Candidate>> {
        let previous =
            unsafe { SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) };
        if previous.is_null() {
            return Err(crate::windows::error(
                "Cannot establish physical window coordinates",
            ));
        }
        struct Dpi(DPI_AWARENESS_CONTEXT);
        impl Drop for Dpi {
            fn drop(&mut self) {
                unsafe {
                    SetThreadDpiAwarenessContext(self.0);
                }
            }
        }
        let _dpi = Dpi(previous);
        let foreground = unsafe { GetForegroundWindow() };
        let mut owner = 0;
        unsafe {
            GetWindowThreadProcessId(foreground, &mut owner);
        }
        let root = if owner == pid {
            unsafe { GetAncestor(foreground, GA_ROOTOWNER) }
        } else {
            std::ptr::null_mut()
        };
        let mut state = Enumeration {
            pid,
            foreground,
            foreground_root: root,
            seen: 0,
            items: Vec::new(),
        };
        if unsafe { EnumWindows(Some(enumerate), (&mut state as *mut Enumeration) as isize) } == 0 {
            return Err(RuntimeError::invalid(
                "The complete game window list could not be inspected.",
            ));
        }
        Ok(state.items)
    }
    #[derive(Default)]
    struct WindowState {
        session: Option<String>,
        previous: usize,
    }
    #[derive(Default)]
    pub struct WindowTracker {
        state: Mutex<WindowState>,
    }
    impl WindowTracker {
        pub fn reset(&self) {
            if let Ok(mut state) = self.state.lock() {
                *state = WindowState::default();
            }
        }
        pub fn read(&self, trainer_id: Option<&str>, target: &Value, memory: &Value) -> Value {
            let mut result = json!({"trainerId":trainer_id,"sessionId":memory["sessionId"],"processId":target["processId"],"startTimeUtcTicks":target["processId"].as_u64().map(|_|ticks(target).to_string()),"available":false,"windowId":null,"visible":false,"minimized":false,"foreground":false,"clientRect":null});
            let Ok(mut state) = self.state.lock() else {
                return result;
            };
            let session = memory["sessionId"].as_str();
            if trainer_id.is_none()
                || target.is_null()
                || memory["attached"] != true
                || session.is_none()
                || memory["processId"] != target["processId"]
            {
                *state = WindowState::default();
                return result;
            }
            if state.session.as_deref() != session {
                *state = WindowState {
                    session: session.map(str::to_owned),
                    previous: 0,
                };
            }
            let inspect = (|| -> Result<Option<Candidate>> {
                let pid = target["processId"]
                    .as_u64()
                    .ok_or_else(|| RuntimeError::argument("Missing window process identity."))?
                    as u32;
                let matches = || -> Result<bool> {
                    let current = crate::windows::process_identity(pid)?;
                    Ok(ticks(&current) == ticks(target)
                        && current["executablePath"]
                            .as_str()
                            .unwrap_or("")
                            .eq_ignore_ascii_case(target["executablePath"].as_str().unwrap_or("")))
                };
                if !matches()? {
                    return Err(RuntimeError::invalid(
                        "The window process identity changed.",
                    ));
                }
                let items = windows(pid)?;
                let previous = items.iter().find(|item| item.handle == state.previous);
                let mut usable: Vec<_> = items
                    .iter()
                    .filter(|item| item.visible && !item.minimized && item.area > 0)
                    .collect();
                usable.sort_by_key(|item| std::cmp::Reverse(item.area));
                let selected = usable
                    .iter()
                    .copied()
                    .find(|item| item.foreground)
                    .or_else(|| {
                        previous.filter(|item| item.minimized || item.visible && item.area > 0)
                    })
                    .or_else(|| usable.first().copied())
                    .or(previous)
                    .cloned();
                if !matches()? {
                    return Err(RuntimeError::invalid(
                        "The window process identity changed.",
                    ));
                }
                Ok(selected)
            })();
            match inspect {
                Ok(Some(window)) => {
                    state.previous = window.handle;
                    result["available"] = json!(true);
                    result["windowId"] = json!(format!("{:X}", window.handle));
                    result["visible"] = json!(window.visible);
                    result["minimized"] = json!(window.minimized);
                    result["foreground"] = json!(window.foreground);
                    result["clientRect"] = window.rect.unwrap_or(Value::Null);
                }
                Ok(None) => state.previous = 0,
                Err(_) => *state = WindowState::default(),
            };
            result
        }
    }
}
#[cfg(windows)]
pub use native::WindowTracker;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn drawing_requires_run_attachment_and_increasing_sequence() {
        let gate = DrawingGate::default();
        let target = json!({"processId":42,"startTimeUtcTicks":123,"executablePath":"fixture.exe"});
        let memory = json!({"attached":true,"sessionId":"11111111-1111-4111-8111-111111111111","processId":42});
        let run = "22222222-2222-4222-8222-222222222222";
        gate.begin(run, &target, &memory).unwrap();
        let mut update = json!({"runId":run,"sessionId":memory["sessionId"],"processId":42,"sequence":1,"frame":{"width":100,"height":100,"commands":[{"kind":"line"}]}});
        assert!(gate.accept(&update, &target, &memory));
        assert!(!gate.accept(&update, &target, &memory));
        update["sequence"] = json!(2);
        let mut replaced = target.clone();
        replaced["startTimeUtcTicks"] = json!(124);
        assert!(!gate.accept(&update, &replaced, &memory));
        assert_eq!(gate.end(Some(run)).unwrap()["sequence"], 2);
        assert!(!gate.accept(&update, &target, &memory));
    }
    #[test]
    fn drawing_limits_are_validated_before_acceptance() {
        assert!(
            validate_drawing_frame(
                &json!({"width":100,"height":100,"commands":[{"kind":"text","color":"#bad"}]})
            )
            .is_err()
        );
        assert!(validate_drawing_frame(&json!({"width":0,"height":100,"commands":[]})).is_err());
        assert!(
            validate_drawing_frame(
                &json!({"width":100,"height":100,"commands":[],"lifetimeMilliseconds":2001})
            )
            .is_err()
        );
    }
}
