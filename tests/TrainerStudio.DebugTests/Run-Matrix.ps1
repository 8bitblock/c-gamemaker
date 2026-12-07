$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
Push-Location $projectRoot
try {
    function Invoke-Dotnet([string[]] $Arguments) {
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) { throw "dotnet failed: $($Arguments -join ' ')" }
    }
    $testProject = Join-Path $PSScriptRoot 'TrainerStudio.DebugTests.csproj'
    $fixtureProject = Join-Path $PSScriptRoot 'Fixture\Fixture.csproj'
    $source = Join-Path $PSScriptRoot 'Fixture\Program.cs'
    Invoke-Dotnet @('build', $testProject, '-v:q')
    $passed = [Collections.Generic.List[string]]::new()
    foreach ($architecture in @('x64', 'x86')) {
        $workerDir = Join-Path $PSScriptRoot "bin\workers\win-$architecture"
        Invoke-Dotnet @('publish', 'src/TrainerStudio.DebugWorker/TrainerStudio.DebugWorker.csproj', '-c', 'Debug', '-r', "win-$architecture", '--self-contained', 'false', '-o', $workerDir, '-v:q')
        $worker = Join-Path $workerDir 'TrainerStudio.DebugWorker.exe'
        foreach ($framework in @('net48', 'net8.0-windows', 'net9.0-windows', 'net10.0-windows')) {
            $fixtureDir = Join-Path $PSScriptRoot "bin\fixtures\$framework-$architecture"
            $symbolType = switch ($framework) { 'net9.0-windows' { 'portable' } 'net10.0-windows' { 'embedded' } default { 'full' } }
            $buildArguments = @('build', $fixtureProject, '-f', $framework, "-p:PlatformTarget=$architecture", "-p:DebugType=$symbolType", '-o', $fixtureDir, '-t:Rebuild', '-v:q')
            if ($framework -ne 'net48') { $buildArguments += @('-r', "win-$architecture", '--self-contained', 'false') }
            Invoke-Dotnet $buildArguments
            foreach ($mode in @('attach', 'launch')) {
                Write-Output "Testing $framework $architecture $symbolType $mode"
                Invoke-Dotnet @('run', '--no-build', '--project', $testProject, '--', $worker, (Join-Path $fixtureDir 'Fixture.exe'), $source, $mode)
                $passed.Add("$framework $architecture $symbolType $mode")
            }
        }
    }
    $passed | Set-Content (Join-Path $PSScriptRoot 'bin\matrix-passed.txt')
    Write-Output "$($passed.Count) debugger configurations passed."
}
finally { Pop-Location }
