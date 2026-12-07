#![cfg_attr(not(debug_assertions), windows_subsystem = "console")]
fn main() {
    #[cfg(windows)]
    if let Err(error) = studio_runtime::transaction_worker_main() {
        eprintln!("{}", error.message);
        std::process::exit(1);
    }
}
