param(
    [Parameter(Mandatory = $true)][string]$GameDirectory,
    [Parameter(Mandatory = $true)][string]$OutputFile
)

$ErrorActionPreference = 'Stop'
# Drive-rooted and UNC paths work in both Windows PowerShell 5.1 and PowerShell 7.
$absoluteWindowsPath = '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+(?:[\\/]|$))'
if ($GameDirectory -notmatch $absoluteWindowsPath -or $OutputFile -notmatch $absoluteWindowsPath) {
    throw 'Use absolute paths for the game directory and output file.'
}
if (Test-Path -LiteralPath $OutputFile) {
    throw 'The output already exists; choose a new specification path.'
}

$gameRoot = [IO.Path]::GetFullPath($GameDirectory)
$expectedFiles = [ordered]@{
    'BloonsTD6.exe' = '87A2FBB4FA82A67BAE78CAB377BB9F50EACC2865A05AA63DAFF64CE1A2927CAF'
    'GameAssembly.dll' = 'CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C'
    'UnityPlayer.dll' = 'EEA205BECA44A252E1751E57EC5A1F866EEE2A9B4066263E5089BDE7D70C7350'
}
foreach ($entry in $expectedFiles.GetEnumerator()) {
    $gameFile = Join-Path $gameRoot $entry.Key
    if (-not (Test-Path -LiteralPath $gameFile -PathType Leaf)) {
        throw "Required game file not found: $gameFile"
    }
    if ((Get-FileHash -LiteralPath $gameFile -Algorithm SHA256).Hash -ne $entry.Value) {
        throw "Unsupported build: $($entry.Key). Recover and verify the new layout before building this inspector."
    }
}

$template = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'verified-inspection.json') -Raw | ConvertFrom-Json
if ($template.InspectOnly -ne $true -or $template.Fields.Count -ne 3 -or $null -ne $template.Adapter) {
    throw 'The historical read-only inspection template is invalid.'
}
$specification = [ordered]@{
    InspectOnly = $true
    ExecutablePath = Join-Path $gameRoot 'BloonsTD6.exe'
    Name = $template.Name
    Fields = $template.Fields
}

$outputPath = [IO.Path]::GetFullPath($OutputFile)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputPath)) | Out-Null
$json = $specification | ConvertTo-Json -Depth 20
$stream = [IO.File]::Open($outputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
    try { $writer.Write($json) } finally { $writer.Dispose() }
} finally { $stream.Dispose() }
Write-Output "Created read-only inspection specification: $outputPath"
