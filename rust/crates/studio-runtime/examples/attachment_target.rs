//! Inert, test-owned target; it contains no game API and exits after one minute.
fn main() {
    std::thread::sleep(std::time::Duration::from_secs(60));
}
