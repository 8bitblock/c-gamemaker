param([string]$Destination, [switch]$Test)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $Destination) { $Destination = Join-Path $projectRoot '.cache/native-game-runtime-attach' }
$destinationRoot = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory($destinationRoot) | Out-Null
$nativeBuild = Join-Path $projectRoot '.cache/native-game-runtime-build'
$buildOptions = @{ OutputDirectory = $nativeBuild }
if ($Test) { $buildOptions.TestTransport = $true; $buildOptions.TestGlacier = $true; $buildOptions.TestApex = $true; $buildOptions.TestEnfusion = $true; $buildOptions.TestDispatch = $true }
& (Join-Path $projectRoot 'trainers/HelperRuntime/NativeGameRuntime/Build.ps1') @buildOptions
if ($LASTEXITCODE -ne 0) { throw 'Native game runtime build failed.' }
$name = 'TrainerStudio.NativeGameRuntime.dll'
Copy-Item -LiteralPath (Join-Path $nativeBuild $name) -Destination $destinationRoot -Force
$file = Get-Item -LiteralPath (Join-Path $destinationRoot $name)
$files = @(@{ relativePath=$name; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; size=$file.Length })
$json = @{ schemaVersion=1; files=$files } | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText((Join-Path $destinationRoot 'components.json'), $json, (New-Object Text.UTF8Encoding $false))
Write-Output "Trainer Studio native game runtime: $destinationRoot"
