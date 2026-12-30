using System.Collections;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace MavLink.Net.CodeGen.Tests;

/// <summary>
/// The MavlinkGenerate task, run directly with a recording build engine against scratch dialects that
/// include the upstream common.xml from the mavlink submodule. Cases that run the generator need
/// Python 3 and are skipped without it; the hash gate itself needs none.
/// </summary>
public sealed class MavlinkGenerateTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string UpstreamXml = Path.Combine(RepoRoot, "external", "mavlink", "message_definitions", "v1.0");
    private static readonly bool HasPython = Python.Find(null) is not null;

    // The generator as the package ships it: only MavlinkGenerate.GeneratorFiles and VectorGeneratorFiles,
    // copied out of the submodule, plus the COMMIT file packing writes. A file the generator imports but
    // the lists miss fails here, not in a consumer's build.
    private static readonly string GeneratorPath = BundleGenerator();

    // What the test bundle's COMMIT file says, so tests can check it reaches the vector files.
    private const string BundledCommit = "0123456789abcdef0123456789abcdef01234567";

    private static string BundleGenerator()
    {
        string bundle = Path.Combine(Path.GetTempPath(), "mavlink-codegen-tests", "bundle-" + Guid.NewGuid().ToString("N"));

        foreach (string file in MavlinkGenerate.GeneratorFiles.Concat(MavlinkGenerate.VectorGeneratorFiles))
        {
            string target = Path.Combine(bundle, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(RepoRoot, "external", file), target);
        }

        File.WriteAllText(Path.Combine(bundle, MavlinkGenerate.CommitFile), BundledCommit + "\n");
        return bundle;
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mavlink-codegen-tests", Guid.NewGuid().ToString("N"));

    public MavlinkGenerateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private const string AcmeXml = """
        <?xml version="1.0"?>
        <mavlink>
          <include>common.xml</include>
          <enums>
            <enum name="MAV_CMD">
              <entry value="42777" name="MAV_CMD_ACME_PING"><description>Ping.</description></entry>
            </enum>
          </enums>
          <messages>
            <message id="42778" name="ACME_STATUS">
              <description>Status.</description>
              <field type="uint8_t" name="frame" enum="MAV_FRAME">Frame.</field>
              <field type="char[8]" name="label">Label.</field>
            </message>
          </messages>
        </mavlink>
        """;

    private string WriteDialect(string name = "acme.xml", string xml = AcmeXml)
    {
        string dir = Path.Combine(_root, "defs");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, xml);
        return path;
    }

    private (MavlinkGenerate Task, RecordingEngine Engine) CreateTask(string dialect, string? @namespace = "Acme.Mavlink", string? python = null)
    {
        var item = new TaskItem(dialect);
        if (@namespace is not null)
        {
            item.SetMetadata("Namespace", @namespace);
        }

        var engine = new RecordingEngine();
        var task = new MavlinkGenerate
        {
            BuildEngine = engine,
            Dialects = [item],
            GeneratedDirectory = Path.Combine(_root, "Generated"),
            ProjectDirectory = _root,
            IntermediateDirectory = Path.Combine(_root, "obj"),
            GeneratorPath = GeneratorPath,
            IncludePaths = [UpstreamXml],
            UpstreamDefinitionsDirectory = UpstreamXml,
            Python = python,
            BuildInfoNamespace = "Acme.Mavlink",
        };

        return (task, engine);
    }

    private string GeneratedDir => Path.Combine(_root, "Generated");

    // Paths use '/', as the manifest does; converted for the OS here.
    private string Generated(string file) => Path.Combine(GeneratedDir, file.Replace('/', Path.DirectorySeparatorChar));

    // The files acme.xml generates: one per message, its enum entries, and the dialect class.
    private const string AcmeMessage = "acme/mavlink_acme_status_t.g.cs";
    private const string AcmeEnums = "acme/Enums.g.cs";
    private const string AcmeDialect = "acme/AcmeDialect.g.cs";

    private string Relative(ITaskItem item)
        => Path.GetRelativePath(GeneratedDir, item.ItemSpec).Replace(Path.DirectorySeparatorChar, '/');

    // ---- generation ------------------------------------------------------------------------------

    [Fact]
    public void Generates_TheRootOnly_InItsNamespace_ReferringToCoresTypes()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());

        task.Execute().ShouldBeTrue(engine.Summary);

        task.Regenerated.ShouldBeTrue();
        task.GeneratedFiles.Select(Relative)
            .ShouldBe([AcmeDialect, AcmeEnums, AcmeMessage, "MavlinkBuildInfo.g.cs"], ignoreOrder: true);
        Directory.Exists(Generated("common")).ShouldBeFalse("Emit=root does not regenerate includes");

        string message = File.ReadAllText(Generated(AcmeMessage));
        message.ShouldStartWith("// <auto-generated>");
        message.ShouldContain("namespace Acme.Mavlink;");
        message.ShouldContain("public unsafe partial struct mavlink_acme_status_t");
        message.ShouldContain("public global::MavLink.Net.Dialects.Common.MAV_FRAME frame;");
        message.ShouldContain("public string label");

        string enums = File.ReadAllText(Generated(AcmeEnums));
        enums.ShouldContain("namespace Acme.Mavlink;");
        enums.ShouldContain("ACME_PING = 42777,", customMessage: "only this file's MAV_CMD entries");
        enums.ShouldNotContain("struct mavlink_");

        string dialect = File.ReadAllText(Generated(AcmeDialect));
        dialect.ShouldContain("namespace Acme.Mavlink;");
        dialect.ShouldContain("public enum MessageId : uint");
        dialect.ShouldContain("public sealed class AcmeDialect");
        dialect.ShouldNotContain("struct mavlink_");

        File.ReadAllText(Generated("MavlinkBuildInfo.g.cs")).ShouldContain("// output: " + AcmeMessage);
        engine.Messages.ShouldContain(m => m.Contains("RegisterDialect(AcmeDialect.Instance)"));
    }

    [Fact]
    public void SecondRun_WithUnchangedInputs_DoesNothing_AndNeedsNoPython()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();
        var written = File.GetLastWriteTimeUtc(Generated(AcmeMessage));

        var (again, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));
        again.Execute().ShouldBeTrue(engine.Summary);

        again.Regenerated.ShouldBeFalse();
        again.GeneratedFiles.Length.ShouldBe(4);
        File.GetLastWriteTimeUtc(Generated(AcmeMessage)).ShouldBe(written);
    }

    /// <summary>
    /// Force regenerates over an up-to-date manifest, and reproduces the same bytes -- the property a
    /// CI check of "this machine generates the committed code" relies on.
    /// </summary>
    [Fact]
    public void Force_RegeneratesEvenWhenUpToDate_ToTheSameBytes()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();
        var before = Directory.GetFiles(GeneratedDir, "*.g.cs", SearchOption.AllDirectories)
                              .ToDictionary(f => f, File.ReadAllBytes);

        var (forced, engine) = CreateTask(dialect);
        forced.Force = true;
        forced.Execute().ShouldBeTrue(engine.Summary);

        forced.Regenerated.ShouldBeTrue("the inputs are unchanged, so only Force can have regenerated");
        engine.Messages.ShouldContain(m => m.Contains("forced by MavlinkForceRegenerate"));

        var after = Directory.GetFiles(GeneratedDir, "*.g.cs", SearchOption.AllDirectories);
        after.ShouldBe(before.Keys, ignoreOrder: true);
        foreach (string file in after)
        {
            File.ReadAllBytes(file).ShouldBe(before[file], $"{Path.GetFileName(file)} changed on regeneration");
        }
    }

    [Fact]
    public void Force_WithoutPython_FailsWithAClearError()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        var (forced, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));
        forced.Force = true;

        forced.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN010");
        error.Message.ShouldNotBeNull().ShouldContain("MavlinkForceRegenerate", customMessage: "nothing changed, so the error names the real reason");
    }

    // ---- reference vectors (MavlinkGenerateVectors / MavlinkVectorsDir) -----------------------------------

    // Relative to the project folder (_root), as a user would write it: outside the generated folder.
    private const string VectorsFolder = "tests/vectors";

    private string Vectors(string dialect) => Path.Combine(_root, "tests", "vectors", dialect + ".v2.json");

    private static void EnableVectors(MavlinkGenerate task, string folder = VectorsFolder)
    {
        task.GenerateVectors = true;
        task.VectorsDirectory = folder;
    }

    private static System.Text.Json.JsonElement ReadJson(string path)
        => System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement;

    /// <summary>
    /// With vectors on, <c>acme.v2.json</c> is written to the chosen folder -- not beside the code -- from
    /// the same XML, recorded in the manifest like any output, and never handed to the compiler.
    /// </summary>
    [Fact]
    public void Vectors_WhenOn_GoToTheirFolder_TrackedButNotCompiled()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (task, engine) = CreateTask(dialect);
        EnableVectors(task);

        task.Execute().ShouldBeTrue(engine.Summary);

        var vectors = ReadJson(Vectors("acme"));
        vectors.GetProperty("dialect").GetString().ShouldBe("acme");
        vectors.GetProperty("xmlFile").GetString().ShouldBe("acme.xml");
        vectors.GetProperty("xmlHash").GetString().ShouldBe(BuildInfo.HashText(dialect), "the hash MavlinkBuildInfo.XmlHashes records");
        vectors.GetProperty("pymavlink").GetString().ShouldBe(BundledCommit, "the commit recorded at pack time, not git's guess");
        var cases = vectors.GetProperty("vectors").EnumerateArray().ToList();
        cases.Count.ShouldBe(4, "ACME_STATUS, four cases");
        cases.ShouldAllBe(v => v.GetProperty("name").GetString() == "ACME_STATUS");

        Directory.GetFiles(GeneratedDir, "*.json", SearchOption.AllDirectories).ShouldBeEmpty("nothing is written beside the code");
        File.ReadAllText(Generated("MavlinkBuildInfo.g.cs")).ShouldContain("// output: ../tests/vectors/acme.v2.json");
        task.GeneratedFiles.Select(f => f.ItemSpec).ShouldNotContain(f => f.EndsWith(".json"), "vectors are not compiled");
        File.ReadAllBytes(Vectors("acme")).ShouldNotContain((byte)'\r', "LF on every OS, like the code");
    }

    /// <summary>An up-to-date build with the vectors present does nothing, and needs no Python.</summary>
    [Fact]
    public void Vectors_SecondRun_IsUpToDate()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (first, _) = CreateTask(dialect);
        EnableVectors(first);
        first.Execute().ShouldBeTrue();
        var written = File.GetLastWriteTimeUtc(Vectors("acme"));

        var (again, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));
        EnableVectors(again);
        again.Execute().ShouldBeTrue(engine.Summary);

        again.Regenerated.ShouldBeFalse();
        File.GetLastWriteTimeUtc(Vectors("acme")).ShouldBe(written);
    }

    /// <summary>On without a folder is an error, and nothing is generated: never a surprise location.</summary>
    [Fact]
    public void Vectors_OnWithoutAFolder_IsAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.GenerateVectors = true;

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN025");
        error.Message.ShouldNotBeNull().ShouldContain("VectorsDir");
        error.Message.ShouldContain("MavlinkVectorsDir");
        Directory.Exists(GeneratedDir).ShouldBeFalse();
    }

    /// <summary>
    /// Off by default, and a project that leaves it off keeps exactly the inputs hash it had: shipping the
    /// feature must not make every consumer regenerate. A folder set without vectors on changes nothing.
    /// </summary>
    [Fact]
    public void Vectors_OffByDefault_DoNotChangeTheInputsHash()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();
        string manifest = File.ReadAllText(Generated("MavlinkBuildInfo.g.cs"));

        var (again, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));
        again.VectorsDirectory = VectorsFolder;
        again.Dialects[0].SetMetadata("GenerateVectors", "false");
        again.Execute().ShouldBeTrue(engine.Summary);

        again.Regenerated.ShouldBeFalse();
        File.ReadAllText(Generated("MavlinkBuildInfo.g.cs")).ShouldBe(manifest);
        File.Exists(Vectors("acme")).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, "false", false)]
    [InlineData(false, "true", true)]
    [InlineData(false, "TRUE", true)]
    public void Vectors_DialectMetadata_OverridesTheProperty(bool property, string metadata, bool expected)
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());
        task.GenerateVectors = property;
        task.VectorsDirectory = VectorsFolder;
        task.Dialects[0].SetMetadata("GenerateVectors", metadata);

        task.Execute().ShouldBeTrue(engine.Summary);

        File.Exists(Vectors("acme")).ShouldBe(expected);
    }

    /// <summary>
    /// The item's VectorsDir wins over MavlinkVectorsDir, and resolves against the project folder -- the
    /// documented form: one XML file with its options on it.
    /// </summary>
    [Fact]
    public void Vectors_ItemFolder_OverridesThePropertyFolder_RelativeToTheProject()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());
        task.VectorsDirectory = "property-folder";
        task.Dialects[0].SetMetadata("GenerateVectors", "true");
        task.Dialects[0].SetMetadata("VectorsDir", @"item-folder\nested\");

        task.Execute().ShouldBeTrue(engine.Summary);

        File.Exists(Path.Combine(_root, "item-folder", "nested", "acme.v2.json")).ShouldBeTrue();
        Directory.Exists(Path.Combine(_root, "property-folder")).ShouldBeFalse();
    }

    /// <summary>Turning vectors on regenerates once; turning them off removes the file but keeps the folder.</summary>
    [Fact]
    public void Vectors_Toggling_RegeneratesAndCleansUp_ButKeepsTheFolder()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        var (on, onEngine) = CreateTask(dialect);
        EnableVectors(on);
        on.Execute().ShouldBeTrue(onEngine.Summary);
        on.Regenerated.ShouldBeTrue("the setting is an input");
        File.Exists(Vectors("acme")).ShouldBeTrue();
        File.WriteAllText(Path.Combine(_root, "tests", "vectors", "README.md"), "mine");

        var (off, offEngine) = CreateTask(dialect);
        off.Execute().ShouldBeTrue(offEngine.Summary);
        off.Regenerated.ShouldBeTrue();
        File.Exists(Vectors("acme")).ShouldBeFalse("a vector file no longer produced is removed like any stale output");
        File.Exists(Path.Combine(_root, "tests", "vectors", "README.md")).ShouldBeTrue("other files in the folder are left alone");
        File.Exists(Generated(AcmeMessage)).ShouldBeTrue("the code is untouched");
    }

    /// <summary>
    /// A vectors folder is the user's: emptied of the task's last file, it is still kept (unlike folders
    /// inside Generated/, which the task owns).
    /// </summary>
    [Fact]
    public void Vectors_EmptiedFolder_IsKept()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (on, _) = CreateTask(dialect);
        EnableVectors(on);
        on.Execute().ShouldBeTrue();

        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        File.Exists(Vectors("acme")).ShouldBeFalse();
        Directory.Exists(Path.Combine(_root, "tests", "vectors")).ShouldBeTrue();
    }

    /// <summary>Moving the folder regenerates: the vectors are written to the new one and removed from the old.</summary>
    [Fact]
    public void Vectors_ChangingTheFolder_MovesThem()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (first, _) = CreateTask(dialect);
        EnableVectors(first);
        first.Execute().ShouldBeTrue();

        var (moved, engine) = CreateTask(dialect);
        EnableVectors(moved, "other/vectors");
        moved.Execute().ShouldBeTrue(engine.Summary);

        moved.Regenerated.ShouldBeTrue("the folder is an input");
        File.Exists(Path.Combine(_root, "other", "vectors", "acme.v2.json")).ShouldBeTrue();
        File.Exists(Vectors("acme")).ShouldBeFalse();
    }

    /// <summary>
    /// With vectors already on for one dialect, turning them on for a second still regenerates: the
    /// setting is an input per dialect, not just "vectors are on somewhere". Both share the folder.
    /// </summary>
    [Fact]
    public void Vectors_TurningOnForASecondDialect_Regenerates()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string acme = WriteDialect();
        string beta = WriteDialect("beta.xml", AcmeXml.Replace("42777", "42787").Replace("42778", "42788").Replace("ACME_", "BETA_"));

        MavlinkGenerate Task(string betaVectors)
        {
            var (task, _) = CreateTask(acme);
            task.VectorsDirectory = VectorsFolder;
            var acmeItem = new TaskItem(acme);
            acmeItem.SetMetadata("Namespace", "Acme.Mavlink");
            acmeItem.SetMetadata("GenerateVectors", "true");
            var betaItem = new TaskItem(beta);
            betaItem.SetMetadata("Namespace", "Beta.Mavlink");
            betaItem.SetMetadata("GenerateVectors", betaVectors);
            task.Dialects = [acmeItem, betaItem];
            return task;
        }

        Task("false").Execute().ShouldBeTrue();
        File.Exists(Vectors("beta")).ShouldBeFalse();

        var second = Task("true");
        second.Execute().ShouldBeTrue();

        second.Regenerated.ShouldBeTrue("beta's setting changed, so the inputs changed");
        File.Exists(Vectors("acme")).ShouldBeTrue();
        File.Exists(Vectors("beta")).ShouldBeTrue();
    }

    /// <summary>A deleted vector file is missing output, so the next build puts it back.</summary>
    [Fact]
    public void Vectors_Missing_AreRegenerated()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (first, _) = CreateTask(dialect);
        EnableVectors(first);
        first.Execute().ShouldBeTrue();
        File.Delete(Vectors("acme"));

        var (again, engine) = CreateTask(dialect);
        EnableVectors(again);
        again.Execute().ShouldBeTrue(engine.Summary);

        again.Regenerated.ShouldBeTrue();
        File.Exists(Vectors("acme")).ShouldBeTrue();
    }

    [Fact]
    public void Vectors_ForcedRegeneration_ReproducesThemByteForByte()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (first, _) = CreateTask(dialect);
        EnableVectors(first);
        first.Execute().ShouldBeTrue();
        byte[] before = File.ReadAllBytes(Vectors("acme"));

        var (forced, engine) = CreateTask(dialect);
        EnableVectors(forced);
        forced.Force = true;
        forced.Execute().ShouldBeTrue(engine.Summary);

        forced.Regenerated.ShouldBeTrue();
        File.ReadAllBytes(Vectors("acme")).ShouldBe(before);
    }

    /// <summary>
    /// The task stages XML with &lt;include&gt; paths rewritten to bare names, so a dialect that includes
    /// by relative path stages to different text. The vectors must still record the ORIGINAL file's hash,
    /// or a consumer's staleness check against MavlinkBuildInfo.XmlHashes would always fail.
    /// </summary>
    [Fact]
    public void Vectors_RecordTheOriginalXmlHash_WhenStagingRewroteIncludes()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string upstream = Path.Combine(_root, "upstream");
        Directory.CreateDirectory(upstream);
        foreach (string file in (string[])["common.xml", "standard.xml", "minimal.xml"])
        {
            File.Copy(Path.Combine(UpstreamXml, file), Path.Combine(upstream, file));
        }

        string dialect = WriteDialect(xml: AcmeXml.Replace("<include>common.xml</include>", "<include>../upstream/common.xml</include>"));
        var (task, engine) = CreateTask(dialect);
        task.IncludePaths = [];
        EnableVectors(task);

        task.Execute().ShouldBeTrue(engine.Summary);

        string original = BuildInfo.HashText(dialect);
        string staged = BuildInfo.HashText(Path.Combine(_root, "obj", "mavgen", "0", "xml", "acme.xml"));
        staged.ShouldNotBe(original, "precondition: staging rewrote the include");
        ReadJson(Vectors("acme")).GetProperty("xmlHash").GetString().ShouldBe(original);
    }

    /// <summary>Emit="all" writes a vector file for every file it generates code for, all in the one folder.</summary>
    [Fact]
    public void Vectors_EmitAll_CoverEveryGeneratedFile()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());
        task.Dialects[0].SetMetadata("Emit", "all");
        EnableVectors(task);

        task.Execute().ShouldBeTrue(engine.Summary);

        foreach (string name in (string[])["acme", "common", "standard", "minimal"])
        {
            string source = name == "acme" ? Path.Combine(_root, "defs", "acme.xml") : Path.Combine(UpstreamXml, name + ".xml");
            var vectors = ReadJson(Vectors(name));
            vectors.GetProperty("dialect").GetString().ShouldBe(name);
            vectors.GetProperty("xmlHash").GetString().ShouldBe(BuildInfo.HashText(source));
        }
    }

    /// <summary>Two dialects whose vectors would be the same file in the same folder: refused, as for code.</summary>
    [Fact]
    public void Vectors_TwoDialectsWritingTheSameFile_IsMAVGEN024()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string acme = WriteDialect();
        string other = Path.Combine(_root, "elsewhere", "acme.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, AcmeXml.Replace("42777", "42797").Replace("42778", "42798"));

        var (task, engine) = CreateTask(acme);
        var first = new TaskItem(acme);
        first.SetMetadata("Namespace", "Acme.Mavlink");
        first.SetMetadata("GenerateVectors", "true");
        var second = new TaskItem(other);
        second.SetMetadata("Namespace", "Other.Mavlink");
        second.SetMetadata("GenerateVectors", "true");
        task.Dialects = [first, second];
        task.VectorsDirectory = VectorsFolder;

        task.Execute().ShouldBeFalse();
        engine.Errors.ShouldContain(e => e.Code == "MAVGEN024");
    }

    [Fact]
    public void Vectors_OnAMavlink1Dialect_AreAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        EnableVectors(task);
        task.Dialects[0].SetMetadata("WireProtocol", "1.0");

        task.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN025");
        error.Message.ShouldNotBeNull().ShouldContain("MAVLink 2 only");
    }

    [Fact]
    public void Vectors_InvalidMetadata_IsAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.Dialects[0].SetMetadata("GenerateVectors", "yes");

        task.Execute().ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("MAVGEN025");
    }

    [Fact]
    public void Vectors_WithoutTheVectorGenerator_IsAnError()
    {
        // A generator folder with the C# path only, as an older package or a partial checkout would have.
        string partial = Path.Combine(_root, "partial-generator");
        foreach (string file in MavlinkGenerate.GeneratorFiles)
        {
            string target = Path.Combine(partial, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(GeneratorPath, file), target);
        }

        var (task, engine) = CreateTask(WriteDialect());
        task.GeneratorPath = partial;
        EnableVectors(task);

        task.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN030");
        error.Message.ShouldNotBeNull().ShouldContain("MavlinkGenerateVectors");
    }

    /// <summary>
    /// RelativeDirectory exists because the task targets netstandard2.0, which lacks
    /// Path.GetRelativePath. The tests run on .NET 10, which has it, so it is the reference: for folders
    /// built with Path.Combine under this test's root, the result must be Path.GetRelativePath's, in the
    /// manifest's form ('/'-separated, trailing '/', empty for the same folder). Runs on every OS, and
    /// takes each OS's case rules from .NET itself (repo vs Repo: one folder on Windows, two elsewhere).
    /// </summary>
    [Theory]
    [InlineData(new[] { "src", "Proj", "Generated" }, new[] { "tests", "vectors" }, false)]
    [InlineData(new[] { "Generated" }, new[] { "Generated" }, false)]
    [InlineData(new[] { "Generated" }, new[] { "Generated", "vectors" }, false)]
    [InlineData(new[] { "Generated" }, new[] { "Tests #1" }, true)]
    [InlineData(new[] { "repo", "Generated" }, new[] { "Repo", "vectors" }, false)]
    public void RelativeDirectory_MatchesPathGetRelativePath(string[] fromSegments, string[] toSegments, bool trailingSeparator)
    {
        string from = Path.Combine([_root, .. fromSegments]);
        string to = Path.Combine([_root, .. toSegments]);
        if (trailingSeparator)
        {
            from += Path.DirectorySeparatorChar;
            to += Path.DirectorySeparatorChar;
        }

        // GetRelativePath keeps a trailing separator when the input had one; the manifest form adds exactly one.
        string reference = Path.TrimEndingDirectorySeparator(Path.GetRelativePath(from, to));
        string expected = reference == "." ? string.Empty : reference.Replace(Path.DirectorySeparatorChar, '/') + "/";

        MavlinkGenerate.RelativeDirectory(from, to).ShouldBe(expected);
    }

    /// <summary>The exact form written into the manifest, pinned once.</summary>
    [Fact]
    public void RelativeDirectory_IsForwardSlashed_WithATrailingSlash()
    {
        string from = Path.Combine(_root, "src", "Proj", "Generated");
        string to = Path.Combine(_root, "tests", "vectors");

        MavlinkGenerate.RelativeDirectory(from, to).ShouldBe("../../../tests/vectors/");
    }

    /// <summary>Only Windows has drives: across them there is no relative path, and the task reports it.</summary>
    [Fact]
    public void RelativeDirectory_AcrossDrives_IsNull()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has drive letters.");

        MavlinkGenerate.RelativeDirectory(@"C:\repo\Generated", @"D:\vectors").ShouldBeNull();
    }

    /// <summary>
    /// Project files are written with '\'. On Linux that is a filename character, so every path the task
    /// combines itself is normalised to the OS separator first. The inputs are literal on purpose: they are
    /// what a project file contains, whichever OS builds it.
    /// </summary>
    [Theory]
    [InlineData(@"..\..\tests\vectors\")]
    [InlineData("../../tests/vectors/")]
    [InlineData(@"..\../tests\vectors/")]
    public void NormalizeSeparators_UsesTheOsSeparatorThroughout(string projectFileText)
    {
        string expected = Path.Combine("..", "..", "tests", "vectors") + Path.DirectorySeparatorChar;

        MavlinkGenerate.NormalizeSeparators(projectFileText).ShouldBe(expected);
    }

    /// <summary>
    /// The property form with Windows separators, as a csproj usually has it, lands in the right folder on
    /// every OS -- not in a folder whose name contains backslashes.
    /// </summary>
    [Fact]
    public void Vectors_BackslashFolderInTheProperty_ResolvesOnEveryOs()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());
        task.GenerateVectors = true;
        task.VectorsDirectory = @"tests\vectors\"; // literal: the text of a Windows-authored project file

        task.Execute().ShouldBeTrue(engine.Summary);

        File.Exists(Vectors("acme")).ShouldBeTrue();
        Directory.GetDirectories(_root, "*", SearchOption.AllDirectories)
                 .Select(Path.GetFileName)
                 .ShouldNotContain(name => name!.Contains('\\'), "no folder named with a backslash");
    }

    [Fact]
    public void LineEndingsAlone_DoNotTriggerRegeneration()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect(xml: AcmeXml.Replace("\r\n", "\n"));
        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        File.WriteAllText(dialect, AcmeXml.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        var (again, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));

        again.Execute().ShouldBeTrue(engine.Summary);
        again.Regenerated.ShouldBeFalse();
    }

    [Fact]
    public void ChangedXml_Regenerates()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        File.WriteAllText(dialect, AcmeXml.Replace("Status.", "Status, edited."));
        var (again, engine) = CreateTask(dialect);

        again.Execute().ShouldBeTrue(engine.Summary);
        again.Regenerated.ShouldBeTrue();
        File.ReadAllText(Generated(AcmeMessage)).ShouldContain("Status, edited.");
    }

    [Fact]
    public void ChangedNamespace_Regenerates()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        var (again, engine) = CreateTask(dialect, @namespace: "Other.Mavlink");

        again.Execute().ShouldBeTrue(engine.Summary);
        again.Regenerated.ShouldBeTrue();
        File.ReadAllText(Generated(AcmeMessage)).ShouldContain("namespace Other.Mavlink;");
    }

    [Fact]
    public void ChangedXml_WithoutPython_FailsWithAClearError()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();
        File.WriteAllText(dialect, AcmeXml.Replace("Status.", "Status, edited."));

        var (again, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));

        again.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN010");
        error.Message.ShouldNotBeNull().ShouldContain("XML or the generator changed");
    }

    [Fact]
    public void NoManifest_WithoutPython_FailsWithAClearError()
    {
        var (task, engine) = CreateTask(WriteDialect(), python: Path.Combine(_root, "no-such-python.exe"));

        task.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN010");
        error.Message.ShouldNotBeNull().ShouldContain("code is missing", customMessage: "nothing changed; the files were never generated or committed");
    }

    [Fact]
    public void CollisionWithAnotherDialect_IsAWarningOnTheUsersFile()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        // 42001 is MAV_CMD_SOLO_BTN_FLY_CLICK in ardupilotmega.xml.
        string dialect = WriteDialect(xml: AcmeXml.Replace("42777", "42001"));
        var (task, engine) = CreateTask(dialect);
        task.CheckAgainst = [new TaskItem(Path.Combine(UpstreamXml, "ardupilotmega.xml"))];

        task.Execute().ShouldBeTrue(engine.Summary);

        var warning = engine.Warnings.ShouldHaveSingleItem();
        warning.Code.ShouldBe("MAVGEN002");
        warning.File.ShouldBe(dialect, "reported against the user's file, not the staged copy");
    }

    [Fact]
    public void FilesNoLongerGenerated_AreRemoved_OthersAreLeftAlone()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (all, _) = CreateTask(dialect);
        all.Dialects[0].SetMetadata("Emit", "all");
        all.Execute().ShouldBeTrue();
        File.Exists(Generated("common/mavlink_battery_status_t.g.cs")).ShouldBeTrue();
        File.Exists(Generated("minimal/mavlink_heartbeat_t.g.cs")).ShouldBeTrue();
        File.WriteAllText(Generated("HandWritten.cs"), "// mine");

        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        Directory.Exists(Generated("common")).ShouldBeFalse("a folder emptied of stale output goes too");
        Directory.Exists(Generated("minimal")).ShouldBeFalse();
        File.Exists(Generated(AcmeMessage)).ShouldBeTrue();
        File.Exists(Generated("HandWritten.cs")).ShouldBeTrue();
    }

    /// <summary>
    /// Two dialects that both generate the same include would write the same files twice, and the
    /// second would silently replace the first. That is refused, and nothing is published.
    /// </summary>
    [Fact]
    public void TwoDialectsGeneratingTheSameFile_IsAnError_AndPublishesNothing()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string acme = WriteDialect();
        string beta = WriteDialect("beta.xml", AcmeXml.Replace("42777", "42787").Replace("42778", "42788")
                                                      .Replace("ACME_", "BETA_"));
        var (task, engine) = CreateTask(acme);

        var acmeItem = new TaskItem(acme);
        acmeItem.SetMetadata("Emit", "all");
        var betaItem = new TaskItem(beta);
        betaItem.SetMetadata("Emit", "all");
        task.Dialects = [acmeItem, betaItem];

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN024");
        // Whichever shared file is met first; all three of common's closure are shared.
        error.Message.ShouldNotBeNull().ShouldMatch(@"^Two dialects generate (common|standard|minimal)/\S+\.g\.cs\.");
        error.File.ShouldBe(beta, "reported against the second dialect to generate it");
        Directory.Exists(GeneratedDir).ShouldBeFalse("nothing is published when generation fails");
    }

    [Fact]
    public void AHandWrittenFile_InAGeneratedFolder_KeepsTheFolder()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        var (all, _) = CreateTask(dialect);
        all.Dialects[0].SetMetadata("Emit", "all");
        all.Execute().ShouldBeTrue();
        File.WriteAllText(Generated("common/Extensions.cs"), "// mine");

        CreateTask(dialect).Task.Execute().ShouldBeTrue();

        File.Exists(Generated("common/Extensions.cs")).ShouldBeTrue();
        Directory.EnumerateFiles(Generated("common")).ShouldHaveSingleItem("only the generated files were removed");
    }

    [Fact]
    public void UpgradingFromTheSingleFileLayout_RemovesTheOldFile()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();

        // What an earlier generator left behind: one file per dialect, listed in a manifest whose
        // inputs hash can no longer match (the generator changed).
        Directory.CreateDirectory(GeneratedDir);
        File.WriteAllText(Generated("acme.g.cs"), "// old layout");
        File.WriteAllText(Generated("MavlinkBuildInfo.g.cs"),
            "// inputs-hash: " + new string('0', 64) + "\n// output: acme.g.cs\n");

        var (task, engine) = CreateTask(dialect);
        task.Execute().ShouldBeTrue(engine.Summary);

        task.Regenerated.ShouldBeTrue();
        File.Exists(Generated("acme.g.cs")).ShouldBeFalse();
        File.Exists(Generated(AcmeMessage)).ShouldBeTrue();
        File.ReadAllText(Generated("MavlinkBuildInfo.g.cs")).ShouldNotContain("// output: acme.g.cs");
    }

    // ---- MavlinkBuildInfo -------------------------------------------------------------------------
    // The MSBuild side (the version stamp, the value at run time) is in MsBuildIntegrationTests.

    [Fact]
    public void BuildInfo_IsInternal_WithAPackageVersionMember()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (task, engine) = CreateTask(WriteDialect());

        task.Execute().ShouldBeTrue(engine.Summary);

        string buildInfo = File.ReadAllText(Generated("MavlinkBuildInfo.g.cs"));
        buildInfo.ShouldContain("internal static class MavlinkBuildInfo");
        buildInfo.ShouldContain("public static string? PackageVersion { get; } = ReadPackageVersion();");
        buildInfo.ShouldContain("#nullable enable", customMessage: "string? needs a nullable context in an auto-generated file");
        buildInfo.ShouldNotContain("using ", customMessage: "no usings: consumers may have implicit usings off");
    }

    [Fact]
    public void BuildInfoPublic_EmitsAPublicClass_AndIsAnInput()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string dialect = WriteDialect();
        CreateTask(dialect).Task.Execute().ShouldBeTrue();
        string internalHash = BuildInfo.TryRead(Generated("MavlinkBuildInfo.g.cs"))!.InputsHash;

        var (task, engine) = CreateTask(dialect);
        task.BuildInfoPublic = true;
        task.Execute().ShouldBeTrue(engine.Summary);

        task.Regenerated.ShouldBeTrue("switching it regenerates");
        BuildInfo.TryRead(Generated("MavlinkBuildInfo.g.cs"))!.InputsHash.ShouldNotBe(internalHash);
        File.ReadAllText(Generated("MavlinkBuildInfo.g.cs")).ShouldContain("public static class MavlinkBuildInfo");
    }

    [Fact]
    public void ManifestFromAnOlderFormat_Regenerates()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        // Committed code from a package before MavlinkBuildInfo.PackageVersion: its manifest (format 1) had
        // no "buildinfo" line, so its inputs hash differs for the same XML and upgrading regenerates once,
        // picking up the new template, even though no generator file changed.
        string dialect = WriteDialect();
        var (first, firstEngine) = CreateTask(dialect);
        first.Execute().ShouldBeTrue(firstEngine.Summary);

        const string prefix = "MAVLink code generation inputs:\n";
        string current = firstEngine.Messages.Single(m => m.StartsWith(prefix)).Substring(prefix.Length);
        current.ShouldStartWith($"mavlink-net-codegen {MavlinkGenerate.ManifestFormat}\n");
        string format1 = current.Replace($"mavlink-net-codegen {MavlinkGenerate.ManifestFormat}\n", "mavlink-net-codegen 1\n")
                                .Replace("buildinfo internal\n", string.Empty);

        string buildInfoPath = Generated("MavlinkBuildInfo.g.cs");
        string written = File.ReadAllText(buildInfoPath);
        File.WriteAllText(buildInfoPath, written.Replace(BuildInfo.TryRead(buildInfoPath)!.InputsHash, BuildInfo.HashString(format1))
                                                .Replace("    public static string? PackageVersion", "    // (older template)"));

        var (task, engine) = CreateTask(dialect);
        task.Execute().ShouldBeTrue(engine.Summary);

        task.Regenerated.ShouldBeTrue();
        File.ReadAllText(buildInfoPath).ShouldBe(written, "the current template, as a fresh generation writes it");
    }

    // ---- message extensions ----------------------------------------------------------------------
    //
    // Fields after <extensions/> are MAVLink 2 extension fields
    // (https://mavlink.io/en/guide/define_xml_element.html#message_extensions):
    //  - they are sent after the base fields, in XML order, never reordered by size
    //    (https://mavlink.io/en/guide/serialization.html#field_reordering);
    //  - they are not part of CRC_EXTRA, so adding one doesn't break older peers
    //    (https://mavlink.io/en/guide/serialization.html#crc_extra);
    //  - MAVLink 1 doesn't send them, and MinPayloadLength (the base fields only) is what an older sender
    //    sends; a receiver zero-fills the rest.
    // The fields here are declared out of size order on purpose, in both parts, so reordering shows.

    private const string ExtensionsXml = """
        <?xml version="1.0"?>
        <mavlink>
          <messages>
            <message id="200" name="ACME_EXT">
              <description>Extensions.</description>
              <field type="uint8_t" name="small">1 byte.</field>
              <field type="uint32_t" name="big">4 bytes.</field>
              <field type="uint16_t" name="mid">2 bytes.</field>
              <extensions/>
              <field type="uint8_t" name="ext_small">1 byte.</field>
              <field type="uint64_t" name="ext_big">8 bytes.</field>
              <field type="uint16_t" name="ext_mid">2 bytes.</field>
            </message>
          </messages>
        </mavlink>
        """;

    private const string ExtensionsMessage = "acme_ext/mavlink_acme_ext_t.g.cs";

    // Generates ExtensionsXml (or a variant) with the given wire protocol and returns the message's source.
    private string GenerateExtensions(string wireProtocol, string xml = ExtensionsXml, string generatedDir = "Generated")
    {
        var (task, engine) = CreateTask(WriteDialect("acme_ext.xml", xml));
        task.Dialects[0].SetMetadata("WireProtocol", wireProtocol);
        task.GeneratedDirectory = Path.Combine(_root, generatedDir);

        task.Execute().ShouldBeTrue(engine.Summary);
        return File.ReadAllText(Path.Combine(_root, generatedDir, ExtensionsMessage.Replace('/', Path.DirectorySeparatorChar)));
    }

    // The struct's fields in declaration order, which is wire order (Sequential, Pack = 1).
    private static string[] FieldsInOrder(string source)
        => [.. System.Text.RegularExpressions.Regex.Matches(source, @"^\s*public (?:byte|sbyte|ushort|short|uint|int|ulong|long|float|double) (\w+);", System.Text.RegularExpressions.RegexOptions.Multiline)
                                                  .Select(m => m.Groups[1].Value)];

    private static int StaticInt(string source, string name)
        => int.Parse(System.Text.RegularExpressions.Regex.Match(source, $@"public static \w+ {name} => (\d+);").Groups[1].Value);

    [Fact]
    public void Extensions_FollowTheBaseFields_InXmlOrder_OutsideTheMinimumLength()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");

        string source = GenerateExtensions("2.0");

        // Base fields largest first; extensions after them exactly as declared (the 8-byte one is not moved up).
        FieldsInOrder(source).ShouldBe(["big", "mid", "small", "ext_small", "ext_big", "ext_mid"]);
        StaticInt(source, "MinPayloadLength").ShouldBe(4 + 2 + 1, "the base fields only: what MAVLink 1 or an older sender sends");
        StaticInt(source, "PayloadLength").ShouldBe(4 + 2 + 1 + 1 + 8 + 2);
        source.ShouldContain("Pack = 1, Size = 18)");
    }

    [Fact]
    public void Extensions_AreNotPartOfCrcExtra()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");

        int withExtensions = StaticInt(GenerateExtensions("2.0"), "CrcExtra");

        // The spec's calculation over the base fields only, in wire order.
        withExtensions.ShouldBe(CrcExtra("ACME_EXT", ("uint32_t", "big"), ("uint16_t", "mid"), ("uint8_t", "small")));

        // And the same message without its extension fields gets the same CRC_EXTRA, so peers with and
        // without them still accept each other's frames.
        string withoutXml = string.Join("\n", ExtensionsXml.Split('\n').Where(l => !l.Contains("ext_") && !l.Contains("<extensions/>")));
        int without = StaticInt(GenerateExtensions("2.0", withoutXml, "GeneratedWithout"), "CrcExtra");
        without.ShouldBe(withExtensions);
    }

    [Fact]
    public void Mavlink1_LeavesExtensionFieldsOut()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");

        string source = GenerateExtensions("1.0");

        FieldsInOrder(source).ShouldBe(["big", "mid", "small"]);
        StaticInt(source, "PayloadLength").ShouldBe(7);
        StaticInt(source, "MinPayloadLength").ShouldBe(7);
        StaticInt(source, "CrcExtra").ShouldBe(StaticInt(GenerateExtensions("2.0", generatedDir: "GeneratedV2"), "CrcExtra"),
                                               "one CRC_EXTRA for both protocols");
    }

    /// <summary>
    /// CRC_EXTRA as the MAVLink spec defines it (https://mavlink.io/en/guide/serialization.html#crc_extra):
    /// CRC-16/MCRF4XX over "NAME " and then "type name " for each base field in wire order (array fields
    /// would add their length byte), folded to one byte. Written out here, independently of pymavlink.
    /// </summary>
    private static int CrcExtra(string message, params (string Type, string Name)[] baseFields)
    {
        ushort crc = 0xFFFF;
        void Accumulate(string text)
        {
            foreach (byte b in System.Text.Encoding.ASCII.GetBytes(text))
            {
                int tmp = b ^ (crc & 0xFF);
                tmp = (tmp ^ (tmp << 4)) & 0xFF;
                crc = (ushort)((crc >> 8) ^ (tmp << 8) ^ (tmp << 3) ^ (tmp >> 4));
            }
        }

        Accumulate(message + " ");
        foreach (var (type, name) in baseFields)
        {
            Accumulate(type + " ");
            Accumulate(name + " ");
        }

        return (crc & 0xFF) ^ (crc >> 8);
    }

    // ---- validation ------------------------------------------------------------------------------

    [Fact]
    public void MissingInclude_IsAnErrorNamingTheIncluder()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.IncludePaths = [];

        task.Execute().ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN023");
        error.File.ShouldEndWith("acme.xml");
    }

    [Fact]
    public void BadEmit_IsAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.Dialects[0].SetMetadata("Emit", "everything");

        task.Execute().ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("MAVGEN025");
    }

    [Fact]
    public void WrongGeneratorPath_IsAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.GeneratorPath = _root;

        task.Execute().ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("MAVGEN030");
    }

    [Fact]
    public void Package_BundlesEveryGeneratorFile()
    {
        string csproj = File.ReadAllText(Path.Combine(RepoRoot, "src", "MavLink.Net.CodeGen", "MavLink.Net.CodeGen.csproj"));

        foreach (string file in MavlinkGenerate.GeneratorFiles.Concat(MavlinkGenerate.VectorGeneratorFiles))
        {
            // pymavlink/generator/mavcrc.py is packed from $(_PymavlinkSource)generator\mavcrc.py.
            string source = "$(_PymavlinkSource)" + file.Substring("pymavlink/".Length).Replace('/', '\\');
            csproj.ShouldContain(source, customMessage: $"{file} is hashed and imported but not packed");
        }
    }

    [Fact]
    public void FailingGenerator_IsOneErrorNamingTheCause_AtItsLine()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        // A duplicate field: valid against the schema, so only mavparse catches it (on stdout).
        string xml = AcmeXml.Replace("name=\"label\"", "name=\"frame\"");
        string dialect = WriteDialect(xml: xml);
        var (task, engine) = CreateTask(dialect);

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN032");
        error.Message!.ShouldNotContain("\n");
        error.Message!.ShouldContain("ERROR: Duplicate field frame in message ACME_STATUS");
        error.Message!.ShouldNotContain("lxml");
        error.File.ShouldBe(dialect, "the user's file, not the staged copy");
        error.LineNumber.ShouldBe(LineOf(xml, "<message id=\"42778\""));
    }

    [Fact]
    public void DuplicateEnumValue_IsReportedAtTheDuplicate_NotAsTheLxmlWarning()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        string xml = AcmeXml.Replace(
            """<entry value="42777" name="MAV_CMD_ACME_PING"><description>Ping.</description></entry>""",
            """
            <entry value="42777" name="MAV_CMD_ACME_PING"><description>Ping.</description></entry>
                  <entry value="42777" name="MAV_CMD_ACME_PONG"><description>Pong.</description></entry>
            """);
        string dialect = WriteDialect(xml: xml);
        var (task, engine) = CreateTask(dialect);

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN032");
        error.Message!.ShouldContain("Duplicate enum values");
        error.Message!.ShouldContain("MAV_CMD_ACME_PONG");
        error.Message!.ShouldNotContain("lxml");
        error.Message!.ShouldNotContain("mavgen" + Path.DirectorySeparatorChar, customMessage: "both entries name the user's file, not the staged copy");
        error.File.ShouldBe(dialect);
        error.LineNumber.ShouldBe(LineOf(xml, "MAV_CMD_ACME_PONG"));
    }

    [Fact]
    public void DuplicateMessageId_IsReportedByName()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        // 0 is HEARTBEAT in minimal.xml.
        var (task, engine) = CreateTask(WriteDialect(xml: AcmeXml.Replace("id=\"42778\"", "id=\"0\"")));

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN032");
        error.Message!.ShouldContain("Duplicate message id 0");
    }

    [Fact]
    public void InvalidXml_IsReportedBeforePython_AllAtOnce()
    {
        // No Python needed: validation runs first.
        string xml = AcmeXml.Replace("type=\"uint8_t\"", "type=\"uint9_t\"").Replace("enum=\"MAV_FRAME\"", "enum=\"NOT_AN_ENUM\"");
        string dialect = WriteDialect(xml: xml);
        var (task, engine) = CreateTask(dialect, python: Path.Combine(_root, "no-such-python.exe"));

        task.Execute().ShouldBeFalse();

        engine.Errors.Select(e => e.Code).ShouldBe(["MAVGEN026", "MAVGEN028"], ignoreOrder: true);
        engine.Errors.ShouldAllBe(e => e.File == dialect && e.LineNumber == LineOf(xml, "uint9_t"));
    }

    [Fact]
    public void UpstreamFindings_AreMessages_NotWarnings()
    {
        // acme includes common.xml, whose GIMBAL_DEVICE_CAP_FLAGS doesn't fit its legacy uint16_t
        // cap_flags (deliberately). Validation runs before Python, so a missing Python ends the run
        // after it without hiding what it logged.
        var (task, engine) = CreateTask(WriteDialect(), python: Path.Combine(_root, "no-such-python.exe"));

        task.Execute();

        engine.Warnings.ShouldBeEmpty();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("MAVGEN010");
        engine.Messages.ShouldContain(m => m.StartsWith("MAVGEN004 (upstream, not reported as a warning): ")
                                           && m.Contains("common.xml(")
                                           && m.Contains("GIMBAL_DEVICE_CAP_FLAGS.GIMBAL_DEVICE_CAP_FLAGS_CAN_POINT_LOCATION_LOCAL = 65536"));
    }

    private static int LineOf(string xml, string text)
        => Array.FindIndex(xml.Split('\n'), l => l.Contains(text)) + 1;

    [Fact]
    public void IncludeFileResolver_FollowsIncludesTransitively_RootFirst()
    {
        var closure = IncludeFileResolver.Resolve(WriteDialect(), [UpstreamXml]);

        closure.Files.Select(Path.GetFileName).ShouldBe(["acme.xml", "common.xml", "standard.xml", "minimal.xml"]);
    }

    // ---- IncludeSearch -----------------------------------------------------------------------------
    //
    // A dialect file shared with another generator (e.g. firmware C) can sit next to that build's own,
    // older common.xml. IncludeSearch="path-first" makes MavlinkIncludePath (the bundled upstream XML) win.

    private const string DecoyCommonXml = """
        <?xml version="1.0"?>
        <mavlink>
          <messages>
            <message id="1" name="DECOY_COMMON">
              <description>Not upstream common.xml.</description>
              <field type="uint8_t" name="x">X.</field>
            </message>
          </messages>
        </mavlink>
        """;

    // acme.xml next to a decoy common.xml; returns acme.xml's path.
    private string WriteDialectNextToDecoyCommon()
    {
        string dialect = WriteDialect();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(dialect)!, "common.xml"), DecoyCommonXml);
        return dialect;
    }

    private string LocalCommon => Path.Combine(_root, "defs", "common.xml");

    private static string UpstreamCommon => Path.Combine(UpstreamXml, "common.xml");

    [Fact]
    public void IncludeSearch_PathFirst_PrefersTheIncludePath_OverTheIncludersFolder()
    {
        var closure = IncludeFileResolver.Resolve(WriteDialectNextToDecoyCommon(), [UpstreamXml], IncludeSearch.PathFirst);

        closure.Files.ShouldContain(UpstreamCommon);
        closure.Files.ShouldNotContain(LocalCommon, "the decoy next to the dialect is never part of the closure");
        closure.Files.Select(Path.GetFileName).ShouldBe(["acme.xml", "common.xml", "standard.xml", "minimal.xml"]);
    }

    [Fact]
    public void IncludeSearch_Default_IsLocalFirst_Unchanged()
    {
        string dialect = WriteDialectNextToDecoyCommon();

        IncludeFileResolver.Resolve(dialect, [UpstreamXml]).Files.ShouldBe([dialect, LocalCommon]);
        IncludeFileResolver.Resolve(dialect, [UpstreamXml], IncludeSearch.LocalFirst).Files.ShouldBe([dialect, LocalCommon]);
    }

    [Fact]
    public void IncludeSearch_PathFirst_StillFindsAnIncludeThatIsOnlyNextToTheFile()
    {
        string dialect = WriteDialect(xml: AcmeXml.Replace("<include>common.xml</include>",
                                                           "<include>common.xml</include>\n  <include>acme_extra.xml</include>"));
        string extra = WriteDialect("acme_extra.xml", "<?xml version=\"1.0\"?>\n<mavlink>\n  <messages/>\n</mavlink>\n");

        var closure = IncludeFileResolver.Resolve(dialect, [UpstreamXml], IncludeSearch.PathFirst);

        closure.Files.ShouldContain(extra);
        closure.Files.ShouldContain(UpstreamCommon);
    }

    [Fact]
    public void IncludeSearch_PathFirst_MissingInclude_ListsTheFolders_InSearchOrder()
    {
        string dialect = WriteDialect(xml: AcmeXml.Replace("common.xml", "nowhere.xml"));

        var ex = Should.Throw<CodeGenException>(() => IncludeFileResolver.Resolve(dialect, [UpstreamXml], IncludeSearch.PathFirst));

        ex.Code.ShouldBe("MAVGEN023");
        ex.Message.ShouldBe($"Included file nowhere.xml not found in MavlinkIncludePath ({UpstreamXml}) or next to acme.xml (IncludeSearch=\"path-first\").");
    }

    [Theory]
    [InlineData("path-first", true)]
    [InlineData("PATH-FIRST", true)]
    [InlineData("local-first", false)]
    [InlineData("", false)]
    public void IncludeSearch_Metadata_DecidesWhichCommonXmlIsGeneratedAgainst(string metadata, bool upstream)
    {
        // The inputs manifest (logged before Python is looked for) names every XML file in the closure
        // with its hash, so no Python is needed to see which common.xml was picked.
        var (task, engine) = CreateTask(WriteDialectNextToDecoyCommon(), python: Path.Combine(_root, "no-such-python.exe"));
        task.Dialects[0].SetMetadata("IncludeSearch", metadata);

        task.Execute();

        string expected = BuildInfo.HashText(upstream ? UpstreamCommon : LocalCommon);
        engine.Messages.ShouldContain(m => m.Contains("xml common.xml " + expected));
    }

    [Fact]
    public void IncludeSearch_PathFirst_GeneratesAgainstTheBundledCommon_NextToADecoy()
    {
        // acme.xml's field uses MAV_FRAME, which only the real common.xml defines.
        var (localFirst, localEngine) = CreateTask(WriteDialectNextToDecoyCommon(), python: Path.Combine(_root, "no-such-python.exe"));
        localFirst.Execute().ShouldBeFalse();
        localEngine.Errors.ShouldContain(e => e.Code == "MAVGEN028" && e.Message!.Contains("MAV_FRAME"), "local-first picks up the decoy");

        Assert.SkipUnless(HasPython, "Python 3 not found.");
        var (pathFirst, engine) = CreateTask(WriteDialectNextToDecoyCommon());
        pathFirst.Dialects[0].SetMetadata("IncludeSearch", "path-first");

        pathFirst.Execute().ShouldBeTrue(engine.Summary);
        File.ReadAllText(Generated(AcmeMessage)).ShouldContain("public global::MavLink.Net.Dialects.Common.MAV_FRAME frame;");
    }

    [Fact]
    public void IncludeSearch_InvalidValue_IsAnError()
    {
        var (task, engine) = CreateTask(WriteDialect());
        task.Dialects[0].SetMetadata("IncludeSearch", "upstream-first");

        task.Execute().ShouldBeFalse();

        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("MAVGEN025");
        error.Message.ShouldBe("IncludeSearch must be 'local-first' or 'path-first', not 'upstream-first'.");
        error.File.ShouldEndWith("acme.xml");
    }

    [Theory]
    [InlineData("common", "Common")]
    [InlineData("ASLUAV", "Asluav")]
    [InlineData("all_dialects", "AllDialects")]
    [InlineData("3dr", "_3dr")]
    public void Pascal_MatchesTheGeneratorsDialectClassNames(string basename, string expected)
        => MavlinkGenerate.Pascal(basename).ShouldBe(expected);

    [Theory]
    [InlineData(@"C:\d\acme.xml: warning MAVGEN001: message id 150 ...", false, "MAVGEN001", @"C:\d\acme.xml", 0)]
    [InlineData(@"C:\d\acme.xml(12): warning MAVGEN002: MAV_CMD 42001 ...", false, "MAVGEN002", @"C:\d\acme.xml", 12)]
    public void MavgenOutput_ParsesCanonicalDiagnostics(string line, bool isError, string code, string file, int lineNumber)
    {
        var d = MavgenOutput.Parse(line).ShouldNotBeNull();
        d.IsError.ShouldBe(isError);
        d.Code.ShouldBe(code);
        d.File.ShouldBe(file);
        d.Line.ShouldBe(lineNumber);
    }

    [Fact]
    public void MavgenOutput_IgnoresOrdinaryLines_AndTheLxmlNotice()
    {
        MavgenOutput.Parse("Parsing common.xml").ShouldBeNull();
        MavgenOutput.Parse("WARNING: Failed to import lxml module etree. XML validation will not be performed").ShouldBeNull();
        MavgenOutput.Parse("WARNING: a real warning").ShouldNotBeNull().Code.ShouldBe("MAVGEN000");
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MavLink.Net.CodeGen.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repo root not found.");
    }

    /// <summary>A build engine that records what the task logs.</summary>
    private sealed class RecordingEngine : IBuildEngine
    {
        public List<BuildErrorEventArgs> Errors { get; } = [];

        public List<BuildWarningEventArgs> Warnings { get; } = [];

        public List<string> Messages { get; } = [];

        public string Summary => string.Join("\n", Errors.Select(e => $"{e.Code}: {e.Message}").Concat(Warnings.Select(w => $"{w.Code}: {w.Message}")));

        public bool ContinueOnError => false;

        public int LineNumberOfTaskNode => 0;

        public int ColumnNumberOfTaskNode => 0;

        public string ProjectFileOfTaskNode => "test.csproj";

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => true;

        public void LogCustomEvent(CustomBuildEventArgs e) { }

        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e);

        public void LogMessageEvent(BuildMessageEventArgs e) => Messages.Add(e.Message ?? string.Empty);

        public void LogWarningEvent(BuildWarningEventArgs e) => Warnings.Add(e);
    }
}
