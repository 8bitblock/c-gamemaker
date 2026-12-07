param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\..\..\artifacts\yomi-maker\YomiSession.exe')
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'YomiSession.csproj'
& dotnet build $project -c Release --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw "HUSTLE session companion compilation failed ($LASTEXITCODE)." }
$built = Join-Path $PSScriptRoot 'bin\Release\net48\YomiSession.exe'
$output = [IO.Path]::GetFullPath($OutputPath)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output)) | Out-Null
if (-not [IO.File]::Exists($output) -or -not [Collections.StructuralComparisons]::StructuralEqualityComparer.Equals([IO.File]::ReadAllBytes($built), [IO.File]::ReadAllBytes($output))) {
    $next = $output + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::Copy($built, $next)
        if ([IO.File]::Exists($output)) {
            [IO.File]::Replace($next, $output, $next + '.bak')
        } else {
            [IO.File]::Move($next, $output)
        }
    } finally {
        [IO.File]::Delete($next)
        [IO.File]::Delete($next + '.bak')
    }
}
Get-Item -LiteralPath $output
