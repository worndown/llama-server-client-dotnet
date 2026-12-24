param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory,

    [Parameter(Mandatory)]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "Invalid package version '$Version'."
}

$expectedDllVersion = "$Version.0"
$validationDirectory = [System.IO.Directory]::CreateTempSubdirectory('LLamaServerClient-package-')
try {
    foreach ($extension in @('nupkg', 'snupkg')) {
        $packagePath = Join-Path $PackageDirectory "LLamaServer.Client.$Version.$extension"
        $archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $packagePath).Path)
        try {
            $nuspecEntry = $archive.GetEntry('LLamaServer.Client.nuspec')
            if (!$nuspecEntry) { throw "Missing NuGet metadata in $packagePath." }
            $reader = [System.IO.StreamReader]::new($nuspecEntry.Open())
            try { [xml] $nuspec = $reader.ReadToEnd() }
            finally { $reader.Dispose() }
            if ($nuspec.package.metadata.id -cne 'LLamaServer.Client' -or $nuspec.package.metadata.version -cne $Version) {
                throw "Unexpected package ID or version in $packagePath."
            }

            $requiredEntries = if ($extension -eq 'nupkg') {
                @('lib/net10.0/LLamaServerClient.dll', 'lib/net10.0/LLamaServerClient.xml', 'LICENSE')
            }
            else {
                @('lib/net10.0/LLamaServerClient.pdb')
            }
            foreach ($entryName in $requiredEntries) {
                $entry = $archive.GetEntry($entryName)
                if (!$entry -or $entry.Length -eq 0) { throw "Missing or empty $entryName in $packagePath." }
            }

            if ($extension -eq 'nupkg') {
                $dllPath = Join-Path $validationDirectory.FullName 'LLamaServerClient.dll'
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('lib/net10.0/LLamaServerClient.dll'), $dllPath)
                $assemblyVersion = [System.Reflection.AssemblyName]::GetAssemblyName($dllPath).Version.ToString()
                $fileInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dllPath)
                $actualVersions = @{
                    AssemblyVersion = $assemblyVersion
                    FileVersion = $fileInfo.FileVersion
                    ProductVersion = $fileInfo.ProductVersion
                }
                foreach ($property in $actualVersions.Keys) {
                    if ($actualVersions[$property] -cne $expectedDllVersion) {
                        throw "$property is '$($actualVersions[$property])'; expected '$expectedDllVersion'."
                    }
                }
                Write-Output "Verified DLL assembly, file and product versions: $expectedDllVersion."
            }
            Write-Output "Verified $packagePath metadata and contents."
        }
        finally { $archive.Dispose() }
    }
}
finally {
    # This absolute directory was created above specifically for package validation.
    $validationDirectory.Delete($true)
}
