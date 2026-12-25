param(
    [Parameter(Mandatory)]
    [string] $Tag,

    [Parameter(Mandatory)]
    [string] $DefaultBranch
)

$ErrorActionPreference = 'Stop'

if ($Tag -cnotmatch '^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "Invalid release tag '$Tag'. Expected vMAJOR.MINOR.PATCH without leading zeroes or suffixes."
}

$tagCommit = git rev-parse --verify "refs/tags/${Tag}^{commit}"
if ($LASTEXITCODE -ne 0) { throw "Cannot resolve release tag '$Tag'." }
$headCommit = git rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the checked-out commit.' }
if ($tagCommit -ne $headCommit) { throw 'The checked-out commit must match the release tag.' }

git merge-base --is-ancestor $tagCommit "refs/remotes/origin/$DefaultBranch"
if ($LASTEXITCODE -ne 0) {
    throw "Release tag '$Tag' must belong to the history of the default branch '$DefaultBranch'."
}

$version = $Tag.Substring(1)
if ($env:GITHUB_OUTPUT) {
    "version=$version" | Out-File -LiteralPath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "assembly-version=$version.0" | Out-File -LiteralPath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
Write-Output "Validated $Tag at $tagCommit; package version $version, DLL versions $version.0."
