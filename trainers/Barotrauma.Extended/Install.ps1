param([string]$GamePath, [string]$DataRoot, [switch]$Separate)
$ErrorActionPreference = 'Stop'
$bundleRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$helperFolder = Join-Path $PSScriptRoot 'runtime'
$setupExecutable = Join-Path $PSScriptRoot 'setup/Barotrauma.Extended.Setup.exe'
$workerExecutable = Join-Path $bundleRoot 'workers/memory/TrainerStudio.TrainerWorker.exe'
foreach ($requiredFile in @($setupExecutable, $workerExecutable, (Join-Path $helperFolder 'Barotrauma.Extended.Bridge.dll'), (Join-Path $helperFolder 'Barotrauma.Extended.Tools.exe'))) {
    if (-not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) { throw "Required bundle file is missing: $requiredFile" }
}
if (-not $DataRoot) { $DataRoot = Join-Path $env:LOCALAPPDATA 'TrainerStudio' }
if (-not $GamePath) {
    $candidates = [Collections.Generic.List[string]]::new()
    $profilesPath = Join-Path $DataRoot 'profiles.json'
    if (Test-Path -LiteralPath $profilesPath) {
        try { foreach ($profile in (Get-Content -LiteralPath $profilesPath -Raw | ConvertFrom-Json).profiles) {
            if ([IO.Path]::GetFileName($profile.executablePath) -ieq 'Barotrauma.exe') { $candidates.Add($profile.executablePath) }
        } } catch { Write-Warning 'Could not read the existing trainer library for game-path discovery.' }
    }
    $steamRoots = [Collections.Generic.List[string]]::new()
    $steam = Get-ItemProperty -LiteralPath 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue
    if ($steam.SteamPath) { $steamRoots.Add($steam.SteamPath) }
    if (${env:ProgramFiles(x86)}) { $steamRoots.Add((Join-Path ${env:ProgramFiles(x86)} 'Steam')) }
    foreach ($root in @($steamRoots.ToArray())) {
        $libraries = [IO.Path]::Combine($root, 'steamapps/libraryfolders.vdf')
        if (Test-Path -LiteralPath $libraries -ErrorAction SilentlyContinue) {
            foreach ($match in [regex]::Matches((Get-Content -LiteralPath $libraries -Raw), '"path"\s+"([^"]+)"')) {
                $steamRoots.Add($match.Groups[1].Value.Replace('\\','\'))
            }
        }
    }
    foreach ($root in $steamRoots) { $candidates.Add([IO.Path]::Combine($root, 'steamapps/common/Barotrauma/Barotrauma.exe')) }
    $found = @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf -ErrorAction SilentlyContinue } | ForEach-Object { [IO.Path]::GetFullPath($_) } | Sort-Object -Unique)
    if ($found.Count -eq 1) { $GamePath = $found[0] }
    else { $GamePath = Read-Host 'Enter the full path to Barotrauma.exe' }
}
$GamePath = (Resolve-Path -LiteralPath $GamePath).Path
$recordPath = Join-Path $DataRoot ('Barotrauma.Extended/install-records/' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
$setupArguments = @('--game', $GamePath, '--helper', $helperFolder, '--worker', $workerExecutable, '--output', $recordPath, '--root', $DataRoot, '--apply')
if ($Separate) { $setupArguments += '--separate' }
& $setupExecutable @setupArguments
if ($LASTEXITCODE -ne 0) { throw 'Trainer installation did not finish. See the error above; do not assume the new controls were published.' }
if ($Separate) { Write-Host 'Open the bundled Trainer Maker or Launcher and select Barotrauma Expedition Workshop.' }
else { Write-Host 'Open the bundled Trainer Maker or Launcher and select Barotrauma Extended.' }
Write-Host 'Start Barotrauma with Launch game so the helper is loaded. Existing game files and global environment settings are unchanged.'
