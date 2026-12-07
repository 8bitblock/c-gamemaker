use crate::{
    emit::Compiler,
    metadata::{
        self, Cell as C, Coded as K, Heaps, Result, Tables, compressed, compressed_signed, u32le,
        u64le,
    },
    model::TypeSig,
};
use sha2::{Digest, Sha256};

pub struct Symbols {
    pub bytes: Vec<u8>,
    pub id: [u8; 20],
    pub document_name: String,
    pub source: String,
}

pub fn build(compiler: &Compiler<'_>) -> Result<Symbols> {
    let mapped = compiler.plan.source_text.is_some()
        && compiler
            .plan
            .types
            .iter()
            .flat_map(|t| &t.methods)
            .any(|m| m.source_line.is_some() || m.body.iter().any(|i| i.line.is_some()));
    let (document_name, source, method_lines) = if mapped {
        let name = compiler
            .plan
            .source_document
            .clone()
            .ok_or("sourceDocument is required for supplied source mappings")?;
        let source = compiler.plan.source_text.clone().expect("source checked");
        let line_count = source.lines().count().max(1) as u32;
        let lines = compiler
            .plan
            .types
            .iter()
            .flat_map(|t| &t.methods)
            .map(|method| {
                method
                    .body
                    .iter()
                    .enumerate()
                    .map(|(index, item)| {
                        let line = item
                            .line
                            .or(if index == 0 { method.source_line } else { None });
                        if line.is_some_and(|line| line == 0 || line > line_count) {
                            return Err(format!(
                                "Source mapping for {} exceeds document lines",
                                method.id
                            ));
                        }
                        Ok(line)
                    })
                    .collect::<Result<Vec<_>>>()
            })
            .collect::<Result<Vec<_>>>()?;
        (name, source, lines)
    } else {
        listing(compiler)?
    };
    if document_name.is_empty()
        || document_name.contains(['/', '\\', '\0'])
        || matches!(document_name.as_str(), "." | "..")
    {
        return Err("Source document must be a single safe file name".into());
    }
    let mut heaps = Heaps::new();
    let mut tables = Tables::default();
    tables.external[6] = compiler.tables.rows[6].len();
    let source_hash = Sha256::digest(source.as_bytes());
    let component = heaps.blob(document_name.as_bytes())?;
    let mut name_blob = vec![b'/'];
    compressed(&mut name_blob, component)?;
    let name = heaps.blob(&name_blob)?;
    let algorithm = heaps.guid(metadata::guid_literal(
        "8829d00f-11b8-4213-878b-770e8597ac16",
    ));
    let language = heaps.guid(metadata::guid_literal(if mapped {
        "3f5162f8-07c6-11d3-9053-00c04fa302a1"
    } else {
        "af046cd2-d0e1-11d2-977c-00a0c9b4d50c"
    }));
    let hash = heaps.blob(&source_hash)?;
    tables.push(
        48,
        vec![
            C::Blob(name),
            C::Guid(algorithm),
            C::Blob(hash),
            C::Guid(language),
        ],
    )?;
    let lengths: Vec<usize> = source
        .lines()
        .map(|line| line.chars().count().min(65530))
        .collect();
    let mut visible = 0;
    for (info, lines) in compiler.method_info.iter().zip(method_lines) {
        if info.code_offsets.len() != lines.len() {
            return Err(format!("Symbol instruction mismatch for {}", info.id));
        }
        let mut blob = Vec::new();
        compressed(&mut blob, info.local_signature)?;
        let mut previous_offset = 0;
        let mut previous_line = 0;
        let mut previous_column = 0;
        let mut first = true;
        for (offset, line) in info.code_offsets.iter().zip(lines) {
            let Some(line) = line else {
                continue;
            };
            compressed(
                &mut blob,
                if first {
                    *offset
                } else {
                    *offset - previous_offset
                },
            )?;
            compressed(&mut blob, 0)?; // A sequence point spans one line.
            compressed(
                &mut blob,
                lengths.get(line as usize - 1).copied().unwrap_or(1).max(1) as u32,
            )?;
            if first {
                compressed(&mut blob, line)?;
                compressed(&mut blob, 1)?;
            } else {
                compressed_signed(&mut blob, line as i32 - previous_line)?;
                compressed_signed(&mut blob, 1 - previous_column)?;
            }
            previous_offset = *offset;
            previous_line = line as i32;
            previous_column = 1;
            first = false;
            visible += 1;
        }
        let sequence = if first { 0 } else { heaps.blob(&blob)? };
        tables.push(
            49,
            vec![C::Index(48, if first { 0 } else { 1 }), C::Blob(sequence)],
        )?;
    }
    if visible == 0 {
        return Err("Helper has no executable source sequence points".into());
    }
    let embedded = heaps.guid(metadata::guid_literal(
        "0e8a571b-6926-466e-b4ad-8ab04611f5fe",
    ));
    let mut embedded_source = vec![0; 4];
    embedded_source.extend(source.as_bytes());
    let blob = heaps.blob(&embedded_source)?;
    tables.push(
        55,
        vec![
            C::Code(
                K::HasCustomDebugInformation,
                K::HasCustomDebugInformation.encode(48, 1)?,
            ),
            C::Guid(embedded),
            C::Blob(blob),
        ],
    )?;
    let table_bytes = tables.encode(&heaps)?;
    let mut header = vec![0; 20];
    u32le(&mut header, 0);
    u64le(&mut header, 1 << 6);
    u32le(&mut header, compiler.tables.rows[6].len() as u32);
    let make = |header: &[u8]| {
        metadata::root(
            &[
                ("#Pdb", header),
                ("#~", &table_bytes),
                ("#Strings", &heaps.strings),
                ("#US", &heaps.user_strings),
                ("#GUID", &heaps.guid),
                ("#Blob", &heaps.blob),
            ],
            true,
        )
    };
    let initial = make(&header)?;
    let hash = Sha256::digest(initial);
    let mut id = [0u8; 20];
    id.copy_from_slice(&hash[..20]);
    id[19] |= 0x80;
    header[..20].copy_from_slice(&id);
    Ok(Symbols {
        bytes: make(&header)?,
        id,
        document_name,
        source,
    })
}

type SourceListing = (String, String, Vec<Vec<Option<u32>>>);

fn listing(compiler: &Compiler<'_>) -> Result<SourceListing> {
    let mut lines = vec![
        "// Rust-emitted CLI helper. These source positions map to the actual instructions below."
            .into(),
        format!(".assembly {}", compiler.plan.assembly_name),
    ];
    if let Some(reference) = &compiler.plan.source_text {
        lines.push(
            "// Reference documentation supplied by the metadata planner (not compiled):".into(),
        );
        for line in reference.lines() {
            lines.push(format!("// {line}"));
        }
    }
    let mut mappings = Vec::new();
    let mut method_index = 0;
    for ty in &compiler.plan.types {
        lines.push(format!(
            ".class {} {}.{}",
            ty.visibility, ty.namespace, ty.name
        ));
        for field in &ty.fields {
            lines.push(format!(
                "  .field {} {} {}",
                field.visibility,
                display_type(&field.r#type),
                field.name
            ));
        }
        for method in &ty.methods {
            let info = &compiler.method_info[method_index];
            method_index += 1;
            lines.push(format!(
                "  .method {} {}{} {}({})",
                method.visibility,
                if method.is_static {
                    "static "
                } else {
                    "instance "
                },
                display_type(&method.return_type),
                method.name,
                method
                    .parameters
                    .iter()
                    .map(|p| format!("{} {}", display_type(&p.r#type), p.name))
                    .collect::<Vec<_>>()
                    .join(", ")
            ));
            lines.push("  {".into());
            let mut mapping = Vec::new();
            for (index, instruction) in method.body.iter().enumerate() {
                let mut operands = Vec::new();
                if let Some(value) = &instruction.value {
                    operands.push(value.to_string());
                }
                if let Some(target) = &instruction.target {
                    operands.push(target.clone());
                }
                if let Some(idx) = instruction.index {
                    operands.push(idx.to_string());
                }
                if let Some(ty) = &instruction.r#type {
                    operands.push(display_type(ty));
                }
                if !instruction.type_arguments.is_empty() {
                    operands.push(format!(
                        "<{}>",
                        instruction
                            .type_arguments
                            .iter()
                            .map(display_type)
                            .collect::<Vec<_>>()
                            .join(", ")
                    ));
                }
                lines.push(format!(
                    "    IL_{:04x}: {} {}",
                    info.code_offsets[index],
                    instruction.op,
                    operands.join(" ")
                ));
                mapping.push(Some(lines.len() as u32));
            }
            lines.push("  }".into());
            mappings.push(mapping);
        }
    }
    Ok((
        format!("{}.il", compiler.plan.assembly_name),
        lines.join("\n") + "\n",
        mappings,
    ))
}
fn display_type(ty: &TypeSig) -> String {
    match ty {
        TypeSig::Name(name) => name.clone(),
        TypeSig::Generic { generic, args } => format!(
            "{}<{}>",
            generic,
            args.iter().map(display_type).collect::<Vec<_>>().join(", ")
        ),
        TypeSig::Modified {
            modifier,
            required,
            r#type,
        } => format!(
            "{} {}({})",
            display_type(r#type),
            if *required { "modreq" } else { "modopt" },
            modifier
        ),
    }
}
