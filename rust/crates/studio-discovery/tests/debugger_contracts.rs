use serde_json::json;
use sha2::{Digest, Sha256};
use std::fs;
use studio_discovery::{debug_source, debugger};
struct Temp(std::path::PathBuf);
impl Temp {
    fn new() -> Self {
        let path = std::env::temp_dir().join(format!(
            "trainer-rust-discovery-test-{}",
            uuid::Uuid::new_v4()
        ));
        fs::create_dir(&path).unwrap();
        Self(path)
    }
}
impl Drop for Temp {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}
#[test]
fn source_snapshot_bom_and_mono_hashes() {
    let dir = Temp::new();
    let path = dir.0.join("Owned.cs");
    let bytes = b"\xef\xbb\xbfclass Owned {}\n";
    fs::write(&path, bytes).unwrap();
    let digest = format!("{:X}", Sha256::digest(bytes));
    let doc = debug_source::read_source(&path, Some(&digest)).unwrap();
    assert_eq!(doc["text"], "class Owned {}\n");
    assert_eq!(doc["verified"], true);
    let wire = format!("20{}", &digest[..30]);
    assert_eq!(debug_source::checksum(bytes, &wire), Some(digest.clone()));
    fs::write(&path, b"changed").unwrap();
    assert_eq!(
        debug_source::read_source(&path, Some(&digest)).unwrap()["verified"],
        false
    );
}
#[test]
fn mapped_source_copy_is_checked_even_with_original_present() {
    let dir = Temp::new();
    let original = dir.0.join("Original.cs");
    let mapped = dir.0.join("mapped");
    fs::create_dir(&mapped).unwrap();
    let copy = mapped.join("Original.cs");
    fs::write(&original, b"class Example {}").unwrap();
    fs::copy(&original, &copy).unwrap();
    let sum = format!("{:X}", Sha256::digest(b"class Example {}"));
    assert!(debug_source::matches_document(
        copy.to_str().unwrap(),
        original.to_str().unwrap(),
        mapped.to_str().unwrap(),
        &sum
    ));
    fs::write(&copy, b"changed").unwrap();
    assert!(!debug_source::matches_document(
        copy.to_str().unwrap(),
        original.to_str().unwrap(),
        mapped.to_str().unwrap(),
        &sum
    ));
}
#[test]
fn preferences_preserve_corruption_and_backup_valid_saves() {
    let dir = Temp::new();
    let id = uuid::Uuid::new_v4().to_string();
    let mut value = debug_source::default_preferences();
    debug_source::save_preferences(&dir.0, &id, &value).unwrap();
    value["watches"] = json!(["player.Health"]);
    debug_source::save_preferences(&dir.0, &id, &value).unwrap();
    assert_eq!(debug_source::load_preferences(&dir.0, &id).unwrap(), value);
    let path = debug_source::preference_path(&dir.0, &id).unwrap();
    assert!(path.with_extension("json.bak").exists());
    fs::write(&path, b"broken").unwrap();
    assert!(debug_source::load_preferences(&dir.0, &id).is_err());
    assert_eq!(fs::read(path).unwrap(), b"broken");
}
#[test]
fn watches_and_backends_reject_unsupported_execution() {
    for expression in [
        "player.Run()",
        "player.Health=1",
        "player[0+1]",
        "a?.b",
        "new Object",
    ] {
        assert!(debugger::parse_expression(expression).is_err());
    }
    assert_eq!(
        debugger::parse_expression("player.Items[122]").unwrap(),
        ["player", "Items", "[122]"]
    );
    assert!(debugger::parse_endpoint("192.0.2.1:10000").is_err());
    assert_eq!(
        debugger::parse_endpoint(" LocalHost:10000 ").unwrap(),
        "127.0.0.1:10000"
    );
    let il2cpp = json!([{"name":"UnityPlayer.dll","path":"UnityPlayer.dll"},{"name":"GameAssembly.dll","path":"GameAssembly.dll"}]);
    assert!(
        debugger::backend_for_modules(&il2cpp)
            .unwrap_err()
            .contains("IL2CPP")
    );
}
#[cfg(windows)]
#[test]
fn mono_endpoint_requires_exact_pid_and_address() {
    use std::net::TcpListener;
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = listener.local_addr().unwrap();
    assert!(debugger::listener_belongs_to(&endpoint.to_string(), std::process::id()).unwrap());
    assert!(
        !debugger::listener_belongs_to(
            &format!("127.0.0.2:{}", endpoint.port()),
            std::process::id()
        )
        .unwrap()
    );
    assert!(!debugger::listener_belongs_to(&endpoint.to_string(), std::process::id() + 1).unwrap());
    let wildcard = TcpListener::bind("0.0.0.0:0").unwrap();
    assert!(
        debugger::listener_belongs_to(
            &format!("127.0.0.1:{}", wildcard.local_addr().unwrap().port()),
            std::process::id()
        )
        .unwrap()
    );
}
#[test]
fn il2cpp_cache_verification_rejects_added_or_modified_outputs() {
    let dir = Temp::new();
    let interop = dir.0.join("interop");
    fs::create_dir(&interop).unwrap();
    let file = interop.join("Fixture.dll");
    fs::write(&file, [1u8, 2, 3]).unwrap();
    let inputs = vec![json!({"relativePath":"GameAssembly.dll","sha256":"A".repeat(64)})];
    let key = studio_discovery::il2cpp_bindings::cache_key("6000.3.23f1", &inputs).unwrap();
    fs::write(dir.0.join("bindings.json"),serde_json::to_vec(&json!({"key":key,"unityVersion":"6000.3.23f1","files":[{"relativePath":"interop/Fixture.dll","sha256":format!("{:X}",Sha256::digest([1u8,2,3]))}],"notes":[]})).unwrap()).unwrap();
    assert_eq!(
        studio_discovery::il2cpp_bindings::verify_runtime_files(&interop, &inputs).unwrap(),
        std::slice::from_ref(&file)
    );
    fs::write(interop.join("Extra.dll"), [0u8]).unwrap();
    assert!(studio_discovery::il2cpp_bindings::verify_runtime_files(&interop, &inputs).is_err());
    fs::remove_file(interop.join("Extra.dll")).unwrap();
    fs::write(file, [9u8]).unwrap();
    assert!(studio_discovery::il2cpp_bindings::verify_runtime_files(&interop, &inputs).is_err());
}
