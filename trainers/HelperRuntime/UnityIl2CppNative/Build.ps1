param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../../.cache/il2cpp-runtime-native'), [switch]$TestPipe)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$vs = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio/2022/Community/VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vs -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw 'Building the IL2CPP runtime requires the installed Visual Studio C++ x64 tools.' }
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kit 'Include') -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Building the IL2CPP runtime requires the Windows SDK.' }
$compilerDirectory = Join-Path $vc.FullName 'bin/Hostx64/x64'
$compiler = Join-Path $compilerDirectory 'cl.exe'
$includes = @((Join-Path $vc.FullName 'include'), (Join-Path $sdk.FullName 'ucrt'), (Join-Path $sdk.FullName 'shared'), (Join-Path $sdk.FullName 'um')) | ForEach-Object { '/I' + $_ }
$libraries = @((Join-Path $vc.FullName 'lib/x64'), (Join-Path $kit "Lib/$($sdk.Name)/ucrt/x64"), (Join-Path $kit "Lib/$($sdk.Name)/um/x64")) | ForEach-Object { '/LIBPATH:' + $_ }
# Static CRT: the game process receives one self-contained DLL and no runtime installer.
$common = @('/nologo','/std:c++17','/W4','/WX','/EHsc','/MT','/O2','/Zi','/guard:cf','/DUNICODE','/D_UNICODE') + $includes
$savedPath = $env:PATH
try {
    $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + $savedPath
    & $compiler @common /LD (Join-Path $PSScriptRoot 'Runtime.cpp') "/Fo$(Join-Path $output 'Runtime.obj')" "/Fd$(Join-Path $output 'Runtime.compile.pdb')" "/Fe$(Join-Path $output 'TrainerStudio.Il2CppRuntime.Native.dll')" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG /OPT:REF /OPT:ICF "/PDB:$(Join-Path $output 'TrainerStudio.Il2CppRuntime.Native.pdb')" @libraries user32.lib advapi32.lib bcrypt.lib
    if ($LASTEXITCODE -ne 0) { throw 'IL2CPP runtime compilation failed.' }
    if ($TestPipe) {
        $testExe = Join-Path $output 'NativePipeTests.exe'
        $testSource = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.UnityRuntimeFixture/Il2Cpp/NativePipeTests.cpp'
        & $compiler @common $testSource "/Fo$(Join-Path $output 'NativePipeTests.obj')" "/Fd$(Join-Path $output 'NativePipeTests.compile.pdb')" "/Fe$testExe" /link /WX /MACHINE:X64 @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Native pipe test compilation failed.' }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw 'Native IL2CPP pipe frame checks failed.' }
    }
}
finally { $env:PATH = $savedPath }
Write-Output "IL2CPP runtime: $(Join-Path $output 'TrainerStudio.Il2CppRuntime.Native.dll')"
