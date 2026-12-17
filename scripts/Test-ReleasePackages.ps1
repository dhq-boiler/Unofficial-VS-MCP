#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string] $Tag
)

$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot '../src'
foreach ($project in 'VsMcp.Extension', 'VsMcp.Extension.VS2019') {
    $path = Join-Path $src "$project/$project.vsix"
    $archive = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('extension.vsixmanifest').Open())
        try { [xml] $manifest = $reader.ReadToEnd() }
        finally { $reader.Dispose() }

        $identity = $manifest.PackageManifest.Metadata.Identity
        [xml] $source = Get-Content (Join-Path $src "$project/source.extension.vsixmanifest") -Raw
        if ("v$($identity.Version)" -cne $Tag -or
            $identity.Id -cne $source.PackageManifest.Metadata.Identity.Id) {
            throw "$project identity or version mismatch for $Tag."
        }

        foreach ($name in 'VsMcp.Extension.dll', 'VsMcp.Shared.dll', 'StdioProxy/VsMcp.StdioProxy.exe',
                          'StdioProxy/VsMcp.StdioProxy.dll', 'UiaWorker/VsMcp.UiaWorker.exe') {
            if ($archive.GetEntry($name).Length -le 0) { throw "$project missing $name." }
        }
        Write-Host "$project $Tag verified"
    }
    finally { $archive.Dispose() }
}
