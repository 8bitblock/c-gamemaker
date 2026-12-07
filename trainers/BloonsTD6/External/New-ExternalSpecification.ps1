param(
    [Parameter(Mandatory = $true)][string]$GameDirectory,
    [Parameter(Mandatory = $true)][string]$OutputFile,
    [switch]$Extended
)
$ErrorActionPreference = 'Stop'
# Drive-rooted and UNC paths work in both Windows PowerShell 5.1 and PowerShell 7.
$absoluteWindowsPath = '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+(?:[\\/]|$))'
if ($GameDirectory -notmatch $absoluteWindowsPath -or $OutputFile -notmatch $absoluteWindowsPath) { throw 'Use absolute paths.' }
if (Test-Path -LiteralPath $OutputFile) { throw 'The output already exists; choose a new specification path.' }
$expected = @{
    'BloonsTD6.exe' = '87A2FBB4FA82A67BAE78CAB377BB9F50EACC2865A05AA63DAFF64CE1A2927CAF'
    'GameAssembly.dll' = 'CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C'
    'UnityPlayer.dll' = 'EEA205BECA44A252E1751E57EC5A1F866EEE2A9B4066263E5089BDE7D70C7350'
}
foreach ($entry in $expected.GetEnumerator()) {
    $path = Join-Path $GameDirectory $entry.Key
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Value) { throw "Unsupported build: $($entry.Key). Recover and verify the new layout before building this trainer." }
}
$helper = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Scripts\ProtectedMatch.csx'))
$specification = [ordered]@{
    executablePath = Join-Path $GameDirectory 'BloonsTD6.exe'
    name = 'Bloons TD6 - External cash and lives'
    identityKey = 'protected-cash-lives-26122510-v1'
    expectedSha256 = 'D1CDE7711D0E22CD2C2BEC1F6517232813CE353B9DC1BCB876C2FC1C452154E7'
    modules = @(
        @{ module = 'GameAssembly.dll'; sha256 = $expected['GameAssembly.dll'] },
        @{ module = 'UnityPlayer.dll'; sha256 = $expected['UnityPlayer.dll'] }
    )
    timeoutSeconds = 30
    scripts = [ordered]@{
        inspect = 'new ProtectedBtdMatch(Api).Run("inspect", 0);' + "`n" + $helper
        addCash = 'new ProtectedBtdMatch(Api).Run("add-cash", Inputs.Get<int>("amount"));' + "`n" + $helper
        setCash = 'new ProtectedBtdMatch(Api).Run("set-cash", Inputs.Get<int>("cash"));' + "`n" + $helper
        setLives = 'new ProtectedBtdMatch(Api).Run("set-lives", Inputs.Get<int>("lives"));' + "`n" + $helper
    }
}
if ($Extended) {
    $specification.name = 'Bloons TD6 - Resource Workshop'
    $specification.identityKey = 'resource-workshop-26122510-v1'
    $specification.scripts.topUpCash = 'new ProtectedBtdMatch(Api).Run("top-up-cash", Inputs.Get<int>("cash"));' + "`n" + $helper
    $specification.scripts.spendCash = 'new ProtectedBtdMatch(Api).Run("spend-cash", Inputs.Get<int>("amount"));' + "`n" + $helper
    $specification.scripts.scaleCash = 'new ProtectedBtdMatch(Api).Run("scale-cash", Inputs.Get<int>("percent"));' + "`n" + $helper
    $specification.scripts.capCash = 'new ProtectedBtdMatch(Api).Run("cap-cash", Inputs.Get<int>("cash"));' + "`n" + $helper
    $specification.scripts.healLives = 'new ProtectedBtdMatch(Api).Run("heal-lives", Inputs.Get<int>("amount"));' + "`n" + $helper
    $specification.scripts.loseLives = 'new ProtectedBtdMatch(Api).Run("lose-lives", Inputs.Get<int>("amount"));' + "`n" + $helper
    $specification.scripts.restoreLives = 'new ProtectedBtdMatch(Api).Run("restore-lives", 0);' + "`n" + $helper
    $specification.scripts.percentLives = 'new ProtectedBtdMatch(Api).Run("percent-lives", Inputs.Get<int>("percent"));' + "`n" + $helper
    $specification.scripts.rescue = 'new ProtectedBtdMatch(Api).Run("rescue", Inputs.Get<int>("threshold"), Inputs.Get<int>("cash"));' + "`n" + $helper
    $specification.scripts.glassCannon = 'new ProtectedBtdMatch(Api).Run("glass-cannon", Inputs.Get<int>("cash"));' + "`n" + $helper
    $specification.scripts.buyLives = 'new ProtectedBtdMatch(Api).Run("buy-lives", Inputs.Get<int>("amount"), Inputs.Get<int>("price"));' + "`n" + $helper
    $specification.scripts.sellLives = 'new ProtectedBtdMatch(Api).Run("sell-lives", Inputs.Get<int>("amount"), Inputs.Get<int>("price"));' + "`n" + $helper
}
$parent = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputFile))
[IO.Directory]::CreateDirectory($parent) | Out-Null
$json = $specification | ConvertTo-Json -Depth 10
$stream = [IO.File]::Open($OutputFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
    try { $writer.Write($json) } finally { $writer.Dispose() }
} finally { $stream.Dispose() }
Write-Output "Created external control specification: $OutputFile"
