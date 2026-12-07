$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'Cargo.toml'
& cargo build --manifest-path $manifest --example attachment-fixture --example attachment-target
if ($LASTEXITCODE -ne 0) { throw 'The x64 attachment fixtures did not build.' }
& cargo build --manifest-path $manifest --target i686-pc-windows-msvc --example attachment-fixture --example attachment-target
if ($LASTEXITCODE -ne 0) { throw 'The x86 attachment fixtures did not build.' }
& cargo test --manifest-path $manifest --lib owned_x64_and_x86_attachments_use_real_remote_abi_and_preserve_timed_out_arguments -- --ignored --nocapture
if ($LASTEXITCODE -ne 0) { throw 'The native attachment ABI integration test failed.' }
