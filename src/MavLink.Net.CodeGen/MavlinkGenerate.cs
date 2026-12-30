using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace MavLink.Net.CodeGen;

/// <summary>
/// Generates split-layout MavLink.Net C# from MAVLink dialect XML, only when its inputs changed.
/// </summary>
/// <remarks>
/// <para>
/// The generated files live in the project and are committed, next to a <c>MavlinkBuildInfo.g.cs</c>
/// manifest. Each build hashes the inputs -- every XML file in each dialect's include closure, the
/// generator's own files, and the options -- and compares that with the manifest. A match does
/// nothing, so machines that never edit the XML (CI included) never need Python. A mismatch runs the
/// bundled pymavlink generator, which does need Python 3, and fails the build with a clear message if
/// there is none.
/// </para>
/// <para>
/// mavgen resolves includes relative to the including file only, so the closure is resolved here
/// against <see cref="IncludePaths"/> and staged flat under <see cref="IntermediateDirectory"/>.
/// </para>
/// </remarks>
public sealed class MavlinkGenerate : Microsoft.Build.Utilities.Task
{
    /// <summary>
    /// Gets or sets the dialect XML files to generate. Metadata: <c>Emit</c> (<c>root</c>, the default,
    /// or <c>all</c> to also generate every included file), <c>Namespace</c> (the root file's namespace;
    /// includes keep theirs), <c>WireProtocol</c> (default <c>2.0</c>).
    /// </summary>
    [Required]
    public ITaskItem[] Dialects { get; set; } = [];

    /// <summary>Gets or sets the folder the generated <c>*.g.cs</c> and the manifest are written to.</summary>
    [Required]
    public string GeneratedDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder for staging; normally under <c>obj/</c>.</summary>
    [Required]
    public string IntermediateDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder that contains the <c>pymavlink</c> package.</summary>
    [Required]
    public string GeneratorPath { get; set; } = string.Empty;

    /// <summary>Gets or sets folders searched for included XML after the includer's own folder.</summary>
    public string[] IncludePaths { get; set; } = [];

    /// <summary>
    /// Gets or sets other dialect XML files to check for message id and MAV_CMD collisions. Collisions
    /// are warnings (MAVGEN001/002); generation still succeeds.
    /// </summary>
    public ITaskItem[] CheckAgainst { get; set; } = [];

    /// <summary>
    /// Gets or sets the folder of the bundled upstream XML, whose validation problems are logged as
    /// information rather than warnings or errors (users can't fix it). Empty for the package's own:
    /// <c>message_definitions/v1.0</c> next to the generator.
    /// </summary>
    public string? UpstreamDefinitionsDirectory { get; set; }

    /// <summary>Gets or sets an explicit Python 3 interpreter; empty to search.</summary>
    public string? Python { get; set; }

    /// <summary>
    /// Gets or sets whether to regenerate even when the inputs match the manifest. For proving a
    /// machine reproduces the committed output (e.g. a Linux CI agent); needs Python like any
    /// regeneration.
    /// </summary>
    public bool Force { get; set; }

    /// <summary>
    /// Gets or sets whether to also generate reference vectors (<c>&lt;dialect&gt;/&lt;dialect&gt;.v2.json</c>)
    /// for each generated XML file, with pymavlink's own Python implementation. A dialect's
    /// <c>GenerateVectors</c> metadata overrides this. MAVLink 2 only.
    /// </summary>
    public bool GenerateVectors { get; set; }

    /// <summary>
    /// Gets or sets the folder reference vectors are written to, for dialects without <c>VectorsDir</c>
    /// metadata. Relative paths resolve against <see cref="ProjectDirectory"/>. Required (here or on the
    /// item) for any dialect with vectors on: there is no default, so they never land in the source tree
    /// by surprise.
    /// </summary>
    public string? VectorsDirectory { get; set; }

    /// <summary>Gets or sets the project folder, against which relative vector folders resolve.</summary>
    public string? ProjectDirectory { get; set; }

    /// <summary>Gets or sets the namespace of the generated <c>MavlinkBuildInfo</c> class.</summary>
    public string? BuildInfoNamespace { get; set; }

    /// <summary>
    /// Gets or sets whether to remind the project to register its dialect after regenerating. Core,
    /// which registers its built-ins itself, turns this off.
    /// </summary>
    public bool RegistrationHint { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the generated <c>MavlinkBuildInfo</c> class is <c>public</c> rather than
    /// <c>internal</c>, so other assemblies can read it.
    /// </summary>
    public bool BuildInfoPublic { get; set; }

    // The first line of the inputs manifest; see Run.
    internal const int ManifestFormat = 2;

    /// <summary>Gets the generated files, manifest included, for the <c>Compile</c> item group.</summary>
    [Output]
    public ITaskItem[] GeneratedFiles { get; private set; } = [];

    /// <summary>Gets whether this run regenerated anything.</summary>
    [Output]
    public bool Regenerated { get; private set; }

    /// <inheritdoc/>
    public override bool Execute()
    {
        try
        {
            Run();
        }
        catch (CodeGenException ex)
        {
            Log.LogError(null, ex.Code, null, ex.File, ex.Line, 0, 0, 0, ex.Message);
        }

        return !Log.HasLoggedErrors;
    }

    // Everything the C# path imports, including mavparse's lazy mavcrc import. The package bundles exactly
    // these (MavLink.Net.CodeGen.csproj), and the tests run the generator from a copy of only these.
    internal static readonly string[] GeneratorFiles =
    [
        "pymavlink/__init__.py",
        "pymavlink/generator/__init__.py",
        "pymavlink/generator/mavgen.py",
        "pymavlink/generator/mavparse.py",
        "pymavlink/generator/mavgen_cs_split.py",
        "pymavlink/generator/mavcrc.py",
        "pymavlink/generator/mavschema.xsd",
        "pymavlink/tools/__init__.py",
        "pymavlink/tools/mavgen.py",
    ];

    // What reference-vector generation adds on top: pymavlink's Python generator (the vectors come from its
    // implementation, not from the C# under test) and the vector script. Bundled with the rest, but
    // hashed only for dialects that ask for vectors, so turning the feature on in the package does not
    // change anyone else's inputs hash.
    internal static readonly string[] VectorGeneratorFiles =
    [
        "pymavlink/generator/mavgen_python.py",
        "pymavlink/generator/mavtemplate.py",
        "pymavlink/tools/mavgen_vectors.py",
    ];

    // Written into the package when it is packed: the pymavlink commit the bundled files come from.
    // mavgen_vectors.py would otherwise record `git rev-parse` of its own folder, which in an installed
    // package is "unknown" -- or, with the packages folder inside a git repo, that repo's commit.
    internal const string CommitFile = "pymavlink/COMMIT";

    private void Run()
    {
        string generatorRoot = Path.GetFullPath(NormalizeSeparators(GeneratorPath));
        var generatorHashes = GeneratorFiles.Select(f =>
        {
            string path = Path.Combine(generatorRoot, f);
            if (!File.Exists(path))
            {
                throw new CodeGenException("MAVGEN030", $"Generator file not found: {path}. Check MavlinkGeneratorPath.", null);
            }

            return f + " " + BuildInfo.HashText(path);
        }).ToList();
        string generatorHash = BuildInfo.HashString(string.Join("\n", generatorHashes));

        string projectDir = Path.GetFullPath(string.IsNullOrWhiteSpace(ProjectDirectory) ? "." : NormalizeSeparators(ProjectDirectory!));
        string generatedDir = Path.GetFullPath(NormalizeSeparators(GeneratedDirectory));
        string[] includePaths = (IncludePaths ?? []).Select(NormalizeSeparators).ToArray();
        var jobs = Dialects.Select(item => new Job(item, IncludeFileResolver.Resolve(item.ItemSpec, includePaths, Job.ReadIncludeSearch(item)),
                                                   GenerateVectors, VectorsDirectory, projectDir, generatedDir)).ToList();
        if (jobs.Count == 0)
        {
            return;
        }

        // Vector generation's own inputs, only when some dialect asks for vectors: the extra generator
        // files and the recorded pymavlink commit (it is written into every vector file).
        string? vectorsHash = null;
        string? pymavlinkCommit = null;
        if (jobs.Any(j => j.Vectors))
        {
            var vectorInputs = VectorGeneratorFiles.Select(f =>
            {
                string path = Path.Combine(generatorRoot, f);
                if (!File.Exists(path))
                {
                    throw new CodeGenException("MAVGEN030", $"Vector generator file not found: {path}. MavlinkGenerateVectors needs it; check MavlinkGeneratorPath.", null);
                }

                return f + " " + BuildInfo.HashText(path);
            }).ToList();

            pymavlinkCommit = ReadCommit(generatorRoot);
            vectorInputs.Add("commit " + (pymavlinkCommit ?? "(from git)"));
            vectorsHash = BuildInfo.HashString(string.Join("\n", vectorInputs));
        }

        // Everything that can change the output. CheckAgainst only adds warnings, so it is left out.
        // Vector lines appear only when vectors are on, so the hash is unchanged for everyone else.
        // The first line is the format of what the task itself writes (the MavlinkBuildInfo.g.cs template is
        // C# here, not a hashed generator file): bump it when that changes, so every consumer regenerates once.
        // 2: MavlinkBuildInfo.PackageVersion, and MavlinkBuildInfoPublic.
        var manifest = new StringBuilder("mavlink-net-codegen ").Append(ManifestFormat).Append('\n');
        manifest.Append("generator ").Append(generatorHash).Append('\n');
        manifest.Append("buildinfo ").Append(BuildInfoPublic ? "public" : "internal").Append('\n');
        if (vectorsHash is not null)
        {
            manifest.Append("vectors ").Append(vectorsHash).Append('\n');
        }

        var xmlHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var job in jobs)
        {
            manifest.Append("dialect ").Append(Path.GetFileName(job.Closure.Root))
                    .Append(" emit=").Append(job.Emit)
                    .Append(" namespace=").Append(job.Namespace)
                    .Append(" wire=").Append(job.WireProtocol);
            if (job.Vectors)
            {
                // The folder, relative to the generated folder so the hash is the same on every machine:
                // moving the vectors regenerates them into the new folder.
                manifest.Append(" vectors=").Append(job.VectorsRelative);
            }

            manifest.Append('\n');

            foreach (string file in job.Closure.Files)
            {
                string hash = BuildInfo.HashText(file);
                xmlHashes[Path.GetFileName(file)] = hash;
                manifest.Append("xml ").Append(Path.GetFileName(file)).Append(' ').Append(hash).Append('\n');
            }
        }

        string inputsHash = BuildInfo.HashString(manifest.ToString());
        Log.LogMessage(MessageImportance.Low, "MAVLink code generation inputs:\n{0}", manifest);
        string buildInfoPath = Path.Combine(generatedDir, BuildInfo.FileName);
        var previous = BuildInfo.TryRead(buildInfoPath);

        if (!Force
            && previous is not null
            && previous.InputsHash == inputsHash
            && previous.Outputs.All(o => File.Exists(FromManifestPath(generatedDir, o))))
        {
            Log.LogMessage(MessageImportance.Low, "MAVLink dialect code is up to date ({0}).", inputsHash.Substring(0, 12));
            GeneratedFiles = [.. previous.Outputs.Where(IsCode).Select(o => Item(FromManifestPath(generatedDir, o))), Item(buildInfoPath)];
            return;
        }

        // Check the XML before anything else, so mistakes are reported (all of them, at their lines) even
        // on a machine without Python. Only here, on the regeneration path: up-to-date inputs need nothing.
        Validate(jobs, generatorRoot);
        if (Log.HasLoggedErrors)
        {
            return;
        }

        bool inputsMatch = previous is not null && previous.InputsHash == inputsHash;
        const string installPython = "Install Python 3 (https://www.python.org/downloads/) or set MavlinkPython to an interpreter";
        var python = CodeGen.Python.Find(Python)
            ?? throw new CodeGenException("MAVGEN010",
                Force && inputsMatch
                    ? "MavlinkForceRegenerate is set, so the dialect code is regenerated even though nothing changed, and that needs Python 3. "
                      + installPython + ", or build without MavlinkForceRegenerate."
                    : previous is null || inputsMatch
                    ? $"The generated MAVLink dialect code is missing from {generatedDir}, so it must be generated, and that needs Python 3. "
                      + installPython + ". Machines without Python need the generated files committed: "
                      + $"generate them once where Python is installed and commit them with {BuildInfo.FileName}."
                    : "The MAVLink dialect XML or the generator changed, so the dialect code must be regenerated, and that needs Python 3. "
                      + installPython + ". "
                      + "Machines that don't change the XML don't need Python: commit the regenerated files.",
                jobs[0].Closure.Root);

        string reason = previous is null ? "no manifest"
                        : previous.InputsHash != inputsHash ? "inputs changed"
                        : Force ? "forced by MavlinkForceRegenerate"
                        : "output missing";
        Log.LogMessage(MessageImportance.High, "Regenerating MAVLink dialect code with {0} ({1}).", python, reason);

        // Keyed by path relative to the generated folder, '/'-separated (e.g. common/mavlink_heartbeat_t.g.cs),
        // so the manifest reads the same whichever OS wrote it.
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string stagingRoot = Path.Combine(Path.GetFullPath(NormalizeSeparators(IntermediateDirectory)), "mavgen");

        for (int i = 0; i < jobs.Count; i++)
        {
            foreach (var (name, file) in Generate(python, jobs[i], Path.Combine(stagingRoot, i.ToString(System.Globalization.CultureInfo.InvariantCulture)), generatorRoot, pymavlinkCommit))
            {
                if (outputs.ContainsKey(name))
                {
                    throw new CodeGenException("MAVGEN024",
                        $"Two dialects generate {name}. Generate each XML file once: use Emit=\"root\" on the dialect that includes the other.", jobs[i].Closure.Root);
                }

                outputs.Add(name, file);
            }
        }

        if (Log.HasLoggedErrors)
        {
            return;
        }

        Publish(generatedDir, previous, outputs);

        var info = new BuildInfo(inputsHash, [.. outputs.Keys.OrderBy(k => k, StringComparer.Ordinal)]);
        info.Write(buildInfoPath, BuildInfoNamespace ?? string.Empty, [.. xmlHashes.Select(x => (x.Key, x.Value))], generatorHash, BuildInfoPublic);

        GeneratedFiles = [.. info.Outputs.Where(IsCode).Select(o => Item(FromManifestPath(generatedDir, o))), Item(buildInfoPath)];
        Regenerated = true;

        Log.LogMessage(MessageImportance.High, "Generated {0} file(s) into {1}. Commit them with {2}.", outputs.Count, generatedDir, BuildInfo.FileName);

        if (RegistrationHint)
        {
            foreach (var job in jobs)
            {
                Log.LogMessage(MessageImportance.High,
                    "Register the generated dialect at startup: MavlinkRegistry.RegisterDialect({0}Dialect.Instance);",
                    Pascal(Path.GetFileNameWithoutExtension(job.Closure.Root)));
            }
        }
    }

    // Logs what DialectValidator finds; a file shared by several dialects' closures is reported once.
    private void Validate(IReadOnlyList<Job> jobs, string generatorRoot)
    {
        var validator = new DialectValidator(Path.Combine(generatorRoot, SchemaFile));
        var reported = new HashSet<string>(StringComparer.Ordinal);

        string upstream = Path.GetFullPath(string.IsNullOrWhiteSpace(UpstreamDefinitionsDirectory)
            ? Path.Combine(generatorRoot, "..", "message_definitions", "v1.0")
            : NormalizeSeparators(UpstreamDefinitionsDirectory!));
        string upstreamPrefix = upstream.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool IsUpstream(string file) => Path.GetFullPath(file).StartsWith(upstreamPrefix, StringComparison.OrdinalIgnoreCase);

        foreach (var job in jobs)
        {
            foreach (var d in validator.Validate(job.Closure, job.WireProtocol, IsUpstream))
            {
                if (!reported.Add($"{d.Code}|{d.File}|{d.Line}|{d.Text}"))
                {
                    continue;
                }

                if (d.Upstream)
                {
                    // The bundled upstream XML can't be fixed by the user, so not a warning or error, but
                    // still visible at normal verbosity (see the README for the known common.xml case).
                    Log.LogMessage(MessageImportance.Normal, "{0} (upstream, not reported as a warning): {1}({2}): {3}",
                                   d.Code, d.File, d.Line, d.Text);
                }
                else if (d.IsError)
                {
                    Log.LogError(null, d.Code, null, d.File, d.Line, 0, 0, 0, d.Text);
                }
                else
                {
                    Log.LogWarning(null, d.Code, null, d.File, d.Line, 0, 0, 0, d.Text);
                }
            }
        }
    }

    private const string SchemaFile = "pymavlink/generator/mavschema.xsd";

    // Returns each generated file as (path relative to the output folder, '/'-separated; full staged path).
    private IEnumerable<(string Name, string File)> Generate(Python python, Job job, string staging, string generatorRoot, string? pymavlinkCommit)
    {
        string xmlDir = Path.Combine(staging, "xml");
        string outDir = Path.Combine(staging, "out");
        var stagedToOriginal = job.Closure.Stage(xmlDir);

        if (Directory.Exists(outDir))
        {
            Directory.Delete(outDir, recursive: true);
        }

        Directory.CreateDirectory(outDir);

        var args = new List<string>
        {
            "-m", "pymavlink.tools.mavgen",
            "--lang=CS",
            "--wire-protocol=" + job.WireProtocol,
            "--cs-layout=split",
            "--cs-emit=" + job.Emit,
            "--output=" + outDir,

            // The task has already validated the XML (DialectValidator), without needing lxml.
            "--no-validate",
        };

        if (!string.IsNullOrEmpty(job.Namespace))
        {
            args.Add("--cs-namespace=" + job.Namespace);
        }

        foreach (var other in CheckAgainst)
        {
            args.Add("--cs-check-against");
            args.Add(Path.GetFullPath(other.ItemSpec));
        }

        args.Add(Path.Combine(xmlDir, Path.GetFileName(job.Closure.Root)));

        var output = new List<(bool IsStderr, string Line)>();
        int code = RunCapturing(python, args, generatorRoot, stagedToOriginal, output);

        if (code != 0)
        {
            // One error carrying the line that says why (mavparse's ERROR, or a Python exception), at the
            // file and line it names. The full output is already in the log at detailed verbosity.
            string summary = Unstage(MavgenOutput.Summarize(output), stagedToOriginal);
            bool located = MavgenOutput.TryLocate(summary, out string file, out int line);
            throw new CodeGenException("MAVGEN032",
                $"mavgen failed (exit code {code}) for {Path.GetFileName(job.Closure.Root)}: {summary} Build with -v:d for the full output.",
                located ? file : job.Closure.Root,
                located ? line : 0);
        }

        IEnumerable<(string Name, string File)> vectors = [];
        if (job.Vectors)
        {
            vectors = WriteVectors(python, job, staging, xmlDir, stagedToOriginal, generatorRoot, pymavlinkCommit);
        }

        // The generator writes a folder per dialect, so search the whole tree.
        string prefix = outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Directory.GetFiles(outDir, "*.g.cs", SearchOption.AllDirectories)
                        .Select(f => (ToManifestPath(f.Substring(prefix.Length)), f))
                        .Concat(vectors)
                        .ToList();
    }

    private const string VectorSuffix = ".v2.json";

    // Generated outputs that are compiled. Vector files are outputs too (tracked, regenerated, cleaned up)
    // but never compiled.
    private static bool IsCode(string name) => name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reference vectors for the XML files this job generated, from pymavlink's Python implementation of the
    /// same staged XML: <c>&lt;basename&gt;.v2.json</c> in the dialect's vectors folder. Written to staging
    /// here and published with the code; returned as (manifest name, staged file), the name relative to
    /// the generated folder (e.g. <c>../../tests/vectors/acme.v2.json</c>).
    /// </summary>
    private IEnumerable<(string Name, string File)> WriteVectors(Python python, Job job, string staging, string xmlDir,
                                                                IReadOnlyDictionary<string, string> stagedToOriginal, string generatorRoot, string? pymavlinkCommit)
    {
        // The files the C# generator emitted: the root, or the whole include closure for Emit=all.
        IReadOnlyList<string> originals = job.Emit == "all" ? job.Closure.Files : new[] { job.Closure.Root };
        string vectorDir = Path.Combine(staging, "vectors");

        if (Directory.Exists(vectorDir))
        {
            Directory.Delete(vectorDir, recursive: true);
        }

        var args = new List<string> { "-m", "pymavlink.tools.mavgen_vectors", "--output", vectorDir };
        args.AddRange(originals.Select(f => Path.Combine(xmlDir, Path.GetFileName(f))));

        var output = new List<(bool IsStderr, string Line)>();
        int code = RunCapturing(python, args, generatorRoot, stagedToOriginal, output);

        if (code != 0)
        {
            string summary = Unstage(MavgenOutput.Summarize(output), stagedToOriginal);
            throw new CodeGenException("MAVGEN033",
                $"Reference vector generation failed (exit code {code}) for {Path.GetFileName(job.Closure.Root)}: {summary} Build with -v:d for the full output.",
                job.Closure.Root);
        }

        var results = new List<(string Name, string File)>();
        foreach (string original in originals)
        {
            string basename = Path.GetFileNameWithoutExtension(original);
            string produced = Path.Combine(vectorDir, basename + VectorSuffix);
            if (!File.Exists(produced))
            {
                throw new CodeGenException("MAVGEN033", $"Reference vector generation wrote no {basename}{VectorSuffix}.", original);
            }

            string json = File.ReadAllText(produced);

            // The XML hash must be the original file's, as MavlinkBuildInfo.XmlHashes records it. Staging
            // rewrites <include> paths to bare names, so the staged copy can hash differently.
            string staged = Path.Combine(xmlDir, Path.GetFileName(original));
            string stagedHash = BuildInfo.HashText(staged);
            string originalHash = BuildInfo.HashText(original);
            if (stagedHash != originalHash)
            {
                json = json.Replace("\"xmlHash\": \"" + stagedHash + "\"", "\"xmlHash\": \"" + originalHash + "\"");
            }

            // The pymavlink commit the package was packed from, rather than whatever git finds.
            if (pymavlinkCommit is not null)
            {
                json = PymavlinkField.Replace(json, "\"pymavlink\": \"" + JsonEscape(pymavlinkCommit) + "\"", 1);
            }

            File.WriteAllText(produced, json, new UTF8Encoding(false));
            results.Add((job.VectorsRelative + basename + VectorSuffix, produced));
        }

        return results;
    }

    private static readonly Regex PymavlinkField = new("\"pymavlink\": \"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.CultureInvariant);

    private static string JsonEscape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // The commit recorded at pack time, or null in a generator checkout (where the script asks git).
    private static string? ReadCommit(string generatorRoot)
    {
        string path = Path.Combine(generatorRoot, CommitFile);
        if (!File.Exists(path))
        {
            return null;
        }

        string commit = File.ReadAllText(path).Trim();
        return commit.Length == 0 ? null : commit;
    }

    private static string ToManifestPath(string relative) => relative.Replace('\\', '/');

    // Full path collapses the ../ of outputs outside the generated folder (vector files).
    private static string FromManifestPath(string generatedDir, string name)
        => Path.GetFullPath(Path.Combine(generatedDir, name.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Makes both '\' and '/' the OS's separator. Project files are usually written with '\', and MSBuild
    /// fixes that up on Linux/macOS only for item specs, not for metadata or properties a task reads as
    /// strings. Unnormalised, <c>VectorsDir="..\..\tests\vectors\"</c> on Linux names ONE folder called
    /// <c>..\..\tests\vectors\</c> inside the project. A literal backslash in a folder name could not be
    /// written in a project file anyway, so nothing usable is lost. A no-op on Windows.
    /// </summary>
    internal static string NormalizeSeparators(string path)
        => path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    /// <summary>
    /// The folder <paramref name="toDir"/> relative to <paramref name="fromDir"/>, '/'-separated with a
    /// trailing '/', e.g. <c>../../tests/vectors/</c>; empty when they are the same folder. Null when no
    /// relative path exists (different drives). netstandard2.0 has no Path.GetRelativePath, and Uri-based
    /// versions mangle names containing '#' or '%', so this compares path segments.
    /// </summary>
    internal static string? RelativeDirectory(string fromDir, string toDir)
    {
        char[] separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
        string from = Path.GetFullPath(fromDir).TrimEnd(separators);
        string to = Path.GetFullPath(toDir).TrimEnd(separators);

        // Windows paths are case-insensitive; elsewhere they are not.
        var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), comparison))
        {
            return null;
        }

        string[] a = from.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        string[] b = to.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        int common = 0;
        while (common < a.Length && common < b.Length && string.Equals(a[common], b[common], comparison))
        {
            common++;
        }

        var parts = Enumerable.Repeat("..", a.Length - common).Concat(b.Skip(common)).ToList();
        return parts.Count == 0 ? string.Empty : string.Join("/", parts) + "/";
    }

    // Runs a pymavlink script, logging each line as it arrives and keeping both streams, in order, for
    // the failure summary. The two streams are read on separate threads.
    private int RunCapturing(Python python, IEnumerable<string> args, string generatorRoot,
                             IReadOnlyDictionary<string, string> stagedToOriginal, List<(bool IsStderr, string Line)> output)
        => python.Run(
            args,
            new Dictionary<string, string> { ["PYTHONPATH"] = generatorRoot },
            line =>
            {
                lock (output)
                {
                    output.Add((false, line));
                }

                Report(line, stagedToOriginal);
            },
            line =>
            {
                lock (output)
                {
                    output.Add((true, line));
                }

                Report(line, stagedToOriginal);
            });

    private void Report(string line, IReadOnlyDictionary<string, string> stagedToOriginal)
    {
        // mavgen's "Validation skipped" notices: the task validated the XML itself (DialectValidator).
        if (MavgenOutput.IsNoise(line))
        {
            return;
        }

        var diagnostic = MavgenOutput.Parse(line);

        if (diagnostic is null)
        {
            Log.LogMessage(MessageImportance.Low, "mavgen: {0}", Unstage(line, stagedToOriginal));
            return;
        }

        string? file = diagnostic.File is null ? null : Unstage(diagnostic.File, stagedToOriginal);
        string text = Unstage(diagnostic.Text, stagedToOriginal);

        if (diagnostic.IsError)
        {
            Log.LogError(null, diagnostic.Code, null, file, diagnostic.Line, 0, 0, 0, text);
        }
        else
        {
            Log.LogWarning(null, diagnostic.Code, null, file, diagnostic.Line, 0, 0, 0, text);
        }
    }

    // Messages name the staged copies; point them back at the files the user edits.
    private static string Unstage(string text, IReadOnlyDictionary<string, string> stagedToOriginal)
    {
        foreach (var pair in stagedToOriginal)
        {
            text = Replace(text, pair.Key, pair.Value);
        }

        return text;
    }

    // Every occurrence: a failure summary can name the same file twice (e.g. both duplicate enum entries).
    private static string Replace(string text, string oldValue, string newValue)
    {
        int index = text.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            text = text.Substring(0, index) + newValue + text.Substring(index + oldValue.Length);
            index = text.IndexOf(oldValue, index + newValue.Length, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private void Publish(string generatedDir, BuildInfo? previous, IReadOnlyDictionary<string, string> outputs)
    {
        Directory.CreateDirectory(generatedDir);

        // Only files this task wrote last time; anything else in the folder is left alone.
        var emptiedCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string stale in previous?.Outputs ?? [])
        {
            string path = FromManifestPath(generatedDir, stale);
            if (File.Exists(path) && !outputs.ContainsKey(stale))
            {
                File.Delete(path);
                Log.LogMessage(MessageImportance.Normal, "Removed {0}: no longer generated.", stale);
                emptiedCandidates.Add(Path.GetDirectoryName(path)!);
            }
        }

        // A folder is removed only if a stale output was deleted from it and nothing else is left, so a
        // folder holding anything the task didn't write survives. And only a folder strictly inside the
        // generated folder: a vectors folder is the user's (e.g. tests/vectors), kept even when emptied.
        string root = Path.GetFullPath(generatedDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                      + Path.DirectorySeparatorChar;
        foreach (string dir in emptiedCandidates.OrderByDescending(d => d.Length))
        {
            if (Path.GetFullPath(dir).StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(dir)
                && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }

        foreach (var output in outputs)
        {
            string target = FromManifestPath(generatedDir, output.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(output.Value, target, overwrite: true);
        }
    }

    private static ITaskItem Item(string path) => new TaskItem(path);

    // The generator's dialect class naming: common -> Common, ASLUAV -> Asluav, all_dialects -> AllDialects.
    internal static string Pascal(string name)
    {
        var parts = Regex.Split(name, "[^A-Za-z0-9]+").Where(p => p.Length > 0);
        string result = string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1).ToLowerInvariant()));
        return result.Length == 0 || char.IsDigit(result[0]) ? "_" + result : result;
    }

    private sealed class Job
    {
        public Job(ITaskItem item, IncludeFileResolver closure, bool vectorsByDefault, string? vectorsDirByDefault,
                   string projectDir, string generatedDir)
        {
            Closure = closure;
            Emit = Metadata(item, "Emit", "root").ToLowerInvariant();
            Namespace = Metadata(item, "Namespace", string.Empty);
            WireProtocol = Metadata(item, "WireProtocol", "2.0");

            if (Emit is not ("root" or "all"))
            {
                throw new CodeGenException("MAVGEN025", $"Emit must be 'root' or 'all', not '{Emit}'.", closure.Root);
            }

            string vectors = Metadata(item, "GenerateVectors", string.Empty);
            Vectors = vectors.Length == 0
                ? vectorsByDefault
                : bool.TryParse(vectors, out bool parsed)
                    ? parsed
                    : throw new CodeGenException("MAVGEN025", $"GenerateVectors must be 'true' or 'false', not '{vectors}'.", closure.Root);

            if (Vectors && WireProtocol != "2.0")
            {
                throw new CodeGenException("MAVGEN025",
                    $"Reference vectors are MAVLink 2 only, but WireProtocol is '{WireProtocol}'. Set GenerateVectors=\"false\" on this dialect.", closure.Root);
            }

            if (!Vectors)
            {
                return;
            }

            // Where they go: the item's VectorsDir, else MavlinkVectorsDir. No default, so vectors are never
            // written somewhere the user didn't choose (such as the source tree).
            string dir = Metadata(item, "VectorsDir", vectorsDirByDefault ?? string.Empty);
            if (dir.Length == 0)
            {
                throw new CodeGenException("MAVGEN025",
                    $"GenerateVectors is on for {Path.GetFileName(closure.Root)} but no folder is set for the vectors: "
                    + "add VectorsDir=\"...\" to the MavlinkDialect item, or set MavlinkVectorsDir.", closure.Root);
            }

            VectorsDir = Path.GetFullPath(Path.Combine(projectDir, NormalizeSeparators(dir)));
            VectorsRelative = RelativeDirectory(generatedDir, VectorsDir)
                ?? throw new CodeGenException("MAVGEN025",
                    $"The vectors folder {VectorsDir} must be on the same drive as the generated code ({generatedDir}).", closure.Root);
        }

        public bool Vectors { get; }

        /// <summary>Gets the full path of the vectors folder; null when vectors are off.</summary>
        public string? VectorsDir { get; }

        /// <summary>
        /// Gets the vectors folder relative to the generated folder, '/'-separated with a trailing '/'
        /// (empty if they are the same folder): the prefix of each vector file's manifest name.
        /// </summary>
        public string VectorsRelative { get; } = string.Empty;

        public IncludeFileResolver Closure { get; }

        /// <summary>
        /// The item's <c>IncludeSearch</c> metadata: <c>local-first</c> (the default) or <c>path-first</c>.
        /// Read before the closure is resolved, since it decides which files are in it.
        /// </summary>
        public static IncludeSearch ReadIncludeSearch(ITaskItem item)
        {
            string value = Metadata(item, "IncludeSearch", "local-first");
            return value.ToLowerInvariant() switch
            {
                "local-first" => IncludeSearch.LocalFirst,
                "path-first" => IncludeSearch.PathFirst,
                _ => throw new CodeGenException("MAVGEN025",
                         $"IncludeSearch must be 'local-first' or 'path-first', not '{value}'.", Path.GetFullPath(item.ItemSpec)),
            };
        }

        public string Emit { get; }

        public string Namespace { get; }

        public string WireProtocol { get; }

        private static string Metadata(ITaskItem item, string name, string fallback)
        {
            string value = item.GetMetadata(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }
    }
}
