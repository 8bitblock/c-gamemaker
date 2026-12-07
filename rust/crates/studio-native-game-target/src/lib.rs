//! Exact-build native engine providers and authenticated in-process transport.
pub use studio_target_common::Result;
#[cfg(windows)]
mod abi;
#[cfg(windows)]
mod entry;
#[cfg(windows)]
mod glacier;
pub mod protocol;
#[cfg(windows)]
mod qualified;
#[cfg(windows)]
mod queue;
