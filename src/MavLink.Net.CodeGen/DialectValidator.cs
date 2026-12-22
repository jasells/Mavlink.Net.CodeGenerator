using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace MavLink.Net.CodeGen;

/// <summary>
/// Checks dialect XML before mavgen runs, so mistakes are reported with the file and line the user
/// edits, all at once, and without needing any Python package.
/// </summary>
/// <remarks>
/// <para>
/// mavgen validates against <c>mavschema.xsd</c> only when the Python <c>lxml</c> package is installed,
/// and silently skips it (plus its forbidden-name and missing-enum checks) otherwise. This does those
/// checks with the BCL instead, and the task runs mavgen with <c>--no-validate</c>.
/// </para>
/// <para>
/// It also checks what nothing in mavgen does: payloads over MAVLink's 255-byte limit, enum references
/// from MAV_CMD params, enum values too large for the fields that carry them, and messages that MAVLink 1
/// silently drops. Duplicate ids, names and enum values are left to mavparse, which reports them with
/// their location: reproducing its enum merging exactly is not worth the risk of disagreeing with it.
/// </para>
/// </remarks>
internal sealed class DialectValidator
{
    private readonly XmlSchemaSet _schema;

    /// <summary>Loads and compiles the schema, relaxed the way mavgen relaxes it without <c>--strict-units</c>.</summary>
    /// <param name="schemaPath"> The generator's <c>mavschema.xsd</c>. </param>
    public DialectValidator(string schemaPath)
    {
        try
        {
            var document = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(schemaPath, SafeSettings()))
            {
                document.Load(reader);
            }

            // mavgen replaces the strict SI_Unit list with xs:string unless --strict-units is given.
            var ns = new XmlNamespaceManager(document.NameTable);
            ns.AddNamespace("xs", XmlSchema.Namespace);
            foreach (XmlElement units in document.SelectNodes("/xs:schema/xs:attribute[@name='units']", ns)!)
            {
                units.SetAttribute("type", "xs:string");
            }

            _schema = new XmlSchemaSet { XmlResolver = null };
            using (var nodeReader = new XmlNodeReader(document))
            {
                _schema.Add(XmlSchema.Read(nodeReader, null)!);
            }

            _schema.Compile();
        }
        catch (Exception ex) when (ex is XmlException or XmlSchemaException or IOException)
        {
            throw new CodeGenException("MAVGEN030", $"The generator's XML schema could not be loaded: {schemaPath}: {ex.Message}", schemaPath);
        }
    }

    /// <summary>
    /// Checks every file in <paramref name="closure"/>; cross-file checks (enum references, enum widths)
    /// see the whole closure, as mavgen does.
    /// </summary>
    /// <param name="closure"> The dialect and everything it includes. </param>
    /// <param name="wireProtocol"> The dialect's <c>WireProtocol</c>, <c>1.0</c> or <c>2.0</c>. </param>
    /// <param name="isUpstream">
    /// Whether a file is the bundled upstream XML, which the user can't fix: what is found in it is marked
    /// <see cref="Diagnostic.Upstream"/>, for the task to log as information rather than as a warning or
    /// error. (Upstream common.xml deliberately has GIMBAL_DEVICE_CAP_FLAGS values that its legacy
    /// uint16_t cap_flags field can't hold, for example.) A problem between a user's file and an upstream
    /// one is reported in the user's.
    /// </param>
    /// <returns> Errors and warnings. </returns>
    public IReadOnlyList<Diagnostic> Validate(IncludeFileResolver closure, string wireProtocol, Func<string, bool>? isUpstream = null)
    {
        isUpstream ??= _ => false;
        var diagnostics = new List<Diagnostic>();
        var documents = new List<(string File, XDocument Xml)>();

        foreach (string file in closure.Files)
        {
            ValidateSchema(file, diagnostics);

            try
            {
                documents.Add((file, XDocument.Load(file, LoadOptions.SetLineInfo)));
            }
            catch (XmlException)
            {
                // Already reported by the schema pass, with its line.
            }
        }

        bool mavlink1 = wireProtocol == "1.0";
        var enums = MergeEnums(documents);

        foreach (var (file, xml) in documents)
        {
            CheckForbiddenNames(file, xml, diagnostics);
            CheckParamEnums(file, xml, enums, diagnostics);
        }

        var tooWide = new List<TooWide>();

        foreach (var (file, xml) in documents)
        {
            foreach (var message in xml.Root?.Elements("messages").Elements("message") ?? [])
            {
                string name = (string?)message.Attribute("name") ?? "?";

                // mavparse drops these before anything else looks at them.
                if (mavlink1 && TryParseInteger((string?)message.Attribute("id"), out var id) && id > 255)
                {
                    diagnostics.Add(new Diagnostic(false, "MAVGEN003", file, LineOf(message),
                        $"Message {name} has id {id}, but MAVLink 1 only carries ids 0-255, so it is not generated. Use WireProtocol=\"2.0\" or an id below 256."));
                    continue;
                }

                CheckMessage(file, message, name, mavlink1, enums, tooWide, diagnostics);
            }
        }

        ReportTooWide(tooWide, isUpstream, diagnostics);

        foreach (var d in diagnostics)
        {
            d.Upstream = isUpstream(d.File);
        }

        return diagnostics;
    }

    // An enum value too large for a field that carries it. Reported at the entry, naming every field it
    // doesn't fit: the entry is usually what was just added. But when the entry is upstream and the field
    // is the user's, at the field instead, naming the entries, so the user's file carries the warning.
    private static void ReportTooWide(List<TooWide> tooWide, Func<string, bool> isUpstream, List<Diagnostic> diagnostics)
    {
        const string fix = "Use a smaller value or a wider field type.";

        foreach (var group in tooWide.Where(t => !isUpstream(t.Entry.File) || isUpstream(t.FieldFile)).GroupBy(t => t.Entry))
        {
            var entry = group.Key;
            var fields = group.Select(t => t.Field).ToList();
            diagnostics.Add(new Diagnostic(false, "MAVGEN004", entry.File, entry.Line,
                $"{entry.Enum}.{entry.Name} = {entry.Value} does not fit {string.Join(", ", fields)}, so it can't be sent in "
                + (fields.Count == 1 ? "that field. " : "those fields. ") + fix));
        }

        foreach (var group in tooWide.Where(t => isUpstream(t.Entry.File) && !isUpstream(t.FieldFile))
                                     .GroupBy(t => (t.FieldFile, t.FieldLine, t.Field)))
        {
            var entries = group.Select(t => $"{t.Entry.Name} = {t.Entry.Value}").ToList();
            diagnostics.Add(new Diagnostic(false, "MAVGEN004", group.Key.FieldFile, group.Key.FieldLine,
                $"{group.Key.Field} can't carry every value of {group.First().Entry.Enum}: {string.Join(", ", entries)}. {fix}"));
        }
    }

    private sealed class TooWide
    {
        public TooWide(EnumEntry entry, string field, string fieldFile, int fieldLine)
        {
            Entry = entry;
            Field = field;
            FieldFile = fieldFile;
            FieldLine = fieldLine;
        }

        public EnumEntry Entry { get; }

        /// <summary>Gets the field, described: <c>MSG.field (uint8_t, max 255)</c>.</summary>
        public string Field { get; }

        public string FieldFile { get; }

        public int FieldLine { get; }
    }

    private void ValidateSchema(string file, List<Diagnostic> diagnostics)
    {
        var settings = SafeSettings();
        settings.ValidationType = ValidationType.Schema;
        settings.Schemas = _schema;
        settings.ValidationEventHandler += (_, e) =>
        {
            if (e.Severity == XmlSeverityType.Error)
            {
                diagnostics.Add(new Diagnostic(true, "MAVGEN026", file, e.Exception?.LineNumber ?? 0, "Schema validation: " + e.Message));
            }
        };

        try
        {
            using var reader = XmlReader.Create(file, settings);
            while (reader.Read())
            {
            }
        }
        catch (XmlException ex)
        {
            diagnostics.Add(new Diagnostic(true, "MAVGEN026", file, ex.LineNumber, "Not valid XML: " + ex.Message));
        }
    }

    // mavgen_validate's keyword list. Upstream's regex is split with backslash-newline continuations whose
    // indentation ends up inside the pattern, so the first word on each continued line (export, return,
    // enum, abstract, short) can never match there; here they all do.
    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "break", "case", "class", "catch", "const", "continue", "debugger", "default", "delete", "do", "else",
        "export", "extends", "finally", "for", "function", "if", "import", "in", "instanceof", "let", "new",
        "return", "super", "switch", "this", "throw", "try", "typeof", "var", "void", "while", "with", "yield",
        "enum", "await", "implements", "package", "protected", "static", "interface", "private", "public",
        "abstract", "boolean", "byte", "char", "double", "final", "float", "goto", "int", "long", "native",
        "short", "synchronized", "transient", "volatile",
    };

    private static readonly HashSet<string> NamedElements = new(StringComparer.Ordinal) { "enum", "entry", "message", "field" };

    private static void CheckForbiddenNames(string file, XDocument xml, List<Diagnostic> diagnostics)
    {
        foreach (var element in xml.Descendants().Where(e => NamedElements.Contains(e.Name.LocalName)))
        {
            string? name = (string?)element.Attribute("name");
            if (name is not null && ForbiddenNames.Contains(name))
            {
                diagnostics.Add(new Diagnostic(true, "MAVGEN027", file, LineOf(element),
                    $"The {element.Name.LocalName} name '{name}' is a reserved word in a language MAVLink generates; rename it."));
            }
        }
    }

    private static void CheckParamEnums(string file, XDocument xml, IReadOnlyDictionary<string, List<EnumEntry>> enums, List<Diagnostic> diagnostics)
    {
        foreach (var e in xml.Root?.Elements("enums").Elements("enum") ?? [])
        {
            foreach (var entry in e.Elements("entry"))
            {
                foreach (var param in entry.Elements("param"))
                {
                    string? reference = (string?)param.Attribute("enum");
                    if (!string.IsNullOrEmpty(reference) && !enums.ContainsKey(reference!))
                    {
                        diagnostics.Add(new Diagnostic(true, "MAVGEN028", file, LineOf(param),
                            $"Enum {reference} in {(string?)e.Attribute("name")}.{(string?)entry.Attribute("name")} param {(string?)param.Attribute("index")} does not exist."));
                    }
                }
            }
        }
    }

    private static void CheckMessage(string file, XElement message, string name, bool mavlink1,
                                     IReadOnlyDictionary<string, List<EnumEntry>> enums,
                                     List<TooWide> tooWide, List<Diagnostic> diagnostics)
    {
        int payload = 0;
        bool sizeKnown = true;
        bool inExtensions = false;

        foreach (var child in message.Elements())
        {
            if (child.Name.LocalName == "extensions")
            {
                inExtensions = true;
                continue;
            }

            if (child.Name.LocalName != "field")
            {
                continue;
            }

            string field = (string?)child.Attribute("name") ?? "?";
            string type = (string?)child.Attribute("type") ?? string.Empty;

            // MAVLink 1 has no extension fields; mavparse leaves them out of the message.
            if (mavlink1 && inExtensions)
            {
                continue;
            }

            if (TryParseType(type, out string baseType, out int length) && TypeSizes.TryGetValue(baseType, out int size))
            {
                payload += size * length;
            }
            else
            {
                sizeKnown = false; // reported by the schema pass
            }

            string? reference = (string?)child.Attribute("enum");
            if (string.IsNullOrEmpty(reference))
            {
                continue;
            }

            if (!enums.TryGetValue(reference!, out var entries))
            {
                diagnostics.Add(new Diagnostic(true, "MAVGEN028", file, LineOf(child), $"Enum {reference} in {name}.{field} does not exist."));
                continue;
            }

            if (IntegerMax.TryGetValue(baseType, out var max))
            {
                foreach (var entry in entries.Where(e => e.Value > max))
                {
                    tooWide.Add(new TooWide(entry, $"{name}.{field} ({baseType}, max {max})", file, LineOf(child)));
                }
            }
        }

        if (sizeKnown && payload > MaxPayload)
        {
            diagnostics.Add(new Diagnostic(true, "MAVGEN029", file, LineOf(message),
                $"Message {name} has a {payload}-byte payload; MAVLink payloads are at most {MaxPayload} bytes. Remove or shrink fields."));
        }
    }

    private const int MaxPayload = 255;

    private static readonly Dictionary<string, int> TypeSizes = new(StringComparer.Ordinal)
    {
        ["float"] = 4, ["double"] = 8, ["char"] = 1,
        ["int8_t"] = 1, ["uint8_t"] = 1, ["uint8_t_mavlink_version"] = 1,
        ["int16_t"] = 2, ["uint16_t"] = 2, ["int32_t"] = 4, ["uint32_t"] = 4, ["int64_t"] = 8, ["uint64_t"] = 8,
    };

    private static readonly Dictionary<string, BigInteger> IntegerMax = new(StringComparer.Ordinal)
    {
        ["int8_t"] = sbyte.MaxValue, ["uint8_t"] = byte.MaxValue, ["uint8_t_mavlink_version"] = byte.MaxValue,
        ["int16_t"] = short.MaxValue, ["uint16_t"] = ushort.MaxValue,
        ["int32_t"] = int.MaxValue, ["uint32_t"] = uint.MaxValue,
        ["int64_t"] = long.MaxValue, ["uint64_t"] = ulong.MaxValue,
    };

    private static readonly Regex FieldType = new(@"^(?<base>[a-z0-9_]+)(?:\[(?<length>\d+)\])?$", RegexOptions.CultureInvariant);

    private static bool TryParseType(string type, out string baseType, out int length)
    {
        var m = FieldType.Match(type.Trim());
        baseType = m.Success ? m.Groups["base"].Value : string.Empty;
        length = 1;
        return m.Success && (!m.Groups["length"].Success || int.TryParse(m.Groups["length"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out length));
    }

    /// <summary>
    /// Every enum's entries across the closure with the values mavparse gives them: an entry without a
    /// value is one more than the highest value so far in its declaration (the first is 1), and when an
    /// enum is extended in several files, earlier auto-assigned values that collide with a later
    /// declaration move above it (<c>mavparse.merge_enums</c>).
    /// </summary>
    internal static Dictionary<string, List<EnumEntry>> MergeEnums(IEnumerable<(string File, XDocument Xml)> documents)
    {
        var merged = new Dictionary<string, (BigInteger? Start, BigInteger Highest, List<EnumEntry> Entries)>(StringComparer.Ordinal);

        foreach (var (file, xml) in documents)
        {
            foreach (var e in xml.Root?.Elements("enums").Elements("enum") ?? [])
            {
                string? name = (string?)e.Attribute("name");
                if (name is null)
                {
                    continue;
                }

                BigInteger? start = null;
                BigInteger highest = 0;
                var entries = new List<EnumEntry>();

                foreach (var entry in e.Elements("entry"))
                {
                    BigInteger value;
                    bool auto = entry.Attribute("value") is null;
                    if (auto)
                    {
                        value = highest + 1;
                    }
                    else if (!TryParseInteger((string?)entry.Attribute("value"), out value))
                    {
                        continue; // reported by the schema pass
                    }

                    if (start is null || value < start)
                    {
                        start = value;
                    }

                    if (value > highest)
                    {
                        highest = value;
                    }

                    entries.Add(new EnumEntry(name, (string?)entry.Attribute("name") ?? "?", value, auto, file, LineOf(entry)));
                }

                if (!merged.TryGetValue(name, out var existing))
                {
                    merged[name] = (start, highest, entries);
                    continue;
                }

                if (existing.Start is not null && start is not null && existing.Start <= highest && existing.Highest >= start)
                {
                    foreach (var earlier in existing.Entries)
                    {
                        if (earlier.Value <= highest && earlier.Auto)
                        {
                            earlier.Value = highest + 1;
                            highest = earlier.Value;
                        }
                    }
                }

                existing.Entries.AddRange(entries);
            }
        }

        return merged.ToDictionary(p => p.Key, p => p.Value.Entries, StringComparer.Ordinal);
    }

    /// <summary>The integer forms mavparse accepts (it <c>eval</c>s them): decimal, <c>0x</c>, <c>0b</c> and <c>2**n</c>.</summary>
    internal static bool TryParseInteger(string? text, out BigInteger value)
    {
        value = 0;
        if (text is null)
        {
            return false;
        }

        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return BigInteger.TryParse("0" + s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Length == 2)
            {
                return false;
            }

            foreach (char c in s.Substring(2))
            {
                if (c is not ('0' or '1'))
                {
                    return false;
                }

                value = (value << 1) + (c - '0');
            }

            return true;
        }

        if (s.StartsWith("2**", StringComparison.Ordinal))
        {
            if (int.TryParse(s.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out int exponent) && exponent < 1024)
            {
                value = BigInteger.Pow(2, exponent);
                return true;
            }

            return false;
        }

        return BigInteger.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static int LineOf(XObject node) => node is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : 0;

    private static XmlReaderSettings SafeSettings() => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    /// <summary>An enum entry with the value mavparse gives it.</summary>
    internal sealed class EnumEntry
    {
        public EnumEntry(string @enum, string name, BigInteger value, bool auto, string file, int line)
        {
            Enum = @enum;
            Name = name;
            Value = value;
            Auto = auto;
            File = file;
            Line = line;
        }

        public string Enum { get; }

        public string Name { get; }

        public BigInteger Value { get; set; }

        public bool Auto { get; }

        public string File { get; }

        public int Line { get; }
    }

    /// <summary>An error or warning about a dialect file.</summary>
    internal sealed class Diagnostic
    {
        public Diagnostic(bool isError, string code, string file, int line, string text)
        {
            IsError = isError;
            Code = code;
            File = file;
            Line = line;
            Text = text;
        }

        public bool IsError { get; }

        public string Code { get; }

        public string File { get; }

        public int Line { get; }

        public string Text { get; }

        /// <summary>Gets whether this is in the bundled upstream XML, which the user can't fix.</summary>
        public bool Upstream { get; set; }
    }
}
