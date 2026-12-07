use std::sync::mpsc::{self, Receiver, Sender};

#[derive(Clone, Debug)]
pub enum ShortcutEvent {
    Pressed(u32),
    Unavailable(String),
}
enum Command {
    Replace(Vec<(u32, String)>),
    Stop,
}
pub struct Shortcuts {
    sender: Sender<Command>,
    events: Receiver<ShortcutEvent>,
}
impl Default for Shortcuts {
    fn default() -> Self {
        Self::new()
    }
}
impl Shortcuts {
    pub fn new() -> Self {
        let (sender, commands) = mpsc::channel();
        let (events_tx, events) = mpsc::channel();
        std::thread::spawn(move || run(commands, events_tx));
        Self { sender, events }
    }
    pub fn replace(&self, shortcuts: Vec<(u32, String)>) {
        let _ = self.sender.send(Command::Replace(shortcuts));
    }
    pub fn drain(&self) -> Vec<ShortcutEvent> {
        self.events.try_iter().collect()
    }
}
impl Drop for Shortcuts {
    fn drop(&mut self) {
        let _ = self.sender.send(Command::Stop);
    }
}

fn parse(shortcut: &str) -> Option<(u32, u32)> {
    let mut modifiers = 0x4000u32;
    let mut key = None;
    for part in shortcut
        .split('+')
        .map(|part| part.trim().to_ascii_uppercase())
    {
        match part.as_str() {
            "CTRL" | "CONTROL" => modifiers |= 2,
            "ALT" => modifiers |= 1,
            "SHIFT" => modifiers |= 4,
            "WIN" | "SUPER" | "META" => modifiers |= 8,
            _ => {
                if key.is_some() {
                    return None;
                }
                key = match part.as_str() {
                    "SPACE" => Some(0x20),
                    "INSERT" => Some(0x2D),
                    "DELETE" => Some(0x2E),
                    "HOME" => Some(0x24),
                    "END" => Some(0x23),
                    "PAGEUP" => Some(0x21),
                    "PAGEDOWN" => Some(0x22),
                    _ => {
                        if let Some(number) =
                            part.strip_prefix('F').and_then(|n| n.parse::<u32>().ok())
                        {
                            (1..=24).contains(&number).then_some(0x70 + number - 1)
                        } else if part.len() == 1 && part.as_bytes()[0].is_ascii_alphanumeric() {
                            Some(u32::from(part.as_bytes()[0]))
                        } else {
                            None
                        }
                    }
                };
                key?;
            }
        }
    }
    Some((modifiers, key?))
}
#[cfg(windows)]
fn run(commands: Receiver<Command>, events: Sender<ShortcutEvent>) {
    use windows_sys::Win32::UI::{
        Input::KeyboardAndMouse::{RegisterHotKey, UnregisterHotKey},
        WindowsAndMessaging::{MSG, PM_REMOVE, PeekMessageW, WM_HOTKEY},
    };
    let mut registered = Vec::new();
    loop {
        while let Ok(command) = commands.try_recv() {
            match command {
                Command::Stop => {
                    for id in &registered {
                        unsafe {
                            UnregisterHotKey(std::ptr::null_mut(), *id);
                        }
                    }
                    return;
                }
                Command::Replace(bindings) => {
                    for id in registered.drain(..) {
                        unsafe {
                            UnregisterHotKey(std::ptr::null_mut(), id);
                        }
                    }
                    for (id, shortcut) in bindings {
                        if let Some((modifiers, key)) = parse(&shortcut) {
                            if unsafe {
                                RegisterHotKey(std::ptr::null_mut(), id as i32, modifiers, key)
                            } != 0
                            {
                                registered.push(id as i32);
                            } else {
                                let _ = events.send(ShortcutEvent::Unavailable(format!(
                                    "Shortcut {shortcut} is already in use."
                                )));
                            }
                        } else {
                            let _ = events.send(ShortcutEvent::Unavailable(format!(
                                "Unsupported shortcut: {shortcut}"
                            )));
                        }
                    }
                }
            }
        }
        let mut message: MSG = unsafe { std::mem::zeroed() };
        while unsafe {
            PeekMessageW(
                &mut message,
                std::ptr::null_mut(),
                WM_HOTKEY,
                WM_HOTKEY,
                PM_REMOVE,
            )
        } != 0
        {
            let _ = events.send(ShortcutEvent::Pressed(message.wParam as u32));
        }
        std::thread::sleep(std::time::Duration::from_millis(16));
    }
}
#[cfg(not(windows))]
fn run(commands: Receiver<Command>, events: Sender<ShortcutEvent>) {
    while let Ok(command) = commands.recv() {
        match command {
            Command::Stop => return,
            Command::Replace(bindings) => {
                for (_, shortcut) in bindings {
                    let _ = parse(&shortcut);
                    let _ = events.send(ShortcutEvent::Unavailable(
                        "Global shortcuts require Windows.".into(),
                    ));
                }
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parses_supported_shortcuts() {
        assert_eq!(parse("Ctrl+Shift+F5"), Some((0x4006, 0x74)));
        assert_eq!(parse("Control+Shift+Space"), Some((0x4006, 0x20)));
        assert_eq!(parse("Ctrl+Bogus"), None);
        assert_eq!(parse("Ctrl+A+Space"), None);
        assert_eq!(parse("F5+Home"), None);
    }
}
