# Rust managed helper emitter

`trainer-studio-helper --plan plan.json --output ExampleGameHelper.dll`

The executable writes a managed AnyCPU DLL directly from a bounded metadata/CIL
plan. It does not invoke `dotnet`, Roslyn, `csc`, `ilasm`, or a managed emitter.
Existing discovery code supplies metadata identities and wrappers; precompiled
Core broker support performs operations when the generated helper runs.

The successful stdout line is JSON containing `success`, `generator`, `dllPath`,
`pdbPath`, `sourcePath`, `sha256`, `typeCount` and `methodCount`. Errors use stderr
JSON and a nonzero exit status. Existing different output bytes are never replaced.
The caller owns a disposable staging directory and publishes all outputs together.

## IR version 1

The complete serde schema is [src/model.rs](src/model.rs). Every plan declares
`schemaVersion: 1`, `assemblyName`, and `types`. Other top-level collections are
`assemblyRefs`, `typeRefs`, `methodRefs`, `fieldRefs`, and `resources`.

- Assembly references specify a four-part `version` and optional hexadecimal
  eight-byte `publicKeyToken`.
- Local and external types have stable `id` values. A type signature is an ID,
  a primitive (`void`, `bool`, `char`, `i1`/`u1` through `i8`/`u8`, `r4`, `r8`,
  `string`, `object`, `nativeint`, `nativeuint`), or a generic variable (`!0` for
  a type parameter, `!!0` for a method parameter).
- String signatures accept `[]`, `&`, and `*` suffixes. Constructed generics use
  `{"generic":"type-id","args":["i4"]}`. Signature modifiers use
  `{"modifier":"type-id","required":true,"type":"void"}`.
- Types declare fields, methods, properties, generic parameters, interfaces and
  optional explicit overrides. Enum constants use the underlying `value__`
  field's primitive representation. Property accessors must be declared on the
  same type and have matching signatures.
- Method references specify `parent`, `name`, `returnType`, parameter type
  signatures, `hasThis`, and `genericArity`. Calls provide `typeArguments` when
  invoking a generic method. Constructed generic parents produce TypeSpec rows.
- Methods declare an instruction list, optional locals, and `maxStack` (32 by
  default). Instruction targets are method/field IDs, type signatures, or
  zero-based instruction indices for branches. Branches are patched from the
  final instruction offsets. The compiler validates reachable stack heights,
  return stack balance, argument/local indices, targets and generic call arity.
- Resources use `name` and `dataBase64`. Their exact bytes are embedded in the
  managed image; no resource path is opened by the emitter.

The instruction vocabulary is implemented in [src/il.rs](src/il.rs). It includes
argument/local access, constants, field access, calls/constructors, generic calls,
boxing/casts, object and array operations, numeric conversions, arithmetic,
comparisons, conditional branches, indirect loads/stores, returns and throws.
Exception handlers, arbitrary native entrypoints and P/Invoke are deliberately
outside this wrapper IR. Unsupported instructions fail explicitly.

## Symbols and reproducibility

Portable PDBs contain source checksums, uncompressed embedded source and real
instruction sequence points. Without explicit source mappings, the compiler
writes an `.il` document describing the exact emitted instructions. Planner
`sourceText` is retained as clearly labelled reference comments in that listing.
When `sourceDocument`, `sourceText` and actual `sourceLine`/instruction `line`
values are supplied, those verified line bounds are used instead. CodeView GUID
and stamp match the PDB content ID. The source, DLL and PDB are deterministic for
the same plan and PDB basename.

## Additions and validation

- Added a standalone Rust PE32/CLI metadata and CIL compiler with no managed
  compilation dependency.
- Added generic instantiations, typed properties, enums, resources, optional
  constants, interfaces and portable symbols.
- Added checks for invalid references, stack underflow, inconsistent branch
  heights, oversized metadata and conflicting output files.
- Added unit coverage for deterministic artifacts, meaningful IL source,
  Unicode string heaps, index-width boundaries and invalid plans.
- Routed advanced numeric recipe DLLs and grouped managed-library DLLs through
  the same Rust emitter, with the original C# source retained for reference.
- Preserved recipe bounds, checked addition, verified read-back, cancellation,
  managed atomic operations and read-only/Boolean method availability through
  shared broker execution support; forced-Rust behavior tests load emitted DLLs.

