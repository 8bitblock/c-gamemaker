//! Shared native target ABI and transport primitives. No process selection or game addresses live here.
pub type Result<T> = std::result::Result<T, String>;
pub mod json;
#[cfg(windows)]
pub mod pipe;
#[cfg(windows)]
pub mod windows;
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicI64, Ordering},
    },
    time::{Duration, Instant},
};
pub const FILETIME_EPOCH: i64 = 504_911_232_000_000_000;
pub fn now_ticks() -> i64 {
    use std::time::{SystemTime, UNIX_EPOCH};
    let d = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    621_355_968_000_000_000
        + (d.as_secs() as i64).saturating_mul(10_000_000)
        + i64::from(d.subsec_nanos() / 100)
}
pub struct Cancellation {
    pub cancelled: AtomicBool,
    /// Set after the response is delivered or the transport abandons this request.
    pub finished: AtomicBool,
    pub mutation_started: AtomicBool,
    deadline: AtomicI64,
    started: Instant,
    #[cfg(windows)]
    pub disconnected: Option<Arc<windows::Handle>>,
}
impl Cancellation {
    pub fn new(deadline: i64) -> Self {
        Self {
            cancelled: AtomicBool::new(false),
            finished: AtomicBool::new(false),
            mutation_started: AtomicBool::new(false),
            deadline: AtomicI64::new(deadline),
            started: Instant::now(),
            #[cfg(windows)]
            disconnected: None,
        }
    }
    pub fn set_deadline(&self, deadline: i64) {
        self.deadline.store(deadline, Ordering::Release);
    }
    pub fn check(&self) -> Result<()> {
        let disconnected = cfg!(windows) && self.disconnected();
        if self.cancelled.load(Ordering::Acquire)
            || now_ticks() >= self.deadline.load(Ordering::Acquire)
            || self.started.elapsed() > Duration::from_secs(15)
            || disconnected
        {
            return Err("Native request expired, disconnected, or was cancelled before execution. No retry was made.".into());
        }
        Ok(())
    }
    #[cfg(windows)]
    fn disconnected(&self) -> bool {
        self.disconnected.as_ref().is_some_and(|event| unsafe {
            windows_sys::Win32::System::Threading::WaitForSingleObject(event.0, 0)
                != windows_sys::Win32::Foundation::WAIT_TIMEOUT
        })
    }
    #[cfg(not(windows))]
    fn disconnected(&self) -> bool {
        false
    }
    pub fn before_mutation(&self) -> Result<()> {
        self.check()?;
        self.mutation_started.store(true, Ordering::Release);
        Ok(())
    }
    pub fn error(&self, error: String) -> String {
        if self.mutation_started.load(Ordering::Acquire) {
            format!(
                "{error} A change may have started; inspect the target before retrying. No mutation was replayed."
            )
        } else {
            error
        }
    }
}
pub fn constant_time_equal(left: &str, right: &str) -> bool {
    left.len() == right.len()
        && left
            .bytes()
            .zip(right.bytes())
            .fold(0u8, |sum, (a, b)| sum | (a ^ b))
            == 0
}
pub fn valid_hash(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_hexdigit())
}
pub fn valid_guid(text: &str) -> bool {
    text.len() == 36 && uuid::Uuid::parse_str(text).is_ok_and(|id| !id.is_nil())
}
