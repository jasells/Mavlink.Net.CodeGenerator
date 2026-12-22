using System.Xml;

namespace MavLink.Net.CodeGen;

/// <summary>
/// Resolves a dialect XML file and everything it includes, transitively.
/// </summary>
/// <remarks>
/// mavgen resolves <c>&lt;include&gt;</c> relative to the including file's folder only. A consumer's
/// <c>acme.xml</c> includes <c>common.xml</c> from the package's bundled copy, so the closure is
/// resolved here instead -- by default the including file's folder first, then each include path in
/// order (<see cref="IncludeSearch.LocalFirst"/>) -- and staged flat for mavgen (see <see cref="Stage"/>).
/// Flat staging means two files in one closure may not share a base name.
/// <para>
/// <see cref="IncludeSearch.PathFirst"/> searches the include paths before the including file's folder.
/// It is for a dialect file that lives next to XML it must not pick up: e.g. a <c>griffon.xml</c> shared
/// with a firmware build, in a folder that also holds the firmware's own (older) <c>common.xml</c>, while
/// the C# must be generated against the bundled one.
/// </para>
/// </remarks>
internal sealed class IncludeFileResolver
{
    private IncludeFileResolver(IReadOnlyList<string> files) => Files = files;

    /// <summary>Gets the closure, root first, then includes in first-seen order. Full paths.</summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>Gets the root XML file.</summary>
    public string Root => Files[0];

    /// <summary>
    /// Resolves the closure of <paramref name="root"/>.
    /// </summary>
    /// <param name="root"> The dialect XML file. </param>
    /// <param name="includePaths">
    /// Folders searched, in order, after the including file's own folder -- or before it, with
    /// <see cref="IncludeSearch.PathFirst"/>.
    /// </param>
    /// <param name="search"> Whether the including file's folder or the include paths are searched first. </param>
    /// <returns> The closure. </returns>
    /// <exception cref="CodeGenException"> A file is missing, or two files share a base name. </exception>
    public static IncludeFileResolver Resolve(string root, IEnumerable<string> includePaths, IncludeSearch search = IncludeSearch.LocalFirst)
    {
        var searchPaths = includePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).ToList();
        string rootPath = Path.GetFullPath(root);

        if (!File.Exists(rootPath))
        {
            throw new CodeGenException("MAVGEN020", $"Dialect XML not found: {rootPath}", null);
        }

        var ordered = new List<string>();
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(rootPath);

        while (pending.Count > 0)
        {
            string file = pending.Dequeue();
            string name = Path.GetFileName(file);

            if (byName.TryGetValue(name, out string? seen))
            {
                if (!SamePath(seen, file))
                {
                    throw new CodeGenException("MAVGEN021",
                        $"Two dialect files named {name} in one include closure: {seen} and {file}. Rename one.", file);
                }

                continue;
            }

            byName.Add(name, file);
            ordered.Add(file);

            foreach (string include in ReadIncludes(file))
            {
                pending.Enqueue(Find(include, file, searchPaths, search));
            }
        }

        return new IncludeFileResolver(ordered);
    }

    /// <summary>
    /// Copies the closure into <paramref name="directory"/>, flat, with every include rewritten to the
    /// bare file name so mavgen finds it next to the includer.
    /// </summary>
    /// <param name="directory"> The staging folder; created if needed, and cleared of XML first. </param>
    /// <returns> Staged path to original path, for mapping mavgen's messages back. </returns>
    public IReadOnlyDictionary<string, string> Stage(string directory)
    {
        Directory.CreateDirectory(directory);

        foreach (string stale in Directory.GetFiles(directory, "*.xml"))
        {
            File.Delete(stale);
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Files)
        {
            string staged = Path.Combine(directory, Path.GetFileName(file));
            string text = File.ReadAllText(file);
            text = IncludeElement.Replace(text, m => "<include>" + Path.GetFileName(m.Groups[1].Value.Trim()) + "</include>");
            File.WriteAllText(staged, text);
            map[staged] = file;
        }

        return map;
    }

    private static readonly System.Text.RegularExpressions.Regex IncludeElement =
        new(@"<include>\s*([^<]+?)\s*</include>", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static IEnumerable<string> ReadIncludes(string file)
    {
        var includes = new List<string>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

        try
        {
            using var reader = XmlReader.Create(file, settings);

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Name == "include" && reader.Depth == 1)
                {
                    includes.Add(reader.ReadElementContentAsString().Trim());
                }
            }
        }
        catch (XmlException ex)
        {
            throw new CodeGenException("MAVGEN022", $"Not valid XML: {ex.Message}", file, ex.LineNumber);
        }

        return includes;
    }

    private static string Find(string include, string includer, IReadOnlyList<string> searchPaths, IncludeSearch search)
    {
        string local = Path.GetDirectoryName(includer)!;
        List<string> folders = search == IncludeSearch.PathFirst ? [.. searchPaths, local] : [local, .. searchPaths];

        foreach (string folder in folders)
        {
            string candidate = Path.Combine(folder, include);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        // The folders in the order they were searched.
        string where = search == IncludeSearch.PathFirst
            ? $"in MavlinkIncludePath ({string.Join("; ", searchPaths)}) or next to {Path.GetFileName(includer)} (IncludeSearch=\"path-first\")"
            : $"next to {Path.GetFileName(includer)} or in MavlinkIncludePath ({string.Join("; ", searchPaths)})";
        throw new CodeGenException("MAVGEN023", $"Included file {include} not found {where}.", includer);
    }

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Where <see cref="IncludeFileResolver"/> looks for an included file first: the <c>IncludeSearch</c> metadata of
/// a <c>MavlinkDialect</c> item.
/// </summary>
internal enum IncludeSearch
{
    /// <summary><c>local-first</c>, the default: the including file's folder, then MavlinkIncludePath.</summary>
    LocalFirst,

    /// <summary><c>path-first</c>: MavlinkIncludePath, then the including file's folder.</summary>
    PathFirst,
}

/// <summary>A failure with an MSBuild error code and, when known, the file it concerns.</summary>
internal sealed class CodeGenException : Exception
{
    public CodeGenException(string code, string message, string? file, int line = 0)
        : base(message)
    {
        Code = code;
        File = file;
        Line = line;
    }

    public string Code { get; }

    public string? File { get; }

    /// <summary>Gets the line in <see cref="File"/> the failure concerns; 0 when unknown.</summary>
    public int Line { get; }
}
