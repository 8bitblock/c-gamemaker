param([string]$ComponentsDirectory = (Join-Path $PSScriptRoot '../../../.cache/clr-attach-native'))
$ErrorActionPreference = 'Stop'
$components = [IO.Path]::GetFullPath($ComponentsDirectory)
$fixture = Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.cache'))) ('clr-attach-fixture-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture) | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
& $compiler /nologo /target:exe /platform:x86 "/out:$(Join-Path $fixture 'OwnedFixture.exe')" (Join-Path $PSScriptRoot 'Fixture.cs')
if ($LASTEXITCODE -ne 0) { throw 'The owned x86 fixture did not compile.' }
& $compiler /nologo /target:exe /platform:x64 "/out:$(Join-Path $fixture 'OwnedFixture64.exe')" (Join-Path $PSScriptRoot 'Fixture.cs')
if ($LASTEXITCODE -ne 0) { throw 'The owned x64 refusal fixture did not compile.' }
& $compiler /nologo /target:library "/out:$(Join-Path $fixture 'TrainerStudio.ClrAttach.Bootstrap.dll')" (Join-Path $PSScriptRoot 'FixtureBootstrap.cs')
if ($LASTEXITCODE -ne 0) { throw 'The owned fixture bootstrap did not compile.' }
$attach = Join-Path $components 'TrainerStudio.ClrAttach.exe'
$bootstrap = Join-Path $fixture 'TrainerStudio.ClrAttach.Bootstrap.dll'
$checks = 0
function Check([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw "FAIL $Name" }
    $script:checks++
    Write-Output "PASS $Name"
}
function Start-Fixture([string]$Executable, [string]$Folder) {
    [IO.Directory]::CreateDirectory($Folder) | Out-Null
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.ArgumentList.Add($Folder)
    [void]$start.Environment.Remove('APPDOMAIN_MANAGER_ASM')
    [void]$start.Environment.Remove('APPDOMAIN_MANAGER_TYPE')
    [void]$start.Environment.Remove('TRAINER_STUDIO_CLR_RUNTIME_ROOT')
    $child = [Diagnostics.Process]::Start($start)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath (Join-Path $Folder 'ready'))) {
        if ($child.HasExited -or $clock.Elapsed.TotalSeconds -ge 10) { throw 'The owned fixture did not become ready.' }
        Start-Sleep -Milliseconds 20
    }
    return $child
}
function Stop-Fixture($Child, [string]$Folder) {
    if ($null -eq $Child) { return }
    [IO.File]::WriteAllText((Join-Path $Folder 'stop'), '')
    if (-not $Child.WaitForExit(5000)) { $Child.Kill(); $Child.WaitForExit() }
    $Child.Dispose()
}
$x86Folder = Join-Path $fixture 'state-x86'
$x64Folder = Join-Path $fixture 'state-x64'
$child = $null
$child64 = $null
try {
    $exe = Join-Path $fixture 'OwnedFixture.exe'
    $child = Start-Fixture $exe $x86Folder
    $ticks = $child.StartTime.ToUniversalTime().Ticks
    Check (-not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'normal startup has no attachment bootstrap'
    & $attach $child.Id ($ticks + 1) $exe $bootstrap $x86Folder
    Check ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'stale process start time refuses before entry'
    & $attach $child.Id $ticks (Join-Path $fixture 'OwnedFixture64.exe') $bootstrap $x86Folder
    Check ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'different executable refuses before entry'
    & $attach $child.Id $ticks $exe (Join-Path $fixture 'missing-bootstrap.dll') $x86Folder
    Check ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'missing bootstrap refuses before entry'
    $brokenComponents = Join-Path $fixture 'missing-native-dependency'
    [IO.Directory]::CreateDirectory($brokenComponents) | Out-Null
    Copy-Item -LiteralPath $attach -Destination (Join-Path $brokenComponents 'TrainerStudio.ClrAttach.exe')
    $bridgeBytes = [IO.File]::ReadAllBytes((Join-Path $components 'TrainerStudio.ClrAttach.Native.dll'))
    $importName = [Text.Encoding]::ASCII.GetBytes('mscoree.dll')
    $missingName = [Text.Encoding]::ASCII.GetBytes('missing.dll')
    $changed = 0
    for ($offset = 0; $offset -le $bridgeBytes.Length - $importName.Length; $offset++) {
        if ($bridgeBytes[$offset] -ne $importName[0]) { continue }
        $match = $true
        for ($letter = 1; $letter -lt $importName.Length; $letter++) { if ($bridgeBytes[$offset + $letter] -ne $importName[$letter]) { $match = $false; break } }
        if ($match) { [Array]::Copy($missingName, 0, $bridgeBytes, $offset, $missingName.Length); $changed++ }
    }
    if ($changed -ne 1) { throw 'Expected one import name in the owned missing-dependency fixture.' }
    [IO.File]::WriteAllBytes((Join-Path $brokenComponents 'TrainerStudio.ClrAttach.Native.dll'), $bridgeBytes)
    $loaderFailure = & (Join-Path $brokenComponents 'TrainerStudio.ClrAttach.exe') $child.Id $ticks $exe $bootstrap $x86Folder 2>&1
    $loaderExit = $LASTEXITCODE
    $loaderFailure | Write-Output
    Check ($loaderExit -ne 0 -and ($loaderFailure -join '') -match 'target Windows error 126; file attributes 32' -and -not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'missing native dependency reports exact target loader error without invoking bootstrap'
    $probeOutput = & $attach $child.Id $ticks $exe $bootstrap $x86Folder --probe-bridge
    $probeExit = $LASTEXITCODE
    $probeOutput | Write-Output
    $probeResult = $probeOutput | ConvertFrom-Json
    Check ($probeExit -eq 0 -and $probeResult.bridgeLoaded -and -not $probeResult.bootstrapInvoked -and -not (Test-Path -LiteralPath (Join-Path $x86Folder 'attached'))) 'bridge-only probe loads native component without invoking managed bootstrap'
    & $attach $child.Id $ticks $exe $bootstrap $x86Folder
    Check ($LASTEXITCODE -eq 0 -and [IO.File]::ReadAllText((Join-Path $x86Folder 'attached')) -eq "$($child.Id):1") 'bootstrap enters already-running x86 CLR without startup configuration'
    Check (-not $child.HasExited -and $child.StartTime.ToUniversalTime().Ticks -eq $ticks) 'target process remains the same and alive'
    & $attach $child.Id $ticks $exe $bootstrap $x86Folder
    Check ($LASTEXITCODE -eq 0 -and [IO.File]::ReadAllText((Join-Path $x86Folder 'attached')) -eq "$($child.Id):2") 'repeat attachment resolves existing exact native module'
    [IO.File]::WriteAllText((Join-Path $x86Folder 'slow'), '')
    & $attach $child.Id $ticks $exe $bootstrap $x86Folder
    Check ($LASTEXITCODE -ne 0 -and -not $child.HasExited) 'bounded wait reports unknown outcome without terminating target thread'
    $waitForLateResult = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $lateMarker = $null
        try { $lateMarker = [IO.File]::ReadAllText((Join-Path $x86Folder 'attached')) }
        catch [IO.IOException] { }
        if ($lateMarker -eq "$($child.Id):3") { break }
        if ($child.HasExited -or $waitForLateResult.Elapsed.TotalSeconds -gt 8) { throw 'The delayed bootstrap did not safely complete after the injector timeout.' }
        Start-Sleep -Milliseconds 20
    }
    Check (-not $child.HasExited) 'remote request remains valid until delayed target thread completes'
    Remove-Item -LiteralPath (Join-Path $x86Folder 'slow')
    [IO.File]::WriteAllText((Join-Path $x86Folder 'reject'), '')
    & $attach $child.Id $ticks $exe $bootstrap $x86Folder
    Check ($LASTEXITCODE -ne 0 -and [IO.File]::ReadAllText((Join-Path $x86Folder 'attached')) -eq "$($child.Id):3") 'managed rejection returns failure without changing prior marker'
    $exe64 = Join-Path $fixture 'OwnedFixture64.exe'
    $child64 = Start-Fixture $exe64 $x64Folder
    & $attach $child64.Id $child64.StartTime.ToUniversalTime().Ticks $exe64 $bootstrap $x64Folder
    Check ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath (Join-Path $x64Folder 'attached'))) 'x64 process refuses before entry'
    Write-Output "PASS $checks late-attachment checks; owned fixture: $fixture"
}
finally { Stop-Fixture $child64 $x64Folder; Stop-Fixture $child $x86Folder }
