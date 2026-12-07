# Two-phase update of an existing package. First run -StageOnly, verify the staged
# Maker host, then run -UseExistingBuild <reported directory>. Replacements are
# backed up; one obsolete C# source is retained as text outside the compile tree.
# All non-TrainerStudio published dependencies must already match the package.
[CmdletBinding()]
param(
    [string]$PackageRoot,
    [string]$Configuration = 'Release',
    [switch]$StageOnly,
    [string]$UseExistingBuild,
    [string]$BackupRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (($StageOnly -and $UseExistingBuild) -or (-not $StageOnly -and -not $UseExistingBuild)) {
    throw 'Choose -StageOnly first, or -UseExistingBuild <verified staging directory> to apply that exact build.'
}
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
if (-not $PackageRoot) { $PackageRoot = Join-Path $projectRoot 'artifacts\current' }
$package = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
$obsoleteGlacierSource = 'builder-resources\portable\symbols\source\TrainerStudio.Core\GlacierClient.cs'
$retiredGlacierSource = 'builder-resources\portable\symbols\retired-source\TrainerStudio.Core\GlacierClient.cs.txt'
$utf8 = New-Object Text.UTF8Encoding $false
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

function Get-ChildPath([string]$Root, [string]$Relative) {
    $resolved = [IO.Path]::GetFullPath((Join-Path $Root $Relative))
    if (-not $resolved.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path leaves its intended directory: $Relative"
    }
    return $resolved
}
function Get-Relative([string]$Root, [string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path)
    if (-not $resolved.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path leaves its intended directory: $Path"
    }
    return $resolved.Substring($Root.TrimEnd('\').Length + 1)
}
function Assert-NoReparse([string]$Path, [string]$Root) {
    $cursor = [IO.Path]::GetFullPath($Path)
    while ($cursor.Length -ge $Root.Length) {
        if (Test-Path -LiteralPath $cursor) {
            if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing a package or staging path through a reparse point: $cursor"
            }
        }
        if ($cursor.Equals($Root, [StringComparison]::OrdinalIgnoreCase)) { break }
        $cursor = Split-Path -Parent $cursor
    }
}
function Get-Hash([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Get-EntryHash($Entry) {
    $stream = $Entry.Open()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '') }
    finally { $sha.Dispose(); $stream.Dispose() }
}
function Write-Json([string]$Path, $Value) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $Value -Depth 12), $utf8)
}
function Assert-PackageIdle {
    $busy = New-Object 'Collections.Generic.List[string]'
    foreach ($process in Get-Process) {
        $processPath = $null
        try { $processPath = $process.Path } catch { }
        if (($processPath -and $processPath.StartsWith($package + '\', [StringComparison]::OrdinalIgnoreCase)) -or
            (-not $processPath -and $process.ProcessName -match '^(TrainerStudio(?:\..*)?|Trainer Maker|Trainer Launcher)$')) {
            $busy.Add("$($process.ProcessName) (PID $($process.Id))")
        }
    }
    if ($busy.Count -gt 0) { throw "Close the running package processes before continuing: $($busy -join ', '). No process was stopped." }
}
function Test-OwnedBinary([string]$Name) { return $Name -match '^TrainerStudio.*\.(dll|pdb|exe|deps\.json|runtimeconfig\.json)$' }
function Publish-Project([string]$Project, [string]$Runtime, [string]$Output) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r $Runtime --self-contained true -o $Output -p:PublishSingleFile=false -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project ($Runtime)" }
}
if (-not (Test-Path -LiteralPath $package -PathType Container)) { throw "Package directory not found: $package" }
Assert-NoReparse $package $package
Assert-PackageIdle

if ($StageOnly) {
    $build = Get-ChildPath $projectRoot ('.cache\native-helpers-delivery-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $build | Out-Null
    $prepared = Join-Path $build 'prepared'
    New-Item -ItemType Directory -Path $prepared | Out-Null
    $nativeComponents = Join-Path $build 'native-game-runtime'
    # Snapshot the already verified native build. Recompiling here would change
    # its component identity after the owned runtime fixtures were checked.
    $nativeCache = Join-Path $projectRoot '.cache\native-game-runtime-attach'
    Assert-NoReparse $nativeCache $projectRoot
    $nativeManifestPath = Join-Path $nativeCache 'components.json'
    if (-not (Test-Path -LiteralPath $nativeManifestPath -PathType Leaf)) { throw 'Run scripts/Prepare-NativeGameRuntime.ps1 -Test before staging this delivery.' }
    $nativeManifest = Get-Content -LiteralPath $nativeManifestPath -Raw | ConvertFrom-Json
    if ($nativeManifest.schemaVersion -ne 1 -or @($nativeManifest.files).Count -ne 1 -or $nativeManifest.files[0].relativePath -ne 'TrainerStudio.NativeGameRuntime.dll' -or
        $nativeManifest.files[0].sha256 -notmatch '^[0-9a-fA-F]{64}$') { throw 'The prepared native-game component manifest is invalid.' }
    $nativeCachedDll = Join-Path $nativeCache 'TrainerStudio.NativeGameRuntime.dll'
    $nativeBuildDll = Join-Path $projectRoot '.cache\native-game-runtime-build\TrainerStudio.NativeGameRuntime.dll'
    $expectedNative = $nativeManifest.files[0]
    if ((Get-Item -LiteralPath $nativeCachedDll).Length -ne $expectedNative.size -or (Get-Hash $nativeCachedDll) -ne $expectedNative.sha256 -or
        (Get-Hash $nativeBuildDll) -ne $expectedNative.sha256) { throw 'The prepared native runtime differs from its manifest or matching native build/PDB. Prepare and test it again.' }
    New-Item -ItemType Directory -Path $nativeComponents | Out-Null
    Copy-Item -LiteralPath $nativeCachedDll, $nativeManifestPath -Destination $nativeComponents
    $copiedNativeManifest = Get-Content -LiteralPath (Join-Path $nativeComponents 'components.json') -Raw | ConvertFrom-Json
    if ($copiedNativeManifest.schemaVersion -ne 1 -or @($copiedNativeManifest.files).Count -ne 1 -or
        $copiedNativeManifest.files[0].relativePath -ne $expectedNative.relativePath -or $copiedNativeManifest.files[0].size -ne $expectedNative.size -or
        $copiedNativeManifest.files[0].sha256 -ne $expectedNative.sha256 -or (Get-Hash (Join-Path $nativeComponents $expectedNative.relativePath)) -ne $expectedNative.sha256) {
        throw 'The native component changed while its delivery snapshot was being copied.'
    }
    $nativePdb = Join-Path $prepared 'TrainerStudio.NativeGameRuntime.pdb'
    Copy-Item -LiteralPath (Join-Path $projectRoot '.cache\native-game-runtime-build\TrainerStudio.NativeGameRuntime.pdb') -Destination $nativePdb
    $targets = @(
        @{ Name = 'app'; Project = 'src\TrainerStudio.App\TrainerStudio.App.csproj'; Runtime = 'win-x64'; Destinations = @('') },
        @{ Name = 'maker-host'; Project = 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj'; Runtime = 'win-x64'; Destinations = @('launcher\resources\host') },
        @{ Name = 'launcher-host'; Project = 'src\TrainerStudio.LauncherHost\TrainerStudio.LauncherHost.csproj'; Runtime = 'win-x64'; Destinations = @('launcher\resources\host') },
        @{ Name = 'memory'; Project = 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj'; Runtime = 'win-x64'; Destinations = @('workers\memory', 'launcher\resources\host\workers\memory') },
        @{ Name = 'memory-x86'; Project = 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj'; Runtime = 'win-x86'; Destinations = @('workers\memory-x86', 'launcher\resources\host\workers\memory-x86') },
        @{ Name = 'script'; Project = 'src\TrainerStudio.ScriptWorker\TrainerStudio.ScriptWorker.csproj'; Runtime = 'win-x64'; Destinations = @('workers\script', 'launcher\resources\host\workers\script') }
    )
    foreach ($target in $targets) { Publish-Project $target.Project $target.Runtime (Join-Path $build $target.Name) }

    $replacements = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    $baseline = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    $inventory = New-Object 'Collections.Generic.List[object]'
    $retirements = New-Object 'Collections.Generic.List[object]'
    $dependencyProblems = New-Object 'Collections.Generic.List[string]'
    function Add-Baseline([string]$Relative) {
        if ($baseline.ContainsKey($Relative)) { return }
        $targetPath = Get-ChildPath $package $Relative
        Assert-NoReparse $targetPath $package
        $originalHash = if (Test-Path -LiteralPath $targetPath -PathType Leaf) { Get-Hash $targetPath } else { $null }
        $baseline.Add($Relative, [pscustomobject]@{ path = $Relative; sha256 = $originalHash })
    }
    function Add-Replacement([string]$Source, [string]$Relative) {
        $sourceRelative = Get-Relative $build $Source
        $hash = Get-Hash $Source
        if ($replacements.ContainsKey($Relative)) {
            if ($replacements[$Relative].sha256 -ne $hash) { throw "Staged projects disagree on shared file: $Relative" }
            return
        }
        Add-Baseline $Relative
        $replacements.Add($Relative, [pscustomobject]@{ path = $Relative; source = $sourceRelative; sha256 = $hash; previousSha256 = $baseline[$Relative].sha256 })
    }
    function Add-Snapshot([string]$Source, [string]$Relative) {
        $snapshot = Get-ChildPath $prepared ('files\' + $Relative)
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $snapshot) | Out-Null
        Copy-Item -LiteralPath $Source -Destination $snapshot
        Add-Replacement $snapshot $Relative
    }

    # Check the entire published dependency tree before preparing any installed-file writes.
    foreach ($target in $targets) {
        $output = Join-Path $build $target.Name
        foreach ($file in Get-ChildItem -LiteralPath $output -File -Recurse) {
            $relative = Get-Relative $output $file.FullName
            $hash = Get-Hash $file.FullName
            $inventory.Add([pscustomobject]@{ path = (Get-Relative $build $file.FullName); sha256 = $hash })
            foreach ($destination in $target.Destinations) {
                $installedRelative = if ($destination) { Join-Path $destination $relative } else { $relative }
                if (Test-OwnedBinary $file.Name) { Add-Replacement $file.FullName $installedRelative }
                else {
                    Add-Baseline $installedRelative
                    if ($baseline[$installedRelative].sha256 -ne $hash) { $dependencyProblems.Add($installedRelative) }
                }
            }
        }
    }
    if ($dependencyProblems.Count -gt 0) {
        Write-Json (Join-Path $build 'dependency-mismatches.json') @($dependencyProblems | Sort-Object -Unique)
        throw "Non-TrainerStudio dependencies differ; a full package publish is required. Nothing in the package was changed. See $build\dependency-mismatches.json"
    }

    # Every existing Core copy shares the new script contracts, including auxiliary workers.
    $core = Join-Path $build 'app\TrainerStudio.Core.dll'
    $corePdb = Join-Path $build 'app\TrainerStudio.Core.pdb'
    foreach ($file in Get-ChildItem -LiteralPath $package -Filter 'TrainerStudio.Core.dll' -File -Recurse) {
        Add-Replacement $core (Get-Relative $package $file.FullName)
        $pdb = [IO.Path]::ChangeExtension($file.FullName, '.pdb')
        if (Test-Path -LiteralPath $pdb -PathType Leaf) { Add-Replacement $corePdb (Get-Relative $package $pdb) }
    }

    # Offline verification must use these published workers, not source-tree fallbacks.
    foreach ($worker in 'memory', 'memory-x86', 'script') {
        $source = Join-Path $build $worker
        $destination = Join-Path $build "maker-host\workers\$worker"
        foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse) {
            $copy = Get-ChildPath $destination (Get-Relative $source $file.FullName)
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $copy) | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $copy
            $inventory.Add([pscustomobject]@{ path = (Get-Relative $build $copy); sha256 = (Get-Hash $file.FullName) })
        }
    }
    # These two files are our explicitly scoped runtime component, not a changed
    # third-party publish dependency. The fixture DLL is never selected or shipped.
    $nativeRelative = 'helper-runtime\attach\NativeGame'
    foreach ($name in 'TrainerStudio.NativeGameRuntime.dll', 'components.json') {
        $source = Join-Path $nativeComponents $name
        Add-Replacement $source (Join-Path $nativeRelative $name)
        Add-Replacement $source (Join-Path ('launcher\resources\host\' + $nativeRelative) $name)
        $stagedHost = Get-ChildPath $build ('maker-host\' + $nativeRelative + '\' + $name)
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $stagedHost) | Out-Null
        Copy-Item -LiteralPath $source -Destination $stagedHost
        $inventory.Add([pscustomobject]@{ path = (Get-Relative $build $stagedHost); sha256 = (Get-Hash $source) })
    }

    # Stage Electron's archive independently. Keep extraction and replacement artifacts for review.
    $asarRelative = 'launcher\resources\app.asar'
    Add-Baseline $asarRelative
    $asarOutput = Join-Path $prepared 'app.asar'
    $asarScript = Join-Path $prepared 'patch-asar.cjs'
    $makerSnapshot = Join-Path $prepared 'maker.js'
    Copy-Item -LiteralPath (Join-Path $projectRoot 'src\TrainerStudio.Launcher\maker\maker.js') -Destination $makerSnapshot
    $asarCode = @'
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
(async () => {
  const [source, original, destination, snapshot] = process.argv.slice(2);
  const asar = await import(pathToFileURL(path.join(source, 'node_modules/@electron/asar/lib/asar.js')).href);
  const extracted = path.join(path.dirname(destination), 'asar-extracted');
  if (fs.existsSync(extracted) || fs.existsSync(destination)) throw new Error('ASAR staging paths must be fresh.');
  asar.extractAll(original, extracted);
  if (!fs.existsSync(path.join(extracted, 'maker/maker.js'))) throw new Error('Package has no maker/maker.js.');
  fs.copyFileSync(snapshot, path.join(extracted, 'maker/maker.js'));
  await asar.createPackage(extracted, destination);
  let checked = 0;
  for (const name of asar.listPackage(destination)) {
    const relative = name.replace(/^[/\\]+/, '');
    if (relative.startsWith('node_modules') || !/\.(cjs|js|html|css)$/.test(relative)) continue;
    const current = path.join(source, relative);
    if (!fs.existsSync(current) || !fs.statSync(current).isFile()) continue;
    if (!fs.readFileSync(current).equals(asar.extractFile(destination, relative))) throw new Error('Unstaged Electron source differs: ' + relative);
    checked++;
  }
  console.log(JSON.stringify({ stagedArchive: destination, verifiedSourceFiles: checked }));
})().catch(error => { console.error(error); process.exitCode = 1; });
'@
    [IO.File]::WriteAllText($asarScript, $asarCode, $utf8)
    & node $asarScript (Join-Path $projectRoot 'src\TrainerStudio.Launcher') (Get-ChildPath $package $asarRelative) $asarOutput $makerSnapshot
    if ($LASTEXITCODE -ne 0) { throw "ASAR staging failed. Package unchanged; retained stage: $build" }
    Add-Replacement $asarOutput $asarRelative

    # Preflight portable dependencies as well; its runtime excludes PDBs by design.
    $portable = 'builder-resources\portable'
    $archiveRelative = Join-Path $portable 'player-runtime.zip'
    $templateRelative = Join-Path $portable 'template.json'
    Add-Baseline $archiveRelative
    Add-Baseline $templateRelative
    Add-Baseline (Join-Path $portable 'PortableLauncher.exe')
    $template = Get-Content -LiteralPath (Get-ChildPath $package $templateRelative) -Raw | ConvertFrom-Json
    if ($template.schemaVersion -ne 1 -or $template.runtimeSha256 -ne $baseline[$archiveRelative].sha256 -or
        $template.stubSha256 -ne $baseline[(Join-Path $portable 'PortableLauncher.exe')].sha256) {
        throw 'The existing portable template failed its manifest hash check. Package unchanged.'
    }
    $portableEntries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    $portableTargets = @(
        @{ Source = 'launcher-host'; Prefix = 'resources/host/' },
        @{ Source = 'memory'; Prefix = 'resources/host/workers/memory/' },
        @{ Source = 'memory-x86'; Prefix = 'resources/host/workers/memory-x86/' },
        @{ Source = 'script'; Prefix = 'resources/host/workers/script/' }
    )
    $zip = [IO.Compression.ZipFile]::OpenRead((Get-ChildPath $package $archiveRelative))
    try {
        $entryNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (-not $entryNames.Add($entry.FullName)) { throw "Duplicate portable runtime entry: $($entry.FullName)" }
        }
        foreach ($target in $portableTargets) {
            $output = Join-Path $build $target.Source
            foreach ($file in Get-ChildItem -LiteralPath $output -File -Recurse) {
                $relative = (Get-Relative $output $file.FullName).Replace('\', '/')
                if ($file.Extension -eq '.pdb') {
                    if (Test-OwnedBinary $file.Name) {
                        Add-Replacement $file.FullName (Join-Path $portable ('symbols\runtime\' + ($target.Prefix + $relative).Replace('/', '\')))
                    }
                    continue
                }
                $entryName = $target.Prefix + $relative
                $entry = $zip.GetEntry($entryName)
                $hash = Get-Hash $file.FullName
                if (Test-OwnedBinary $file.Name) {
                    $portableEntries.Add($entryName, [pscustomobject]@{ entry = $entryName; source = (Get-Relative $build $file.FullName); sha256 = $hash })
                }
                elseif (-not $entry -or (Get-EntryHash $entry) -ne $hash) { $dependencyProblems.Add('player-runtime.zip:' + $entryName) }
            }
        }
        foreach ($entry in $zip.Entries) {
            if (-not $entry.FullName.EndsWith('/TrainerStudio.Core.dll', [StringComparison]::OrdinalIgnoreCase)) { continue }
            if (-not $portableEntries.ContainsKey($entry.FullName)) {
                $portableEntries.Add($entry.FullName, [pscustomobject]@{ entry = $entry.FullName; source = (Get-Relative $build $core); sha256 = (Get-Hash $core) })
            }
            $symbolEntry = $entry.FullName.Substring(0, $entry.FullName.Length - 4) + '.pdb'
            Add-Replacement $corePdb (Join-Path $portable ('symbols\runtime\' + $symbolEntry.Replace('/', '\')))
            if ($zip.GetEntry($symbolEntry) -and -not $portableEntries.ContainsKey($symbolEntry)) {
                $portableEntries.Add($symbolEntry, [pscustomobject]@{ entry = $symbolEntry; source = (Get-Relative $build $corePdb); sha256 = (Get-Hash $corePdb) })
            }
        }
    }
    finally { $zip.Dispose() }
    if ($dependencyProblems.Count -gt 0) {
        Write-Json (Join-Path $build 'dependency-mismatches.json') @($dependencyProblems | Sort-Object -Unique)
        throw "Portable non-TrainerStudio dependencies differ; a full package publish is required. Package unchanged. See $build\dependency-mismatches.json"
    }
    foreach ($name in 'TrainerStudio.NativeGameRuntime.dll', 'components.json') {
        $source = Join-Path $nativeComponents $name
        $entryName = 'resources/host/helper-runtime/attach/NativeGame/' + $name
        $portableEntries.Add($entryName, [pscustomobject]@{ entry = $entryName; source = (Get-Relative $build $source); sha256 = (Get-Hash $source) })
    }
    Add-Replacement $nativePdb (Join-Path $portable 'symbols\runtime\resources\host\helper-runtime\attach\NativeGame\TrainerStudio.NativeGameRuntime.pdb')
    $preparedArchive = Join-Path $prepared 'player-runtime.zip'
    Copy-Item -LiteralPath (Get-ChildPath $package $archiveRelative) -Destination $preparedArchive
    $zip = [IO.Compression.ZipFile]::Open($preparedArchive, [IO.Compression.ZipArchiveMode]::Update)
    try {
        foreach ($item in $portableEntries.Values) {
            $existing = $zip.GetEntry($item.entry)
            if ($existing) { $existing.Delete() }
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Get-ChildPath $build $item.source), $item.entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally { $zip.Dispose() }
    $zip = [IO.Compression.ZipFile]::OpenRead($preparedArchive)
    try {
        foreach ($item in $portableEntries.Values) {
            $entry = $zip.GetEntry($item.entry)
            if (-not $entry -or (Get-EntryHash $entry) -ne $item.sha256) { throw "Portable staging hash mismatch: $($item.entry)" }
        }
    }
    finally { $zip.Dispose() }
    Add-Replacement $preparedArchive $archiveRelative
    $template.runtimeSha256 = Get-Hash $preparedArchive
    $preparedTemplate = Join-Path $prepared 'template.json'
    Write-Json $preparedTemplate $template
    Add-Replacement $preparedTemplate $templateRelative

    # Match retained portable symbols to the sources that produced this stage.
    foreach ($project in @('TrainerStudio.Core', 'TrainerStudio.Memory', 'TrainerStudio.MakerHost', 'TrainerStudio.LauncherHost', 'TrainerStudio.TrainerWorker', 'TrainerStudio.ScriptWorker', 'TrainerStudio.PortableBootstrap', 'TrainerStudio.App\Services', 'Shared')) {
        $source = Join-Path $projectRoot "src\$project"
        foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
            $relative = Get-Relative $source $file.FullName
            if ($relative -match '(^|[\\/])(bin|obj)([\\/]|$)' -or $file.Extension -notin @('.cs', '.csproj')) { continue }
            Add-Snapshot $file.FullName (Join-Path $portable "symbols\source\$project\$relative")
        }
    }
    foreach ($name in 'Directory.Build.props', 'global.json') {
        Add-Snapshot (Join-Path $projectRoot $name) (Join-Path $portable "symbols\source\$name")
    }
    $nativeSource = Join-Path $projectRoot 'trainers\HelperRuntime\NativeGameRuntime'
    foreach ($file in Get-ChildItem -LiteralPath $nativeSource -File -Recurse) {
        if ($file.Extension -notin @('.cpp', '.h', '.hpp', '.ps1', '.md')) { continue }
        Add-Snapshot $file.FullName (Join-Path $portable ('symbols\source\trainers\HelperRuntime\NativeGameRuntime\' + (Get-Relative $nativeSource $file.FullName)))
    }
    Add-Snapshot (Join-Path $projectRoot 'trainers\HelperRuntime\UnityIl2CppNative\Json.hpp') (Join-Path $portable 'symbols\source\trainers\HelperRuntime\UnityIl2CppNative\Json.hpp')
    # Keep the removed Editor implementation as historical text outside the
    # implicit C# compile tree. Only this explicitly named obsolete file is retired.
    $obsolete = Get-ChildPath $package $obsoleteGlacierSource
    if (Test-Path -LiteralPath $obsolete -PathType Leaf) {
        Add-Baseline $obsoleteGlacierSource
        Add-Snapshot $obsolete $retiredGlacierSource
        $retirements.Add([pscustomobject]@{ path = $obsoleteGlacierSource; retiredPath = $retiredGlacierSource; sha256 = $baseline[$obsoleteGlacierSource].sha256 })
    }
    foreach ($name in 'README.md', 'CHANGELOG.md') { Add-Snapshot (Join-Path $projectRoot $name) $name }
    $nativeDocs = Join-Path $projectRoot 'trainers\NativeHelpers'
    foreach ($file in Get-ChildItem -LiteralPath $nativeDocs -Recurse -File) {
        Add-Snapshot $file.FullName ('trainers\NativeHelpers\' + (Get-Relative $nativeDocs $file.FullName))
    }
    $manifest = [pscustomobject]@{
        schemaVersion = 1; ready = $true; createdUtc = [DateTime]::UtcNow.ToString('o'); package = $package; configuration = $Configuration
        build = $build; makerHost = (Join-Path $build 'maker-host\TrainerStudio.MakerHost.exe')
        inventory = $inventory.ToArray(); baseline = @($baseline.Values | Sort-Object path)
        replacements = @($replacements.Values | Sort-Object path); portableEntries = @($portableEntries.Values | Sort-Object entry)
        retirements = $retirements.ToArray()
        runtimeSha256 = $template.runtimeSha256
    }
    Write-Json (Join-Path $build 'stage-manifest.json') $manifest
    Write-Output "Stage ready; package unchanged. Verify this Maker host before applying: $($manifest.makerHost)"
    Write-Output "Build directory: $build"
    Write-Output "Apply the exact verified stage with: -UseExistingBuild '$build'"
    return
}

$build = [IO.Path]::GetFullPath($UseExistingBuild).TrimEnd('\')
Assert-NoReparse $build $build
$manifestPath = Get-ChildPath $build 'stage-manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or -not $manifest.ready -or $manifest.package -ne $package -or $manifest.build -ne $build) {
    throw 'The staging manifest is incomplete or belongs to a different package/build directory.'
}
$retirements = if ($manifest.PSObject.Properties['retirements']) { @($manifest.retirements) } else { @() }
foreach ($item in $retirements) {
    if ($item.path -ne $obsoleteGlacierSource -or $item.retiredPath -ne $retiredGlacierSource -or $item.sha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw 'Only the explicitly named obsolete GlacierClient.cs source can be retired by this delivery.'
    }
    $copy = @($manifest.replacements | Where-Object { $_.path -eq $item.retiredPath -and $_.sha256 -eq $item.sha256 })
    if ($copy.Count -ne 1) { throw 'The obsolete source retirement lacks its exact historical copy.' }
}
foreach ($item in @($manifest.inventory) + @($manifest.replacements | ForEach-Object { [pscustomobject]@{ path = $_.source; sha256 = $_.sha256 } })) {
    $source = Get-ChildPath $build $item.path
    Assert-NoReparse $source $build
    if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or (Get-Hash $source) -ne $item.sha256) { throw "Verified staging file changed: $($item.path)" }
}
foreach ($item in $manifest.baseline) {
    $target = Get-ChildPath $package $item.path
    Assert-NoReparse $target $package
    $actual = if (Test-Path -LiteralPath $target -PathType Leaf) { Get-Hash $target } else { $null }
    if ($actual -ne $item.sha256) { throw "Package changed after staging: $($item.path). Create a fresh stage." }
}
Assert-PackageIdle
$backup = if ($BackupRoot) { [IO.Path]::GetFullPath($BackupRoot).TrimEnd('\') }
    else { Get-ChildPath $projectRoot ('artifacts\native-helpers-backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N')) }
if ($backup.Equals($package, [StringComparison]::OrdinalIgnoreCase) -or $backup.StartsWith($package + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $backup.Equals($build, [StringComparison]::OrdinalIgnoreCase) -or $backup.StartsWith($build + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The backup must be outside the package and verified build.'
}
if (Test-Path -LiteralPath $backup) { throw "Backup directory must be fresh: $backup" }
New-Item -ItemType Directory -Path $backup | Out-Null
$changed = @($manifest.replacements | Where-Object { $_.previousSha256 -ne $_.sha256 })
$applied = New-Object 'Collections.Generic.List[string]'
$retired = New-Object 'Collections.Generic.List[string]'
$report = [ordered]@{ package = $package; build = $build; backup = $backup; manifestSha256 = (Get-Hash $manifestPath); success = $false; changed = @($changed | ForEach-Object { $_.path }); applied = @(); hashes = @(); portableHashes = @(); retired = @(); runtimeSha256 = $manifest.runtimeSha256 }
try {
    # Complete and hash-check all backups before changing the first package file.
    foreach ($item in $changed) {
        if ($null -eq $item.previousSha256) { continue }
        $saved = Get-ChildPath $backup $item.path
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $saved) | Out-Null
        Copy-Item -LiteralPath (Get-ChildPath $package $item.path) -Destination $saved
        if ((Get-Hash $saved) -ne $item.previousSha256) { throw "Backup verification failed: $($item.path)" }
    }
    foreach ($item in $retirements) {
        $saved = Get-ChildPath $backup $item.path
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $saved) | Out-Null
        Copy-Item -LiteralPath (Get-ChildPath $package $item.path) -Destination $saved
        if ((Get-Hash $saved) -ne $item.sha256) { throw "Retired source backup verification failed: $($item.path)" }
    }
    foreach ($item in $changed) {
        $target = Get-ChildPath $package $item.path
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath (Get-ChildPath $build $item.source) -Destination $target -Force
        $applied.Add($item.path)
    }
    foreach ($item in $retirements) {
        $original = Get-ChildPath $package $item.path
        $historical = Get-ChildPath $package $item.retiredPath
        Assert-NoReparse $original $package
        Assert-NoReparse $historical $package
        if ((Get-Hash $original) -ne $item.sha256 -or (Get-Hash $historical) -ne $item.sha256) { throw 'Retired Glacier source hashes do not match; original was preserved.' }
        # One exact contained file, already backed up and copied byte-for-byte.
        # There is deliberately no recursive deletion or computed directory target.
        Remove-Item -LiteralPath $original -Force
        $retired.Add($item.path)
    }
    $parity = New-Object 'Collections.Generic.List[object]'
    foreach ($item in $manifest.replacements) {
        $actual = Get-Hash (Get-ChildPath $package $item.path)
        if ($actual -ne $item.sha256) { throw "Installed hash mismatch: $($item.path)" }
        $parity.Add([pscustomobject]@{ path = $item.path; sha256 = $actual; matchesStage = $true })
    }
    $portableParity = New-Object 'Collections.Generic.List[object]'
    $zip = [IO.Compression.ZipFile]::OpenRead((Get-ChildPath $package 'builder-resources\portable\player-runtime.zip'))
    try {
        foreach ($item in $manifest.portableEntries) {
            $entry = $zip.GetEntry($item.entry)
            if (-not $entry -or (Get-EntryHash $entry) -ne $item.sha256) { throw "Installed portable hash mismatch: $($item.entry)" }
            $portableParity.Add([pscustomobject]@{ entry = $item.entry; sha256 = $item.sha256; matchesStage = $true })
        }
    }
    finally { $zip.Dispose() }
    $report.hashes = $parity.ToArray()
    $report.portableHashes = $portableParity.ToArray()
    $report.success = $true
}
finally {
    $report.applied = @($applied)
    $report.retired = @($retired)
    Write-Json (Join-Path $backup 'delivery.json') $report
}
Write-Output "Updated $($changed.Count) package files; all staged and portable hashes match. Backup and report: $backup"
