[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration='Release',[string]$SourceRuntime,[string]$Destination)
$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$artifactsRoot=Join-Path $projectRoot 'artifacts'
$sourceRoot=[IO.Path]::GetFullPath($(if($SourceRuntime){$SourceRuntime}else{Join-Path $artifactsRoot 'current'}))
$runtimeRoot=[IO.Path]::GetFullPath($(if($Destination){$Destination}else{Join-Path $artifactsRoot 'rust-runtime-native'}))
$prefix=$artifactsRoot.TrimEnd('\','/')+'\'
function Assert-Owned([string]$Path){
    $resolved=[IO.Path]::GetFullPath($Path)
    if(-not $resolved.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or $resolved.Equals($sourceRoot,[StringComparison]::OrdinalIgnoreCase) -or $resolved.StartsWith($sourceRoot.TrimEnd('\','/')+'\',[StringComparison]::OrdinalIgnoreCase) -or $sourceRoot.StartsWith($resolved.TrimEnd('\','/')+'\',[StringComparison]::OrdinalIgnoreCase)){throw "Runtime output must be separate from the source package and stay within artifacts: $resolved"}
    for($parent=$resolved;$parent;$parent=[IO.Path]::GetDirectoryName($parent)){if(Test-Path -LiteralPath $parent){if(((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw "Runtime paths cannot traverse links: $parent"}}}
    return $resolved
}
function Copy-Tree([string]$Source,[string]$Target){
    if(-not(Test-Path -LiteralPath $Source -PathType Container)){throw "Required runtime folder missing: $Source"}
    New-Item -ItemType Directory -Path $Target -Force|Out-Null
    foreach($file in Get-ChildItem -LiteralPath $Source -Recurse -Force){if(($file.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw "Runtime copying cannot follow links: $($file.FullName)"};if($file.PSIsContainer){continue};$path=Join-Path $Target ([IO.Path]::GetRelativePath($Source,$file.FullName));New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($path)) -Force|Out-Null;Copy-Item -LiteralPath $file.FullName -Destination $path -Force}
}
function Publish-Interop([string]$Name,[string]$Architecture,[string]$Target){
    $project=Join-Path $projectRoot ("rust\compat\TrainerStudio.{0}Bridge\TrainerStudio.{0}Bridge.csproj" -f $Name)
    & dotnet publish $project -c $Configuration -r "win-$Architecture" --self-contained true -p:PlatformTarget=$Architecture -p:PublishSingleFile=false -o $Target --nologo -v:minimal
    if($LASTEXITCODE -ne 0){throw "CLR integration publication failed: $Name ($Architecture)"}
}
function Write-Components([string]$Directory,[string[]]$Names){
    $files=@(foreach($name in $Names){$file=Get-Item -LiteralPath (Join-Path $Directory $name);[ordered]@{relativePath=$name;sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash;size=$file.Length}})
    [IO.File]::WriteAllText((Join-Path $Directory 'components.json'),([ordered]@{schemaVersion=1;backend='rust-native-v1';files=$files}|ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
}
function Build-Provider([string]$Name,[string]$Target,[string]$NativeLibrary){
    $project=Join-Path $projectRoot "trainers\HelperRuntime\$Name\TrainerStudio.HelperRuntime.$Name.csproj"
    & dotnet build $project -c ("RustNative"+$Configuration) -p:RustNativeRuntime=true -o $Target --nologo -v:minimal
    if($LASTEXITCODE -ne 0){throw "Managed target integration build failed: $Name"}
    Copy-Item -LiteralPath $NativeLibrary -Destination (Join-Path $Target 'studio_managed_target.dll') -Force
}
$runtimeRoot=Assert-Owned $runtimeRoot
$stage=Assert-Owned (Join-Path $artifactsRoot ('.rust-native-stage-'+[guid]::NewGuid().ToString('N')))
New-Item -ItemType Directory -Path $stage|Out-Null
$mode=$Configuration.ToLowerInvariant()
$cargoArgs=@('build','--manifest-path',(Join-Path $projectRoot 'rust\Cargo.toml'),'--locked','--workspace')
if($Configuration -eq 'Release'){$cargoArgs+='--release'}
& cargo @cargoArgs
if($LASTEXITCODE -ne 0){throw 'Native runtime build failed.'}
$target=Join-Path $projectRoot "rust\target\$mode"
$nativeX64=Join-Path $target 'studio_managed_target.dll'
$crossArgs=@('build','--manifest-path',(Join-Path $projectRoot 'rust\Cargo.toml'),'--locked','--target','i686-pc-windows-msvc','-p','studio-managed-target')
if($Configuration -eq 'Release'){$crossArgs+='--release'}
& cargo @crossArgs
if($LASTEXITCODE -ne 0){throw 'Native x86 managed target build failed.'}
$nativeX86=Join-Path $projectRoot "rust\target\i686-pc-windows-msvc\$mode\studio_managed_target.dll"
foreach($name in @('trainer-studio-service.exe','trainer-studio-runtime-worker.exe','studio_runtime.dll','trainer-studio-helper.exe','trainer-studio-planner.exe','trainer-studio-discovery.exe')){Copy-Item -LiteralPath (Join-Path $target $name) -Destination $stage}
Publish-Interop 'Compiler' 'x64' (Join-Path $stage 'compiler')
Publish-Interop 'Semantic' 'x64' (Join-Path $stage 'semantic')
Publish-Interop 'Semantic' 'x86' (Join-Path $stage 'semantic-x86')
foreach($directory in @('helper-runtime','adapter-resources','notices')){Copy-Tree (Join-Path $sourceRoot $directory) (Join-Path $stage $directory)}
foreach($provider in @('Barotrauma','UnityIl2Cpp','ClrFramework')){
    $native=if($provider -eq 'ClrFramework'){$nativeX86}else{$nativeX64}
    Build-Provider $provider (Join-Path $stage "helper-runtime\providers\$provider") $native
}
$mono=Join-Path $stage 'helper-runtime\attach\UnityMono'
& (Join-Path $projectRoot 'scripts\Prepare-MonoRuntimeAttach.ps1') -Destination $mono -Configuration ("RustNative"+$Configuration) -RustNativeRuntime -RustNativeX64 $nativeX64 -RustNativeX86 $nativeX86
foreach($component in @(@('NativeGame','studio_native_game_target.dll','TrainerStudio.NativeGameRuntime.dll'),@('UnityIl2Cpp','studio_il2cpp_target.dll','TrainerStudio.Il2CppRuntime.Native.dll'))){
    $componentRoot=Join-Path $stage ("helper-runtime\attach\"+$component[0])
    Copy-Item -LiteralPath (Join-Path $target $component[1]) -Destination (Join-Path $componentRoot $component[2]) -Force
    Write-Components $componentRoot @($component[2])
}
Copy-Item -LiteralPath (Join-Path $sourceRoot 'THIRD-PARTY-NOTICES.md') -Destination $stage
$portable=Join-Path $stage 'builder-resources\portable'
$player=Assert-Owned (Join-Path $artifactsRoot ('.rust-player-stage-'+[guid]::NewGuid().ToString('N')))
New-Item -ItemType Directory -Path $portable -Force|Out-Null
New-Item -ItemType Directory -Path $player|Out-Null
foreach($file in Get-ChildItem -LiteralPath $stage -File){Copy-Item -LiteralPath $file.FullName -Destination $player}
foreach($directory in @('compiler','semantic','semantic-x86','helper-runtime','adapter-resources','notices')){Copy-Tree (Join-Path $stage $directory) (Join-Path $player $directory)}
Copy-Item -LiteralPath (Join-Path $target 'trainer-studio.exe') -Destination $player
Copy-Item -LiteralPath (Join-Path $target 'trainer-studio-portable.exe') -Destination (Join-Path $portable 'PortableLauncher.exe')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive=Join-Path $portable 'player-runtime.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($player,$archive,[IO.Compression.CompressionLevel]::Optimal,$false)
$template=[ordered]@{schemaVersion=1;backend='rust-native';stubSha256=(Get-FileHash -LiteralPath (Join-Path $portable 'PortableLauncher.exe') -Algorithm SHA256).Hash;runtimeSha256=(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash}
[IO.File]::WriteAllText((Join-Path $portable 'template.json'),($template|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
$symbols=Join-Path $portable 'symbols'
New-Item -ItemType Directory -Path $symbols -Force|Out-Null
foreach($name in @('trainer_studio.pdb','trainer_studio_service.pdb','trainer_studio_portable.pdb','trainer_studio_runtime_worker.pdb','trainer_studio_helper.pdb','trainer_studio_planner.pdb','trainer_studio_discovery.pdb','studio_runtime.pdb','studio_managed_target.pdb','studio_native_game_target.pdb','studio_il2cpp_target.pdb')){if(Test-Path -LiteralPath (Join-Path $target $name)){Copy-Item -LiteralPath (Join-Path $target $name) -Destination $symbols}}
$x86Symbols=Join-Path ([IO.Path]::GetDirectoryName($nativeX86)) 'studio_managed_target.pdb'
if(Test-Path -LiteralPath $x86Symbols){New-Item -ItemType Directory -Path (Join-Path $symbols 'x86') -Force|Out-Null;Copy-Item -LiteralPath $x86Symbols -Destination (Join-Path $symbols 'x86')}
foreach($crate in Get-ChildItem -LiteralPath (Join-Path $projectRoot 'rust\crates') -Directory){Copy-Tree $crate.FullName (Join-Path $symbols "source\rust\crates\$($crate.Name)")}
foreach($name in @('Cargo.toml','Cargo.lock')){Copy-Item -LiteralPath (Join-Path $projectRoot "rust\$name") -Destination (Join-Path $symbols 'source\rust')}
Copy-Item -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Destination (Join-Path $symbols 'source')
foreach($sourceRootEntry in @('rust\compat','src\TrainerStudio.Core','src\TrainerStudio.HelperRuntime','trainers\HelperRuntime')){
    $sourceFolder=Join-Path $projectRoot $sourceRootEntry
    foreach($file in Get-ChildItem -LiteralPath $sourceFolder -Recurse -File){
        if($file.FullName -match '\\(bin|obj|target)\\' -or $file.Extension -notin @('.cs','.csproj','.props','.targets','.c','.cpp','.h','.ps1','.md')){continue}
        if(($file.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw "Source symbols cannot follow links: $($file.FullName)"}
        $destination=Join-Path $symbols ('source\'+[IO.Path]::GetRelativePath($projectRoot,$file.FullName))
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force|Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
}
$inventory=@(Get-ChildItem -LiteralPath $stage -File|ForEach-Object{[ordered]@{path=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}})
[IO.File]::WriteAllText((Join-Path $stage 'rust-runtime-build.json'),([ordered]@{schemaVersion=2;backend='rust-native';preparedUtc=[DateTime]::UtcNow.ToString('O');files=$inventory;portable=$template}|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
# Check final absolute destinations before moving; preserve the previous build.
$stage=Assert-Owned $stage
$backup=$null
if(Test-Path -LiteralPath $runtimeRoot){$backup=Assert-Owned (Join-Path $artifactsRoot ('.rust-runtime-previous-'+[guid]::NewGuid().ToString('N')));[IO.Directory]::Move($runtimeRoot,$backup)}
try{[IO.Directory]::Move($stage,$runtimeRoot)}catch{if($backup -and -not(Test-Path -LiteralPath $runtimeRoot)){[IO.Directory]::Move($backup,$runtimeRoot)};throw}
Write-Output "Native Rust runtime ready: $runtimeRoot"
Write-Output "Portable runtime staged at: $player"
if($backup){Write-Output "Previous runtime preserved: $backup"}
