param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\..\..\artifacts\yomi-winforms\Yomi-Hustle-Trainer.exe')
)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework x64 C# compiler could not be found.'
}

$target = [IO.Path]::GetFullPath($OutputPath)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File |
    Where-Object { $_.Name -notmatch '(?:Tests?|Fixtures?)\.cs$' } |
    ForEach-Object { $_.FullName })
$options = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    '/reference:System.Core.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Runtime.Serialization.dll',
    "/out:$target")
$options += '/resource:' + (Join-Path $PSScriptRoot '../../../src/TrainerStudio.MakerHost/Discovery/HustleNetworkMethods.json') + ',HustleNetworkMethods.json'
foreach ($script in 'MultiplayerLoop.gd', 'MultiplayerTurn.gd', 'MultiplayerControls.gd', 'MultiplayerSettings.gd', 'LockedMove.gd', 'LockMarker.gd', 'LockedPrediction.gd', 'CombatEditor.gd') {
    $options += '/resource:' + (Join-Path $PSScriptRoot $script) + ',' + $script
}
& $compiler @options @sources
if ($LASTEXITCODE -ne 0) { throw "Trainer compilation failed ($LASTEXITCODE)." }
Get-Item -LiteralPath $target
