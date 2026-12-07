param([string]$Destination = (Join-Path $PSScriptRoot '../.cache/clr-runtime-attach'), [string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destinationRoot = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory($destinationRoot) | Out-Null
$nativeBuild = Join-Path $projectRoot '.cache/clr-attach-native-build'
& (Join-Path $projectRoot 'trainers/HelperRuntime/ClrFrameworkAttachNative/Build.ps1') -OutputDirectory $nativeBuild
& dotnet build (Join-Path $projectRoot 'src/TrainerStudio.ClrAttach.Bootstrap/TrainerStudio.ClrAttach.Bootstrap.csproj') -c $Configuration -v:minimal
if ($LASTEXITCODE -ne 0) { throw 'CLR attachment bootstrap compilation failed.' }
$bootstrap = Join-Path $projectRoot "src/TrainerStudio.ClrAttach.Bootstrap/bin/$Configuration/net48/TrainerStudio.ClrAttach.Bootstrap.dll"
Copy-Item -LiteralPath $bootstrap -Destination $destinationRoot -Force
foreach ($name in @('TrainerStudio.ClrAttach.exe', 'TrainerStudio.ClrAttach.Native.dll')) {
    Copy-Item -LiteralPath (Join-Path $nativeBuild $name) -Destination $destinationRoot -Force
}
$files = foreach ($name in @('TrainerStudio.ClrAttach.Bootstrap.dll', 'TrainerStudio.ClrAttach.exe', 'TrainerStudio.ClrAttach.Native.dll')) {
    $file = Get-Item -LiteralPath (Join-Path $destinationRoot $name)
    @{ relativePath=$name; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; size=$file.Length }
}
@{ schemaVersion=1; files=@($files) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $destinationRoot 'components.json') -Encoding utf8
Write-Output "CLR attach support: $destinationRoot"
