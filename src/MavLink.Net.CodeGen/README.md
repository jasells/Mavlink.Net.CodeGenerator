# MavLink.Net.CodeGen

<img src="https://dev.azure.com/xdevapps/MavLink.Net/_apis/git/repositories/CodeGenerator.Task/items?path=/src/Designer-mav-dark.png&versionDescriptor.versionType=commit&versionDescriptor.version=de171a197c0646ae70a9bb1db6a68b5105c93db6&api-version=7.0" alt="MavLink.Net.CodeGen" width="200" height="200" align="left">

Latest release: [![NuGet stable](https://img.shields.io/nuget/v/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Latest build: [![NuGet pre-release](https://img.shields.io/nuget/vpre/MavLink.Net.CodeGen)](https://www.nuget.org/packages/MavLink.Net.CodeGen)

Alpha builds: [Mavlink.Net feed](https://dev.azure.com/xdevapps/MavLink.Net/_artifacts/feed/Mavlink.Net/NuGet/MavLink.Net.CodeGen)
(NuGet source `https://pkgs.dev.azure.com/xdevapps/MavLink.Net/_packaging/Mavlink.Net/nuget/v3/index.json`)

Build status: [![Build status](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/MavLink.Net.CodeGen-CI?branchName=dev)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=159&branchName=dev)

Tests: [![PR validation](https://dev.azure.com/xdevapps/MavLink.Net/_apis/build/status/CodeGen-PR%20validation?branchName=master)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157&branchName=master) [![Tests](https://img.shields.io/azure-devops/tests/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157) [![Coverage](https://img.shields.io/azure-devops/coverage/xdevapps/MavLink.Net/157)](https://dev.azure.com/xdevapps/MavLink.Net/_build/latest?definitionId=157)

Source [repo](https://dev.azure.com/xdevapps/MavLink.Net/_git/CodeGenerator.Task) · GitHub [mirror](https://github.com/jasells/Mavlink.Net.CodeGenerator)

Generates [MavLink.Net](https://dev.azure.com/xdevapps/MavLink.Net/_git/MavLink.Net)
C# from your MAVLink dialect XML at build time.  You don't need this build tool to use packages (custom dialect libs) built from this.

## Requirements

- **Python 3**, but only on machines that *regenerate*. A build regenerates only when the XML, the generator
  or the options changed, or when the generated files are missing; otherwise it just compares hashes.
  If the generated code is committed, including the `MavlinkBuildInfo.g.cs` manifest of input hashes, 
  CI agents and anyone not editing the XML need no Python. If it
  isn't, every fresh clone and CI agent regenerates on its first build and needs Python 3 (error
  MAVGEN010 without it).  Committing the generated code is recommended, so that users of the package don't need Python 3,
  and it also makes any dialect changes more visible in PRs/git history.
- Python is found through `py -3`, `python3` or `python` on PATH, or a per-user python.org install on
  Windows. Set `MavlinkPython` to choose one. No Python packages are needed (`lxml` included).
- Before regenerating, the task checks the dialect XML itself. It reports every problem at once, each at
  its file and line, even on a machine without Python:
  - **Schema (MAVGEN026):** the XML must be well formed and valid against the MAVLink schema: known
    elements in the right order, required attributes present, names made of word characters only,
    known field types, and numbers in a supported format.
  - **Reserved words (MAVGEN027):** enum, entry, message and field names can't be words reserved in a
    language MAVLink generates (e.g. `class`, `return`, `int`).
  - **Missing enums (MAVGEN028):** every `enum="..."` on a message field or a MAV_CMD `<param>` must name
    an enum defined in the dialect or a file it includes.
  - **Payload size (MAVGEN029):** a message's fields, extensions included, can total at most 255 bytes.
  - **MAVLink 1 message ids (MAVGEN003, warning):** with `WireProtocol="1.0"`, a message with an id over
    255 can't be carried, so it is not generated.
  - **Enum value width (MAVGEN004, warning):** an enum's values must fit the type of every field that
    uses the enum, e.g. no 4096 in an enum carried by a `uint8_t` field.
  - **Duplicates (MAVGEN032):** duplicate message ids, message names, field names and enum names or
    values are caught by the generator, and reported the same way, at the duplicate's line.

  Problems found in the bundled upstream XML, which you can't fix, are not warnings or errors. They are
  logged as information instead, visible at normal verbosity (`dotnet build -v:n`), as
  `MAVGEN0xx (upstream, not reported as a warning): ...`. Which files count as upstream is set by
  `MavlinkUpstreamDefinitionsDir`. A problem between your file and an upstream one, such as your
  `uint8_t` field carrying an upstream enum with larger values, is still a warning in your file.

  Known upstream case: in [`common.xml`](https://github.com/mavlink/mavlink/blob/master/message_definitions/v1.0/common.xml),
  `GIMBAL_DEVICE_CAP_FLAGS_CAN_POINT_LOCATION_LOCAL` (65536) and `..._GLOBAL` (131072) don't fit
  `GIMBAL_DEVICE_INFORMATION.cap_flags`, which is `uint16_t`. This is deliberate. Upstream commit
  [`f81911d5`](https://github.com/mavlink/mavlink/commit/f81911d57ea9aa3fa34ff40fb1c6743c03dc9ef9)
  ([mavlink/mavlink#2414](https://github.com/mavlink/mavlink/pull/2414), March 2026) added those flags
  together with a 32-bit `cap_flags2` extension field that carries all of them. The legacy `cap_flags`
  still names the same enum for backward compatibility and carries only the low 16 bits. Extension
  fields are MAVLink 2 only, so a MAVLink 1 link only ever sees the 16-bit field.

## What this package bundles

Each package version bundles one snapshot of the upstream MAVLink XML and one commit of the generator.
Upstream `mavlink/mavlink` has published no release tags since `1.0.12` (2019), so **the commit is the
version**. To generate another language from exactly the XML this package used, check out that commit,
or use the bundled XML from this package.

| Component | Package folder | Source | Commit | Date |
|---|---|---|---|---|
| MAVLink XML | `message_definitions/v1.0` | [mavlink/mavlink](https://github.com/mavlink/mavlink) | [`ecb6b2cb2e3cd6b257731709a6f7f643a847bde5`](https://github.com/mavlink/mavlink/commit/ecb6b2cb2e3cd6b257731709a6f7f643a847bde5) | 2026-11-26 |
| Generator (C# path of pymavlink) | `tools/pymavlink` | [jasells/pymavlink](https://github.com/jasells/pymavlink), branch `mavlink-net/split-layout`, a fork of [ArduPilot/pymavlink](https://github.com/ArduPilot/pymavlink) | [`13e69f0d0e755e500cf77744c1d9918635cabb66`](https://github.com/jasells/pymavlink/commit/13e69f0d0e755e500cf77744c1d9918635cabb66) | 2026-12-30 |

These are this tool-repo's `external/mavlink` and `external/pymavlink` submodule commits; a test fails if the
table and the submodules disagree. Generated code records the SHA-256 of every XML file it was generated
from in `MavlinkBuildInfo.XmlHashes`, so a consumer can confirm which XML a dialect library was built
against (see [Build info](#build-info-mavlinkbuildinfo)).

## Usage

```xml
<ItemGroup>
  <PackageReference Include="MavLink.Net" Version="1.*" />
  <!-- Pin an exact version: the generator and XML snapshot are part of what you commit. -->
  <PackageReference Include="MavLink.Net.CodeGen" Version="0.0.1-alpha001">
    <PrivateAssets>all</PrivateAssets>
    <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
  </PackageReference>
  <MavlinkDialect Include="message_definitions\acme.xml" Namespace="Acme.Mavlink" />
</ItemGroup>
```

MavLink.Net.CodeGen is a *development dependency*, so `dotnet add package MavLink.Net.CodeGen` and Visual
Studio write the two inner lines for you:

- `PrivateAssets=all` keeps the build tool out of your own package's dependencies: anyone using a dialect
  library built with it gets the generated code, not the generator.
- `IncludeAssets` must keep `build`: that is what brings in the task (the `MavlinkDialect` item and the
  generation step). Without it, nothing is generated.

`acme.xml` can `<include>common.xml</include>`. Upstream definitions are bundled and searched after the
file's own folder (or before it, with [`IncludeSearch="path-first"`](#one-dialect-file-for-c-and-c)). Build once, then commit everything under `Generated\`: the manifest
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

### Build info (`MavlinkBuildInfo`)

Next to the dialect code, the task writes `Generated\MavlinkBuildInfo.g.cs`: a static class
`MavlinkBuildInfo` in the project's `RootNamespace`, committed with the code. It records what the code was
generated from, and which package version the assembly was built as:

| Member | Value |
|---|---|
| `InputsHash` | Hash over every generation input: the XML files, the generator's files and the options. The build compares it with the inputs to decide whether to regenerate. |
| `GeneratorHash` | Hash over the bundled generator's files. |
| `XmlHashes` | SHA-256 of each XML file the code was generated from (LF-normalised), by file name. |
| `PackageVersion` | The assembly's `$(PackageVersion)` (which defaults to `$(Version)`), stamped at build time. `null` when it isn't stamped: `MavlinkStampPackageVersion=false`, or the SDK's `GenerateAssemblyInfo` off. |

`PackageVersion` is not written into the committed file. A value that changes every build would change
the committed code and the inputs hash every build, so the hash gate would regenerate every time and a
check that the build reproduces the committed code would always fail. Instead the build adds
`[assembly: AssemblyMetadata("PackageVersion", "<version>")]` to the SDK's generated `AssemblyInfo.cs`
under `obj\`, and the property reads it back.

In the dialect project itself, use it directly:

```csharp
string? version = Acme.Mavlink.MavlinkBuildInfo.PackageVersion;
```

It is `internal` by default. To read it from other assemblies:

1. **Make it public:** set `<MavlinkBuildInfoPublic>true</MavlinkBuildInfoPublic>`. Every assembly built
   with this package has its own `MavlinkBuildInfo` (MavLink.Net's is `MavLink.Net.MavlinkBuildInfo`).
   Inside a dialect project its own wins, but code that imports two of their namespaces gets an
   ambiguous-reference error (CS0104) on the bare name. Use the full name, or an alias:

   ```csharp
   using AcmeBuildInfo = Acme.Mavlink.MavlinkBuildInfo;
   ```

2. **Expose only what you want:** a public wrapper in the dialect library, so you choose the public API:

   ```csharp
   public static class AcmeDialectInfo
   {
       public static string? PackageVersion => MavlinkBuildInfo.PackageVersion;
   }
   ```

3. **Test projects:** `InternalsVisibleTo`, e.g. for checking reference vectors against `XmlHashes`.
4. **The version only, with neither:** read the attribute from the dialect assembly:

   ```csharp
   string? version = typeof(AcmeDialect).Assembly
       .GetCustomAttributes<AssemblyMetadataAttribute>()
       .FirstOrDefault(a => a.Key == "PackageVersion")?.Value;
   ```

Upgrading from a package without `PackageVersion` regenerates once, on the first build after the upgrade
(which needs Python, as any regeneration does), to write the new `MavlinkBuildInfo`. Commit the result.

### One dialect file for C and C#

In a repo that also generates C (or other languages) with plain mavgen, the dialect XML can be the single
source of truth for both. The catch: mavgen finds `<include>`d files only next to the including file, so
the shared `acme.xml` has to sit beside the `common.xml` the C build uses. That is often a fork's own,
older copy. By default this task also looks next to the file first, so the C# would be generated against
that copy instead of the bundled one MavLink.Net was compiled from.

`IncludeSearch="path-first"` reverses the order for one dialect: `MavlinkIncludePath` (the bundled
upstream XML by default) first, then the file's own folder. Pass the shared file with a relative path:

```xml
<MavlinkDialect Include="..\..\message_definitions\v1.0\acme.xml" Namespace="Acme.Mavlink"
                IncludeSearch="path-first" />
```

- `<include>common.xml</include>` now resolves to the bundled `common.xml`, and the fork's copy next to
  `acme.xml` is never read.
- An include that exists only next to the file (e.g. your own `acme_extras.xml`) is still found there.
- The C and C# code are then generated from the same `acme.xml`, but against different `common.xml`
  files. The messages `acme.xml` defines are wire-identical in both, since a message's layout and
  CRC_EXTRA come only from its own fields. Enum entries without an explicit `value` can be numbered
  differently when merged into a different `common.xml`'s enum, so give shared entries explicit values.
  Anything else taken from `common.xml` is only as close as the two copies are. See the next section for
  messages defined differently in the two.

### Messages your `common.xml` defines differently

If your `common.xml` defines some messages differently from the bundled one (e.g. extra fields in
`ESC_STATUS`), the C# gets the bundled definitions. To use yours in C#, put those messages in a separate
overrides dialect:

- Its XML holds only the differing messages and must **not** `<include>` `common.xml`: mavparse rejects
  a message id defined twice in one include tree (MAVGEN032). For the same reason it can't see
  `common.xml`'s enums, so remove `enum="..."` from those fields; the wire format doesn't change.
- Generate it as its own dialect, e.g. in an overrides project the main project references.
- Register it after MavLink.Net's built-in dialects. Registration is last-one-wins, so its definitions
  replace the bundled ones:

  ```csharp
  MavlinkRegistry.RegisterDialect(AcmeOverridesDialect.Instance);
  ```

Cross-language wire tests (C# against the generated C) are what catch these differences. Reference vectors
don't: they come from the same bundled XML as the C#.

-- *TODO: provide example*

## Pymavlink reference vectors

Generated code can be wrong in ways that still compile: a field out of wire order, a wrong CRC_EXTRA, a
payload truncated differently from other implementations. Reference vectors catch that. For every message a
dialect defines they hold four payloads (`zeros`, `max`, `random`, `trailing`) and the exact MAVLink 2
frame **pymavlink's own Python implementation** produces for each, so they are independent of the C#
under test. Any language's generated code can be checked against the same files.

(Older notes and releases call these "golden vectors". They are the same files.)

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

### Testing against them

A vector file holds, per message and case, the field values (`fields`) and pymavlink's frame (`frame`, hex).
Value rules: 64-bit integers are decimal strings, `char[N]` fields are hex strings of exactly N bytes,
other arrays are lists, enum fields are numbers, floats are exact float32 values.

A test for a message decodes pymavlink's frame, checks the fields, and encodes it again: the bytes must be
pymavlink's exactly, MAVLink 2 payload truncation included. A second test checks the vectors and the code
came from the same XML. First, copy the vectors next to the test assembly, in the test project:

```xml
<ItemGroup>
  <None Include="..\..\tests\vectors\*.v2.json" Link="vectors\%(Filename)%(Extension)"
        CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Then, with xUnit (any test framework works the same way):

```csharp
using System.Text.Json;
using Acme.Mavlink;
using MavLink.Net;

public class AcmeVectorTests
{
    static AcmeVectorTests() => MavlinkRegistry.RegisterDialect(AcmeDialect.Instance);

    private static readonly JsonElement Vectors = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "acme.v2.json"))).RootElement;

    private static JsonElement Vector(string name, string @case)
        => Vectors.GetProperty("vectors").EnumerateArray()
                  .Single(v => v.GetProperty("name").GetString() == name && v.GetProperty("case").GetString() == @case);

    [Theory]
    [InlineData("zeros")]
    [InlineData("max")]
    [InlineData("random")]
    [InlineData("trailing")]
    public void AcmeStatus_MatchesPymavlink(string @case)
    {
        var vector = Vector("ACME_STATUS", @case);
        byte[] expected = Convert.FromHexString(vector.GetProperty("frame").GetString()!);
        var fields = vector.GetProperty("fields");

        // Decode: pymavlink's frame must read (CRC_EXTRA and lengths agree), with the same field values.
        Assert.Equal(MavlinkFrameStatus.Ok,
                     MavlinkFrameReader.TryRead(expected, null, DateTime.UtcNow, out var frame, out _));
        var payload = frame.Payload<mavlink_acme_status_t>();
        Assert.Equal(fields.GetProperty("frame").GetByte(), (byte)payload.frame);              // enum field
        Assert.Equal(Convert.FromHexString(fields.GetProperty("label").GetString()!),          // char[8] field
                     payload.label_span.ToArray());

        // Encode: our frame must be pymavlink's, byte for byte.
        var buffer = new byte[MavlinkFrameWriter.MaxFrameLength];
        Assert.True(MavlinkFrameWriter.TryWrite(in payload, buffer, frame.SystemId, frame.ComponentId,
                                                frame.Sequence, out int written));
        Assert.Equal(expected, buffer[..written]);
    }

    [Fact]
    public void Vectors_AreFromTheSameXmlAsTheCode()
    {
        // MavlinkBuildInfo is internal by default, so read it by reflection here (or see "Build info").
        var hashes = (IReadOnlyDictionary<string, string>)typeof(AcmeDialect).Assembly
            .GetType("Acme.Mavlink.MavlinkBuildInfo")!.GetField("XmlHashes")!.GetValue(null)!;

        Assert.Equal(hashes[Vectors.GetProperty("xmlFile").GetString()!], Vectors.GetProperty("xmlHash").GetString());
    }
}
```

Add a theory like the first for each message. MavLink.Net's own test helpers (`PymavlinkVectors`,
`DialectConformance` in the
[MavLink.Net repo](https://dev.azure.com/xdevapps/MavLink.Net/_git/MavLink.Net)'s
`tests/MavLink.Net.TestKit`) do the same for every message of a dialect at once, by reflection; MavLink.Net
tests its core, PX4 and ArduPilot dialects with them.

### `MavlinkDialect` metadata

| Metadata | Default | Meaning |
|---|---|---|
| `Emit` | `root` | `root`: generate this file only; its includes come from the packages that already generate them (MavLink.Net for minimal/standard/common). `all`: also generate every included file. |
| `Namespace` | the file's `<namespace>`, else `MavLink.Net.Dialects.<Name>` | Namespace of this file's types. Included files keep theirs, so your typed fields refer to MavLink.Net's types. |
| `WireProtocol` | `2.0` | `2.0` or `1.0`. |
| `IncludeSearch` | `local-first` | Where an `<include>` is looked for first. `local-first`: next to the including file, then `MavlinkIncludePath`. `path-first`: `MavlinkIncludePath` first, then next to the including file. See [One dialect file for C and C#](#one-dialect-file-for-c-and-c). |
| `GenerateVectors` | `$(MavlinkGenerateVectors)`, which is `false` | `true` or `false`: reference vectors for this dialect. See [Pymavlink reference vectors](#pymavlink-reference-vectors). |
| `VectorsDir` | `$(MavlinkVectorsDir)`, which is empty | Folder for this dialect's vectors, relative to the project folder. **Required when vectors are on.** |

### Properties

| Property | Default | Meaning |
|---|---|---|
| `MavlinkGeneratedDir` | `$(MSBuildProjectDirectory)\Generated\` | Where generated code and the manifest go. |
| `MavlinkIncludePath` | bundled `message_definitions\v1.0\` | Folders searched for `<include>`d XML. |
| `MavlinkPython` | (search) | Python 3 interpreter. |
| `MavlinkForceRegenerate` | `false` | Regenerate even when the inputs are unchanged. Needs Python 3. For checking that a machine reproduces the committed code: build with `-p:MavlinkForceRegenerate=true`, then fail if `git status --porcelain` lists anything under `Generated` (it reports new files too, which `git diff` does not). |
| `MavlinkGenerateVectors` | `false` | Generate reference vectors for every dialect in the project (a dialect's `GenerateVectors` overrides it). See [Pymavlink reference vectors](#pymavlink-reference-vectors). |
| `MavlinkVectorsDir` | (empty) | Folder for the vectors, relative to the project folder (a dialect's `VectorsDir` overrides it). **Required when vectors are on.** |
| `MavlinkCheckAgainstUpstream` | `true` | Warn (MAVGEN001/002) when a message id or MAV_CMD value is defined differently in upstream `all.xml`. Add `MavlinkCheckAgainst` items to check other XML too. |
| `MavlinkUpstreamDefinitionsDir` | bundled `message_definitions\v1.0\` | Upstream XML: validation problems in files under it are logged as information, not warnings or errors. Set it if you include your own copy of upstream. |
| `MavlinkGeneratorPath` | bundled `tools\` | Folder containing the `pymavlink` package, for using another generator checkout. |
| `MavlinkRegistrationHint` | `true` | After regenerating, print the `RegisterDialect` call to add. |
| `MavlinkStampPackageVersion` | `true` | Stamp `$(PackageVersion)` into the assembly for `MavlinkBuildInfo.PackageVersion`. See [Build info](#build-info-mavlinkbuildinfo). |
| `MavlinkBuildInfoPublic` | `false` | Generate `MavlinkBuildInfo` as `public` instead of `internal`. |

The generator writes LF line endings on every OS. If you commit the generated code and check that a
build reproduces it, add `**/Generated/** text eol=lf` to `.gitattributes`. Otherwise a Windows
checkout with `core.autocrlf` gets CRLF files, and every one shows as changed after regenerating.

The package also sets `AllowUnsafeBlocks`, because generated payload structs declare fixed buffers. Code
that uses them needs no unsafe context.

### Diagnostics

| Code | Meaning |
|---|---|
| MAVGEN001 / 002 | A message id / MAV_CMD value is defined differently in another dialect. Prefer an id unique across dialects. |
| MAVGEN003 | A message id over 255 in a `WireProtocol="1.0"` dialect: MAVLink 1 can't carry it, so it is not generated. |
| MAVGEN004 | An enum value is too large for a field that carries the enum, so it can't be sent in that field. |
| MAVGEN010 | Inputs changed and no Python 3 was found. |
| MAVGEN020–025 | A dialect file is missing or invalid, an include can't be found, two files share a name, or metadata is invalid (including vectors on with no `VectorsDir`/`MavlinkVectorsDir`, on a MAVLink 1 dialect, or in a folder on a different drive from `Generated\`). |
| MAVGEN026–029 | Dialect XML fails schema validation, uses a reserved word as a name, references an enum that doesn't exist, or has a message payload over 255 bytes. |
| MAVGEN030–032 | The generator (or, with vectors on, the vector generator) is missing, timed out or failed. MAVGEN032 carries the generator's own error (e.g. a duplicate enum value), at the line it names. |
| MAVGEN033 | Reference vector generation failed. |

## Licensing

The task assembly is MIT. The package bundles two third-party components:
- the C# path of the pymavlink generator, plus its Python generator and vector script for reference vectors
  (`tools/pymavlink`), GPL-3.0-or-later
- the upstream MAVLink XML (`message_definitions`), (L)GPL v3

The task runs the generator as a separate process. **Generated code and vectors are not covered by the
GPL:** the MAVLink license grants an explicit MIT exception for generator output. See
`THIRD-PARTY-NOTICES.txt`.
