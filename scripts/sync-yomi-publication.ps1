param([Parameter(Mandatory=$true)][string]$Plan)
$ErrorActionPreference = 'Stop'

# A published-only import has no Maker profile to pass to maker.publish.
# Use the normal publication.lock, immutable asset directories and .bak
# convention; refuse to replace any revision the installer did not inspect.
$change = [IO.File]::ReadAllText($Plan) | ConvertFrom-Json
$root = [IO.Path]::GetFullPath($change.root)
$id = [Guid]::ParseExact($change.id, 'D').ToString('D')
$sourceId = [Guid]::ParseExact($change.sourceId, 'D').ToString('D')
$generation = [Guid]::ParseExact($change.generation, 'N').ToString('N')
$published = Join-Path $root 'published'
$owned = Join-Path $published $id
$sourceRoot = Join-Path $published $sourceId
$assetsRoot = Join-Path $owned 'files'
$folder = Join-Path $assetsRoot $generation
$record = Join-Path $owned 'trainer.json'
$temporary = Join-Path $owned ('trainer.'+$generation+'.tmp')
$lockPath = Join-Path $owned 'publication.lock'
$allowed = @('YomiSession.exe', 'YomiMakerClient.dll')
if ($id -eq $sourceId -or $change.assets.Count -ne $allowed.Count) { throw 'Invalid publication asset selection.' }

function Hash([string]$path) {
    $stream = [IO.File]::OpenRead($path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','') }
    finally { $algorithm.Dispose(); $stream.Dispose() }
}
function CheckPath([string]$path) {
    while ($path -and $path.Length -ge $root.Length) {
        if (([IO.Directory]::Exists($path) -or [IO.File]::Exists($path)) -and
            ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint)) { throw "Unexpected link: $path" }
        $path = [IO.Path]::GetDirectoryName($path)
    }
}
CheckPath $lockPath
$publicationLock = [IO.File]::Open($lockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
$created = $false
$committed = $false
try {
    CheckPath $record
    CheckPath ($record+'.bak')
    if ((Hash $record) -ne $change.expected) { throw 'HUSTLE publication changed during the upgrade. Rerun against the new revision.' }
    CheckPath $assetsRoot
    if ([IO.Directory]::Exists($folder)) { throw 'The publication asset directory already exists.' }
    $document = $change.document | ConvertFrom-Json
    if ($document.profile.id -ne $id -or $document.profile.files.Count -ne $allowed.Count) { throw 'Invalid publication identity.' }
    [void][IO.Directory]::CreateDirectory($folder)
    $created = $true
    foreach ($name in $allowed) {
        $assets = @($change.assets | Where-Object { $_.name -ceq $name })
        $files = @($document.profile.files | Where-Object { $_.relativePath -ceq $name })
        if ($assets.Count -ne 1 -or $files.Count -ne 1) { throw "Missing publication asset: $name" }
        $asset = $assets[0]; $file = $files[0]
        $source = [IO.Path]::GetFullPath($asset.source)
        $dest = Join-Path $folder $name
        if (!$source.StartsWith($sourceRoot+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
            $file.storedPath -ne $dest -or $file.sha256 -ne $asset.hash -or $file.size -ne $asset.size) { throw "Invalid source or destination: $name" }
        CheckPath $source
        [IO.File]::Copy($source,$dest)
        if ((Hash $dest) -ne $asset.hash -or ([IO.FileInfo]$dest).Length -ne $asset.size) { throw "Published asset did not match its source: $name" }
    }
    [IO.File]::WriteAllText($temporary,$change.document,[Text.UTF8Encoding]::new($false))
    [IO.File]::Replace($temporary,$record,$record+'.bak')
    $committed = $true
    Write-Output "Updated matching HUSTLE publication $id."
} finally {
    [IO.File]::Delete($temporary)
    if ($created -and !$committed) {
        foreach ($name in $allowed) { [IO.File]::Delete((Join-Path $folder $name)) }
        [IO.Directory]::Delete($folder)
    }
    $publicationLock.Dispose()
}
