param(
    [Parameter(Mandatory=$true)][string]$ExecutablePath,
    [Parameter(Mandatory=$true)][string]$OutputDirectory
)
$ErrorActionPreference='Stop'
$adapterSource=[IO.Path]::GetFullPath($PSScriptRoot)
$adapterOutput=[IO.Path]::GetFullPath($OutputDirectory)
$adapterBuild=Join-Path ([IO.Path]::GetTempPath()) ('btd6-adapter-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
try {
    & cmake -S $adapterSource -B $adapterBuild -G 'Visual Studio 17 2022' -A x64
    if($LASTEXITCODE -ne 0){throw 'Native adapter configuration failed.'}
    & cmake --build $adapterBuild --config Release
    if($LASTEXITCODE -ne 0){throw 'Native adapter compilation failed.'}
    & ctest --test-dir $adapterBuild -C Release --output-on-failure
    if($LASTEXITCODE -ne 0){throw 'Native adapter self-tests failed.'}
    & dotnet run --project (Join-Path $adapterSource 'Packager/BloonsTD6.Adapter.Packager.csproj') -c Release -- $ExecutablePath (Join-Path $adapterBuild 'Release/TrainerStudio.BloonsTD6.Adapter.dll') $adapterSource $adapterOutput
    if($LASTEXITCODE -ne 0){throw 'Native adapter packaging failed.'}
}
finally {
    $adapterResolved=[IO.Path]::GetFullPath($adapterBuild)
    $adapterTemp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if((Split-Path $adapterResolved -Parent) -eq $adapterTemp -and (Split-Path $adapterResolved -Leaf).StartsWith('btd6-adapter-') -and (Test-Path -LiteralPath $adapterResolved)) {
        Remove-Item -LiteralPath $adapterResolved -Recurse -Force
    }
}
