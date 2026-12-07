#Requires -Version 7.0
param(
    [string]$StageDirectory = ('artifacts\ui-update-' + (Get-Date -Format 'yyyyMMdd')),
    [switch]$Apply,
    [string]$PackageDirectory = 'artifacts\current'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot 'artifacts'))
$sourceRoot = Join-Path $projectRoot 'src\TrainerStudio.Launcher'
$separator = [IO.Path]::DirectorySeparatorChar

function Resolve-ArtifactDirectory([string]$Value, [string]$ParameterName, [bool]$MustExist) {
    if ([string]::IsNullOrWhiteSpace($Value)) { throw "$ParameterName must name a folder below this project\artifacts." }
    $resolved = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Value, $projectRoot))
    if (!$resolved.StartsWith($artifactsRoot + $separator, [StringComparison]::OrdinalIgnoreCase)) {
        throw "$ParameterName must be below this project\artifacts."
    }
    if ($MustExist -and !(Test-Path -LiteralPath $resolved -PathType Container)) {
        throw "$ParameterName does not exist or is not a directory: $resolved"
    }
    # Reject junctions and symbolic links in either path so lexical containment
    # cannot redirect the backup, prepared files or package outside artifacts.
    $ancestor = $resolved
    while ($ancestor.StartsWith($artifactsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        if (Test-Path -LiteralPath $ancestor) {
            $item = Get-Item -LiteralPath $ancestor -Force
            if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "$ParameterName must use ordinary directories, without junctions or symbolic links: $ancestor"
            }
        }
        if ($ancestor.Equals($artifactsRoot, [StringComparison]::OrdinalIgnoreCase)) { break }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
    return $resolved
}
$packageRoot = Resolve-ArtifactDirectory $PackageDirectory 'PackageDirectory' $true
$stageRoot = Resolve-ArtifactDirectory $StageDirectory 'StageDirectory' $false
if ($stageRoot.Equals($packageRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $stageRoot.StartsWith($packageRoot + $separator, [StringComparison]::OrdinalIgnoreCase) -or
    $packageRoot.StartsWith($stageRoot + $separator, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'StageDirectory and PackageDirectory must be separate, nonoverlapping folders below this project\artifacts.'
}
# This update touches only these three existing package files. No runtime folders are rebuilt or removed.
$relativeFiles = @('launcher\resources\app.asar', 'builder-resources\portable\player-runtime.zip', 'builder-resources\portable\template.json')
foreach ($relative in $relativeFiles) {
    if (!(Test-Path -LiteralPath (Join-Path $packageRoot $relative) -PathType Leaf)) { throw "Package file is missing: $relative" }
}
$backupRoot = Join-Path $stageRoot 'backup'
$preparedRoot = Join-Path $stageRoot 'prepared'
$reportPath = Join-Path $stageRoot 'report.json'
function File-Hash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Ensure-Parent([string]$Path) { New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($Path)) -Force | Out-Null }
function Assert-SourceSnapshot($Snapshot) {
    $currentPaths = @(
        foreach ($folder in @('renderer', 'maker', 'shared', 'drawing')) {
            foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot $folder) -File -Recurse) {
                [IO.Path]::GetRelativePath($sourceRoot, $file.FullName).Replace('\', '/')
            }
        }
        foreach ($file in Get-ChildItem -LiteralPath $sourceRoot -File -Filter '*.cjs') { $file.Name }
    )
    if (Compare-Object ($currentPaths | Sort-Object) (@($Snapshot | ForEach-Object { $_.path }) | Sort-Object)) {
        throw 'UI source files were added or removed since staging. Stage again before applying.'
    }
    foreach ($file in $Snapshot) {
        $path = [IO.Path]::GetFullPath((Join-Path $sourceRoot $file.path))
        if (!$path.StartsWith($sourceRoot + $separator, [StringComparison]::OrdinalIgnoreCase) -or
            !(Test-Path -LiteralPath $path -PathType Leaf) -or (File-Hash $path) -ne $file.sha256) {
            throw "UI source changed since staging: $($file.path). Stage again before applying."
        }
    }
}

if ($Apply) {
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if ($report.schemaVersion -ne 1 -or $report.packageRoot -ne $packageRoot -or $report.stageRoot -ne $stageRoot) { throw 'Staged report does not match this package.' }
    Assert-SourceSnapshot $report.sources
    if (@($report.files).Count -ne $relativeFiles.Count) { throw 'Unexpected staged package file list.' }
    foreach ($relative in $relativeFiles) {
        $record = @($report.files | Where-Object { $_.path -eq $relative })
        if ($record.Count -ne 1) { throw "Missing staged record: $relative" }
        if ((File-Hash (Join-Path $backupRoot $relative)) -ne $record[0].beforeSha256 -or
            (File-Hash (Join-Path $packageRoot $relative)) -ne $record[0].beforeSha256 -or
            (File-Hash (Join-Path $preparedRoot $relative)) -ne $record[0].afterSha256) {
            throw "Backup, package or prepared file changed: $relative"
        }
    }
    $running = @(Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($packageRoot + $separator, [StringComparison]::OrdinalIgnoreCase) })
    if ($running.Count) { throw ('Close the selected package before applying: ' + (($running | Select-Object -ExpandProperty ProcessName -Unique) -join ', ')) }
    try {
        foreach ($relative in $relativeFiles) { Copy-Item -LiteralPath (Join-Path $preparedRoot $relative) -Destination (Join-Path $packageRoot $relative) -Force }
        foreach ($record in $report.files) {
            if ((File-Hash (Join-Path $packageRoot $record.path)) -ne $record.afterSha256) { throw "Applied hash mismatch: $($record.path)" }
        }
    }
    catch {
        $failure = $_
        foreach ($relative in $relativeFiles) { Copy-Item -LiteralPath (Join-Path $backupRoot $relative) -Destination (Join-Path $packageRoot $relative) -Force }
        throw $failure
    }
    [ordered]@{ appliedUtc = [DateTime]::UtcNow.ToString('o'); report = $reportPath; files = $report.files } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $stageRoot 'applied.json') -Encoding utf8
    Write-Output "Applied UI update. Original package files remain at: $backupRoot"
    return
}

New-Item -ItemType Directory -Path $stageRoot, $backupRoot, $preparedRoot -Force | Out-Null
foreach ($relative in $relativeFiles) {
    $original = Join-Path $packageRoot $relative
    $backup = Join-Path $backupRoot $relative
    Ensure-Parent $backup
    if (Test-Path -LiteralPath $backup) {
        if ((File-Hash $backup) -ne (File-Hash $original)) { throw "Existing backup differs from current package: $relative. Choose another StageDirectory." }
    } else { Copy-Item -LiteralPath $original -Destination $backup }
    Ensure-Parent (Join-Path $preparedRoot $relative)
}
$templateRelative = $relativeFiles[2]
$zipRelative = $relativeFiles[1]
$template = Get-Content -LiteralPath (Join-Path $backupRoot $templateRelative) -Raw | ConvertFrom-Json
$stubHash = File-Hash (Join-Path $packageRoot 'builder-resources\portable\PortableLauncher.exe')
if ($template.schemaVersion -ne 1 -or $template.stubSha256 -ne $stubHash -or
    $template.runtimeSha256 -ne (File-Hash (Join-Path $backupRoot $zipRelative))) { throw 'Selected portable template hashes are invalid.' }
$workRoot = Join-Path $stageRoot ('work-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workRoot | Out-Null
$mainArchive = Join-Path $preparedRoot $relativeFiles[0]
$playerArchive = Join-Path $workRoot 'player.asar'
$nodeReport = Join-Path $workRoot 'archives.json'

# Reuse installed production dependencies; replace only the renderer, Maker UI and shared appearance files.
# Top-level application/IPC code and all other archive entries must be unchanged.
$packScript = @'
const fs = require('node:fs/promises');
const sync = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { pathToFileURL } = require('node:url');
const { spawnSync } = require('node:child_process');
(async () => {
  const [source, original, work, main, player, report, packageScript] = process.argv.slice(2);
  const asar = await import(pathToFileURL(path.join(source, 'node_modules/@electron/asar/lib/asar.js')).href);
  const read = (archive, name) => asar.extractFile(archive, path.normalize(name));
  const stat = (archive, name) => asar.statFile(archive, path.normalize(name));
  const sha = bytes => crypto.createHash('sha256').update(bytes).digest('hex').toUpperCase();
  const ui = name => /^(renderer|shared|drawing)\//.test(name) || /^maker\/(?!main\.cjs$|preload\.cjs$|mode\.cjs$)/.test(name);
  const mainFiles = name => name.replace(/^[/\\]+/, '').replaceAll('\\', '/');
  const originalFiles = new Set(asar.listPackage(original).map(mainFiles).filter(name => 'size' in stat(original, name)));
  for (const name of originalFiles) {
    if (!name.endsWith('.cjs') || name.startsWith('node_modules/')) continue;
    if (!(await fs.readFile(path.join(source, name))).equals(read(original, name))) throw new Error('Non-UI source differs from package: ' + name);
  }
  const app = path.join(work, 'main-app');
  asar.extractAll(original, app);
  for (const folder of ['renderer', 'maker', 'shared', 'drawing']) await fs.cp(path.join(source, folder), path.join(app, folder), { recursive: true });
  await asar.createPackage(app, main);
  const changed = [];
  let unchanged = 0;
  for (const name of originalFiles) {
    const same = read(original, name).equals(read(main, name));
    if (!same && !ui(name)) throw new Error('Unexpected non-UI archive change: ' + name);
    if (same) unchanged++; else changed.push(name);
  }
  for (const name of asar.listPackage(main).map(mainFiles)) {
    if (originalFiles.has(name) || !('size' in stat(main, name))) continue;
    if (!ui(name)) throw new Error('Unexpected non-UI archive addition: ' + name);
    changed.push(name);
  }
  const result = spawnSync(process.execPath, [packageScript, source, path.join(work, 'player-app'), player], { encoding: 'utf8' });
  if (result.status !== 0) throw new Error(result.stderr || result.stdout || 'Player packaging failed');
  const sources = [];
  async function snapshot(folder) {
    for (const entry of await fs.readdir(path.join(source, folder), { withFileTypes: true })) {
      const name = path.posix.join(folder, entry.name);
      if (entry.isDirectory()) await snapshot(name);
      else if (entry.isFile()) {
        const bytes = await fs.readFile(path.join(source, name));
        if (!read(main, name).equals(bytes)) throw new Error('Source changed during packaging: ' + name);
        if (!name.startsWith('maker/') && !read(player, name).equals(bytes)) throw new Error('Player source differs: ' + name);
        sources.push({ path: name, sha256: sha(bytes) });
      }
    }
  }
  for (const folder of ['renderer', 'maker', 'shared', 'drawing']) await snapshot(folder);
  for (const name of (await fs.readdir(source)).filter(name => name.endsWith('.cjs'))) sources.push({ path: name, sha256: sha(await fs.readFile(path.join(source, name))) });
  for (const name of ['renderer/index.html', 'shared/appearance.css', 'shared/appearance.js']) {
    if (!read(main, name).length || !read(player, name).length) throw new Error('Missing UI asset: ' + name);
  }
  const playerFiles = asar.listPackage(player).map(mainFiles);
  if (playerFiles.some(name => /^(maker|node_modules)(\/|$)/.test(name))) throw new Error('Portable player contains authoring dependencies');
  await fs.writeFile(report, JSON.stringify({ changedMainFiles: changed, unchangedMainFileCount: unchanged, sources, playerFileCount: playerFiles.length }, null, 2));
  console.log('Main/portable ASARs built; source bytes and non-UI archive contents verified.');
})().catch(error => { console.error(error.stack); process.exitCode = 1; });
'@
$packScript | & node - $sourceRoot (Join-Path $backupRoot $relativeFiles[0]) $workRoot $mainArchive $playerArchive $nodeReport (Join-Path $projectRoot 'scripts\package-player.cjs')
if ($LASTEXITCODE -ne 0) { throw 'ASAR packaging failed.' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$originalZip = Join-Path $backupRoot $zipRelative
$preparedZip = Join-Path $preparedRoot $zipRelative
$originalPlayer = Join-Path $workRoot 'original-player.asar'
$zip = [IO.Compression.ZipFile]::OpenRead($originalZip)
try {
    $oldEntry = $zip.GetEntry('resources/app.asar')
    if (!$oldEntry) { throw 'Portable ZIP is missing resources/app.asar.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($oldEntry, $originalPlayer, $false)
} finally { $zip.Dispose() }
$verifyPlayer = @'
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
(async () => {
  const [source, before, after] = process.argv.slice(2);
  const asar = await import(pathToFileURL(path.join(source, 'node_modules/@electron/asar/lib/asar.js')).href);
  for (const raw of asar.listPackage(before)) {
    const name = raw.replace(/^[/\\]+/, '').replaceAll('\\', '/');
    if (!('size' in asar.statFile(before, path.normalize(name))) || /^(renderer|shared|drawing)\//.test(name)) continue;
    if (!asar.extractFile(before, path.normalize(name)).equals(asar.extractFile(after, path.normalize(name)))) throw new Error('Non-UI player archive change: ' + name);
  }
  console.log('Portable application entrypoint and IPC files are unchanged.');
})().catch(error => { console.error(error.stack); process.exitCode = 1; });
'@
$verifyPlayer | & node - $sourceRoot $originalPlayer $playerArchive
if ($LASTEXITCODE -ne 0) { throw 'Portable ASAR verification failed.' }

Copy-Item -LiteralPath $originalZip -Destination $preparedZip -Force
$zip = [IO.Compression.ZipFile]::Open($preparedZip, [IO.Compression.ZipArchiveMode]::Update)
try {
    $entry = $zip.GetEntry('resources/app.asar')
    $entryStream = $entry.Open()
    $sourceStream = [IO.File]::OpenRead($playerArchive)
    try { $entryStream.SetLength(0); $sourceStream.CopyTo($entryStream) } finally { $sourceStream.Dispose(); $entryStream.Dispose() }
    $entry.LastWriteTime = [DateTimeOffset]::Now
} finally { $zip.Dispose() }

# Verify every runtime entry, not just archive length or filenames.
function Entry-Hash($Entry) {
    $stream = $Entry.Open()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [Convert]::ToHexString($sha.ComputeHash($stream)) } finally { $sha.Dispose(); $stream.Dispose() }
}
$beforeZip = [IO.Compression.ZipFile]::OpenRead($originalZip)
$afterZip = [IO.Compression.ZipFile]::OpenRead($preparedZip)
try {
    if ($beforeZip.Entries.Count -ne $afterZip.Entries.Count) { throw 'Portable ZIP entry count changed.' }
    $unchangedEntries = 0
    foreach ($before in $beforeZip.Entries) {
        $after = $afterZip.GetEntry($before.FullName)
        if (!$after) { throw "Portable ZIP entry missing: $($before.FullName)" }
        if ($before.FullName -eq 'resources/app.asar') {
            if ((Entry-Hash $after) -ne (File-Hash $playerArchive)) { throw 'New portable ASAR bytes do not match the ZIP.' }
        } else {
            if ($before.Length -ne $after.Length -or (Entry-Hash $before) -ne (Entry-Hash $after)) { throw "Runtime bytes changed: $($before.FullName)" }
            $unchangedEntries++
        }
    }
} finally { $beforeZip.Dispose(); $afterZip.Dispose() }
$template.runtimeSha256 = File-Hash $preparedZip
$template | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $preparedRoot $templateRelative) -Encoding utf8
$archiveReport = Get-Content -LiteralPath $nodeReport -Raw | ConvertFrom-Json
Assert-SourceSnapshot $archiveReport.sources
$files = foreach ($relative in $relativeFiles) {
    [ordered]@{ path = $relative; beforeSha256 = File-Hash (Join-Path $backupRoot $relative); afterSha256 = File-Hash (Join-Path $preparedRoot $relative) }
}
[ordered]@{
    schemaVersion = 1
    stagedUtc = [DateTime]::UtcNow.ToString('o')
    packageRoot = $packageRoot
    stageRoot = $stageRoot
    unchangedRuntimeZipEntries = $unchangedEntries
    unchangedMainArchiveFiles = $archiveReport.unchangedMainFileCount
    changedMainFiles = $archiveReport.changedMainFiles
    sources = $archiveReport.sources
    files = $files
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Output "UI update staged at: $stageRoot"
Write-Output "Verified $unchangedEntries unchanged portable runtime entries. Selected package has not been modified."
Write-Output 'After UI verification, run this script with the same PackageDirectory and StageDirectory and -Apply.'
