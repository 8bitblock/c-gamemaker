[CmdletBinding()]
param([string]$Runtime, [switch]$SkipSmoke)

$ErrorActionPreference = 'Stop'
$rustRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectRoot = [IO.Path]::GetFullPath((Join-Path $rustRoot '..'))
$manifest = Join-Path $rustRoot 'Cargo.toml'

& cargo fmt --manifest-path $manifest --all -- --check
if ($LASTEXITCODE -ne 0) { throw 'Rust formatting validation failed.' }
& cargo test --manifest-path $manifest --workspace --locked
if ($LASTEXITCODE -ne 0) { throw 'Rust tests failed.' }
& cargo clippy --manifest-path $manifest --workspace --all-targets --locked -- -D warnings
if ($LASTEXITCODE -ne 0) { throw 'Rust lint validation failed.' }

if (-not $SkipSmoke) {
    if (-not $Runtime) { $Runtime = Join-Path $projectRoot 'artifacts\rust-runtime-native' }
    $smokeRoot = Join-Path $projectRoot ('.cache\rust-smoke-' + [Guid]::NewGuid().ToString('N'))
    & cargo run --manifest-path $manifest --locked -p studio-desktop -- --smoke-test --runtime $Runtime --data-root $smokeRoot
    if ($LASTEXITCODE -ne 0) { throw 'Native worker smoke validation failed.' }
    Write-Output "Smoke data retained for inspection: $smokeRoot"
}
Write-Output 'Rust validation passed.'
