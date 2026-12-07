# Builds the owned Unity Mono stand-in host and its fixture assembly for MonoRuntimeAttachLiveTests.
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../../.cache/mono-attach-fixture'), [ValidateSet('x64','x86')][string]$Architecture = 'x64')
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($Architecture -eq 'x86') { $output = Join-Path $output 'x86' }
[IO.Directory]::CreateDirectory($output) | Out-Null
$vs = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio/2022/Community/VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vs -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw 'Building the Mono fixture host requires the installed Visual Studio C++ build tools.' }
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kit 'Include') -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$compilerDirectory = Join-Path $vc.FullName "bin/Hostx64/$Architecture"
$includes = @((Join-Path $vc.FullName 'include'), (Join-Path $sdk.FullName 'ucrt'), (Join-Path $sdk.FullName 'shared'), (Join-Path $sdk.FullName 'um')) | ForEach-Object { '/I' + $_ }
$libraries = @((Join-Path $vc.FullName "lib/$Architecture"), (Join-Path $kit "Lib/$($sdk.Name)/ucrt/$Architecture"), (Join-Path $kit "Lib/$($sdk.Name)/um/$Architecture")) | ForEach-Object { '/LIBPATH:' + $_ }
$savedPath = $env:PATH
try {
    $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + $savedPath
    & (Join-Path $compilerDirectory 'cl.exe') /nologo /std:c++17 /W4 /WX /EHsc /MT /O2 /DUNICODE /D_UNICODE @includes (Join-Path $PSScriptRoot 'Host.cpp') "/Fo$(Join-Path $output 'Host.obj')" "/Fe$(Join-Path $output 'MonoAttachFixtureHost.exe')" /link /WX /MACHINE:$Architecture /SUBSYSTEM:CONSOLE @libraries user32.lib
    if ($LASTEXITCODE -ne 0) { throw 'Mono fixture host compilation failed.' }
}
finally { $env:PATH = $savedPath }
& dotnet build (Join-Path $PSScriptRoot 'Game/MonoAttachFixture.csproj') -c Release -o $output -v:quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'Mono fixture assembly build failed.' }
Write-Output "Mono attach fixture: $output"
