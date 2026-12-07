param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../../.cache/clr-attach-native'))
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$vs = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio/2022/Community/VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vs -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw 'Building the CLR attachment component requires the installed Visual Studio C++ x86 tools.' }
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kit 'Include') -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$netfx = Get-ChildItem -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/NETFXSDK') -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk -or -not $netfx) { throw 'Building the CLR attachment component requires the Windows and .NET Framework SDKs.' }
$compilerDirectory = Join-Path $vc.FullName 'bin/Hostx64/x86'
$compiler = Join-Path $compilerDirectory 'cl.exe'
$includes = @((Join-Path $vc.FullName 'include'), (Join-Path $sdk.FullName 'ucrt'), (Join-Path $sdk.FullName 'shared'),
    (Join-Path $sdk.FullName 'um'), (Join-Path $netfx.FullName 'Include/um')) | ForEach-Object { '/I' + $_ }
$libraries = @((Join-Path $vc.FullName 'lib/x86'), (Join-Path $kit "Lib/$($sdk.Name)/ucrt/x86"),
    (Join-Path $kit "Lib/$($sdk.Name)/um/x86"), (Join-Path $netfx.FullName 'Lib/um/x86')) | ForEach-Object { '/LIBPATH:' + $_ }
$common = @('/nologo','/std:c++17','/W4','/WX','/EHsc','/MT','/O2','/guard:cf','/DUNICODE','/D_UNICODE') + $includes
$savedPath = $env:PATH
try {
    $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + $savedPath
    & $compiler @common (Join-Path $PSScriptRoot 'Attach.cpp') "/Fo$(Join-Path $output 'Attach.obj')" "/Fe$(Join-Path $output 'TrainerStudio.ClrAttach.exe')" /link /WX /MACHINE:X86 /DYNAMICBASE /NXCOMPAT @libraries psapi.lib
    if ($LASTEXITCODE -ne 0) { throw 'CLR attachment executable compilation failed.' }
    & $compiler @common /LD (Join-Path $PSScriptRoot 'Bridge.cpp') "/Fo$(Join-Path $output 'Bridge.obj')" "/Fe$(Join-Path $output 'TrainerStudio.ClrAttach.Native.dll')" /link /WX /MACHINE:X86 /DYNAMICBASE /NXCOMPAT "/DEF:$(Join-Path $PSScriptRoot 'Bridge.def')" @libraries mscoree.lib
    if ($LASTEXITCODE -ne 0) { throw 'CLR attachment bridge compilation failed.' }
}
finally { $env:PATH = $savedPath }
Write-Output "CLR attachment components: $output"
