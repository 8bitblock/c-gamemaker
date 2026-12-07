use crate::{
    emit::{Compiler, MethodInfo},
    metadata::{Cell, Result, align, compressed, u16le, u32le},
    model::{Instruction, MethodDef},
};
use std::collections::VecDeque;

struct Encoded {
    bytes: Vec<u8>,
    pop: usize,
    push: usize,
    branch: Option<usize>,
    terminal: bool,
    conditional: bool,
}

impl Compiler<'_> {
    pub fn method_body(&mut self, method: &MethodDef) -> Result<(u32, MethodInfo)> {
        if method.body.is_empty() {
            return Err("Non-abstract method requires an IL body".into());
        }
        if method.body.len() > 1_000_000 {
            return Err("Method exceeds one million instructions".into());
        }
        if method.locals.len() > 65535 {
            return Err("Method exceeds local variable limit".into());
        }
        let local_signature = if method.locals.is_empty() {
            0
        } else {
            let mut bytes = vec![7];
            compressed(&mut bytes, method.locals.len() as u32)?;
            for local in &method.locals {
                if local.is_void() {
                    return Err("A local cannot have void type".into());
                }
                self.signature(local, &mut bytes)?;
            }
            let blob = self.heaps.blob(&bytes)?;
            self.tables.push(17, vec![Cell::Blob(blob)])?
        };
        let mut code = Vec::new();
        let mut offsets = Vec::new();
        let mut instructions = Vec::new();
        for (index, instruction) in method.body.iter().enumerate() {
            offsets.push(code.len() as u32);
            let encoded = self
                .instruction(instruction, method)
                .map_err(|e| format!("instruction {index} ({}): {e}", instruction.op))?;
            code.extend(&encoded.bytes);
            instructions.push(encoded);
        }
        for (index, instruction) in instructions.iter().enumerate() {
            if let Some(target) = instruction.branch {
                if target >= offsets.len() {
                    return Err(format!(
                        "Branch target instruction {target} is out of bounds"
                    ));
                }
                let patch = offsets[index] as usize + instruction.bytes.len() - 4;
                let displacement = i64::from(offsets[target]) - (patch as i64 + 4);
                let displacement = i32::try_from(displacement)
                    .map_err(|_| "Branch displacement overflows Int32")?;
                code[patch..patch + 4].copy_from_slice(&displacement.to_le_bytes());
            }
        }
        let required = validate_stack(&instructions, method)?;
        if required > method.max_stack as usize {
            return Err(format!(
                "Evaluation stack needs {required} slots, but maxStack is {}",
                method.max_stack
            ));
        }
        align(&mut self.text, 4);
        let offset = self.text.len() as u32;
        // Fat method header: initialized locals, three 32-bit words, no EH sections.
        u16le(&mut self.text, 0x3013);
        u16le(&mut self.text, method.max_stack.max(required as u16));
        u32le(&mut self.text, code.len() as u32);
        u32le(
            &mut self.text,
            if local_signature == 0 {
                0
            } else {
                0x1100_0000 | local_signature
            },
        );
        self.text.extend(code);
        Ok((
            0x2000 + offset,
            MethodInfo {
                id: method.id.clone(),
                code_offsets: offsets,
                local_signature,
            },
        ))
    }
    fn instruction(&mut self, instruction: &Instruction, method: &MethodDef) -> Result<Encoded> {
        let mut out = Encoded {
            bytes: vec![],
            pop: 0,
            push: 0,
            branch: None,
            terminal: false,
            conditional: false,
        };
        let op = instruction.op.as_str();
        let index = || {
            instruction
                .index
                .ok_or_else(|| "Instruction needs index".to_string())
        };
        let target = || {
            instruction
                .target
                .as_deref()
                .ok_or_else(|| "Instruction needs target".to_string())
        };
        let ty = || {
            instruction
                .r#type
                .as_ref()
                .ok_or_else(|| "Instruction needs type".to_string())
        };
        let value = || {
            instruction
                .value
                .as_ref()
                .ok_or_else(|| "Instruction needs value".to_string())
        };
        let integer = || {
            value()?
                .as_i64()
                .or_else(|| value().ok()?.as_str()?.parse().ok())
                .ok_or_else(|| "Instruction needs a signed integer value".to_string())
        };
        match op {
            "ldarg" | "ldarga" | "starg" | "ldloc" | "ldloca" | "stloc" => {
                let idx = index()?;
                let argument = matches!(op, "ldarg" | "ldarga" | "starg");
                let count = if argument {
                    method.parameters.len() + usize::from(!method.is_static)
                } else {
                    method.locals.len()
                };
                if idx as usize >= count {
                    return Err(format!(
                        "{} index {idx} exceeds {count}",
                        if argument { "Argument" } else { "Local" }
                    ));
                }
                let code = match op {
                    "ldarg" => 9,
                    "ldarga" => 10,
                    "starg" => 11,
                    "ldloc" => 12,
                    "ldloca" => 13,
                    _ => 14,
                };
                out.bytes.extend([0xfe, code]);
                u16le(
                    &mut out.bytes,
                    idx.try_into()
                        .map_err(|_| "Argument/local index exceeds UInt16")?,
                );
                if matches!(op, "starg" | "stloc") {
                    out.pop = 1;
                } else {
                    out.push = 1;
                }
            }
            "ldstr" => {
                let text = value()?.as_str().ok_or("ldstr value must be a string")?;
                out.bytes.push(0x72);
                u32le(&mut out.bytes, 0x7000_0000 | self.heaps.user_string(text)?);
                out.push = 1;
            }
            "ldc.i4" => {
                out.bytes.push(0x20);
                let number = integer()?;
                let bits = if let Ok(signed) = i32::try_from(number) {
                    signed as u32
                } else {
                    u32::try_from(number).map_err(|_| "ldc.i4 exceeds 32-bit integer bits")?
                };
                u32le(&mut out.bytes, bits);
                out.push = 1;
            }
            "ldc.i8" => {
                out.bytes.push(0x21);
                let bits = value()?
                    .as_i64()
                    .map(|n| n as u64)
                    .or_else(|| value().ok()?.as_u64())
                    .or_else(|| {
                        value()
                            .ok()?
                            .as_str()?
                            .parse::<i64>()
                            .ok()
                            .map(|n| n as u64)
                    })
                    .or_else(|| value().ok()?.as_str()?.parse::<u64>().ok())
                    .ok_or("Invalid ldc.i8 value")?;
                out.bytes.extend(bits.to_le_bytes());
                out.push = 1;
            }
            "ldc.r4" | "ldc.r8" => {
                let number = value()?.as_f64().ok_or("Invalid floating point literal")?;
                if !number.is_finite() {
                    return Err("Nonfinite floating point literals are not supported".into());
                }
                if op == "ldc.r4" {
                    out.bytes.push(0x22);
                    out.bytes.extend((number as f32).to_le_bytes());
                } else {
                    out.bytes.push(0x23);
                    out.bytes.extend(number.to_le_bytes());
                }
                out.push = 1;
            }
            "call" | "callvirt" | "newobj" => {
                let id = target()?;
                let token = self.method_token(id, &instruction.type_arguments)?;
                let shape = &self.method_shapes[id];
                if op == "callvirt" && !shape.has_this {
                    return Err("callvirt requires an instance method".into());
                }
                if op == "newobj" && !shape.has_this {
                    return Err("newobj requires an instance constructor".into());
                }
                out.bytes.push(match op {
                    "call" => 0x28,
                    "callvirt" => 0x6f,
                    _ => 0x73,
                });
                u32le(&mut out.bytes, token.raw());
                out.pop = shape.parameters + usize::from(shape.has_this && op != "newobj");
                out.push = usize::from(shape.returns || op == "newobj");
            }
            "ldfld" | "ldflda" | "stfld" | "ldsfld" | "ldsflda" | "stsfld" => {
                let id = target()?;
                let token = self
                    .fields
                    .get(id)
                    .ok_or_else(|| format!("Unknown field {id}"))?;
                out.bytes.push(match op {
                    "ldfld" => 0x7b,
                    "ldflda" => 0x7c,
                    "stfld" => 0x7d,
                    "ldsfld" => 0x7e,
                    "ldsflda" => 0x7f,
                    _ => 0x80,
                });
                u32le(&mut out.bytes, token.raw());
                out.pop = match op {
                    "stfld" => 2,
                    "ldfld" | "ldflda" | "stsfld" => 1,
                    _ => 0,
                };
                out.push = usize::from(!matches!(op, "stfld" | "stsfld"));
            }
            "box" | "unbox.any" | "unbox" | "castclass" | "isinst" | "newarr" | "ldobj"
            | "stobj" | "initobj" | "ldelem" | "stelem" | "ldelema" | "sizeof" => {
                let token = self.type_token(ty()?)?;
                match op {
                    "initobj" => out.bytes.extend([0xfe, 0x15]),
                    "sizeof" => out.bytes.extend([0xfe, 0x1c]),
                    _ => out.bytes.push(match op {
                        "box" => 0x8c,
                        "unbox.any" => 0xa5,
                        "unbox" => 0x79,
                        "castclass" => 0x74,
                        "isinst" => 0x75,
                        "newarr" => 0x8d,
                        "ldobj" => 0x71,
                        "stobj" => 0x81,
                        "ldelem" => 0xa3,
                        "ldelema" => 0x8f,
                        _ => 0xa4,
                    }),
                };
                u32le(&mut out.bytes, token.raw());
                out.pop = match op {
                    "sizeof" => 0,
                    "stobj" | "ldelem" | "ldelema" => 2,
                    "stelem" => 3,
                    _ => 1,
                };
                out.push = usize::from(!matches!(op, "stobj" | "initobj" | "stelem"));
            }
            "ldtoken" => {
                let token = if let Some(ty) = &instruction.r#type {
                    self.type_token(ty)?
                } else {
                    let id = target()?;
                    *self
                        .methods
                        .get(id)
                        .or_else(|| self.fields.get(id))
                        .ok_or_else(|| format!("Unknown token {id}"))?
                };
                out.bytes.push(0xd0);
                u32le(&mut out.bytes, token.raw());
                out.push = 1;
            }
            "br" | "brtrue" | "brfalse" | "beq" | "bne.un" | "blt" | "bgt" | "ble" | "bge"
            | "blt.un" | "bgt.un" | "ble.un" | "bge.un" => {
                out.bytes.push(match op {
                    "br" => 0x38,
                    "brfalse" => 0x39,
                    "brtrue" => 0x3a,
                    "beq" => 0x3b,
                    "bge" => 0x3c,
                    "bgt" => 0x3d,
                    "ble" => 0x3e,
                    "blt" => 0x3f,
                    "bne.un" => 0x40,
                    "bge.un" => 0x41,
                    "bgt.un" => 0x42,
                    "ble.un" => 0x43,
                    _ => 0x44,
                });
                u32le(&mut out.bytes, 0);
                out.branch = Some(index()? as usize);
                out.conditional = op != "br";
                out.pop = match op {
                    "br" => 0,
                    "brtrue" | "brfalse" => 1,
                    _ => 2,
                };
            }
            "ret" => {
                out.bytes.push(0x2a);
                out.pop = usize::from(!method.return_type.is_void());
                out.terminal = true;
            }
            "throw" => {
                out.bytes.push(0x7a);
                out.pop = 1;
                out.terminal = true;
            }
            "nop" => out.bytes.push(0),
            "ldnull" => {
                out.bytes.push(0x14);
                out.push = 1;
            }
            "dup" => {
                out.bytes.push(0x25);
                out.pop = 1;
                out.push = 2;
            }
            "pop" => {
                out.bytes.push(0x26);
                out.pop = 1;
            }
            "ldlen" => {
                out.bytes.push(0x8e);
                out.pop = 1;
                out.push = 1;
            }
            "ldelem.ref" => {
                out.bytes.push(0x9a);
                out.pop = 2;
                out.push = 1;
            }
            "stelem.ref" => {
                out.bytes.push(0xa2);
                out.pop = 3;
            }
            "ceq" | "cgt" | "cgt.un" | "clt" | "clt.un" => {
                out.bytes.extend([
                    0xfe,
                    match op {
                        "ceq" => 1,
                        "cgt" => 2,
                        "cgt.un" => 3,
                        "clt" => 4,
                        _ => 5,
                    },
                ]);
                out.pop = 2;
                out.push = 1;
            }
            "add" | "sub" | "mul" | "div" | "div.un" | "rem" | "rem.un" | "and" | "or" | "xor"
            | "shl" | "shr" | "shr.un" => {
                out.bytes.push(match op {
                    "add" => 0x58,
                    "sub" => 0x59,
                    "mul" => 0x5a,
                    "div" => 0x5b,
                    "div.un" => 0x5c,
                    "rem" => 0x5d,
                    "rem.un" => 0x5e,
                    "and" => 0x5f,
                    "or" => 0x60,
                    "xor" => 0x61,
                    "shl" => 0x62,
                    "shr" => 0x63,
                    _ => 0x64,
                });
                out.pop = 2;
                out.push = 1;
            }
            "neg" | "not" => {
                out.bytes.push(if op == "neg" { 0x65 } else { 0x66 });
                out.pop = 1;
                out.push = 1;
            }
            "conv.i1" | "conv.i2" | "conv.i4" | "conv.i8" | "conv.r4" | "conv.r8" | "conv.u4"
            | "conv.u8" | "conv.u2" | "conv.u1" | "conv.i" | "conv.u" => {
                out.bytes.push(match op {
                    "conv.i1" => 0x67,
                    "conv.i2" => 0x68,
                    "conv.i4" => 0x69,
                    "conv.i8" => 0x6a,
                    "conv.r4" => 0x6b,
                    "conv.r8" => 0x6c,
                    "conv.u4" => 0x6d,
                    "conv.u8" => 0x6e,
                    "conv.u2" => 0xd1,
                    "conv.u1" => 0xd2,
                    "conv.i" => 0xd3,
                    _ => 0xe0,
                });
                out.pop = 1;
                out.push = 1;
            }
            "ldind.i1" | "ldind.u1" | "ldind.i2" | "ldind.u2" | "ldind.i4" | "ldind.u4"
            | "ldind.i8" | "ldind.i" | "ldind.r4" | "ldind.r8" | "ldind.ref" => {
                out.bytes.push(match op {
                    "ldind.i1" => 0x46,
                    "ldind.u1" => 0x47,
                    "ldind.i2" => 0x48,
                    "ldind.u2" => 0x49,
                    "ldind.i4" => 0x4a,
                    "ldind.u4" => 0x4b,
                    "ldind.i8" => 0x4c,
                    "ldind.i" => 0x4d,
                    "ldind.r4" => 0x4e,
                    "ldind.r8" => 0x4f,
                    _ => 0x50,
                });
                out.pop = 1;
                out.push = 1;
            }
            "stind.ref" | "stind.i1" | "stind.i2" | "stind.i4" | "stind.i8" | "stind.r4"
            | "stind.r8" | "stind.i" => {
                out.bytes.push(match op {
                    "stind.ref" => 0x51,
                    "stind.i1" => 0x52,
                    "stind.i2" => 0x53,
                    "stind.i4" => 0x54,
                    "stind.i8" => 0x55,
                    "stind.r4" => 0x56,
                    "stind.r8" => 0x57,
                    _ => 0xdf,
                });
                out.pop = 2;
            }
            _ => return Err(format!("Unsupported IL operation {op}")),
        }
        if op != "call"
            && op != "callvirt"
            && op != "newobj"
            && !instruction.type_arguments.is_empty()
        {
            return Err("Type arguments are only valid on calls".into());
        }
        Ok(out)
    }
}

fn validate_stack(instructions: &[Encoded], method: &MethodDef) -> Result<usize> {
    let mut heights = vec![None; instructions.len()];
    let mut todo = VecDeque::from([(0usize, 0usize)]);
    let mut maximum = 0;
    while let Some((index, height)) = todo.pop_front() {
        if index >= instructions.len() {
            return Err("Control flow falls off the end of a method".into());
        }
        if let Some(old) = heights[index] {
            if old != height {
                return Err(format!(
                    "Inconsistent stack at instruction {index}: {old} versus {height}"
                ));
            }
            continue;
        }
        heights[index] = Some(height);
        let item = &instructions[index];
        if height < item.pop {
            return Err(format!("Evaluation stack underflow at instruction {index}"));
        }
        let next = height - item.pop + item.push;
        maximum = maximum.max(height).max(next);
        if item.terminal {
            if next != 0 {
                return Err(format!(
                    "{} leaves {next} unexpected values on the evaluation stack at instruction {index}",
                    method.body[index].op
                ));
            }
            continue;
        }
        if let Some(target) = item.branch {
            todo.push_back((target, next));
            if !item.conditional {
                continue;
            }
        }
        todo.push_back((index + 1, next));
    }
    Ok(maximum)
}
