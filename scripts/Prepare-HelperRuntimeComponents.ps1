param([string]$Destination = (Join-Path $PSScriptRoot '../.cache/helper-runtime-components'), [switch]$BuildProviders, [string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$Destination = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory($Destination) | Out-Null
$components = @(
    @{ Name='il2cpp-791'; File='bepinex-il2cpp-791.zip'; Url='https://builds.bepinex.dev/projects/bepinex_be/791/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.791%2Bb782da4.zip'; Sha256='BB1C510909B69522733791F3A0817A487379A52DA6468A492F1C9C19B3EC6F9A' },
    @{ Name='unity-libs-6000.3.23/libraries'; File='unity-libs-6000.3.23/6000.3.23.zip'; Url='https://unity.bepinex.dev/libraries/6000.3.23.zip'; Sha256='7FD81244413F3B15281A30AD1E3C28F6EF1FB9C879581111A9E46BAE8A2F5CCF' }
)
foreach ($component in $components) {
    $archive = Join-Path $Destination $component.File
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($archive)) | Out-Null
    if (!(Test-Path -LiteralPath $archive)) { Invoke-WebRequest $component.Url -OutFile $archive }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $component.Sha256) { throw "Pinned component hash mismatch: $($component.Name)" }
    $expanded = Join-Path $Destination $component.Name
    if (!(Test-Path -LiteralPath $expanded)) { Expand-Archive -LiteralPath $archive -DestinationPath $expanded }
    $expanded = [IO.Path]::GetFullPath($expanded)
    if ((Get-Item -LiteralPath $expanded).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Pinned component uses a directory link: $($component.Name)" }
    $expectedFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $target = [IO.Path]::GetFullPath((Join-Path $expanded $entry.FullName))
            if (!$target.StartsWith($expanded.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'A pinned component entry escapes its folder.' }
            $expectedFiles.Add($target) | Out-Null
            $contents = $entry.Open()
            try { $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($contents)) }
            finally { $contents.Dispose() }
            if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $expectedHash) { throw "Expanded pinned component changed: $target" }
        }
    }
    finally { $zip.Dispose() }
    foreach ($entry in Get-ChildItem -LiteralPath $expanded -Recurse -Force) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Pinned component uses a file link: $($entry.FullName)" }
        if (!$entry.PSIsContainer -and !$expectedFiles.Contains($entry.FullName)) { throw "Unexpected file in pinned component: $($entry.FullName)" }
    }
}
$components | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $Destination 'components.json') -Encoding utf8
if ($BuildProviders) {
    # Unity Mono helpers use the attached runtime from Prepare-MonoRuntimeAttach.ps1, which needs no loader.
    foreach ($provider in @('UnityIl2Cpp','Barotrauma','ClrFramework')) {
        dotnet build (Join-Path $PSScriptRoot "../trainers/HelperRuntime/$provider/TrainerStudio.HelperRuntime.$provider.csproj") -c $Configuration "-p:HelperRuntimeComponents=$Destination" -v:q
        if ($LASTEXITCODE -ne 0) { throw "Could not build helper runtime provider $provider" }
    }
}
