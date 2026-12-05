# MavLink.Net.CodeGen

<img src="https://dev.azure.com/xdevapps/MavLink.Net/_apis/git/repositories/CodeGenerator.Task/items?path=/src/Designer-mav-dark.png&versionDescriptor.versionType=commit&versionDescriptor.version=de171a197c0646ae70a9bb1db6a68b5105c93db6&api-version=7.0" alt="MavLink.Net.CodeGen" width="200" height="200" align="left">

Latest release: [![NuGet stable](https://img.shields.io/nuget/v/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Latest build: [![NuGet pre-release](https://img.shields.io/nuget/vpre/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Alpha builds: [Mavlink.Net feed](https://dev.azure.com/xdevapps/MavLink.Net/_artifacts/feed/Mavlink.Net/NuGet/MavLink.Net.CodeGen)
(NuGet source `https://pkgs.dev.azure.com/xdevapps/MavLink.Net/_packaging/Mavlink.Net/nuget/v3/index.json`)

Build status: [![Build status](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/MavLink.Net-CI?branchName=dev)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=159&branchName=dev)

Tests: [![PR validation](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/CodeGen-PR%20validation?branchName=master)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157&branchName=master) [![Tests](https://img.shields.io/azure-devops/tests/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157) [![Coverage](https://img.shields.io/azure-devops/coverage/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157)

Source [repo](https://dev.azure.com/xdevapps/MavLink.Net/_git/CodeGenerator.Task) · GitHub [mirror](https://github.com/jasells/Mavlink.Net.CodeGenerator)

The MSBuild task and NuGet package that generate [MavLink.Net](https://dev.azure.com/xdevapps/MavLink.Net/_git/MavLink.Net)
C# from MAVLink dialect XML. MavLink.Net's own dialect packages (core, PX4/Development, ArduPilot) are
generated with it, and so can your own dialects.

**Using the package:** see [src/MavLink.Net.CodeGen/README.md](src/MavLink.Net.CodeGen/README.md), which
is also the package's README. It lists the exact upstream commits each version bundles.

## Layout

| Path | Contents |
|---|---|
| `src/MavLink.Net.CodeGen` | The task (`netstandard2.0`), its `build/` props and targets, the package README and notices. |
| `tests/MavLink.Net.CodeGen.Tests` | Task tests. Cases that run the generator need Python 3 and are skipped without it. |
| `external/mavlink` | Submodule: upstream MAVLink XML, bundled as `message_definitions/v1.0`. |
| `external/pymavlink` | Submodule: the generator fork (`jasells/pymavlink`, branch `mavlink-net/split-layout`), bundled as `tools/pymavlink`. |
| `tools/Generate-Vectors.ps1` | Regenerates the golden test vectors from the two submodules. |
| `BuildInfo.txt` | Package name and release version for XDev.EasyVersion. |

## Building

```powershell
git clone --recurse-submodules <repo url>
dotnet build MavLink.Net.CodeGen.slnx      # also packs, into nupkg/
dotnet test --solution MavLink.Net.CodeGen.slnx
```

Every build packs the package into `nupkg/` at the repo root (git-ignored), so it can be used straight
away as a local folder feed. The package is packed from the submodules' checked-out commits, so
`git submodule update --init` must have run. Python 3 is needed only for the tests that run the generator.

## Versioning

`BuildInfo.txt` holds `[Release Version]`; CI computes the full version from it with XDev.EasyVersion
(build number and prerelease suffix) and passes it as `-p:Version=...`. Local builds are
`0.0.1-local`, set in `MavLink.Net.CodeGen.csproj` along with the rest of the package metadata. The package stays at `0.0.x` while it is proved in test runs, and goes to `1.0.0` when it
is released from the main branch with CI-CD. Bump rules are in `BuildInfo.txt`.

When bumping a submodule, update the "What this package bundles" table in the package README (a test
checks it) and regenerate the vectors.
