use crate::{
    emit::Compiler,
    metadata::{self, Result, align, patch32, u16le, u32le},
    pdb::Symbols,
};

/// Writes an AnyCPU IL-only DLL with a single PE32 .text section and a portable-PDB CodeView record.
pub fn build(compiler: &mut Compiler<'_>, symbols: &Symbols, pdb_name: &str) -> Result<Vec<u8>> {
    let table_bytes = compiler.tables.encode(&compiler.heaps)?;
    let metadata = metadata::root_version(
        &[
            ("#~", &table_bytes),
            ("#Strings", &compiler.heaps.strings),
            ("#US", &compiler.heaps.user_strings),
            ("#GUID", &compiler.heaps.guid),
            ("#Blob", &compiler.heaps.blob),
        ],
        compiler
            .plan
            .metadata_version
            .as_deref()
            .unwrap_or("v4.0.30319"),
    )?;
    align(&mut compiler.text, 4);
    let metadata_offset = compiler.text.len() as u32;
    let metadata_size = metadata.len() as u32;
    compiler.text.extend(metadata);
    align(&mut compiler.text, 4);
    let codeview_offset = compiler.text.len() as u32;
    compiler.text.extend(b"RSDS");
    compiler.text.extend(&symbols.id[..16]);
    u32le(&mut compiler.text, 1);
    compiler.text.extend(pdb_name.as_bytes());
    compiler.text.push(0);
    let codeview_size = compiler.text.len() as u32 - codeview_offset;
    align(&mut compiler.text, 4);
    let debug_offset = compiler.text.len() as u32;
    u32le(&mut compiler.text, 0);
    compiler.text.extend(&symbols.id[16..20]);
    u16le(&mut compiler.text, 0x0100);
    u16le(&mut compiler.text, 0x504d);
    u32le(&mut compiler.text, 2);
    u32le(&mut compiler.text, codeview_size);
    u32le(&mut compiler.text, 0x2000 + codeview_offset);
    u32le(&mut compiler.text, 0x200 + codeview_offset);
    // CLI header: ILONLY, no entrypoint and no native image flags.
    patch32(&mut compiler.text, 0, 72);
    compiler.text[4..8].copy_from_slice(&[2, 0, 5, 0]);
    patch32(&mut compiler.text, 8, 0x2000 + metadata_offset);
    patch32(&mut compiler.text, 12, metadata_size);
    patch32(&mut compiler.text, 16, 1);
    if compiler.resource_size > 0 {
        patch32(&mut compiler.text, 24, 0x2000 + compiler.resource_offset);
        patch32(&mut compiler.text, 28, compiler.resource_size);
    }
    if compiler.text.len() > 128 * 1024 * 1024 {
        return Err("Helper DLL exceeds 128 MiB artifact limit".into());
    }
    let virtual_size = compiler.text.len() as u32;
    align(&mut compiler.text, 0x200);
    let raw_size = compiler.text.len() as u32;
    let mut pe = vec![0u8; 0x80];
    pe[..2].copy_from_slice(b"MZ");
    patch32(&mut pe, 0x3c, 0x80);
    pe.extend(b"PE\0\0");
    u16le(&mut pe, 0x14c);
    u16le(&mut pe, 1);
    u32le(&mut pe, 0);
    u32le(&mut pe, 0);
    u32le(&mut pe, 0);
    u16le(&mut pe, 0xe0);
    u16le(&mut pe, 0x2102);
    let optional = pe.len();
    pe.resize(optional + 0xe0, 0);
    pe[optional..optional + 2].copy_from_slice(&0x10bu16.to_le_bytes());
    pe[optional + 2] = 0x30;
    patch32(&mut pe, optional + 4, raw_size);
    patch32(&mut pe, optional + 20, 0x2000);
    patch32(&mut pe, optional + 28, 0x0040_0000);
    patch32(&mut pe, optional + 32, 0x2000);
    patch32(&mut pe, optional + 36, 0x200);
    pe[optional + 40..optional + 44].copy_from_slice(&[4, 0, 0, 0]);
    pe[optional + 48..optional + 52].copy_from_slice(&[4, 0, 0, 0]);
    patch32(
        &mut pe,
        optional + 56,
        (0x2000 + virtual_size).div_ceil(0x2000) * 0x2000,
    );
    patch32(&mut pe, optional + 60, 0x200);
    pe[optional + 68..optional + 72].copy_from_slice(&[3, 0, 0x40, 0x85]);
    patch32(&mut pe, optional + 72, 0x100000);
    patch32(&mut pe, optional + 76, 0x1000);
    patch32(&mut pe, optional + 80, 0x100000);
    patch32(&mut pe, optional + 84, 0x1000);
    patch32(&mut pe, optional + 92, 16);
    patch32(&mut pe, optional + 96 + 6 * 8, 0x2000 + debug_offset);
    patch32(&mut pe, optional + 100 + 6 * 8, 28);
    patch32(&mut pe, optional + 96 + 14 * 8, 0x2000);
    patch32(&mut pe, optional + 100 + 14 * 8, 72);
    pe.extend(b".text\0\0\0");
    u32le(&mut pe, virtual_size);
    u32le(&mut pe, 0x2000);
    u32le(&mut pe, raw_size);
    u32le(&mut pe, 0x200);
    u32le(&mut pe, 0);
    u32le(&mut pe, 0);
    u16le(&mut pe, 0);
    u16le(&mut pe, 0);
    u32le(&mut pe, 0x6000_0020);
    if pe.len() > 0x200 {
        return Err("PE header exceeded its allocated range".into());
    }
    pe.resize(0x200, 0);
    pe.extend(&compiler.text);
    Ok(pe)
}
