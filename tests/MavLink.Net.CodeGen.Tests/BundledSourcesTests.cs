using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MavLink.Net.CodeGen.Tests;

/// <summary>
/// The package README states which upstream commits the package bundles. Those commits are the only
/// version upstream MAVLink XML has, and someone generating another language relies on them, so the
/// README must name exactly the submodule commits the package is packed from.
/// </summary>
public sealed class BundledSourcesTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string Readme = File.ReadAllText(Path.Combine(RepoRoot, "src", "MavLink.Net.CodeGen", "README.md"));

    [Theory]
    [InlineData("| MAVLink XML |", "external/mavlink")]
    [InlineData("| Generator (C# path of pymavlink) |", "external/pymavlink")]
    public void Readme_NamesTheSubmoduleCommitThePackageBundles(string row, string submodule)
    {
        string? checkedOut = Git(Path.Combine(RepoRoot, submodule), "rev-parse HEAD");
        Assert.SkipWhen(checkedOut is null, "git not available, or the submodule is not checked out.");

        string line = Readme.Split('\n').SingleOrDefault(l => l.StartsWith(row, StringComparison.Ordinal))
                      ?? throw new InvalidOperationException($"README has no row starting {row}");
        var commits = Regex.Matches(line, "[0-9a-f]{40}").Select(m => m.Value).Distinct().ToList();

        commits.ShouldHaveSingleItem($"the {row} row should name one full commit hash");
        commits[0].ShouldBe(checkedOut,
            $"README names {commits[0][..8]} but {submodule} is at {checkedOut![..8]}: update the table when bumping the submodule");
    }

    private static string? Git(string workingDirectory, string arguments)
    {
        if (!Directory.Exists(workingDirectory))
        {
            return null;
        }

        try
        {
            var start = new ProcessStartInfo("git", $"-C \"{workingDirectory}\" {arguments}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 && Regex.IsMatch(output, "^[0-9a-f]{40}$") ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // no git on PATH
        }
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
