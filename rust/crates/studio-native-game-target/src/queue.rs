use crate::Result;
use serde_json::Value;
use std::{
    collections::VecDeque,
    sync::{Arc, Condvar, Mutex, atomic::Ordering},
    time::{Duration, Instant},
};
use studio_target_common::Cancellation;
pub struct Job {
    pub request: Value,
    pub cancellation: Arc<Cancellation>,
    pub state: Mutex<Value>,
    result: Mutex<Option<Result<Value>>>,
    done: Condvar,
}
impl Job {
    pub fn new(request: Value, cancellation: Arc<Cancellation>) -> Self {
        Self {
            request,
            cancellation,
            state: Mutex::new(Value::Null),
            result: Mutex::new(None),
            done: Condvar::new(),
        }
    }
    pub fn check(&self) -> Result<()> {
        self.cancellation.check()
    }
    pub fn finish(&self, result: Result<Value>) {
        if let Ok(mut slot) = self.result.lock() {
            *slot = Some(result.map_err(|error| self.cancellation.error(error)));
            self.done.notify_all();
        }
    }
}
#[derive(Default)]
pub struct Queue(Mutex<VecDeque<Arc<Job>>>);
impl Queue {
    pub fn submit(&self, request: Value, cancellation: Arc<Cancellation>) -> Result<Value> {
        cancellation.check()?;
        let job = Arc::new(Job::new(request, cancellation));
        {
            let mut queue = self.0.lock().map_err(|_| "Engine queue lock failed")?;
            queue.retain(|job| !job.cancellation.cancelled.load(Ordering::Acquire));
            if queue.len() >= 16 {
                return Err("The engine request queue is full.".into());
            }
            queue.push_back(job.clone());
        }
        let started = Instant::now();
        let mut result = job.result.lock().map_err(|_| "Engine result lock failed")?;
        loop {
            if let Some(result) = result.take() {
                job.check()?;
                return result;
            }
            let checked=job.check().and_then(|_|if started.elapsed()>Duration::from_secs(8){Err("The engine update did not dispatch the request before its deadline. Resume a loaded world.".into())}else{Ok(())});
            if let Err(error) = checked {
                job.cancellation.cancelled.store(true, Ordering::Release);
                if let Ok(mut queue) = self.0.lock() {
                    queue.retain(|queued| !Arc::ptr_eq(queued, &job));
                }
                return Err(job.cancellation.error(error));
            }
            result = job
                .done
                .wait_timeout(result, Duration::from_millis(20))
                .map_err(|_| "Engine completion wait failed")?
                .0;
        }
    }
    pub fn requeue(&self, job: Arc<Job>) {
        if let Ok(mut queue) = self.0.lock() {
            queue.push_back(job);
        }
    }
    pub fn take(&self) -> Option<Arc<Job>> {
        self.0.lock().ok()?.pop_front()
    }
}
