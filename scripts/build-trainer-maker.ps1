<#
.SYNOPSIS
    Builds a fresh portable Trainer Maker.exe (Electron Trainer Maker + Trainer Launcher + .NET hosts & workers).

.DESCRIPTION
    Publishes TrainerStudio.MakerHost, TrainerStudio.LauncherHost, the worker executables,
    packages the Electron UI (including latest maker/ and renderer/ changes), and compiles a
    brand-new Trainer Maker.exe starter alongside launcher\Trainer Launcher.exe.

.EXAMPLE
    .\scripts\build-trainer-maker.ps1
    .\scripts\build-trainer-maker.ps1 -OutputDirectory .\artifacts\my-maker -LaunchAfterBuild
    .\scripts\build-trainer-maker.ps1 -SkipClassicMaker -SkipWorkers
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputDirectory,
    [switch]$SkipClassicMaker,
    [switch]$SkipWorkers,
    [switch]$IncludeInternalMenu,
    [switch]$CleanInstall,
    [switch]$LaunchAfterBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$projectRoot = if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'TrainerStudio.sln') -PathType Leaf) {
    [IO.Path]::GetFullPath($PSScriptRoot)
} else {
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
}
$packageRoot = if ($OutputDirectory) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    Join-Path $projectRoot 'artifacts\trainer-maker'
}

$launcherSource = Join-Path $projectRoot 'src\TrainerStudio.Launcher'
$stagingRoot    = Join-Path $projectRoot ('.cache\build-maker-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$launcherHost   = Join-Path $stagingRoot 'launcher-host'
$makerHost      = Join-Path $stagingRoot 'maker-host'
$workersStage   = Join-Path $stagingRoot 'workers'
$electronOut    = Join-Path $stagingRoot 'electron'

function Write-Step([string]$Message) {
    Write-Host "`n==> $Message" -ForegroundColor Cyan
}

function Assert-Tool([string]$CommandName, [string]$Hint) {
    if (-not (Get-Command $CommandName -ErrorAction SilentlyContinue)) {
        throw "Required tool '$CommandName' was not found on PATH. $Hint"
    }
}

function Assert-OutputIdle([string]$TargetRoot) {
    if (-not (Test-Path -LiteralPath $TargetRoot)) { return }
    $prefix = $TargetRoot.TrimEnd('\') + '\'
    $running = New-Object 'Collections.Generic.List[string]'
    foreach ($proc in Get-Process) {
        $procPath = $null
        try { $procPath = $proc.Path } catch { }
        if ($procPath -and $procPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $running.Add("$($proc.ProcessName) (PID $($proc.Id))")
        }
    }
    if ($running.Count -gt 0) {
        throw "Close running processes inside '$TargetRoot' before building: $($running -join ', ')"
    }
}

function Publish-DotNet([string]$RelativeProject, [string]$Runtime, [string]$Destination) {
    $projPath = Join-Path $projectRoot $RelativeProject
    if (-not (Test-Path -LiteralPath $projPath -PathType Leaf)) {
        throw "Project file not found: $projPath"
    }
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Write-Host "  Publishing $RelativeProject ($Runtime, $Configuration)..."
    & dotnet publish $projPath -c $Configuration -r $Runtime --self-contained true -o $Destination -p:PublishSingleFile=false -v:minimal
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $RelativeProject ($Runtime)."
    }
}

function Find-CscCompiler {
    $candidates = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    throw 'Could not locate Windows csc.exe (.NET Framework 4.x) to compile Trainer Maker.exe.'
}

function Copy-OptionalAdapterReferences([string]$DestinationReferences) {
    $refPackRoot = Join-Path $env:ProgramFiles 'dotnet\packs\Microsoft.NETCore.App.Ref'
    if (-not (Test-Path -LiteralPath $refPackRoot -PathType Container)) {
        Write-Warning "Skipping .NET 8 adapter reference pack copy (not found at $refPackRoot)."
        return
    }
    $refPack = Get-ChildItem -LiteralPath $refPackRoot -Directory |
        Where-Object { $_.Name -like '8.*' } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
    if (-not $refPack) {
        Write-Warning 'Skipping .NET 8 adapter reference pack copy (no 8.x pack installed).'
        return
    }
    $net8Dir = Join-Path $DestinationReferences 'net8.0'
    New-Item -ItemType Directory -Path $net8Dir -Force | Out-Null
    Copy-Item -Path (Join-Path $refPack.FullName 'ref\net8.0\*.dll') -Destination $net8Dir -Force
    Set-Content -LiteralPath (Join-Path $DestinationReferences 'pack-version.txt') -Value $refPack.Name -Encoding utf8
}

function Copy-DirectoryContents([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source -PathType Container)) { return }
    $sourceFull = [IO.Path]::GetFullPath($Source).TrimEnd('\')
    $prefix = $sourceFull + '\'
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $sourceFull -Recurse -File) {
        $relative = $file.FullName.Substring($prefix.Length)
        $target = Join-Path $Destination $relative
        $targetDir = Split-Path -Path $target -Parent
        if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

function Resolve-ElectronPackagerScript([string]$LauncherDir) {
    $pkgPath = Join-Path $LauncherDir 'node_modules\@electron\packager\package.json'
    if (-not (Test-Path -LiteralPath $pkgPath -PathType Leaf)) {
        return $null
    }
    $pkg = Get-Content -LiteralPath $pkgPath -Raw | ConvertFrom-Json
    $binRel = $null
    if ($pkg.bin -is [string]) {
        $binRel = $pkg.bin
    } elseif ($pkg.bin -and ($pkg.bin.PSObject.Properties.Name -contains 'electron-packager')) {
        $binRel = [string]$pkg.bin.'electron-packager'
    } elseif ($pkg.bin) {
        $firstProp = $pkg.bin.PSObject.Properties | Select-Object -First 1
        if ($firstProp) { $binRel = [string]$firstProp.Value }
    }
    if (-not $binRel) { return $null }
    $scriptPath = [IO.Path]::GetFullPath((Join-Path (Split-Path -Path $pkgPath -Parent) $binRel))
    if (Test-Path -LiteralPath $scriptPath -PathType Leaf) { return $scriptPath }
    return $null
}

try {
    Write-Step 'Checking prerequisites'
    Assert-Tool 'dotnet' 'Install the .NET 10 SDK.'
    Assert-Tool 'node' 'Install Node.js 22+.'
    $npmCmd = if (Get-Command 'npm.cmd' -ErrorAction SilentlyContinue) { 'npm.cmd' } else { 'npm' }
    $csc = Find-CscCompiler
    Assert-OutputIdle $packageRoot

    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

    Write-Step 'Publishing .NET hosts (MakerHost & LauncherHost)'
    Publish-DotNet 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj' 'win-x64' $makerHost
    Publish-DotNet 'src\TrainerStudio.LauncherHost\TrainerStudio.LauncherHost.csproj' 'win-x64' $launcherHost

    if (-not $SkipClassicMaker) {
        Write-Step 'Publishing classic WPF Trainer Maker (TrainerStudio.exe)'
        Publish-DotNet 'src\TrainerStudio.App\TrainerStudio.App.csproj' 'win-x64' $packageRoot
        Copy-OptionalAdapterReferences (Join-Path $packageRoot 'adapter-resources\references')
    }

    if (-not $SkipWorkers) {
        Write-Step 'Publishing worker executables'
        $workerDefs = @(
            @{ Project = 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj'; Runtime = 'win-x64'; Folder = 'memory' },
            @{ Project = 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj'; Runtime = 'win-x86'; Folder = 'memory-x86' },
            @{ Project = 'src\TrainerStudio.ScriptWorker\TrainerStudio.ScriptWorker.csproj'; Runtime = 'win-x64'; Folder = 'script' },
            @{ Project = 'src\TrainerStudio.RecoveryWorker\TrainerStudio.RecoveryWorker.csproj'; Runtime = 'win-x64'; Folder = 'recovery' },
            @{ Project = 'src\TrainerStudio.Il2CppBindingWorker\TrainerStudio.Il2CppBindingWorker.csproj'; Runtime = 'win-x64'; Folder = 'il2cpp-bindings' },
            @{ Project = 'src\TrainerStudio.DebugWorker\TrainerStudio.DebugWorker.csproj'; Runtime = 'win-x64'; Folder = 'debug-x64' },
            @{ Project = 'src\TrainerStudio.DebugWorker\TrainerStudio.DebugWorker.csproj'; Runtime = 'win-x86'; Folder = 'debug-x86' }
        )
        foreach ($worker in $workerDefs) {
            Publish-DotNet $worker.Project $worker.Runtime (Join-Path $workersStage $worker.Folder)
        }
        if (-not $SkipClassicMaker) {
            Copy-DirectoryContents $workersStage (Join-Path $packageRoot 'workers')
        }
    }

    Write-Step 'Packaging Electron Trainer Maker & Launcher UI'
    Push-Location $launcherSource
    try {
        $hasElectron = Test-Path -LiteralPath (Join-Path $launcherSource 'node_modules\electron')
        $packagerJs = Resolve-ElectronPackagerScript $launcherSource
        if ($CleanInstall -or -not $hasElectron -or -not $packagerJs) {
            if (Test-Path -LiteralPath (Join-Path $launcherSource 'package-lock.json')) {
                & $npmCmd ci --no-fund
            } else {
                & $npmCmd install --no-fund
            }
            if ($LASTEXITCODE -ne 0) { throw 'Electron dependency install failed.' }
            $packagerJs = Resolve-ElectronPackagerScript $launcherSource
        }
        if (-not $packagerJs) {
            throw "Could not resolve @electron/packager CLI script under $launcherSource\node_modules\@electron\packager."
        }
        New-Item -ItemType Directory -Path $electronOut -Force | Out-Null
        # Invoke via node.exe directly (not .cmd) so Windows cmd.exe never mangles regex characters like | or ^.
        $packagerArgs = @(
            $packagerJs,
            '.', 'Trainer Launcher',
            '--platform=win32', '--arch=x64',
            "--out=$electronOut",
            '--overwrite', '--asar',
            '--ignore=^/tests($|/)',
            '--ignore=^/host($|/)',
            '--ignore=package-lock.json',
            '--ignore=/node_modules/monaco-editor/(esm|dev)/'
        )
        & node @packagerArgs
        if ($LASTEXITCODE -ne 0) { throw 'Electron packaging failed.' }
    }
    finally {
        Pop-Location
    }

    $electronBuild = Join-Path $electronOut 'Trainer Launcher-win32-x64'
    if (-not (Test-Path -LiteralPath (Join-Path $electronBuild 'Trainer Launcher.exe') -PathType Leaf)) {
        throw "Packaged Electron binary was not found at $electronBuild\Trainer Launcher.exe"
    }

    Write-Step 'Assembling resources\host (MakerHost + LauncherHost + Workers)'
    $hostDestination = Join-Path $electronBuild 'resources\host'
    New-Item -ItemType Directory -Path $hostDestination -Force | Out-Null

    Copy-DirectoryContents $launcherHost $hostDestination
    Copy-DirectoryContents $makerHost $hostDestination

    if (-not $SkipWorkers -and (Test-Path -LiteralPath $workersStage)) {
        Copy-DirectoryContents $workersStage (Join-Path $hostDestination 'workers')
    }

    Copy-OptionalAdapterReferences (Join-Path $hostDestination 'adapter-resources\references')

    # Carry existing helper-runtime or internal menu DLL if present
    $internalMenuScript = Join-Path $projectRoot 'trainers\HelperRuntime\InternalMenuRuntime\Build.ps1'
    $menuCache = Join-Path $projectRoot '.cache\internal-menu-runtime'
    if ($IncludeInternalMenu -and (Test-Path -LiteralPath $internalMenuScript -PathType Leaf)) {
        Write-Step 'Building internal menu runtime DLL'
        & $internalMenuScript -OutputDirectory $menuCache
    }
    $menuDll = Join-Path $menuCache 'TrainerStudio.InternalMenu.dll'
    if (Test-Path -LiteralPath $menuDll -PathType Leaf) {
        $menuDest = Join-Path $hostDestination 'helper-runtime\attach\InternalMenu'
        New-Item -ItemType Directory -Path $menuDest -Force | Out-Null
        Copy-Item -LiteralPath $menuDll -Destination $menuDest -Force
    }
    $existingHelperRuntime = Join-Path $projectRoot 'artifacts\current\helper-runtime'
    if (Test-Path -LiteralPath $existingHelperRuntime -PathType Container) {
        Copy-DirectoryContents $existingHelperRuntime (Join-Path $hostDestination 'helper-runtime')
    }

    Write-Step 'Compiling fresh Trainer Maker.exe'
    $starterSource = Join-Path $projectRoot 'src\TrainerStudio.MakerStarter\TrainerMakerStarter.cs'
    $iconSource    = Join-Path $launcherSource 'maker\icon.ico'
    $starterIcon   = Join-Path $stagingRoot 'TrainerMaker.ico'
    $makerExeInLauncher = Join-Path $electronBuild 'Trainer Maker.exe'

    $cscArgs = @('/nologo', '/target:winexe', '/optimize+', '/r:System.Windows.Forms.dll', "/out:$makerExeInLauncher")
    if (Test-Path -LiteralPath $iconSource -PathType Leaf) {
        Add-Type -AssemblyName System.Drawing
        $icon = New-Object System.Drawing.Icon($iconSource)
        $iconStream = [IO.File]::Create($starterIcon)
        try { $icon.Save($iconStream) } finally { $iconStream.Dispose(); $icon.Dispose() }
        $cscArgs += "/win32icon:$starterIcon"
    }
    $cscArgs += $starterSource

    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) { throw 'Failed to compile Trainer Maker.exe.' }

    Write-Step "Copying final build into $packageRoot"
    $launcherDestination = Join-Path $packageRoot 'launcher'
    if (Test-Path -LiteralPath $launcherDestination) {
        Remove-Item -LiteralPath $launcherDestination -Recurse -Force
    }
    Copy-DirectoryContents $electronBuild $launcherDestination
    Copy-Item -LiteralPath $makerExeInLauncher -Destination (Join-Path $packageRoot 'Trainer Maker.exe') -Force

    # Verify outputs
    $finalMakerExe    = Join-Path $packageRoot 'Trainer Maker.exe'
    $finalLauncherExe = Join-Path $launcherDestination 'Trainer Launcher.exe'
    $finalMakerHost   = Join-Path $launcherDestination 'resources\host\TrainerStudio.MakerHost.exe'
    foreach ($required in @($finalMakerExe, $finalLauncherExe, $finalMakerHost)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
            throw "Expected output binary missing: $required"
        }
    }

    Write-Step 'Build succeeded'
    Write-Host "  Trainer Maker (Electron): $finalMakerExe" -ForegroundColor Green
    Write-Host "  Trainer Launcher:         $finalLauncherExe" -ForegroundColor Green
    Write-Host "  Maker Host Backend:       $finalMakerHost" -ForegroundColor Green
    if (-not $SkipClassicMaker) {
        $classicExe = Join-Path $packageRoot 'TrainerStudio.exe'
        if (Test-Path -LiteralPath $classicExe -PathType Leaf) {
            Write-Host "  Classic Maker (WPF):      $classicExe" -ForegroundColor Green
        }
    }

    if ($LaunchAfterBuild) {
        Write-Host "`nLaunching Trainer Maker.exe..." -ForegroundColor Cyan
        Start-Process -FilePath $finalMakerExe -WorkingDirectory $packageRoot
    }
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
