fn main() {
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        cc::Build::new()
            .file("src/abi.c")
            .warnings(true)
            .compile("trainer_game_abi");
        println!("cargo:rerun-if-changed=src/abi.c");
    }
}
