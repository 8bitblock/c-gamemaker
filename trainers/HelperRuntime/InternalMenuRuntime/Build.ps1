[CmdletBinding()]
param([string]$OutputDirectory, [switch]$Test, [switch]$TestBackground, [switch]$TestOpenGLMemory, [switch]$TestGlacierMemory)
$ErrorActionPreference = 'Stop'
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot '../../../.cache/internal-menu-runtime' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
$build = Join-Path $output 'obj'
$fixture = if ($Test -or $TestBackground -or $TestOpenGLMemory -or $TestGlacierMemory) { 'ON' } else { 'OFF' }
& cmake -S $PSScriptRoot -B $build -G 'Visual Studio 17 2022' -A x64 "-DINTERNAL_MENU_FIXTURE=$fixture" "-DCMAKE_RUNTIME_OUTPUT_DIRECTORY_RELEASE=$output"
if ($LASTEXITCODE) { throw 'Could not configure the internal menu runtime build.' }
& cmake --build $build --config Release
if ($LASTEXITCODE) { throw 'Could not build the internal menu runtime.' }
$runtime = Join-Path $output 'TrainerStudio.InternalMenu.dll'
if ($Test -or $TestBackground -or $TestOpenGLMemory -or $TestGlacierMemory) {
    $fixtureTarget = if ($TestGlacierMemory) { '--glacier-memory' } elseif ($TestOpenGLMemory) { '--opengl-memory' } elseif ($TestBackground) { '--background' } else { $runtime }
    & (Join-Path $output 'MenuFixture.exe') $fixtureTarget
    if ($LASTEXITCODE) { throw 'The internal menu graphics fixture failed.' }
}
Write-Output $runtime
