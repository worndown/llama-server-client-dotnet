[CmdletBinding()]
param(
    [string] $RepositoryRoot = (Join-Path $PSScriptRoot '../..'),
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    # Workflows pass their already-built DLL to preserve release version properties.
    [string] $LibraryPath,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$artifactRoot = Join-Path $RepositoryRoot 'artifacts/docs-validation/generated'
$documents = @{}
$examples = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)

function Read-Markdown([string] $Path) {
    if ($documents.ContainsKey($Path)) { return $documents[$Path] }
    $lines = [IO.File]::ReadAllLines($Path)
    $prose = [System.Collections.Generic.List[string]]::new()
    $blocks = [System.Collections.Generic.List[object]]::new()
    $anchors = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $fence = $null
    $language = ''
    $code = [System.Collections.Generic.List[string]]::new()
    $identifier = $null
    $setup = $null
    $previous = ''
    $startLine = 0
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        if ($null -ne $fence) {
            if ($line -match ('^\s{0,3}' + [regex]::Escape($fence.Substring(0, 1)) + '{' + $fence.Length + ',}\s*$')) {
                if ($language -in @('csharp', 'cs', 'c#')) {
                    $blocks.Add([pscustomobject]@{
                        Id = $identifier; Setup = $setup; Path = $Path
                        Line = $startLine; Code = ($code -join "`n") + "`n"
                    })
                }
                $fence = $null
                $previous = ''
            }
            else { $code.Add($line) }
            continue
        }
        if ($line -match '^\s{0,3}(?<fence>`{3,}|~{3,})\s*(?<language>\S*)\s*$') {
            $fence = $Matches.fence
            $language = $Matches.language.ToLowerInvariant()
            $code.Clear()
            $startLine = $i + 2
            $identifier = $null
            $setup = $null
            if ($language -in @('csharp', 'cs', 'c#')) {
                if ($previous -cnotmatch '^<!-- example: (?<id>[a-z0-9]+(?:-[a-z0-9]+)*)(?: setup: (?<setup>[a-z0-9]+(?:-[a-z0-9]+)*))? -->$') {
                    throw "${Path}:$($i + 1): C# fence needs a stable example comment immediately before it."
                }
                $identifier = $Matches.id
                if ($Matches.ContainsKey('setup')) { $setup = $Matches.setup }
            }
            continue
        }
        $prose.Add($line)
        if ($line -match '^\s{0,3}#{1,6}\s+(?<heading>.+?)(?:\s+#+)?\s*$') {
            $heading = $Matches.heading -replace '<[^>]*>', ''
            $slug = ($heading.ToLowerInvariant() -replace '[^\p{L}\p{M}\p{N}_\-\s]', '') -replace '\s', '-'
            $anchor = $slug
            $suffix = 0
            while (!$anchors.Add($anchor)) { $suffix++; $anchor = "$slug-$suffix" }
        }
        if (![string]::IsNullOrWhiteSpace($line)) { $previous = $line.Trim() }
    }
    if ($null -ne $fence) { throw "${Path}: unclosed Markdown fence." }
    $body = $prose -join "`n"
    $declarations = @([regex]::Matches($body, '<!--\s*example:'))
    if ($declarations.Count -ne $blocks.Count) { throw "${Path}: orphaned or malformed example comment." }
    $packages = @([regex]::Matches($body, '<!-- package: (?<name>[A-Za-z0-9_.-]+)@(?<version>[0-9][A-Za-z0-9_.-]*) -->') | ForEach-Object {
        [pscustomobject]@{ Name = $_.Groups['name'].Value; Version = $_.Groups['version'].Value }
    })
    foreach ($package in $packages) {
        $command = "dotnet add package $($package.Name) --version $($package.Version)"
        if (![IO.File]::ReadAllText($Path).Contains($command)) {
            throw "${Path}: declared package requires its visible installation command: $command"
        }
    }
    $document = [pscustomobject]@{
        Path = $Path; Lines = $lines; Prose = $body; Blocks = $blocks
        Anchors = $anchors; Packages = $packages
    }
    $documents[$Path] = $document
    return $document
}

function Test-RelativeLink([string] $Source, [string] $Target) {
    $Target = $Target.Trim('<', '>')
    if ($Target -match '^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|//)') { return }
    $parts = $Target.Split('#', 2)
    $file = [Uri]::UnescapeDataString($parts[0])
    $path = if ($file.Length -eq 0) { $Source } else {
        [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $Source) $file))
    }
    if (!(Test-Path -LiteralPath $path)) { throw "${Source}: broken relative link '$Target'." }
    if ($parts.Length -eq 2 -and $parts[1].Length -gt 0 -and [IO.Path]::GetExtension($path) -eq '.md') {
        $document = Read-Markdown $path
        $anchor = [Uri]::UnescapeDataString($parts[1])
        if (!$document.Anchors.Contains($anchor)) { throw "${Source}: missing heading anchor in '$Target'." }
    }
}

function Test-DocumentLinks($Document) {
    $prose = $Document.Prose -replace '<!--[\s\S]*?-->', '' -replace '(`+).*?\1', ''
    foreach ($link in [regex]::Matches($prose, '!?\[[^\]\r\n]+\]\((?<target><[^>]+>|[^\s)]+)(?:\s+"[^"]*")?\)')) {
        Test-RelativeLink $Document.Path $link.Groups['target'].Value
    }
    $references = @{}
    foreach ($reference in [regex]::Matches($prose, '(?m)^\s{0,3}\[(?<id>[^\]]+)\]:\s*(?<target><[^>]+>|\S+)')) {
        $references[$reference.Groups['id'].Value] = $reference.Groups['target'].Value
        Test-RelativeLink $Document.Path $reference.Groups['target'].Value
    }
    foreach ($link in [regex]::Matches($prose, '\[(?<text>[^\]\r\n]+)\]\[(?<id>[^\]\r\n]*)\]')) {
        $id = if ($link.Groups['id'].Value) { $link.Groups['id'].Value } else { $link.Groups['text'].Value }
        if (!$references.ContainsKey($id)) { throw "$($Document.Path): missing link reference '$id'." }
    }
}

function Write-ExampleProject([string] $Id, [string] $Code, $Packages) {
    $directory = Join-Path $artifactRoot $Id
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $directory 'Program.cs'), $Code)
    $references = [System.Collections.Generic.List[string]]::new()
    # Direct DLL references do not carry NuGet dependencies transitively. Include the
    # library's own dependencies, plus only packages explicitly declared on this page.
    $dependencyVersions = @{}
    foreach ($dependency in $libraryProject.SelectNodes('/Project/ItemGroup/PackageReference')) {
        $dependencyVersions[$dependency.Include] = $dependency.Version
    }
    foreach ($package in $Packages) {
        if ($dependencyVersions.ContainsKey($package.Name) -and $dependencyVersions[$package.Name] -ne $package.Version) {
            throw "${Id}: conflicting package versions for $($package.Name)."
        }
        $dependencyVersions[$package.Name] = $package.Version
    }
    foreach ($name in ($dependencyVersions.Keys | Sort-Object)) {
        $references.Add('<PackageReference Include="' + [Security.SecurityElement]::Escape($name) +
            '" Version="' + [Security.SecurityElement]::Escape($dependencyVersions[$name]) + '" />')
    }
    $dll = [Security.SecurityElement]::Escape($LibraryPath)
    $project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>Documentation.$Id</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="LLamaServerClient"><HintPath>$dll</HintPath></Reference>
    $($references -join "`n    ")
  </ItemGroup>
</Project>
"@
    $path = Join-Path $directory "$Id.csproj"
    [IO.File]::WriteAllText($path, $project)
    return $path
}

function Invoke-DocsBuild([string] $Path) {
    $output = @(& dotnet build $Path --configuration $Configuration --nologo --verbosity quiet 2>&1)
    $code = $LASTEXITCODE
    [IO.File]::WriteAllText("$Path.build.log", ($output -join "`n"))
    return [pscustomobject]@{ ExitCode = $code; Output = $output -join "`n" }
}

$markdownPaths = @(& git -C $RepositoryRoot ls-files --cached --others --exclude-standard -- '*.md')
if ($LASTEXITCODE -ne 0) { throw 'Cannot discover repository Markdown files.' }
foreach ($relative in ($markdownPaths | Sort-Object -Unique)) {
    $document = Read-Markdown (Join-Path $RepositoryRoot $relative)
    Test-DocumentLinks $document
    foreach ($example in $document.Blocks) {
        if ($examples.ContainsKey($example.Id)) { throw "Duplicate example identifier '$($example.Id)'." }
        $examples.Add($example.Id, $example)
    }
}
if ($examples.Count -eq 0) { throw 'No C# documentation examples discovered.' }
foreach ($example in $examples.Values) {
    if ($example.Setup) {
        if (!$examples.ContainsKey($example.Setup)) { throw "$($example.Id): unknown setup '$($example.Setup)'." }
        $setup = $examples[$example.Setup]
        if ($setup.Path -ne $example.Path -or $setup.Setup) {
            throw "$($example.Id): setup must be one complete example on the same page."
        }
    }
}
$readme = Read-Markdown (Join-Path $RepositoryRoot 'README.md')
$wordCount = [regex]::Matches(($readme.Prose -replace '<!--[\s\S]*?-->', ''), '\S+').Count
if ($readme.Lines.Count -lt 30 -or $readme.Lines.Count -gt 35 -or $wordCount -lt 170 -or $wordCount -gt 230) {
    throw "README must have 30-35 lines and approximately 200 words (170-230); found $($readme.Lines.Count) lines, $wordCount words."
}

$libraryProjectPath = Join-Path $RepositoryRoot 'src/LLamaServerClient/LLamaServerClient.csproj'
[xml] $libraryProject = [IO.File]::ReadAllText($libraryProjectPath)
if (!$LibraryPath) {
    & dotnet build $libraryProjectPath --configuration $Configuration --nologo --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw 'Library build failed.' }
    $LibraryPath = Join-Path $RepositoryRoot "src/LLamaServerClient/bin/$Configuration/net10.0/LLamaServerClient.dll"
}
$LibraryPath = (Resolve-Path -LiteralPath $LibraryPath).Path
[IO.Directory]::CreateDirectory($artifactRoot) | Out-Null
$manifest = @(
    foreach ($example in ($examples.Values | Sort-Object Id)) {
        $code = $example.Code
        if ($example.Setup) { $code = $examples[$example.Setup].Code + "`n" + $code }
        $packages = $documents[$example.Path].Packages
        $project = Write-ExampleProject $example.Id $code $packages
        [pscustomobject]@{
            Id = $example.Id; Source = [IO.Path]::GetRelativePath($RepositoryRoot, $example.Path)
            Line = $example.Line; Setup = $example.Setup; Project = $project; Packages = $packages
        }
    }
)
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $artifactRoot 'manifest.json') -Encoding utf8
$solution = '<Solution>' + "`n" + (($manifest | ForEach-Object {
    '  <Project Path="' + [Security.SecurityElement]::Escape([IO.Path]::GetRelativePath($artifactRoot, $_.Project)) + '" />'
}) -join "`n") + "`n</Solution>"
$solutionPath = Join-Path $artifactRoot 'docs.slnx'
[IO.File]::WriteAllText($solutionPath, $solution)
$result = Invoke-DocsBuild $solutionPath
if ($result.ExitCode -ne 0) { throw "Documentation compilation failed:`n$($result.Output)" }
Write-Output "Validated $($markdownPaths.Count) Markdown files, $($examples.Count) C# programs, relative links and anchors; README: $wordCount words, $($readme.Lines.Count) lines."

if ($SelfTest) {
    $example = $examples['getting-started-chat']
    $cases = @(
        @{ Id = 'reject-missing-import'; Code = $example.Code.Replace("using LLamaServerClient.Server;`n", ''); Diagnostic = 'CS0246' },
        @{ Id = 'reject-undefined-variable'; Code = $example.Code + "`nConsole.WriteLine(undeclaredDocumentationValue);`n"; Diagnostic = 'CS0103' }
    )
    foreach ($case in $cases) {
        $fixture = Join-Path $artifactRoot "$($case.Id).md"
        [IO.File]::WriteAllText($fixture, "<!-- example: $($case.Id) -->`n" + '```csharp' + "`n" + $case.Code + '```' + "`n")
        $parsed = Read-Markdown $fixture
        $project = Write-ExampleProject $case.Id $parsed.Blocks[0].Code @()
        $result = Invoke-DocsBuild $project
        if ($result.ExitCode -eq 0 -or !$result.Output.Contains($case.Diagnostic)) {
            throw "Validator self-test '$($case.Id)' did not reject the expected error:`n$($result.Output)"
        }
        Write-Output "Self-test rejected $($case.Id) ($($case.Diagnostic))."
    }
    foreach ($target in @('__missing-docs-link__.md', 'README.md#__missing-heading__')) {
        $rejected = $false
        $fixture = Join-Path $artifactRoot 'reject-link.md'
        $relativeTarget = if ($target.StartsWith('README.md')) {
            [IO.Path]::GetRelativePath($artifactRoot, $readme.Path) + '#__missing-heading__'
        } else { $target }
        [IO.File]::WriteAllText($fixture, "[Broken]($relativeTarget)`n")
        $documents.Remove($fixture)
        try { Test-DocumentLinks (Read-Markdown $fixture) }
        catch { $rejected = $true }
        if (!$rejected) { throw "Validator self-test did not reject '$target'." }
    }
    Write-Output 'Self-test rejected a broken relative link and missing heading anchor.'
}
