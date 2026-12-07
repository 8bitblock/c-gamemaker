param([string]$Configuration = 'Release', [switch]$SkipZip, [switch]$SkipLauncher, [string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$packageRoot = if ($PackageDirectory) { [IO.Path]::GetFullPath($PackageDirectory) } else { Join-Path $projectRoot 'artifacts\current' }
function Publish-Project([string]$Project, [string]$Runtime, [string]$Destination) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r $Runtime --self-contained true -o $Destination -p:PublishSingleFile=false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project ($Runtime)" }
}
function Remove-BundledUnityLibraries([string]$RuntimeRoot) {
    $runtimePath = [IO.Path]::GetFullPath($RuntimeRoot)
    $cachedLibraries = [IO.Path]::GetFullPath((Join-Path $runtimePath 'components\unity-libs-6000.3.23'))
    if (!$cachedLibraries.StartsWith($runtimePath.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to remove an unexpected cached-library path.' }
    if (Test-Path -LiteralPath $cachedLibraries) { Remove-Item -LiteralPath $cachedLibraries -Recurse -Force }
}
New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null
& (Join-Path $projectRoot 'scripts\Prepare-HelperRuntimeComponents.ps1') -BuildProviders -Configuration $Configuration
Publish-Project 'src\TrainerStudio.App\TrainerStudio.App.csproj' 'win-x64' $packageRoot
# The in-app adapter compiler targets the game's .NET 8 surface, not Maker's
# .NET 10 runtime. Ship reference assemblies so portable authoring needs no SDK.
$adapterRefPackRoot = Join-Path $env:ProgramFiles 'dotnet\packs\Microsoft.NETCore.App.Ref'
$adapterRefPack = Get-ChildItem -LiteralPath $adapterRefPackRoot -Directory | Where-Object { $_.Name -like '8.*' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $adapterRefPack) { throw 'Publishing the adapter workspace requires the .NET 8 reference pack.' }
$adapterReferences = Join-Path $packageRoot 'adapter-resources\references\net8.0'
New-Item -ItemType Directory -Path $adapterReferences -Force | Out-Null
Copy-Item -Path (Join-Path $adapterRefPack.FullName 'ref\net8.0\*.dll') -Destination $adapterReferences -Force
Set-Content -LiteralPath (Join-Path $packageRoot 'adapter-resources\references\pack-version.txt') -Value $adapterRefPack.Name -Encoding utf8
foreach ($adapterNotice in @('LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')) {
    $adapterNoticePath = Join-Path $adapterRefPack.FullName $adapterNotice
    if (-not (Test-Path -LiteralPath $adapterNoticePath)) {
        $adapterNoticeCache = Join-Path $projectRoot "notices\dotnet-ref\$($adapterRefPack.Name)"
        New-Item -ItemType Directory -Path $adapterNoticeCache -Force | Out-Null
        $adapterNoticePath = Join-Path $adapterNoticeCache $adapterNotice
        if (-not (Test-Path -LiteralPath $adapterNoticePath)) {
            Invoke-WebRequest -Uri "https://raw.githubusercontent.com/dotnet/runtime/v$($adapterRefPack.Name)/$adapterNotice" -OutFile $adapterNoticePath -TimeoutSec 30
        }
    }
    Copy-Item -LiteralPath $adapterNoticePath -Destination (Join-Path $packageRoot 'adapter-resources\references') -Force
}
Publish-Project 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x64' (Join-Path $packageRoot 'workers\memory')
# Managed fields of 32-bit games are resolved by an x86 build of the same worker.
Publish-Project 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x86' (Join-Path $packageRoot 'workers\memory-x86')
Publish-Project 'src\TrainerStudio.ScriptWorker\TrainerStudio.ScriptWorker.csproj' 'win-x64' (Join-Path $packageRoot 'workers\script')
Publish-Project 'src\TrainerStudio.RecoveryWorker\TrainerStudio.RecoveryWorker.csproj' 'win-x64' (Join-Path $packageRoot 'workers\recovery')
Publish-Project 'src\TrainerStudio.Il2CppBindingWorker\TrainerStudio.Il2CppBindingWorker.csproj' 'win-x64' (Join-Path $packageRoot 'workers\il2cpp-bindings')
foreach ($architecture in @('x64', 'x86')) {
    Publish-Project 'src\TrainerStudio.DebugWorker\TrainerStudio.DebugWorker.csproj' "win-$architecture" (Join-Path $packageRoot "workers\debug-$architecture")
}
# Both Makers carry the pinned offline generation inputs and the optional runtime providers.
$helperRuntime = Join-Path $packageRoot 'helper-runtime'
$helperComponents = Join-Path $helperRuntime 'components'
New-Item -ItemType Directory -Path $helperComponents -Force | Out-Null
& (Join-Path $projectRoot 'scripts/Prepare-ClrRuntimeAttach.ps1') -Destination (Join-Path $helperRuntime 'attach/ClrFramework') -Configuration $Configuration
# IL2CPP helpers load this native runtime into the running game on first use; no BepInEx is installed.
& (Join-Path $projectRoot 'scripts/Prepare-Il2CppRuntimeAttach.ps1') -Destination (Join-Path $helperRuntime 'attach/UnityIl2Cpp')
# Unity Mono helpers load Trainer Studio's own runtime through the game's Mono runtime on first use; no BepInEx is shipped or installed.
& (Join-Path $projectRoot 'scripts/Prepare-MonoRuntimeAttach.ps1') -Destination (Join-Path $helperRuntime 'attach/UnityMono') -Configuration $Configuration
& (Join-Path $projectRoot 'scripts/Prepare-NativeGameRuntime.ps1') -Destination (Join-Path $helperRuntime 'attach/NativeGame')
Remove-BundledUnityLibraries $helperRuntime
foreach ($component in @('components.json', 'bepinex-il2cpp-791.zip', 'il2cpp-791')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot ".cache\helper-runtime-components\$component") -Destination $helperComponents -Recurse -Force
}
foreach ($provider in @(
    @{ Name='UnityIl2Cpp'; Framework='net6.0' }, @{ Name='Barotrauma'; Framework='net8.0' },
    @{ Name='ClrFramework'; Framework='net48' }
)) {
    $providerDestination = Join-Path $helperRuntime "providers\$($provider.Name)"
    $providerSource = Join-Path $projectRoot "trainers\HelperRuntime\$($provider.Name)\bin\$Configuration\$($provider.Framework)"
    New-Item -ItemType Directory -Path $providerDestination -Force | Out-Null
    $providerFiles = @("TrainerStudio.HelperRuntime.$($provider.Name).dll", 'TrainerStudio.HelperRuntime.dll', 'Newtonsoft.Json.dll')
    if ($provider.Name -eq 'ClrFramework') { $providerFiles += '0Harmony.dll' }
    foreach ($file in $providerFiles) {
        Copy-Item -LiteralPath (Join-Path $providerSource $file) -Destination $providerDestination -Force
    }
}
# Keep the maker and player as two independently launched applications.
if (-not $SkipLauncher) {
    $menuBuild = Join-Path $projectRoot '.cache\internal-menu-runtime'
    & (Join-Path $projectRoot 'trainers\HelperRuntime\InternalMenuRuntime\Build.ps1') -OutputDirectory $menuBuild
    $menuDestination = Join-Path $helperRuntime 'attach\InternalMenu'
    New-Item -ItemType Directory -Path $menuDestination -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $menuBuild 'TrainerStudio.InternalMenu.dll') -Destination $menuDestination -Force
    $launcherSource = Join-Path $projectRoot 'src\TrainerStudio.Launcher'
    $launcherHost = Join-Path $projectRoot 'artifacts\launcher-host'
    Publish-Project 'src\TrainerStudio.LauncherHost\TrainerStudio.LauncherHost.csproj' 'win-x64' $launcherHost
    $makerHost = Join-Path $projectRoot 'artifacts\maker-host'
    Publish-Project 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj' 'win-x64' $makerHost
    # Integration tests must run this publication and its workers. An artifacts
    # folder has no build configuration in its path, so repo lookup could use Debug.
    $makerTestWorkers = Join-Path $makerHost 'workers'
    New-Item -ItemType Directory -Path $makerTestWorkers -Force | Out-Null
    foreach ($worker in @('memory', 'memory-x86', 'script', 'debug-x64', 'debug-x86', 'recovery', 'il2cpp-bindings')) {
        Copy-Item -LiteralPath (Join-Path $packageRoot "workers\$worker") -Destination $makerTestWorkers -Recurse -Force
    }
    Push-Location $launcherSource
    try {
        & npm.cmd ci --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'Electron dependency restore failed.' }
        $previousTestMakerHost = [Environment]::GetEnvironmentVariable('TRAINER_STUDIO_TEST_MAKER_HOST', 'Process')
        $previousTestConfiguration = [Environment]::GetEnvironmentVariable('TRAINER_STUDIO_TEST_CONFIGURATION', 'Process')
        $previousScriptWorker = [Environment]::GetEnvironmentVariable('TRAINERSTUDIO_SCRIPT_WORKER', 'Process')
        try {
            $env:TRAINER_STUDIO_TEST_MAKER_HOST = Join-Path $makerHost 'TrainerStudio.MakerHost.exe'
            $env:TRAINER_STUDIO_TEST_CONFIGURATION = $Configuration
            $env:TRAINERSTUDIO_SCRIPT_WORKER = Join-Path $packageRoot 'workers\script\TrainerStudio.ScriptWorker.exe'
            & npm.cmd test
            if ($LASTEXITCODE -ne 0) { throw 'Launcher tests failed.' }
        }
        finally {
            $env:TRAINER_STUDIO_TEST_MAKER_HOST = $previousTestMakerHost
            $env:TRAINER_STUDIO_TEST_CONFIGURATION = $previousTestConfiguration
            $env:TRAINERSTUDIO_SCRIPT_WORKER = $previousScriptWorker
        }
        & npm.cmd run package
        if ($LASTEXITCODE -ne 0) { throw 'Electron packaging failed.' }
    }
    finally { Pop-Location }
    $launcherBuild = Join-Path $projectRoot 'artifacts\launcher\Trainer Launcher-win32-x64'
    $hostDestination = Join-Path $launcherBuild 'resources\host'
    New-Item -ItemType Directory -Path $hostDestination -Force | Out-Null
    Copy-Item -Path (Join-Path $launcherHost '*') -Destination $hostDestination -Recurse -Force
    # Workers are copied with the tested Maker host directories below.
    Copy-Item -LiteralPath $helperRuntime -Destination $hostDestination -Recurse -Force
    Remove-BundledUnityLibraries (Join-Path $hostDestination 'helper-runtime')
    # The Electron Maker's backend shares the Launcher host folder: one .NET runtime and one set of workers.
    # Both hosts are self-contained builds of the same runtime; refuse a shared file whose content differs.
    foreach ($file in Get-ChildItem -LiteralPath $makerHost -File) {
        $shared = Join-Path $hostDestination $file.Name
        if ((Test-Path -LiteralPath $shared) -and (Get-FileHash -LiteralPath $shared).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Maker and Launcher hosts disagree on $($file.Name); publish them to separate folders instead."
        }
        Copy-Item -LiteralPath $file.FullName -Destination $hostDestination -Force
    }
    foreach ($folder in Get-ChildItem -LiteralPath $makerHost -Directory) {
        Copy-Item -LiteralPath $folder.FullName -Destination $hostDestination -Recurse -Force
    }
    # Electron Maker compiles adapters using the same portable .NET 8 references.
    $hostAdapterReferences = Join-Path $hostDestination 'adapter-resources\references'
    New-Item -ItemType Directory -Path $hostAdapterReferences -Force | Out-Null
    Copy-Item -Path (Join-Path $packageRoot 'adapter-resources\references\*') -Destination $hostAdapterReferences -Recurse -Force
    # Trainer Maker.exe is a 5 KB starter for "Trainer Launcher.exe --maker", not a second Electron executable.
    $starterIcon = Join-Path $makerHost 'TrainerMaker.ico'
    Add-Type -AssemblyName System.Drawing
    $icon = New-Object System.Drawing.Icon((Join-Path $launcherSource 'maker\icon.ico'))
    $iconStream = [IO.File]::Create($starterIcon)
    try { $icon.Save($iconStream) } finally { $iconStream.Dispose(); $icon.Dispose() }
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $csc /nologo /target:winexe /optimize+ /r:System.Windows.Forms.dll "/win32icon:$starterIcon" "/out:$(Join-Path $launcherBuild 'Trainer Maker.exe')" (Join-Path $projectRoot 'src\TrainerStudio.MakerStarter\TrainerMakerStarter.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Trainer Maker starter build failed.' }
    Remove-Item -LiteralPath $starterIcon
    $launcherDestination = Join-Path $packageRoot 'launcher'
    New-Item -ItemType Directory -Path $launcherDestination -Force | Out-Null
    Copy-Item -Path (Join-Path $launcherBuild '*') -Destination $launcherDestination -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $launcherBuild 'Trainer Maker.exe') -Destination (Join-Path $packageRoot 'Trainer Maker.exe') -Force
}
# The optional game bridge is distributed separately from the generic workers.
# Its .NET 8 DLL runs inside the game; never copy a .NET 8 runtime over the tools' .NET 10 runtime.
$barotraumaSource = Join-Path $projectRoot 'trainers\Barotrauma.Extended'
$barotraumaDestination = Join-Path $packageRoot 'trainers\Barotrauma.Extended'
Publish-Project 'trainers\Barotrauma.Extended\Tools\Barotrauma.Extended.Tools.csproj' 'win-x64' (Join-Path $barotraumaDestination 'runtime')
& dotnet build (Join-Path $barotraumaSource 'Bridge\Barotrauma.Extended.Bridge.csproj') -c $Configuration -v:minimal
if ($LASTEXITCODE -ne 0) { throw 'Barotrauma bridge build failed.' }
Copy-Item -LiteralPath (Join-Path $barotraumaSource "Bridge\bin\$Configuration\net8.0\Barotrauma.Extended.Bridge.dll") -Destination (Join-Path $barotraumaDestination 'runtime') -Force
Publish-Project 'trainers\Barotrauma.Extended\Setup\Barotrauma.Extended.Setup.csproj' 'win-x64' (Join-Path $barotraumaDestination 'setup')
Copy-Item -LiteralPath (Join-Path $barotraumaSource 'README.md'), (Join-Path $barotraumaSource 'Install.ps1') -Destination $barotraumaDestination -Force
# Self-contained publish does not consistently copy these runtime-pack notices.
$runtimeConfig = Get-Content -LiteralPath (Join-Path $packageRoot 'TrainerStudio.runtimeconfig.json') -Raw | ConvertFrom-Json
$runtimeNotices = Join-Path $projectRoot 'notices\dotnet'
New-Item -ItemType Directory -Path $runtimeNotices -Force | Out-Null
$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
    $packName = if ($framework.name -eq 'Microsoft.NETCore.App') { 'microsoft.netcore.app.runtime.win-x64' } else { 'microsoft.windowsdesktop.app.runtime.win-x64' }
    $packPath = Join-Path $nugetRoot "$packName\$($framework.version)"
    $license = Get-ChildItem -LiteralPath $packPath -File | Where-Object { $_.Name -match '^LICENSE(\.TXT)?$' } | Select-Object -First 1
    if (-not $license) { throw "Runtime license missing: $packPath" }
    Copy-Item -LiteralPath $license.FullName -Destination (Join-Path $runtimeNotices "$($framework.name)-$($framework.version)-LICENSE.txt")
    $thirdParty = Join-Path $packPath 'THIRD-PARTY-NOTICES.TXT'
    if (Test-Path -LiteralPath $thirdParty) { Copy-Item -LiteralPath $thirdParty -Destination (Join-Path $runtimeNotices "$($framework.name)-$($framework.version)-THIRD-PARTY-NOTICES.txt") }
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $packageRoot
$scriptingGuidance = Join-Path $packageRoot 'docs'
New-Item -ItemType Directory -Path $scriptingGuidance -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\scripting.md') -Destination $scriptingGuidance -Force
$nativeGuidance = Join-Path $packageRoot 'trainers\NativeHelpers'
New-Item -ItemType Directory -Path $nativeGuidance -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\NativeHelpers\README.md') -Destination $nativeGuidance -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\Examples') -Destination (Join-Path $packageRoot 'trainers') -Recurse -Force
$hitmanExample = Join-Path $packageRoot 'trainers\HitmanWoA'
New-Item -ItemType Directory -Path $hitmanExample -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\HitmanWoA\Hitman-WoA.trainer.zip'), (Join-Path $projectRoot 'trainers\HitmanWoA\README.md') -Destination $hitmanExample -Force
$yomiExample = Join-Path $packageRoot 'trainers\YomiHustle'
[IO.Directory]::CreateDirectory($yomiExample) | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\YomiHustle\Yomi-Hustle.trainer.zip'), (Join-Path $projectRoot 'trainers\YomiHustle\README.md') -Destination $yomiExample -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'CHANGELOG.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'RELEASE-AUDIT.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'ARTIFACT-REVIEW.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'notices') -Destination $packageRoot -Recurse -Force
if (-not $SkipLauncher) {
    & (Join-Path $projectRoot 'scripts\package-portable-resources.ps1') -ProjectRoot $projectRoot -PackageRoot $packageRoot -LauncherBuild $launcherBuild -LauncherHost $launcherHost -Configuration $Configuration
}
# Retain the older command-line builder alongside Maker, rebuilt against current shared services.
# The External CLI replaces the old machine-bound generated trainer ZIPs with local generation.
$btd6Guidance = Join-Path $packageRoot 'trainers\BloonsTD6'
New-Item -ItemType Directory -Path $btd6Guidance -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\BloonsTD6\README.md'), (Join-Path $projectRoot 'trainers\BloonsTD6\OfflineRecovery.md'), (Join-Path $projectRoot 'trainers\BloonsTD6\verified-inspection.json'), (Join-Path $projectRoot 'trainers\BloonsTD6\New-InspectionSpecification.ps1'), (Join-Path $projectRoot 'trainers\BloonsTD6\HelperRuntimeAcceptance.txt') -Destination $btd6Guidance -Force
$btd6Builder = Join-Path $btd6Guidance 'Builder'
Publish-Project 'trainers\BloonsTD6\Builder\BloonsTD6.Builder.csproj' 'win-x64' $btd6Builder
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\BloonsTD6\Builder\README.md'), (Join-Path $projectRoot 'trainers\BloonsTD6\Builder\CHANGELOG.md') -Destination $btd6Builder -Force
$externalGuidance = Join-Path $btd6Guidance 'External'
New-Item -ItemType Directory -Path $externalGuidance -Force | Out-Null
Publish-Project 'trainers\BloonsTD6\External\BloonsTD6.External.csproj' 'win-x64' $externalGuidance
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\BloonsTD6\External\README.md'), (Join-Path $projectRoot 'trainers\BloonsTD6\External\New-ExternalSpecification.ps1') -Destination $externalGuidance -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\BloonsTD6\External\Scripts') -Destination $externalGuidance -Recurse -Force
$externalAnalysis = Join-Path $externalGuidance 'Analysis'
New-Item -ItemType Directory -Path $externalAnalysis -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers\BloonsTD6\External\Analysis\README.md') -Destination $externalAnalysis -Force
if (-not $SkipZip) {
    $zipPath = Join-Path $projectRoot 'artifacts\TrainerStudio-win-x64.zip'
    Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $zipPath -Force -CompressionLevel Optimal
    Get-FileHash -LiteralPath $zipPath -Algorithm SHA256 | Format-List
}
Write-Output "Classic Maker: $(Join-Path $packageRoot 'TrainerStudio.exe')"
if (-not $SkipLauncher) { Write-Output "Electron Maker: $(Join-Path $packageRoot 'Trainer Maker.exe')" }
if (-not $SkipLauncher) { Write-Output "Trainer Launcher: $(Join-Path $packageRoot 'launcher\Trainer Launcher.exe')" }
