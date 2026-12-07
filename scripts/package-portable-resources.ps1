param(
    [Parameter(Mandatory=$true)][string]$ProjectRoot,
    [Parameter(Mandatory=$true)][string]$PackageRoot,
    [Parameter(Mandatory=$true)][string]$LauncherBuild,
    [Parameter(Mandatory=$true)][string]$LauncherHost,
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$projectPath = [IO.Path]::GetFullPath($ProjectRoot)
$artifactsPath = [IO.Path]::GetFullPath((Join-Path $projectPath 'artifacts'))
$stagingPath = [IO.Path]::GetFullPath((Join-Path $artifactsPath ('portable-template-' + [guid]::NewGuid().ToString('N'))))
$resourcesPath = Join-Path ([IO.Path]::GetFullPath($PackageRoot)) 'builder-resources\portable'
$symbolsPath = Join-Path $resourcesPath 'symbols'
$playerPath = Join-Path $stagingPath 'player'
$appPath = Join-Path $stagingPath 'app'
$bootstrapPath = Join-Path $stagingPath 'bootstrap'
New-Item -ItemType Directory -Path $playerPath, $symbolsPath -Force | Out-Null

function Copy-RuntimeFiles([string]$Source, [string]$Destination, [string]$SymbolDestination) {
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($Source, $file.FullName)
        $target = if ($file.Extension -eq '.pdb') { Join-Path $SymbolDestination $relative } else { Join-Path $Destination $relative }
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($target)) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

try {
    # Electron's executable/runtime files are shared, but its app archive is assembled independently.
    foreach ($file in Get-ChildItem -LiteralPath $LauncherBuild -File) {
        if ($file.Name -ne 'Trainer Maker.exe') { Copy-Item -LiteralPath $file.FullName -Destination $playerPath -Force }
    }
    Copy-Item -LiteralPath (Join-Path $LauncherBuild 'locales') -Destination $playerPath -Recurse -Force
    $playerResources = Join-Path $playerPath 'resources'
    New-Item -ItemType Directory -Path $playerResources -Force | Out-Null
    & node (Join-Path $projectPath 'scripts\package-player.cjs') (Join-Path $projectPath 'src\TrainerStudio.Launcher') $appPath (Join-Path $playerResources 'app.asar')
    if ($LASTEXITCODE -ne 0) { throw 'Portable player application packaging failed.' }
    $playerHost = Join-Path $playerResources 'host'
    Copy-RuntimeFiles $LauncherHost $playerHost (Join-Path $symbolsPath 'runtime\resources\host')
    foreach ($worker in @('memory', 'memory-x86', 'script')) {
        Copy-RuntimeFiles (Join-Path $PackageRoot "workers\$worker") (Join-Path $playerHost "workers\$worker") (Join-Path $symbolsPath "runtime\resources\host\workers\$worker")
    }
    Copy-RuntimeFiles (Join-Path $PackageRoot 'helper-runtime') (Join-Path $playerHost 'helper-runtime') (Join-Path $symbolsPath 'runtime\resources\host\helper-runtime')
    Copy-Item -LiteralPath (Join-Path $PackageRoot 'THIRD-PARTY-NOTICES.md'), (Join-Path $PackageRoot 'notices') -Destination $playerPath -Recurse -Force

    & dotnet publish (Join-Path $projectPath 'src\TrainerStudio.PortableBootstrap\TrainerStudio.PortableBootstrap.csproj') -c $Configuration -r win-x64 --self-contained true -o $bootstrapPath -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=portable -p:DebugSymbols=true -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Portable bootstrap publish failed.' }
    Copy-Item -LiteralPath (Join-Path $bootstrapPath 'TrainerStudio.PortableBootstrap.exe') -Destination (Join-Path $resourcesPath 'PortableLauncher.exe') -Force
    foreach ($symbol in Get-ChildItem -LiteralPath $bootstrapPath -Filter '*.pdb' -File) { Copy-Item -LiteralPath $symbol.FullName -Destination $symbolsPath -Force }
    foreach ($project in @('TrainerStudio.Core', 'TrainerStudio.Memory', 'TrainerStudio.LauncherHost', 'TrainerStudio.TrainerWorker', 'TrainerStudio.ScriptWorker', 'TrainerStudio.PortableBootstrap', 'TrainerStudio.App\Services', 'Shared')) {
        $source = Join-Path $projectPath "src\$project"
        foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File -Include '*.cs','*.csproj') {
            $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
            if ($relative -match '(^|[\\/])(bin|obj)([\\/]|$)') { continue }
            $target = Join-Path $symbolsPath "source\$project\$relative"
            New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($target)) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        }
    }
    Copy-Item -LiteralPath (Join-Path $projectPath 'Directory.Build.props'), (Join-Path $projectPath 'global.json') -Destination (Join-Path $symbolsPath 'source') -Force
    $archivePath = Join-Path $resourcesPath 'player-runtime.zip'
    if (Test-Path -LiteralPath $archivePath) { Remove-Item -LiteralPath $archivePath }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($playerPath, $archivePath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $manifest = @{ schemaVersion = 1; runtimeSha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash; stubSha256 = (Get-FileHash -LiteralPath (Join-Path $resourcesPath 'PortableLauncher.exe') -Algorithm SHA256).Hash }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $resourcesPath 'template.json') -Encoding utf8
    Write-Output "Portable player build resources: $resourcesPath"
}
finally {
    # Resolve and check the exact temporary directory before removing it; never delete a configured output root.
    $cleanupPath = [IO.Path]::GetFullPath($stagingPath)
    if (-not $cleanupPath.StartsWith($artifactsPath.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($cleanupPath) -notlike 'portable-template-*') { throw 'Refusing to clean an unexpected portable build staging path.' }
    if (Test-Path -LiteralPath $cleanupPath) { Remove-Item -LiteralPath $cleanupPath -Recurse -Force }
}
