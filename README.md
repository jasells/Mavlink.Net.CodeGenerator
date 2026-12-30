# MavLink.Net.CodeGen

<img src="https://dev.azure.com/xdevapps/MavLink.Net/_apis/git/repositories/CodeGenerator.Task/items?path=/src/Designer-mav-dark.png&versionDescriptor.versionType=commit&versionDescriptor.version=de171a197c0646ae70a9bb1db6a68b5105c93db6&api-version=7.0" alt="MavLink.Net.CodeGen" width="200" height="200" align="left">

Latest release: [![NuGet stable](https://img.shields.io/nuget/v/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Latest build: [![NuGet pre-release](https://img.shields.io/nuget/vpre/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Alpha builds: [Mavlink.Net feed](https://dev.azure.com/xdevapps/MavLink.Net/_artifacts/feed/Mavlink.Net/NuGet/MavLink.Net.CodeGen)
(NuGet source `https://pkgs.dev.azure.com/xdevapps/MavLink.Net/_packaging/Mavlink.Net/nuget/v3/index.json`)

Build status: [![Build status](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/MavLink.Net.CodeGen-CI?branchName=dev)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=159&branchName=dev)

Tests: [![PR validation](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/CodeGen-PR%20validation?branchName=master)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157&branchName=master) [![Tests](https://img.shields.io/azure-devops/tests/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157) [![Coverage](https://img.shields.io/azure-devops/coverage/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157)

Source [repo](https://dev.azure.com/xdevapps/MavLink.Net/_git/CodeGenerator.Task) · GitHub [mirror](https://github.com/jasells/Mavlink.Net.CodeGenerator)

The MSBuild task and NuGet package that generates idiomatic C# from MAVLink dialect XML for
[MavLink.Net](https://dev.azure.com/xdevapps/MavLink.Net/_git/MavLink.Net). MavLink.Net's own dialect
packages (core, PX4/Development, ArduPilot) are generated with it, and so can your own dialects.

**Why this build tool?**
The legacy MAVLink C# code generator is a Python script whose output is not idiomatic C#, and not
internally consistent in several ways:

* Strings are left as raw `byte[]`s.
* Many enum fields are left as numeric values instead of being typed to their enum.
* All code is generated into a single file, which is hard to read and maintain, especially with
  multiple dialects, and easily leads to message conflicts.
* It lacks support for testing the generated code.
* The serialization code is dated, and doesn't take advantage of modern C# performance features.

This build task wraps an updated Python code generator that solves all of these problems.

Improvements:

* Zero heap allocations for serializing and deserializing messages\*, via structs and `Span<T>`.
  Every message is a blittable struct laid out exactly as its wire payload, so it is written to a
  `Span<byte>` and read from a `ReadOnlySpan<byte>` directly.
* Text members are generated as `string` properties, with the code to convert to and from the wire
  bytes. Every one also has a `<field>_span` accessor (e.g. `callsign_span`), a `Span<byte>` over the
  bytes actually sent on the wire.
* Enum fields are typed to their enum, so no casts are needed.
* One file per message and one namespace per dialect XML file, so dialects don't collide, and the build
  warns about id collisions with other dialects (MAVGEN001/002).
* Reference vectors from pymavlink's independent Python implementation, generated with the code
  (`MavlinkGenerateVectors`), to prove wire compatibility.
* Traceability of the generated code to the original dialect XML, via computed hashes saved as part of
  the generated code (`MavlinkBuildInfo.XmlHashes`).

\* As long as `string` members are not accessed. Allocation happens _only_ when reading or writing a
message's `string` members, so if you are concerned about memory or GC, use the `<field>_span` members
instead, which never allocate.

The generated code is used with [MavLink.Net.Core](https://dev.azure.com/xdevapps/MavLink.Net/_git/MavLink.Net),
which adds a Reactive Extensions (Rx) message bus on top: subscribe to messages by type, filter by source
system and component, and handle async command/acknowledge exchanges with LINQ.


**Using the package:** see [src/MavLink.Net.CodeGen/README.md](src/MavLink.Net.CodeGen/README.md) which
is also the package's README. It lists the exact upstream commits each version bundles.

## Layout

| Path | Contents |
|---|---|
| `src/MavLink.Net.CodeGen` | The task (`netstandard2.0`), its `build/` props and targets, the package README and notices. |
| `tests/MavLink.Net.CodeGen.Tests` | Task tests. Cases that run the generator need Python 3 and are skipped without it. |
| `external/mavlink` | Submodule: upstream MAVLink XML, bundled as `message_definitions/v1.0`. |
| `external/pymavlink` | Submodule: the generator fork (`jasells/pymavlink`, branch `mavlink-net/split-layout`), bundled as `tools/pymavlink`. |
| `tools/Generate-Vectors.ps1` | Regenerates the reference vectors from the two submodules. |
| `tools/Add-SubmoduleProjects.ps1` | Creates the local-only projects in the submodules that the `.slnx` loads (see [Fresh clone](#fresh-clone-submodule-projects)). |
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
