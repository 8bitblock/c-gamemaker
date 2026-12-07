[CmdletBinding()]
param([string]$OutputDirectory, [switch]$TestTransport, [switch]$TransportTestsOnly, [switch]$TestGlacier, [switch]$TestApex, [switch]$TestEnfusion, [switch]$TestDispatch)
$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot '../../../.cache/native-game-runtime' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$vs = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio/2022/Community/VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vs -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw 'Building the owned native runtime requires installed Visual Studio C++ x64 tools.' }
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = Get-ChildItem -LiteralPath (Join-Path $kit 'Include') -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Building the owned native runtime requires the installed Windows SDK.' }
$compilerDirectory = Join-Path $vc.FullName 'bin/Hostx64/x64'
$compiler = Join-Path $compilerDirectory 'cl.exe'
$includes = @((Join-Path $vc.FullName 'include'), (Join-Path $sdk.FullName 'ucrt'), (Join-Path $sdk.FullName 'shared'), (Join-Path $sdk.FullName 'um')) | ForEach-Object { '/I' + $_ }
$libraries = @((Join-Path $vc.FullName 'lib/x64'), (Join-Path $kit "Lib/$($sdk.Name)/ucrt/x64"), (Join-Path $kit "Lib/$($sdk.Name)/um/x64")) | ForEach-Object { '/LIBPATH:' + $_ }
$common = @('/nologo','/std:c++17','/W4','/WX','/EHsc','/MT','/O2','/Zi','/guard:cf','/DUNICODE','/D_UNICODE') + $includes
$savedPath = $env:PATH
try {
    $env:PATH = $compilerDirectory + [IO.Path]::PathSeparator + $savedPath
    $sources = if ($TransportTestsOnly) { @('Runtime') } else { @('Runtime', 'NativeGameDispatch', 'Glacier', 'Apex', 'Enfusion') }
    foreach ($name in $sources) {
            & $compiler @common /c (Join-Path $PSScriptRoot ($name + '.cpp')) "/Fo$(Join-Path $output ($name + '.obj'))" "/Fd$(Join-Path $output ($name + '.compile.pdb'))"
            if ($LASTEXITCODE -ne 0) { throw "Native runtime compilation failed: $name" }
    }
    if (-not $TransportTestsOnly) {
        $objects = @($sources | ForEach-Object { Join-Path $output ($_ + '.obj') })
        & (Join-Path $compilerDirectory 'link.exe') /nologo /DLL /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /GUARD:CF /DEBUG /OPT:REF /OPT:ICF "/OUT:$(Join-Path $output 'TrainerStudio.NativeGameRuntime.dll')" "/PDB:$(Join-Path $output 'TrainerStudio.NativeGameRuntime.pdb')" @objects @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Native runtime link failed.' }
    }
    if ($TestTransport -or $TransportTestsOnly) {
        $fixture = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/TransportTests.cpp'
        $backend = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/TransportBackend.cpp'
        & $compiler @common /c $backend "/Fo$(Join-Path $output 'TransportBackend.obj')" "/Fd$(Join-Path $output 'TransportBackend.compile.pdb')"
        if ($LASTEXITCODE -ne 0) { throw 'Owned native fixture backend compilation failed.' }
        & (Join-Path $compilerDirectory 'link.exe') /nologo /DLL /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /GUARD:CF /DEBUG /OPT:REF /OPT:ICF "/OUT:$(Join-Path $output 'TrainerStudio.NativeGameRuntime.Fixture.dll')" "/PDB:$(Join-Path $output 'TrainerStudio.NativeGameRuntime.Fixture.pdb')" (Join-Path $output 'Runtime.obj') (Join-Path $output 'TransportBackend.obj') @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Owned native fixture DLL link failed.' }
        $testExe = Join-Path $output 'NativeGameTransportTests.exe'
        & $compiler @common $fixture "/Fo$(Join-Path $output 'TransportTests.obj')" "/Fd$(Join-Path $output 'TransportTests.compile.pdb')" "/Fe$testExe" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Owned native transport fixture compilation failed.' }
        & $testExe $output
        if ($LASTEXITCODE -ne 0) { throw 'Owned native transport fixture failed.' }
    }
    if ($TestGlacier) {
        $glacierFixture = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/GlacierTests.cpp'
        $glacierExe = Join-Path $output 'NativeGameGlacierTests.exe'
        & $compiler @common "/I$(Join-Path $sdk.FullName 'winrt')" $glacierFixture "/Fo$(Join-Path $output 'GlacierTests.obj')" "/Fd$(Join-Path $output 'GlacierTests.compile.pdb')" "/Fe$glacierExe" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG @libraries user32.lib advapi32.lib bcrypt.lib dxgi.lib d3d12.lib
        if ($LASTEXITCODE -ne 0) { throw 'Owned Glacier backend fixture compilation failed.' }
        & $glacierExe
        if ($LASTEXITCODE -ne 0) { throw 'Owned Glacier backend fixture failed.' }
    }
    if ($TestApex) {
        $apexFixture = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/ApexTests.cpp'
        $apexExe = Join-Path $output 'NativeGameApexTests.exe'
        & $compiler @common $apexFixture "/Fo$(Join-Path $output 'ApexTests.obj')" "/Fd$(Join-Path $output 'ApexTests.compile.pdb')" "/Fe$apexExe" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Owned Apex backend fixture compilation failed.' }
        & $apexExe
        if ($LASTEXITCODE -ne 0) { throw 'Owned Apex backend fixture failed.' }
    }
    if ($TestEnfusion) {
        $enfusionFixture = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/EnfusionTests.cpp'
        $enfusionExe = Join-Path $output 'NativeGameEnfusionTests.exe'
        & $compiler @common $enfusionFixture "/Fo$(Join-Path $output 'EnfusionTests.obj')" "/Fd$(Join-Path $output 'EnfusionTests.compile.pdb')" "/Fe$enfusionExe" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Owned Enfusion backend fixture compilation failed.' }
        & $enfusionExe
        if ($LASTEXITCODE -ne 0) { throw 'Owned Enfusion backend fixture failed.' }
    }
    if ($TestDispatch) {
        $dispatchFixture = Join-Path $PSScriptRoot '../../../tests/TrainerStudio.NativeGameRuntimeFixture/DispatchTests.cpp'
        $dispatchExe = Join-Path $output 'NativeGameDispatchTests.exe'
        & $compiler @common $dispatchFixture "/Fo$(Join-Path $output 'DispatchTests.obj')" "/Fd$(Join-Path $output 'DispatchTests.compile.pdb')" "/Fe$dispatchExe" /link /WX /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /DEBUG @libraries user32.lib advapi32.lib bcrypt.lib
        if ($LASTEXITCODE -ne 0) { throw 'Native game dispatch fixture compilation failed.' }
        foreach ($engine in 'Glacier', 'Apex', 'Enfusion') {
            & $dispatchExe $engine
            if ($LASTEXITCODE -ne 0) { throw "Native game dispatch fixture failed: $engine" }
        }
    }
}
finally { $env:PATH = $savedPath }
Write-Output "Owned native runtime build: $output"
