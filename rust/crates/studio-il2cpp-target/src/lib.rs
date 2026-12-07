//! Unity IL2CPP target service; request policy and runtime traversal are owned by Rust.
pub use studio_target_common::Result;
#[cfg(windows)]
mod api;
#[cfg(windows)]
mod entry;
#[cfg(all(windows, test))]
mod fixture;
#[cfg(windows)]
mod primitive;
