[CmdletBinding()]
param([switch]$DebugBuild, [switch]$Validate, [switch]$SkipRuntime)

$ErrorActionPreference = 'Stop'
$rustRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectRoot = [IO.Path]::GetFullPath((Join-Path $rustRoot '..'))
$manifest = Join-Path $rustRoot 'Cargo.toml'
$cargo = Get-Command cargo -ErrorAction Stop

if ($Validate) {
    & $cargo.Source fmt --manifest-path $manifest --all -- --check
    if ($LASTEXITCODE -ne 0) { throw 'Rust formatting validation failed.' }
    & $cargo.Source test --manifest-path $manifest --workspace --locked
    if ($LASTEXITCODE -ne 0) { throw 'Rust tests failed.' }
}

$buildArguments = @('build', '--manifest-path', $manifest, '--locked', '--workspace')
if (-not $DebugBuild) { $buildArguments += '--release' }
& $cargo.Source @buildArguments
if ($LASTEXITCODE -ne 0) { throw 'Rust application build failed.' }

$configuration = if ($DebugBuild) { 'debug' } else { 'release' }
if (-not $SkipRuntime) {
    $runtimeConfiguration = if ($DebugBuild) { 'Debug' } else { 'Release' }
    & (Join-Path $PSScriptRoot 'prepare-runtime.ps1') -Configuration $runtimeConfiguration
}
$executable = Join-Path $rustRoot "target\$configuration\trainer-studio.exe"
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Build output was not found: $executable" }
$delivery = Join-Path $projectRoot 'artifacts\rust'
New-Item -ItemType Directory -Path $delivery -Force | Out-Null
$deliveredName = 'Trainer Studio Rust.exe'
try {
    Copy-Item -LiteralPath $executable -Destination (Join-Path $delivery $deliveredName) -Force -ErrorAction Stop
} catch {
    $copyFailure = $_.Exception
    while ($copyFailure.InnerException) { $copyFailure = $copyFailure.InnerException }
    $nativeError = $copyFailure.HResult -band 0xFFFF
    if ($nativeError -notin @(32, 33)) { throw }
    $deliveredName = 'Trainer Studio Rust - native services.exe'
    Copy-Item -LiteralPath $executable -Destination (Join-Path $delivery $deliveredName) -Force -ErrorAction Stop
}
$helper = Join-Path $rustRoot "target\$configuration\trainer-studio-helper.exe"
if (-not (Test-Path -LiteralPath $helper -PathType Leaf)) { throw "Rust helper generator was not found: $helper" }
Copy-Item -LiteralPath $helper -Destination (Join-Path $delivery 'trainer-studio-helper.exe') -Force

foreach ($mode in @('Maker', 'Trainer', 'Overlay')) {
    $lines = @('@echo off', ('start "" "%~dp0' + $deliveredName + '" --' + $mode.ToLowerInvariant() + ' --runtime "%~dp0..\rust-runtime-native"'))
    Set-Content -LiteralPath (Join-Path $delivery "Start $mode.cmd") -Value $lines -Encoding ascii
}
Set-Content -LiteralPath (Join-Path $delivery 'Read me.txt') -Encoding utf8 -Value @'
Trainer Studio Rust

Open Start Maker.cmd, Start Trainer.cmd, or Start Overlay.cmd.
The launchers always select the newly delivered build. An already-open earlier build is preserved.
The Rust app uses its own library under %LOCALAPPDATA%\TrainerStudioRust.
The neighboring artifacts\rust-runtime-native folder supplies the native Rust backend services.
Keep that complete runtime folder; the Rust EXE does not bundle it.
Discovery, helper planning/emission, project storage, debugging orchestration,
trainer execution, and portable export run in Rust. CLR integration libraries
provide C# script compilation and access to the supported managed runtimes.
Portable exports include the Rust Trainer and native backend.

Ctrl+Shift+Space shows or hides the floating overlay.
To copy your existing library, close the app and use rust\scripts\run.ps1
with -ImportLibrary and a new -DataRoot directory. See rust\README.md.
'@
Write-Output "Rust desktop ready: $(Join-Path $delivery $deliveredName)"
