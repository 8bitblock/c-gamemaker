param([string]$Destination = (Join-Path $PSScriptRoot '../.cache/il2cpp-runtime-attach'))
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destinationRoot = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory($destinationRoot) | Out-Null
$nativeBuild = Join-Path $projectRoot '.cache/il2cpp-runtime-native'
& (Join-Path $projectRoot 'trainers/HelperRuntime/UnityIl2CppNative/Build.ps1') -OutputDirectory $nativeBuild
$name = 'TrainerStudio.Il2CppRuntime.Native.dll'
Copy-Item -LiteralPath (Join-Path $nativeBuild $name) -Destination $destinationRoot -Force
$file = Get-Item -LiteralPath (Join-Path $destinationRoot $name)
$files = @(@{ relativePath=$name; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; size=$file.Length })
@{ schemaVersion=1; files=$files } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $destinationRoot 'components.json') -Encoding utf8
Write-Output "IL2CPP attach support: $destinationRoot"
