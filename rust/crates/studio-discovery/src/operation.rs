use crate::Result;
use std::{
    cell::RefCell,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
type State = (Arc<AtomicBool>, Instant);
thread_local! {static CURRENT:RefCell<Option<State>>=const{RefCell::new(None)};}
pub(crate) struct Scope(Option<State>);
impl Scope {
    pub fn new(flag: Arc<AtomicBool>, started: Instant) -> Self {
        Self(CURRENT.with(|state| state.replace(Some((flag, started)))))
    }
}
impl Drop for Scope {
    fn drop(&mut self) {
        CURRENT.with(|state| {
            state.replace(self.0.take());
        });
    }
}
pub(crate) fn checkpoint() -> Result<()> {
    CURRENT.with(|state| {
        if let Some((flag, start)) = &*state.borrow() {
            if flag.load(Ordering::Acquire) {
                return Err("Inspection was cancelled.".into());
            }
            if start.elapsed() >= Duration::from_secs(180) {
                return Err("Inspection exceeded its three-minute deadline.".into());
            }
        }
        Ok(())
    })
}
