param([switch]$DebuggerMatrix)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location $projectRoot
try {
    & dotnet build TrainerStudio.sln -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    & ./scripts/Prepare-HelperRuntimeComponents.ps1 -BuildProviders -Configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Helper runtime component preparation failed' }
    & dotnet build trainers/HelperRuntime/ClrFramework/SelfTest/TrainerStudio.HelperRuntime.ClrFramework.SelfTest.csproj -c Release -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'CLR helper runtime fixture build failed' }
    $clrFixtureRoot = Join-Path $projectRoot ('.cache/clr-bootstrap-test-' + [guid]::NewGuid().ToString('N'))
    & (Join-Path $projectRoot 'trainers/HelperRuntime/ClrFramework/SelfTest/bin/Release/net48/TrainerStudio.ClrFramework.SelfTest.exe') $clrFixtureRoot
    if ($LASTEXITCODE -ne 0) { throw 'CLR helper bootstrap and hook tests failed' }
    # The x64 trainer worker resolves managed fields of x86 targets through its x86 build.
    & dotnet build src/TrainerStudio.TrainerWorker -r win-x86 --self-contained false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'x86 trainer worker build failed' }
    foreach ($project in @('tests/TrainerStudio.TrainerTests', 'tests/TrainerStudio.AppTests', 'tests/TrainerStudio.LauncherTests', 'tests/TrainerStudio.RecoveryWorkerTests', 'tests/TrainerStudio.HelperRuntimeTests')) {
        & dotnet test $project --no-restore -v:minimal
        if ($LASTEXITCODE -ne 0) { throw "Tests failed: $project" }
    }
    & dotnet run --project tests/TrainerStudio.MonoTests
    if ($LASTEXITCODE -ne 0) { throw 'Unity preparation tests failed' }
    foreach ($helperTest in @(
        'trainers/Barotrauma.Extended/Bridge.SelfTest/Barotrauma.Extended.Bridge.SelfTest.csproj',
        'trainers/Barotrauma.Extended/Client.SelfTest/Barotrauma.Extended.Client.SelfTest.csproj',
        'trainers/Barotrauma.Extended/Tools/SelfTest/Barotrauma.Extended.Tools.SelfTest.csproj',
        'trainers/Barotrauma.Extended/Setup/SelfTest/Barotrauma.Extended.Setup.SelfTest.csproj')) {
        & dotnet run --project $helperTest -c Release
        if ($LASTEXITCODE -ne 0) { throw "Barotrauma helper tests failed: $helperTest" }
    }
    if ($DebuggerMatrix) { & ./tests/TrainerStudio.DebugTests/Run-Matrix.ps1 }
    Push-Location (Join-Path $projectRoot 'src\TrainerStudio.Launcher')
    try {
        & npm.cmd ci --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'Launcher dependency restore failed' }
        & npm.cmd test
        if ($LASTEXITCODE -ne 0) { throw 'Launcher UI tests failed' }
    }
    finally { Pop-Location }
}
finally { Pop-Location }
