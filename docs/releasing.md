# Package and release the library

Create packages locally for verification, then publish a new version by pushing
a version tag or manually running the publish workflow for an existing tag.
Run the [contributor checks](contributing.md#run-offline-checks)
first. The package identity is `LLamaServer.Client`; public namespaces remain
`LLamaServerClient` and its subnamespaces.

## Package locally

From the repository root:

```powershell
dotnet pack src/LLamaServerClient/LLamaServerClient.csproj --configuration Release --output artifacts/packages
```

The project defaults to `1.0.0` and produces `.nupkg` and `.snupkg` files. The
package contains the DLL, XML documentation, and GPL v3 license; the symbol package
contains debugging symbols. Packing locally does not publish anything.

## Verify a versioned package

Release tags must match `vMAJOR.MINOR.PATCH`, without leading zeroes, prerelease
suffixes, or build metadata. These commands reproduce packaging for `v1.2.3`;
use a fresh output directory for each verification:

```powershell
dotnet pack src/LLamaServerClient/LLamaServerClient.csproj --configuration Release --output artifacts/packages/1.2.3 `
    -p:ContinuousIntegrationBuild=true -p:Version=1.2.3 `
    -p:AssemblyVersion=1.2.3.0 -p:FileVersion=1.2.3.0 `
    -p:InformationalVersion=1.2.3.0 -p:IncludeSourceRevisionInInformationalVersion=false
pwsh -File .github/scripts/verify-release-packages.ps1 -PackageDirectory artifacts/packages/1.2.3 -Version 1.2.3
```

[publish.yml](../.github/workflows/publish.yml) applies the same version properties
to both build and pack. It verifies package identity, version, required contents,
and the DLL's assembly, file, and product versions before publishing. Tag validation
also requires the tagged commit to be the checked-out commit and belong to the
default branch's history, currently `master`.

## Configure trusted publishing

Before first publication, configure
[NuGet trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)
on the publishing account with GitHub owner `worndown`, repository
`llama-server-client-dotnet`, workflow filename `publish.yml`, and an empty
environment field. Scope the policy to `LLamaServer.Client` and permit initial
publication and subsequent versions.

Add repository Actions variable `NUGET_USER` with that account's NuGet username.
`NuGet/login` obtains a short-lived key through OIDC. Only the publishing job has
`id-token: write`; other jobs have `contents: read`. Actions are pinned to immutable
commit SHAs. The publishing job downloads the verified package artifacts rather
than rebuilding them.

## Push a new version tag

Merge the release commit into the default branch, then create and push a fresh
tag from that commit. Substitute the intended new version:

```powershell
git switch master
git pull --ff-only
git tag v1.2.3
git push origin v1.2.3
```

Tag validation runs before the three-platform Release build, documentation
validation, and unit-test matrix. Linux packs and verifies the artifacts. Publishing
waits for all matrix jobs to pass. The workflows exclude process-fixture execution
and live integration tests; run applicable local acceptance separately.

## Run the publish workflow manually

The workflow with `workflow_dispatch` must be on the default branch before
GitHub shows the **Run workflow** button. Open **Actions**, select **Publish NuGet**,
and choose **Run workflow**. Select the default branch (`master`) and enter the
package version without the `v` prefix, for example `1.2.3`.

The corresponding tag (`v1.2.3`) must already exist on GitHub. Manual runs check
out that tag for both validation and the test matrix, regardless of the branch
selected in the form. They apply the same tag format, default-branch ancestry,
tests, and package verification as tag pushes.

## Retry and protect releases

Watch **Publish NuGet** and confirm both package and symbols reach NuGet.org.
For transient failures, use **Re-run failed jobs** on the same tagged run. Both
explicit package pushes use `--skip-duplicate`, allowing a retry to finish missing
symbols. NuGet versions are immutable: changed contents require a new version
and tag. Do not move or recreate a published tag.

Require the CI checks `Unit tests (ubuntu-latest)`, `Unit tests (windows-latest)`,
and `Unit tests (macos-latest)` on the default branch. Protect `v*` tags against
updates and deletion with a GitHub tag ruleset. The workflows do not create
GitHub Releases or release notes.

[README](../README.md) · [Contributing](contributing.md) · [CI workflow](../.github/workflows/ci.yml) · [Package verification](../.github/scripts/verify-release-packages.ps1)
