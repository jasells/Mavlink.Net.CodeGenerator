namespace MavLink.Net.CodeGen.Tests;

/// <summary>
/// DialectValidator, the XML checks the task runs before mavgen (no Python needed), and the MAVGEN032
/// failure summary.
/// </summary>
public sealed class DialectValidatorTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string UpstreamXml = Path.Combine(RepoRoot, "external", "mavlink", "message_definitions", "v1.0");
    private static readonly DialectValidator Validator = new(Path.Combine(RepoRoot, "external", "pymavlink", "generator", "mavschema.xsd"));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mavlink-codegen-tests", Guid.NewGuid().ToString("N"));

    public DialectValidatorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // Standalone (no includes), so each test sees only its own problems. Line numbers matter: the
    // raw string starts at line 1 with the XML declaration.
    private static string Dialect(string enums = "", string messages = DefaultMessage) => $"""
        <?xml version="1.0"?>
        <mavlink>
          <enums>
            <enum name="ACME_MODE">
              <entry value="1" name="ACME_MODE_IDLE"/>
              <entry value="2" name="ACME_MODE_RUN"/>
            </enum>
        {enums}
          </enums>
          <messages>
        {messages}
          </messages>
        </mavlink>
        """;

    private const string DefaultMessage = """
            <message id="42000" name="ACME_STATUS">
              <description>Status.</description>
              <field type="uint8_t" name="mode" enum="ACME_MODE">Mode.</field>
            </message>
        """;

    private IReadOnlyList<DialectValidator.Diagnostic> Validate(string xml, string wireProtocol = "2.0")
    {
        string path = Path.Combine(_root, "acme.xml");
        File.WriteAllText(path, xml);
        return Validator.Validate(IncludeFileResolver.Resolve(path, []), wireProtocol);
    }

    private static int LineOf(string xml, string text)
        => Array.FindIndex(xml.Split('\n'), l => l.Contains(text)) + 1;

    [Fact]
    public void ValidDialect_HasNoDiagnostics()
        => Validate(Dialect()).ShouldBeEmpty();

    private static bool IsUpstream(string file) => file.StartsWith(UpstreamXml + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void UpstreamDialects_OnlyHaveTheKnownGimbalFlagsWidthIssue()
    {
        // Upstream XML checked unfiltered, so a new upstream problem (or a validator false positive)
        // fails here rather than being silently suppressed for consumers.
        var found = new List<string>();
        foreach (string file in Directory.GetFiles(UpstreamXml, "*.xml"))
        {
            var closure = IncludeFileResolver.Resolve(file, []);
            found.AddRange(Validator.Validate(closure, "2.0").Select(d => $"{Path.GetFileName(d.File)}: {d.Code}: {d.Text}"));
        }

        // common.xml, deliberately (mavlink/mavlink#2414, 2026-03): GIMBAL_DEVICE_CAP_FLAGS gained 32-bit flags
        // (65536, 131072) for the new GIMBAL_DEVICE_INFORMATION.cap_flags2 (uint32_t) extension, while the
        // legacy cap_flags (uint16_t) keeps naming the same enum and carries only the low 16 bits.
        var distinct = found.Distinct().ToList();
        distinct.ShouldAllBe(f => f.StartsWith("common.xml: MAVGEN004: GIMBAL_DEVICE_CAP_FLAGS.GIMBAL_DEVICE_CAP_FLAGS_CAN_POINT_LOCATION_"));
        distinct.Count.ShouldBe(2);
    }

    [Fact]
    public void FindingsInUpstreamFiles_AreMarkedUpstream()
    {
        var found = Directory.GetFiles(UpstreamXml, "*.xml")
                             .SelectMany(file => Validator.Validate(IncludeFileResolver.Resolve(file, []), "2.0", IsUpstream))
                             .ToList();

        found.ShouldNotBeEmpty("the known gimbal flags case");
        found.ShouldAllBe(d => d.Upstream);
    }

    [Fact]
    public void UsersFieldTooNarrowForAnUpstreamEnum_IsReportedAtTheField()
    {
        // MAV_SYS_STATUS_SENSOR (common.xml) has values far above 255.
        string xml = Dialect().Replace("<mavlink>", "<mavlink>\n  <include>common.xml</include>")
                              .Replace("enum=\"ACME_MODE\"", "enum=\"MAV_SYS_STATUS_SENSOR\"");
        string path = Path.Combine(_root, "acme.xml");
        File.WriteAllText(path, xml);

        var d = Validator.Validate(IncludeFileResolver.Resolve(path, [UpstreamXml]), "2.0", IsUpstream).Where(x => !x.Upstream).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN004");
        d.File.ShouldBe(path);
        d.Line.ShouldBe(LineOf(xml, "MAV_SYS_STATUS_SENSOR"));
        d.Text.ShouldStartWith("ACME_STATUS.mode (uint8_t, max 255) can't carry every value of MAV_SYS_STATUS_SENSOR:");
    }

    [Fact]
    public void NameWithASpace_IsASchemaError_AtItsLine()
    {
        string xml = Dialect(enums: """
                <enum name="BAD NAME">
                  <entry value="1" name="X"/>
                </enum>
            """);

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN026");
        d.IsError.ShouldBeTrue();
        d.Line.ShouldBe(LineOf(xml, "BAD NAME"));
        d.File.ShouldEndWith("acme.xml");
    }

    [Fact]
    public void UnknownFieldType_IsASchemaError()
    {
        string xml = Dialect().Replace("type=\"uint8_t\"", "type=\"uint9_t\"");

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN026");
        d.Text.ShouldContain("uint9_t");
        d.Line.ShouldBe(LineOf(xml, "uint9_t"));
    }

    [Fact]
    public void SeveralProblems_AreAllReported()
    {
        string xml = Dialect()
            .Replace("value=\"1\"", "value=\"one\"")
            .Replace("name=\"ACME_MODE_RUN\"", "name=\"ACME MODE RUN\"");

        Validate(xml).Select(d => d.Line).ShouldBe([LineOf(xml, "value=\"one\""), LineOf(xml, "ACME MODE RUN")]);
    }

    [Fact]
    public void ReservedWordName_IsAnError()
    {
        string xml = Dialect().Replace("name=\"mode\"", "name=\"class\"");

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN027");
        d.Line.ShouldBe(LineOf(xml, "name=\"class\""));
    }

    [Fact]
    public void FieldReferencingAMissingEnum_IsAnError()
    {
        string xml = Dialect().Replace("enum=\"ACME_MODE\"", "enum=\"NOT_AN_ENUM\"");

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN028");
        d.Text.ShouldBe("Enum NOT_AN_ENUM in ACME_STATUS.mode does not exist.");
        d.Line.ShouldBe(LineOf(xml, "NOT_AN_ENUM"));
    }

    [Fact]
    public void CommandParamReferencingAMissingEnum_IsAnError()
    {
        string xml = Dialect(enums: """
                <enum name="MAV_CMD">
                  <entry value="42001" name="MAV_CMD_ACME_GO">
                    <param index="1" enum="NOPE">Mode.</param>
                  </entry>
                </enum>
            """);

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN028");
        d.Text.ShouldContain("NOPE");
        d.Line.ShouldBe(LineOf(xml, "enum=\"NOPE\""));
    }

    [Fact]
    public void EnumReferences_ResolveAcrossTheClosure()
    {
        string path = Path.Combine(_root, "acme.xml");
        File.WriteAllText(path, Dialect().Replace("<mavlink>", "<mavlink>\n  <include>common.xml</include>")
                                         .Replace("enum=\"ACME_MODE\"", "enum=\"MAV_FRAME\""));

        Validator.Validate(IncludeFileResolver.Resolve(path, [UpstreamXml]), "2.0", IsUpstream).Where(d => !d.Upstream).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("char[247]", false)] // 247 + 8 = 255: the limit
    [InlineData("char[248]", true)]
    public void PayloadOver255Bytes_IsAnError(string text, bool error)
    {
        string xml = Dialect(messages: $"""
                <message id="42001" name="ACME_BIG">
                  <description>Big.</description>
                  <field type="uint64_t" name="time">Time.</field>
                  <extensions/>
                  <field type="{text}" name="text">Text.</field>
                </message>
            """);

        var diagnostics = Validate(xml);
        if (error)
        {
            var d = diagnostics.ShouldHaveSingleItem();
            d.Code.ShouldBe("MAVGEN029");
            d.Text.ShouldContain("256-byte");
            d.Line.ShouldBe(LineOf(xml, "ACME_BIG"));
        }
        else
        {
            diagnostics.ShouldBeEmpty();
        }
    }

    [Fact]
    public void MessageIdOver255_IsAWarning_OnMavlink1Only()
    {
        string xml = Dialect().Replace("id=\"42000\"", "id=\"300\"");

        Validate(xml).ShouldBeEmpty();

        var d = Validate(xml, "1.0").ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN003");
        d.IsError.ShouldBeFalse();
        d.Line.ShouldBe(LineOf(xml, "id=\"300\""));
    }

    [Fact]
    public void Mavlink1_IgnoresExtensionFields_InThePayloadSize()
    {
        string xml = Dialect(messages: """
                <message id="200" name="ACME_BIG">
                  <description>Big.</description>
                  <field type="uint64_t" name="time">Time.</field>
                  <extensions/>
                  <field type="char[250]" name="text">Text.</field>
                </message>
            """);

        Validate(xml, "1.0").ShouldBeEmpty();
        Validate(xml, "2.0").ShouldHaveSingleItem().Code.ShouldBe("MAVGEN029");
    }

    [Theory]
    [InlineData("uint8_t", true)]
    [InlineData("uint16_t", false)]
    public void EnumValueTooWideForTheField_IsAWarning_AtTheEntry(string type, bool warns)
    {
        string xml = Dialect().Replace("value=\"2\"", "value=\"4096\"").Replace("type=\"uint8_t\"", $"type=\"{type}\"");

        var diagnostics = Validate(xml);
        if (warns)
        {
            var d = diagnostics.ShouldHaveSingleItem();
            d.Code.ShouldBe("MAVGEN004");
            d.IsError.ShouldBeFalse();
            d.Line.ShouldBe(LineOf(xml, "value=\"4096\""));
            d.Text.ShouldContain("ACME_MODE.ACME_MODE_RUN = 4096");
            d.Text.ShouldContain("ACME_STATUS.mode (uint8_t, max 255)");
        }
        else
        {
            diagnostics.ShouldBeEmpty();
        }
    }

    [Fact]
    public void AutoAssignedEnumValue_IsWidthChecked()
    {
        string xml = Dialect().Replace("<entry value=\"2\" name=\"ACME_MODE_RUN\"/>",
                                       "<entry value=\"255\" name=\"ACME_MODE_MAX\"/>\n      <entry name=\"ACME_MODE_OVER\"/>");

        var d = Validate(xml).ShouldHaveSingleItem();
        d.Code.ShouldBe("MAVGEN004");
        d.Text.ShouldContain("ACME_MODE_OVER = 256");
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData("0x1F", 31)]
    [InlineData("0b101", 5)]
    [InlineData("2**12", 4096)]
    public void TryParseInteger_AcceptsMavparsesForms(string text, int expected)
    {
        DialectValidator.TryParseInteger(text, out var value).ShouldBeTrue();
        ((int)value).ShouldBe(expected);
    }

    // ---- the MAVGEN032 summary ---------------------------------------------------------------------

    private const string LxmlWarning = "WARNING: Failed to import lxml module etree. Are lxml, libxml2 and libxslt installed? XML validation will not be performed";

    [Fact]
    public void Summarize_PrefersMavparsesStdoutError_OverTheLxmlWarning()
    {
        var output = new List<(bool, string)>
        {
            (true, LxmlWarning),
            (false, "Parsing C:\\d\\griffon.xml"),
            (false, "ERROR: Duplicate enum values:"),
            (true, "an unrelated stderr line in between"),
            (false, "\tMAV_SYS_STATUS_SENSOR_EXTENDED.MAV_SYS_STATUS_E1_BATTERY3 = 4096 @ C:\\d\\griffon.xml:167"),
            (false, "\tMAV_SYS_STATUS_SENSOR_EXTENDED.MAV_SYS_STATUS_E1_BATTERY2 = 4096 @ C:\\d\\griffon.xml:164"),
            (false, "Something after"),
        };

        string summary = MavgenOutput.Summarize(output);

        summary.ShouldBe("ERROR: Duplicate enum values: MAV_SYS_STATUS_SENSOR_EXTENDED.MAV_SYS_STATUS_E1_BATTERY3 = 4096 @ C:\\d\\griffon.xml:167; "
                         + "MAV_SYS_STATUS_SENSOR_EXTENDED.MAV_SYS_STATUS_E1_BATTERY2 = 4096 @ C:\\d\\griffon.xml:164");
        MavgenOutput.TryLocate(summary, out string file, out int line).ShouldBeTrue();
        file.ShouldBe("C:\\d\\griffon.xml");
        line.ShouldBe(167);
    }

    [Fact]
    public void Summarize_UsesTheExceptionLine_ForATraceback()
    {
        var output = new List<(bool, string)>
        {
            (false, "Parsing acme.xml"),
            (true, "Traceback (most recent call last):"),
            (true, "  File \"mavparse.py\", line 81, in __init__"),
            (true, "pymavlink.generator.mavparse.MAVParseError: unknown type 'uint9_t'"),
            (true, LxmlWarning),
        };

        MavgenOutput.Summarize(output).ShouldBe("pymavlink.generator.mavparse.MAVParseError: unknown type 'uint9_t'");
    }

    [Fact]
    public void Summarize_SaysSo_WhenThereIsNoOutput()
        => MavgenOutput.Summarize([(true, LxmlWarning), (false, "")]).ShouldBe("(no output)");

    [Theory]
    [InlineData("ERROR: Duplicate message id 150 for ACME (C:\\d\\acme.xml:12) also used by X (C:\\d\\b.xml:3)", "C:\\d\\acme.xml", 12)]
    [InlineData("MAVParseError: expected missing field \"type\" attribute at /home/u/acme.xml:40", "/home/u/acme.xml", 40)]
    [InlineData("ERROR: Duplicate enum names: A.B = 1 @ C:\\d\\acme.xml:7; A.B = 1 @ C:\\d\\acme.xml:5", "C:\\d\\acme.xml", 7)]
    public void TryLocate_FindsTheFirstLocation(string text, string file, int line)
    {
        MavgenOutput.TryLocate(text, out string f, out int l).ShouldBeTrue();
        f.ShouldBe(file);
        l.ShouldBe(line);
    }

    [Fact]
    public void TryLocate_IsFalse_WithoutALocation()
        => MavgenOutput.TryLocate("ERROR include tree can't be resolved, no base found!", out _, out _).ShouldBeFalse();

    [Fact]
    public void IsNoise_MatchesMavgensValidationNotices()
    {
        MavgenOutput.IsNoise(LxmlWarning).ShouldBeTrue();
        MavgenOutput.IsNoise("Validation skipped for C:\\d\\common.xml.").ShouldBeTrue();
        MavgenOutput.IsNoise("ERROR: Duplicate message id").ShouldBeFalse();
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
}
