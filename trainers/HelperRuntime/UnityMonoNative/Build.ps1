param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../../.cache/mono-runtime-native'), [ValidateSet('x64','x86')][string]$Architecture = 'x64')
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$vs = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio/2022/Community/VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vs -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw 'Building the Mono runtime loader requires the installed Visual Studio C++ build tools.' }
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kit 'Include') -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Building the Mono runtime loader requires the Windows SDK.' }
$compilerDirectory = Join-Path $vc.FullName "bin/Hostx64/$Architecture"
$compiler = Join-Path $compilerDirectory 'cl.exe'
$includes = @((Join-Path $vc.FullName 'include'), (Join-Path $sdk.FullName 'ucrt'), (Join-Path $sdk.FullName 'shared'), (Join-Path $sdk.FullName 'um')) | ForEach-Object { '/I' + $_ }
$libraries = @((Join-Path $vc.FullName "lib/$Architecture"), (Join-Path $kit "Lib/$($sdk.Name)/ucrt/$Architecture"), (Join-Path $kit "Lib/$($sdk.Name)/um/$Architecture")) | ForEach-Object { '/LIBPATH:' + $_ }
# Static CRT: the game process receives one self-contained DLL and no runtime installer.
$common = @('/nologo','/std:c++17','/W4','/WX','/EHsc','/MT','/O2','/Zi','/guard:cf','/DUNICODE','/D_UNICODE') + $includes
$savedPath = $env:PATH
try {
    $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + $savedPath
    & $compiler @common /LD (Join-Path $PSScriptRoot 'Loader.cpp') "/Fo$(Join-Path $output 'Loader.obj')" "/Fd$(Join-Path $output 'Loader.compile.pdb')" "/Fe$(Join-Path $output 'TrainerStudio.MonoRuntime.Native.dll')" /link /WX /MACHINE:$Architecture /DYNAMICBASE /NXCOMPAT /DEBUG /OPT:REF /OPT:ICF "/PDB:$(Join-Path $output 'TrainerStudio.MonoRuntime.Native.pdb')" @libraries user32.lib
    if ($LASTEXITCODE -ne 0) { throw 'Mono runtime loader compilation failed.' }
}
finally { $env:PATH = $savedPath }
Write-Output "Mono runtime loader: $(Join-Path $output 'TrainerStudio.MonoRuntime.Native.dll')"
