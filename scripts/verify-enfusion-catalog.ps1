# Queries only the parameterless catalog class in a Maker-generated, reimported helper.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Core,
    [Parameter(Mandatory)][string]$Helper,
    [Parameter(Mandatory)][string]$Executable
)

$ErrorActionPreference = 'Stop'
if ([Environment]::Version.Major -lt 10) { throw 'The generated helper requires PowerShell running on .NET 10 or later.' }

[void][Reflection.Assembly]::LoadFrom($Core)
$assembly = [Reflection.Assembly]::LoadFrom($Helper)
$catalogType = $assembly.GetType('ArmaReforgerCatalog', $true)
$catalog = [Activator]::CreateInstance($catalogType)
$entity = $catalog.FindTypes('IEntity', 0, 200) | Where-Object Name -CEQ 'IEntity' | Select-Object -First 1
$origin = $catalog.FindBindings('IEntity.GetOrigin', 0, 200) |
    Where-Object { $_.DeclaringType -ceq 'IEntity' -and $_.Name -ceq 'GetOrigin' } | Select-Object -First 1
if (!$entity -or !$origin) { throw 'The generated catalog did not find IEntity and its GetOrigin binding.' }
$playerId = $catalog.FindBindings('PlayerController.GetPlayerId', 0, 200) |
    Where-Object { $_.DeclaringType -ceq 'PlayerController' -and $_.Name -ceq 'GetPlayerId' } | Select-Object -First 1
if (!$playerId) { throw 'The generated catalog did not resolve the owner of PlayerController.GetPlayerId.' }
$first = $catalog.FindBindings('IEntity', 0, 2)
$second = $catalog.FindBindings('IEntity', 1, 1)
if ($first.Count -ne 2 -or $second.Count -ne 1 -or $first[1].RegistrationRva -ne $second[0].RegistrationRva) {
    throw 'Catalog search pagination returned inconsistent bindings.'
}

$resource = $assembly.GetManifestResourceStream('TrainerStudio.EnfusionNativeEvidence.json')
if (!$resource) { throw 'The imported helper has no embedded Enfusion evidence.' }
try {
    $document = [Text.Json.JsonDocument]::Parse($resource)
    try {
        $evidence = $document.RootElement
        $module = $evidence.GetProperty('module').GetString()
        $version = $evidence.GetProperty('version').GetString()
        $sha256 = $evidence.GetProperty('sha256').GetString()
        if ($module -ine [IO.Path]::GetFileName($Executable) -or
            $version -ne [Diagnostics.FileVersionInfo]::GetVersionInfo($Executable).ProductVersion) {
            throw 'The embedded module or version differs from the selected executable.'
        }
        if ($catalog.TypeCount -ne $evidence.GetProperty('types').GetArrayLength() -or
            $catalog.BindingCount -ne $evidence.GetProperty('bindings').GetArrayLength()) {
            throw 'The generated API and embedded evidence counts differ.'
        }
    }
    finally { $document.Dispose() }
}
finally { $resource.Dispose() }

function Test-PeName($Image, [int]$Rva, [string]$Name) {
    $length = $Name.Length + 1
    $bytes = $Image.GetSectionData($Rva).GetReader(0, $length).ReadBytes($length)
    if ([Text.Encoding]::ASCII.GetString($bytes) -cne ($Name + [char]0)) {
        throw "The catalog RVA for $Name does not point to its name in the selected executable."
    }
}

$file = [IO.File]::OpenRead($Executable)
try {
    $image = [Reflection.PortableExecutable.PEReader]::new($file)
    try {
        Test-PeName $image $entity.NameRva 'IEntity'
        Test-PeName $image $origin.NameRva 'GetOrigin'
        Test-PeName $image $playerId.NameRva 'GetPlayerId'
        $wrapperSection = $image.PEHeaders.SectionHeaders | Where-Object {
            $origin.WrapperRva -ge $_.VirtualAddress -and $origin.WrapperRva -lt ($_.VirtualAddress + $_.VirtualSize)
        }
        if (!$wrapperSection -or !($wrapperSection.SectionCharacteristics -band [Reflection.PortableExecutable.SectionCharacteristics]::MemExecute)) {
            throw 'The recovered GetOrigin wrapper is outside executable code.'
        }
    }
    finally { $image.Dispose() }
}
finally { $file.Dispose() }

[ordered]@{
    version = $version
    executableSha256 = $sha256
    typeCount = $catalog.TypeCount
    bindingCount = $catalog.BindingCount
    binding = "$($origin.DeclaringType).$($origin.Name)"
    wrapperRva = $origin.WrapperRva
    registrationRva = $origin.RegistrationRva
    playerIdBinding = "$($playerId.DeclaringType).$($playerId.Name)"
    playerIdWrapperRva = $playerId.WrapperRva
} | ConvertTo-Json -Compress
