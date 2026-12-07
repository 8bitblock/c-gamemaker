[CmdletBinding()]
param(
    [string]$GameDirectory = "${env:ProgramFiles(x86)}\Steam\steamapps\common\YourOnlyMoveIsHUSTLE",
    [ValidateSet('Both', 'Hurtbox', 'HitFrame')]
    [string]$Trial = 'Both',
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path (Split-Path $PSScriptRoot) 'tests/TrainerStudio.YomiCombatFixture'
$trialNames = if ($Trial -eq 'Both') { 'Hurtbox', 'HitFrame' } else { $Trial }
$inputDirectory = (Resolve-Path -LiteralPath $GameDirectory).Path
$gameFiles = 'YourOnlyMoveIsHUSTLE.exe', 'YourOnlyMoveIsHUSTLE.pck', 'tbfg.dll', 'steam_api64.dll', 'vcruntime140.dll'
$hashes = [ordered]@{}
foreach ($file in $gameFiles) {
    $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $inputDirectory $file)).Hash.ToLowerInvariant()
}
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$work = Join-Path $tempRoot ('yomi-combat-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$results = [ordered]@{}
try {
    $game = (New-Item -ItemType Directory -Path (Join-Path $work 'game')).FullName
    foreach ($file in $gameFiles) {
        Copy-Item -LiteralPath (Join-Path $inputDirectory $file) -Destination $game
    }
    foreach ($name in $trialNames) {
        $controller = (Resolve-Path -LiteralPath (Join-Path $fixtures ($name + 'Trial.gd'))).Path
        $testRoot = Join-Path $work $name
        $roaming = Join-Path $testRoot 'roaming'
        $profile = New-Item -ItemType Directory -Path (Join-Path $roaming 'YourOnlyMoveIsHUSTLE') -Force
        $local = (New-Item -ItemType Directory -Path (Join-Path $testRoot 'local')).FullName
        $temp = (New-Item -ItemType Directory -Path (Join-Path $testRoot 'temp')).FullName
        [IO.File]::WriteAllText((Join-Path $profile.FullName 'modded.json'), '{"modsEnabled":false}')
        $proof = Join-Path $testRoot 'result.json'
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = Join-Path $game 'YourOnlyMoveIsHUSTLE.exe'
        $start.WorkingDirectory = $game
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $main = (Join-Path $fixtures 'Main.gd').Replace('\', '/')
        $start.Arguments = '--windowed --resolution 640x360 --position -8000,-8000 --audio-driver Dummy --script "' + $main + '"'
        $start.EnvironmentVariables['APPDATA'] = $roaming
        $start.EnvironmentVariables['LOCALAPPDATA'] = $local
        $start.EnvironmentVariables['TEMP'] = $temp
        $start.EnvironmentVariables['TMP'] = $temp
        $start.EnvironmentVariables['TRAINER_YOMI_TRIAL'] = $controller.Replace('\', '/')
        $start.EnvironmentVariables['TRAINER_YOMI_PROOF'] = $proof.Replace('\', '/')
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit(120000)) {
                $process.Kill()
                $process.WaitForExit()
                throw "$name timed out waiting for the stock game."
            }
            if (!(Test-Path -LiteralPath $proof)) {
                throw "$name produced no result (game exit $($process.ExitCode))."
            }
            $result = Get-Content -LiteralPath $proof -Raw | ConvertFrom-Json
            if ($process.ExitCode -ne 0 -or $result.passed -isnot [bool] -or !$result.passed) {
                throw "$name failed in the game: $(Get-Content -LiteralPath $proof -Raw)"
            }
            $results[$name] = $result
        } finally {
            $process.Dispose()
        }
    }
    $report = [ordered]@{
        testedAtUtc = [datetime]::UtcNow.ToString('o')
        gameFilesSha256 = $hashes
        trials = $results
    } | ConvertTo-Json -Depth 40
    if ($ReportPath) {
        $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportPath)
        [IO.File]::WriteAllText($path, $report + [Environment]::NewLine)
    }
    $report
} finally {
    $actual = (Resolve-Path -LiteralPath $work).Path
    if ([IO.Path]::GetDirectoryName($actual) -eq $tempRoot -and
        [IO.Path]::GetFileName($actual) -match '^yomi-combat-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
