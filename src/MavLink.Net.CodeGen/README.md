# MavLink.Net.CodeGen

Generates [MavLink.Net](https://xdevapps.visualstudio.com/DefaultCollection/MavLink.Net/_git/MavLink.Net)
C# from your MAVLink dialect XML at build time.  You don't need this build tool to use packages (custom dialect libs) built from this.

## Requirements

- **Python 3**, but only if you need to *regenerate*. The generated code is committed, together with a
  `MavlinkBuildInfo.g.cs` manifest of input hashes. A build regenerates only when the XML, the generator
  or the options changed; otherwise it just compares hashes. CI agents, and anyone not editing the XML,
  need no Python.
- Python is found through `py -3`, `python3` or `python` on PATH, or a per-user python.org install on
  Windows. Set `MavlinkPython` to choose one. No Python packages are needed; if `lxml` is installed, the
  XML is also validated against the schema.

## What this package bundles

Each package version bundles one snapshot of the upstream MAVLink XML and one commit of the generator.
Upstream `mavlink/mavlink` has published no release tags since `1.0.12` (2019), so **the commit is the
version**. To generate another language from exactly the XML this package used, check out that commit,
or use the bundled XML from this package.

| Component | Package folder | Source | Commit | Date |
|---|---|---|---|---|
| MAVLink XML | `message_definitions/v1.0` | [mavlink/mavlink](https://github.com/mavlink/mavlink) | [`ecb6b2cb2e3cd6b257731709a6f7f643a847bde5`](https://github.com/mavlink/mavlink/commit/ecb6b2cb2e3cd6b257731709a6f7f643a847bde5) | 2026-11-26 |
| Generator (C# path of pymavlink) | `tools/pymavlink` | [jasells/pymavlink](https://github.com/jasells/pymavlink), branch `mavlink-net/split-layout`, a fork of [ArduPilot/pymavlink](https://github.com/ArduPilot/pymavlink) | [`74f8e50d32ea75e0c87fcf076bd98fb16c8ceb26`](https://github.com/jasells/pymavlink/commit/74f8e50d32ea75e0c87fcf076bd98fb16c8ceb26) | 2026-11-28 |

These are this tool-repo's `external/mavlink` and `external/pymavlink` submodule commits; a test fails if the
table and the submodules disagree. Generated code records the SHA-256 of every XML file it was generated
from in `MavlinkBuildInfo.XmlHashes`, so a consumer can confirm which XML a dialect library was built
against.

## Usage

```xml
<ItemGroup>
  <PackageReference Include="MavLink.Net" Version="1.*" />
  <!-- Pin an exact version: the generator and XML snapshot are part of what you commit. -->
  <PackageReference Include="MavLink.Net.CodeGen" Version="0.0.1-alpha001" />
  <MavlinkDialect Include="message_definitions\acme.xml" Namespace="Acme.Mavlink" />
</ItemGroup>
```

`acme.xml` can `<include>common.xml</include>`. Upstream definitions are bundled and searched after the
file's own folder. Build once, then commit everything under `Generated\`: the manifest
`Generated\MavlinkBuildInfo.g.cs` and a folder per generated dialect:

```
Generated\
  MavlinkBuildInfo.g.cs
  acme\
    Enums.g.cs                   the enums (and enum entries) acme.xml defines
    AcmeDialect.g.cs             the MessageId enum and the dialect class
    mavlink_acme_status_t.g.cs   one file per message
```

One file per message keeps diffs readable and each file small; coverage reports, for instance, embed
the whole source file in every class's page. Files the task no longer generates are deleted on the next
regeneration, along with folders left empty; anything else under `Generated\` is left alone.

Then register the dialect at startup. Generated dialects never register themselves, so registration order
is call order, last one wins, similar to many IoC frameworks:

```csharp
MavlinkRegistry.RegisterDialect(AcmeDialect.Instance);
```

## Golden test vectors

Generated code can be wrong in ways that still compile: a field out of wire order, a wrong CRC_EXTRA, a
payload truncated differently from other implementations. Golden vectors catch that. For every message a
dialect defines they hold four payloads (`zeros`, `max`, `random`, `trailing`) and the exact MAVLink 2
frame **pymavlink's own Python implementation** produces for each, so they are independent of the C#
under test. Any language's generated code can be checked against the same files.

**Vectors are off by default.** To turn them on for a dialect, set `GenerateVectors` and say where they
go with `VectorsDir`, on the dialect's `MavlinkDialect` item:

```xml
<ItemGroup>
  <MavlinkDialect Include="message_definitions\acme.xml"
                  Namespace="Acme.Mavlink"
                  GenerateVectors="true"
                  VectorsDir="..\..\tests\vectors\" />
</ItemGroup>
```

This writes `tests\vectors\acme.v2.json` (the folder is relative to the project folder), from the same
XML, at the same time as the code. The folder is **required**: there is no default, so vectors are never
written anywhere you didn't choose, and never into `Generated\`. A test folder is the natural place. The
folder is created if needed, and files are flat: `<dialect>.v2.json`. With `Emit="all"`, every XML file
the dialect generates code for gets its own vector file, all in that folder.

For every dialect in a project, use the properties instead; a dialect's metadata overrides them:

```xml
<PropertyGroup>
  <MavlinkGenerateVectors>true</MavlinkGenerateVectors>
  <MavlinkVectorsDir>..\..\tests\vectors\</MavlinkVectorsDir>
</PropertyGroup>
```

Commit the vectors with the code. They are generated behind the same hash gate, so they can't fall out of
step with it:

- turning vectors on or off, or changing the folder, regenerates once (a new folder gets the files, the
  old one loses them); a deleted vector file is regenerated;
- only files the task wrote are ever removed: anything else in the folder is left alone, and the folder
  itself is kept even when empty;
- they are listed in `MavlinkBuildInfo.g.cs` like the code, but never compiled;
- `MavlinkForceRegenerate` reproduces them too, so include the vectors folder in a CI
  `git status --porcelain` check, and in a `.gitattributes` `eol=lf` rule (the files are LF on every OS);
- leaving vectors off changes nothing: a project that doesn't use them keeps the same inputs hash, so
  upgrading the package doesn't regenerate it.

Each file records the SHA-256 of its XML (the same value `MavlinkBuildInfo.XmlHashes` records) and the
pymavlink commit that produced it (the one in the table above). Vectors need only Python 3's standard
library, and are MAVLink 2 only: a dialect with `WireProtocol="1.0"` can't have them.

**Testing against them.** For each vector a test should (1) decode `frame` and compare every field with
`fields`, and (2) encode `fields` and compare the bytes with `frame` exactly; and check once per file that
`xmlHash` equals the generated code's `MavlinkBuildInfo.XmlHashes[xmlFile]`, so vectors and code are known
to come from the same XML. The value rules: 64-bit integers are decimal strings, `char[N]` fields are hex
strings of exactly N bytes, other arrays are lists, floats are exact float32 values. MavLink.Net's own
test helpers (`GoldenVectors`, `DialectConformance` in the
[MavLink.Net repo](https://xdevapps.visualstudio.com/DefaultCollection/MavLink.Net/_git/MavLink.Net)'s
`tests/MavLink.Net.TestKit`) implement these checks; MavLink.Net tests its core, PX4 and ArduPilot
dialects with them.

### `MavlinkDialect` metadata

| Metadata | Default | Meaning |
|---|---|---|
| `Emit` | `root` | `root`: generate this file only; its includes come from the packages that already generate them (MavLink.Net for minimal/standard/common). `all`: also generate every included file. |
| `Namespace` | the file's `<namespace>`, else `MavLink.Net.Dialects.<Name>` | Namespace of this file's types. Included files keep theirs, so your typed fields refer to MavLink.Net's types. |
| `WireProtocol` | `2.0` | `2.0` or `1.0`. |
| `GenerateVectors` | `$(MavlinkGenerateVectors)`, which is `false` | `true` or `false`: golden vectors for this dialect. See [Golden test vectors](#golden-test-vectors). |
| `VectorsDir` | `$(MavlinkVectorsDir)`, which is empty | Folder for this dialect's vectors, relative to the project folder. **Required when vectors are on.** |

### Properties

| Property | Default | Meaning |
|---|---|---|
| `MavlinkGeneratedDir` | `$(MSBuildProjectDirectory)\Generated\` | Where generated code and the manifest go. |
| `MavlinkIncludePath` | bundled `message_definitions\v1.0\` | Folders searched for `<include>`d XML. |
| `MavlinkPython` | (search) | Python 3 interpreter. |
| `MavlinkForceRegenerate` | `false` | Regenerate even when the inputs are unchanged. Needs Python 3. For checking that a machine reproduces the committed code: build with `-p:MavlinkForceRegenerate=true`, then fail if `git status --porcelain` lists anything under `Generated` (it reports new files too, which `git diff` does not). |
| `MavlinkGenerateVectors` | `false` | Generate golden test vectors for every dialect in the project (a dialect's `GenerateVectors` overrides it). See [Golden test vectors](#golden-test-vectors). |
| `MavlinkVectorsDir` | (empty) | Folder for the vectors, relative to the project folder (a dialect's `VectorsDir` overrides it). **Required when vectors are on.** |
| `MavlinkCheckAgainstUpstream` | `true` | Warn (MAVGEN001/002) when a message id or MAV_CMD value is defined differently in upstream `all.xml`. Add `MavlinkCheckAgainst` items to check other XML too. |
| `MavlinkGeneratorPath` | bundled `tools\` | Folder containing the `pymavlink` package, for using another generator checkout. |
| `MavlinkRegistrationHint` | `true` | After regenerating, print the `RegisterDialect` call to add. |

The generator writes LF line endings on every OS. If you commit the generated code and check that a
build reproduces it, add `**/Generated/** text eol=lf` to `.gitattributes`. Otherwise a Windows
checkout with `core.autocrlf` gets CRLF files, and every one shows as changed after regenerating.

The package also sets `AllowUnsafeBlocks`, because generated payload structs declare fixed buffers. Code
that uses them needs no unsafe context.

### Diagnostics

| Code | Meaning |
|---|---|
| MAVGEN001 / 002 | A message id / MAV_CMD value is defined differently in another dialect. Prefer an id unique across dialects. |
| MAVGEN010 | Inputs changed and no Python 3 was found. |
| MAVGEN020–025 | A dialect file is missing or invalid, an include can't be found, two files share a name, or metadata is invalid (including vectors on with no `VectorsDir`/`MavlinkVectorsDir`, on a MAVLink 1 dialect, or in a folder on a different drive from `Generated\`). |
| MAVGEN030–032 | The generator (or, with vectors on, the vector generator) is missing, timed out or failed. |
| MAVGEN033 | Golden vector generation failed. |

## Licensing

The task assembly is MIT. The package bundles two third-party components:
- the C# path of the pymavlink generator, plus its Python generator and vector script for golden vectors
  (`tools/pymavlink`), GPL-3.0-or-later
- the upstream MAVLink XML (`message_definitions`), (L)GPL v3

The task runs the generator as a separate process. **Generated code and vectors are not covered by the
GPL:** the MAVLink license grants an explicit MIT exception for generator output. See
`THIRD-PARTY-NOTICES.txt`.
