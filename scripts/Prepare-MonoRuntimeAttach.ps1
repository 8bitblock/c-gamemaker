# Builds Trainer Studio's attached Unity Mono runtime: the native loader plus the managed entry and runtime
# it loads into the game's own Mono domain. No BepInEx or other loader is built or shipped.
param(
    [string]$Destination = (Join-Path $PSScriptRoot '../.cache/mono-runtime-attach'),
    [string]$Configuration = 'Release',
    [string]$JsonSourceArchive = (Join-Path $PSScriptRoot '../.cache/mono-json-source/Json130r3.zip'),
    [switch]$RustNativeRuntime,
    [string]$RustNativeX64,
    [string]$RustNativeX86
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destinationRoot = [IO.Path]::GetFullPath($Destination)
if ($RustNativeRuntime) {
    foreach ($path in @($RustNativeX64, $RustNativeX86)) {
        if (-not $path -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'Both native managed-target architectures are required for Rust Mono packaging.' }
    }
}
[IO.Directory]::CreateDirectory($destinationRoot) | Out-Null

# The official 13.0.3 release contains both the licensed source and the usual desktop DLL.
# A verified archive can be supplied or cached in advance for offline packaging.
$archive = [IO.Path]::GetFullPath($JsonSourceArchive)
$expected = '093C8BC046C435758C975EA6FE5D5C333EB23850859EB0D949E5F23AC26B6286'
if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($archive)) | Out-Null
    $download = $archive + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        Invoke-WebRequest -Uri 'https://github.com/JamesNK/Newtonsoft.Json/releases/download/13.0.3/Json130r3.zip' -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $expected) { throw 'Downloaded Json.NET 13.0.3 archive failed SHA-256 verification.' }
        try { [IO.File]::Move($download, $archive) } catch [IO.IOException] { if (![IO.File]::Exists($archive)) { throw } }
    } finally { if ([IO.File]::Exists($download)) { [IO.File]::Delete($download) } }
}
$scratchRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot '.cache/mono-profile-build'))
$scratch = Join-Path $scratchRoot ([guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($scratch) | Out-Null
try {
    # Windows PowerShell 5.1 loads neither assembly on its own.
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stream = [IO.File]::OpenRead($archive)
    try {
        if ((Get-FileHash -Algorithm SHA256 -InputStream $stream).Hash -ne $expected) { throw "Invalid Json.NET 13.0.3 source archive: $archive" }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
        try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $scratch) } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    $jsonSource = Join-Path $scratch 'Source/Src/Newtonsoft.Json'
    $profileProject = Join-Path $projectRoot 'trainers/HelperRuntime/UnityMonoProfile/TrainerStudio.HelperRuntime.UnityMonoProfile.csproj'
    $profileOutput = Join-Path $scratch 'profile'
    $runtimeProperty = "-p:RustNativeRuntime=$($RustNativeRuntime.IsPresent.ToString().ToLowerInvariant())"
    & dotnet build $profileProject -c $Configuration "-p:JsonSource=$jsonSource" $runtimeProperty -o $profileOutput -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw 'The stripped Unity Mono profile did not build.' }
    $profileDll = Join-Path $profileOutput 'TrainerStudio.HelperRuntime.dll'
    $managedProject = Join-Path $projectRoot 'trainers/HelperRuntime/UnityMonoAttach/TrainerStudio.HelperRuntime.UnityMonoAttach.csproj'
    $managedBuild = Join-Path $scratch 'entry'
    & dotnet build $managedProject -c $Configuration "-p:StrippedMonoRuntime=$profileDll" $runtimeProperty -o $managedBuild -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw 'The managed Mono runtime entry did not build.' }
    # The staged components are distributed with the pinned source's MIT license.
    Copy-Item -LiteralPath (Join-Path $scratch 'license.txt') -Destination (Join-Path $destinationRoot 'Newtonsoft.Json-LICENSE.txt') -Force
    foreach ($architecture in 'x64','x86') {
        $componentDir = if ($architecture -eq 'x64') { $destinationRoot } else { Join-Path $destinationRoot 'x86' }
        [IO.Directory]::CreateDirectory($componentDir) | Out-Null
        $nativeBuild = Join-Path $projectRoot ".cache/mono-runtime-native/$architecture"
        & (Join-Path $projectRoot 'trainers/HelperRuntime/UnityMonoNative/Build.ps1') -OutputDirectory $nativeBuild -Architecture $architecture
        $sources = [ordered]@{
            'TrainerStudio.MonoRuntime.Native.dll' = $nativeBuild
            'TrainerStudio.HelperRuntime.UnityMonoAttach.dll' = $managedBuild
            'TrainerStudio.HelperRuntime.dll' = $managedBuild
            'Newtonsoft.Json.dll' = $managedBuild
        }
        $files = @()
        foreach ($name in $sources.Keys) {
            Copy-Item -LiteralPath (Join-Path $sources[$name] $name) -Destination $componentDir -Force
            $file = Get-Item -LiteralPath (Join-Path $componentDir $name)
            $files += @{ relativePath=$name; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; size=$file.Length }
        }
        if ($RustNativeRuntime) {
            $nativeRuntime = if ($architecture -eq 'x64') { $RustNativeX64 } else { $RustNativeX86 }
            Copy-Item -LiteralPath $nativeRuntime -Destination (Join-Path $componentDir 'studio_managed_target.dll') -Force
            $file = Get-Item -LiteralPath (Join-Path $componentDir 'studio_managed_target.dll')
            $files += @{ relativePath=$file.Name; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; size=$file.Length }
        }
        @{ schemaVersion=1; files=$files } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $componentDir 'components.json') -Encoding utf8
    }
} finally {
    $cleanup = [IO.Path]::GetFullPath($scratch)
    if ([IO.Path]::GetDirectoryName($cleanup) -ne $scratchRoot) { throw 'Unexpected Mono profile build directory.' }
    Remove-Item -LiteralPath $cleanup -Recurse -Force
}
Write-Output "Mono attach support: $destinationRoot"
