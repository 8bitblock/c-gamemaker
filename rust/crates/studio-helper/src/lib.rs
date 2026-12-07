//! A Rust-owned, bounded ECMA-335 helper compiler. It emits managed metadata,
//! executable CIL and portable symbols directly; it does not invoke Roslyn,
//! `dotnet`, `ilasm`, or a managed code-generation library.
mod emit;
mod il;
mod metadata;
pub mod model;
mod pdb;
mod pe;

use sha2::{Digest, Sha256};
pub type Result<T> = std::result::Result<T, String>;

#[derive(Debug)]
pub struct Artifact {
    pub dll: Vec<u8>,
    pub pdb: Vec<u8>,
    pub source: String,
    pub source_name: String,
    pub sha256: String,
    pub type_count: usize,
    pub method_count: usize,
}

pub fn compile(plan: &model::Plan, pdb_name: &str) -> Result<Artifact> {
    if pdb_name.is_empty() || pdb_name.contains(['/', '\\', '\0']) {
        return Err("PDB path must be a file name".into());
    }
    let mut compiler = emit::Compiler::new(plan)?;
    compiler.build()?;
    let symbols = pdb::build(&compiler)?;
    let dll = pe::build(&mut compiler, &symbols, pdb_name)?;
    let sha256 = format!("{:x}", Sha256::digest(&dll));
    Ok(Artifact {
        dll,
        pdb: symbols.bytes,
        source: symbols.source,
        source_name: symbols.document_name,
        sha256,
        type_count: plan.types.len(),
        method_count: compiler.method_info.len(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> model::Plan {
        serde_json::from_value(serde_json::json!({"schemaVersion":1,"assemblyName":"RustProof","types":[{"id":"proof","name":"Proof","methods":[{"id":"answer","name":"Answer","static":true,"returnType":"i4","body":[{"op":"ldc.i4","value":42},{"op":"ret"}]}]}]})).unwrap()
    }
    #[test]
    fn managed_image_is_deterministic_and_has_real_symbols() {
        let plan = fixture();
        let first = compile(&plan, "RustProof.pdb").unwrap();
        let second = compile(&plan, "RustProof.pdb").unwrap();
        assert_eq!(first.dll, second.dll);
        assert_eq!(first.pdb, second.pdb);
        assert_eq!(&first.dll[..2], b"MZ");
        assert_eq!(&first.pdb[..4], b"BSJB");
        assert!(first.source.contains("IL_0000: ldc.i4 42"));
        assert!(first.dll.windows(4).any(|w| w == b"RSDS"));
    }
    #[test]
    fn invalid_ir_fails_before_producing_an_artifact() {
        let mut plan = fixture();
        plan.types[0].methods[0].body.remove(0);
        assert!(compile(&plan, "x.pdb").unwrap_err().contains("underflow"));
    }
    #[test]
    fn unresolved_types_and_branches_are_rejected() {
        let mut plan = fixture();
        plan.types[0].methods[0].return_type = model::TypeSig::Name("missing".into());
        assert!(
            compile(&plan, "x.pdb")
                .unwrap_err()
                .contains("Unknown signature")
        );
        let mut plan = fixture();
        plan.types[0].methods[0].body[0] =
            serde_json::from_value(serde_json::json!({"op":"br","index":99})).unwrap();
        assert!(
            compile(&plan, "x.pdb")
                .unwrap_err()
                .contains("out of bounds")
        );
    }
    #[test]
    fn explicit_null_defaults_are_preserved() {
        let param: model::Parameter = serde_json::from_value(
            serde_json::json!({"name":"value","type":"string","default":null}),
        )
        .unwrap();
        assert_eq!(param.default, Some(serde_json::Value::Null));
    }
}
