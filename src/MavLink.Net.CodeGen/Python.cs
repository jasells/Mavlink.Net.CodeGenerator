using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace MavLink.Net.CodeGen;

/// <summary>
/// Finds a Python 3 interpreter and runs it.
/// </summary>
internal sealed class Python
{
    private Python(string executable, IReadOnlyList<string> prefixArgs)
    {
        Executable = executable;
        PrefixArgs = prefixArgs;
    }

    /// <summary>Gets the interpreter (or launcher) to start.</summary>
    public string Executable { get; }

    /// <summary>Gets arguments that go before the script's, e.g. <c>-3</c> for the Windows <c>py</c> launcher.</summary>
    public IReadOnlyList<string> PrefixArgs { get; }

    /// <inheritdoc/>
    public override string ToString() => PrefixArgs.Count == 0 ? Executable : Executable + " " + string.Join(" ", PrefixArgs);

    /// <summary>
    /// Finds Python 3: <paramref name="explicitPath"/> if given, else <c>py -3</c>, <c>python3</c> and
    /// <c>python</c> on PATH, else the per-user python.org install folders on Windows.
    /// </summary>
    /// <param name="explicitPath"> The <c>MavlinkPython</c> property; empty to search. </param>
    /// <returns> The interpreter, or null when none runs as Python 3. </returns>
    public static Python? Find(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var given = new Python(explicitPath!, []);
            return given.IsPython3() ? given : null;
        }

        var candidates = new List<Python>
        {
            new("py", ["-3"]),
            new("python3", []),
            new("python", []),
        };

        string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string userInstalls = string.IsNullOrEmpty(localAppData) ? string.Empty : Path.Combine(localAppData, "Programs", "Python");

        if (Directory.Exists(userInstalls))
        {
            candidates.AddRange(Directory.GetDirectories(userInstalls, "Python3*")
                                         .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                                         .Select(d => Path.Combine(d, "python.exe"))
                                         .Where(File.Exists)
                                         .Select(p => new Python(p, [])));
        }

        return candidates.FirstOrDefault(c => c.IsPython3());
    }

    /// <summary>
    /// Runs the interpreter with <paramref name="args"/>, collecting stdout and stderr line by line.
    /// </summary>
    public int Run(IEnumerable<string> args, IDictionary<string, string> environment, Action<string> onStdout, Action<string> onStderr, int timeoutMs = 300_000)
    {
        var start = new ProcessStartInfo(Executable, string.Join(" ", PrefixArgs.Concat(args).Select(Quote)))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // UTF-8 I/O regardless of the console code page; no .pyc files in the package folder.
        start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        start.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var pair in environment)
        {
            start.EnvironmentVariables[pair.Key] = pair.Value;
        }

        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onStdout(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onStderr(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            throw new CodeGenException("MAVGEN031", $"Python did not finish within {timeoutMs / 1000}s.", null);
        }

        // The parameterless overload waits for the redirected streams to drain.
        process.WaitForExit();
        return process.ExitCode;
    }

    private bool IsPython3()
    {
        try
        {
            string? major = null;
            int code = Run(["-c", "import sys; print(sys.version_info[0])"], new Dictionary<string, string>(),
                           line => major ??= line.Trim(), _ => { }, timeoutMs: 15_000);
            return code == 0 && major == "3";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or CodeGenException)
        {
            // Not installed, or the Windows Store alias that only prints an install hint.
            return false;
        }
    }

    // Windows command-line quoting, sufficient for paths and plain options (no embedded quotes expected).
    private static string Quote(string arg)
        => arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";
}

/// <summary>
/// Classifies mavgen's output lines into MSBuild diagnostics.
/// </summary>
internal static class MavgenOutput
{
    // `file(line): warning CODE: text` or `file: warning CODE: text` (the --cs-check-against format).
    private static readonly Regex Canonical = new(
        @"^(?<file>.+?)(?:\((?<line>\d+)\))?:\s*(?<kind>warning|error)\s+(?<code>[A-Z]+\d+)\s*:\s*(?<text>.*)$",
        RegexOptions.CultureInvariant);

    /// <summary>A diagnostic parsed from a line, or null for ordinary output.</summary>
    public static Diagnostic? Parse(string line)
    {
        var m = Canonical.Match(line);

        if (m.Success)
        {
            int lineNumber = m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            return new Diagnostic(m.Groups["kind"].Value == "error", m.Groups["code"].Value, m.Groups["file"].Value, lineNumber, m.Groups["text"].Value);
        }

        // mavgen's own free-form warnings, e.g. a raw text name clash reported by the C# generator.
        if (line.StartsWith("WARNING:", StringComparison.Ordinal) && !IsNoise(line))
        {
            return new Diagnostic(false, "MAVGEN000", null, 0, line.Substring("WARNING:".Length).Trim());
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="line"/> is mavgen's notice that its own XML validation is off (no lxml, or
    /// <c>--no-validate</c>). The task validates the XML itself, so these are never worth showing, and
    /// must never stand in for the real error in a failure summary.
    /// </summary>
    public static bool IsNoise(string line)
        => line.IndexOf("lxml", StringComparison.Ordinal) >= 0
           || line.IndexOf("XML validation will not be performed", StringComparison.Ordinal) >= 0
           || line.TrimStart().StartsWith("Validation skipped for", StringComparison.Ordinal);

    /// <summary>
    /// The one line that best says why mavgen failed, from its output in order (<c>IsStderr</c>, line).
    /// </summary>
    /// <remarks>
    /// mavparse prints its errors (duplicate ids, names and enum values; a broken include tree) to
    /// stdout, as <c>ERROR...</c> followed by tab-indented detail lines; Python exceptions go to stderr
    /// and end with the exception line. So: the last <c>ERROR</c> line from either stream with its
    /// detail, else the last meaningful stderr line, else <c>(no output)</c>.
    /// </remarks>
    public static string Summarize(IReadOnlyList<(bool IsStderr, string Line)> output)
    {
        for (int i = output.Count - 1; i >= 0; i--)
        {
            string line = output[i].Line.Trim();
            if (!line.StartsWith("ERROR", StringComparison.Ordinal))
            {
                continue;
            }

            // The detail lines follow on the same stream; the other stream's lines can arrive in between.
            var detail = new List<string>();
            for (int j = i + 1; j < output.Count; j++)
            {
                if (output[j].IsStderr != output[i].IsStderr)
                {
                    continue;
                }

                if (!output[j].Line.StartsWith("\t", StringComparison.Ordinal))
                {
                    break;
                }

                detail.Add(output[j].Line.Trim());
            }

            return detail.Count == 0 ? line : line + " " + string.Join("; ", detail);
        }

        for (int i = output.Count - 1; i >= 0; i--)
        {
            string line = output[i].Line.Trim();
            if (output[i].IsStderr && line.Length > 0 && !IsNoise(line))
            {
                return line;
            }
        }

        return "(no output)";
    }

    // mavparse's location formats: "... @ <file>:<line>" (enum entries), "(<file>:<line>)" (messages,
    // fields) and "at <file>:<line>" (missing attributes, invalid values).
    private static readonly Regex[] Locations =
    [
        new(@"@ (?<file>.+?):(?<line>\d+)\b", RegexOptions.CultureInvariant),
        new(@"\((?<file>[^()]+?):(?<line>\d+)\)", RegexOptions.CultureInvariant),
        new(@"\bat (?<file>.+?):(?<line>\d+)\b", RegexOptions.CultureInvariant),
    ];

    /// <summary>
    /// The first file and line mavparse names in <paramref name="text"/>: the offending definition (an
    /// "also used by" location comes after it).
    /// </summary>
    public static bool TryLocate(string text, out string file, out int line)
    {
        Match? first = null;
        foreach (var regex in Locations)
        {
            var m = regex.Match(text);
            if (m.Success && (first is null || m.Index < first.Index))
            {
                first = m;
            }
        }

        file = first?.Groups["file"].Value.Trim() ?? string.Empty;
        line = first is null ? 0 : int.Parse(first.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return first is not null;
    }

    /// <summary>A warning or error from mavgen.</summary>
    public sealed class Diagnostic
    {
        public Diagnostic(bool isError, string code, string? file, int line, string text)
        {
            IsError = isError;
            Code = code;
            File = file;
            Line = line;
            Text = text;
        }

        public bool IsError { get; }

        public string Code { get; }

        public string? File { get; set; }

        public int Line { get; }

        public string Text { get; }
    }
}
