using System.Diagnostics;

namespace MavLink.Net.CodeGen.Tests;

/// <summary>
/// The package's MSBuild wiring, end to end: a scratch project that imports this repo's
/// <c>build/MavLink.Net.CodeGen.props/.targets</c> and the task assembly under test, built and run with
/// <c>dotnet</c>. Slower than the task tests (a few builds); needs Python 3 for the first generation.
/// </summary>
/// <remarks>
/// The scratch project compiles only <c>MavlinkBuildInfo.g.cs</c> and a <c>Program.cs</c> printing
/// <c>MavlinkBuildInfo.PackageVersion</c>: the dialect code itself needs MavLink.Net, which is not
/// what is under test here.
/// </remarks>
public sealed class MsBuildIntegrationTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly bool HasPython = Python.Find(null) is not null;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mavlink-codegen-tests", "msbuild-" + Guid.NewGuid().ToString("N"));

    public MsBuildIntegrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string DialectXml = """
        <?xml version="1.0"?>
        <mavlink>
          <messages>
            <message id="42900" name="SCRATCH_STATUS">
              <description>Status.</description>
              <field type="uint8_t" name="state">State.</field>
            </message>
          </messages>
        </mavlink>
        """;

    private const string ProgramCs = """
        System.Console.WriteLine("PackageVersion=" + (Scratch.Dialect.MavlinkBuildInfo.PackageVersion ?? "<null>"));
        """;

    private void WriteProject()
    {
        string build = Path.Combine(RepoRoot, "src", "MavLink.Net.CodeGen", "build");
        string upstream = Path.Combine(RepoRoot, "external", "mavlink", "message_definitions", "v1.0");

        // Warnings as errors and implicit usings off: the generated MavlinkBuildInfo must compile cleanly
        // in a strict consumer. The task runs out of proc so the test host's copy is never locked.
        File.WriteAllText(Path.Combine(_root, "Scratch.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace>Scratch.Dialect</RootNamespace>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <MavlinkTasksAssembly>{typeof(MavlinkGenerate).Assembly.Location}</MavlinkTasksAssembly>
                <MavlinkUseTaskHost>true</MavlinkUseTaskHost>
                <MavlinkGeneratorPath>{Path.Combine(RepoRoot, "external")}{Path.DirectorySeparatorChar}</MavlinkGeneratorPath>
                <MavlinkIncludePath>{upstream}{Path.DirectorySeparatorChar}</MavlinkIncludePath>
                <MavlinkUpstreamDefinitionsDir>{upstream}{Path.DirectorySeparatorChar}</MavlinkUpstreamDefinitionsDir>
                <MavlinkCheckAgainstUpstream>false</MavlinkCheckAgainstUpstream>
                <MavlinkRegistrationHint>false</MavlinkRegistrationHint>
              </PropertyGroup>
              <Import Project="{Path.Combine(build, "MavLink.Net.CodeGen.props")}" />
              <ItemGroup>
                <MavlinkDialect Include="scratch.xml" />
                <Compile Include="Program.cs" />
              </ItemGroup>
              <Import Project="{Path.Combine(build, "MavLink.Net.CodeGen.targets")}" />

              <!-- Compile only the manifest of what was generated; the dialect code needs MavLink.Net. -->
              <Target Name="ScratchOnlyBuildInfo" AfterTargets="MavlinkCodeGen">
                <ItemGroup>
                  <Compile Remove="@(_MavlinkGeneratedFiles)" />
                  <Compile Include="$(MSBuildProjectDirectory)\Generated\MavlinkBuildInfo.g.cs" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "scratch.xml"), DialectXml);
        File.WriteAllText(Path.Combine(_root, "Program.cs"), ProgramCs);
    }

    private string BuildInfoFile => Path.Combine(_root, "Generated", "MavlinkBuildInfo.g.cs");

    // dotnet build with the given properties, then run the output; returns (build output, program output).
    private (string Build, string Run) BuildAndRun(params string[] properties)
    {
        var args = new List<string> { "build", Path.Combine(_root, "Scratch.csproj"), "-nologo", "-nodeReuse:false", "-v:m" };
        args.AddRange(properties.Select(p => "-p:" + p));
        var (code, build) = Dotnet(args);
        code.ShouldBe(0, build);

        var (runCode, run) = Dotnet([Path.Combine(_root, "bin", "Debug", "net10.0", "Scratch.dll")]);
        runCode.ShouldBe(0, run);
        return (build, run.Trim());
    }

    private static (int Code, string Output) Dotnet(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        // Don't inherit the test run's MSBuild settings (e.g. from running under dotnet test).
        start.Environment.Remove("MSBuildExtensionsPath");
        start.Environment.Remove("MSBUILD_EXE_PATH");
        start.Environment.Remove("MSBuildSDKsPath");

        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(300_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("dotnet did not finish within 5 minutes.");
        }

        return (process.ExitCode, stdout + stderr.Result);
    }

    [Fact]
    public void PackageVersion_IsStampedAtBuildTime_WithoutTouchingTheCommittedCode()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        WriteProject();

        var (firstBuild, first) = BuildAndRun("PackageVersion=1.2.3-first");
        first.ShouldBe("PackageVersion=1.2.3-first");
        firstBuild.ShouldContain("Regenerating MAVLink dialect code");
        string buildInfo = File.ReadAllText(BuildInfoFile);

        var (secondBuild, second) = BuildAndRun("PackageVersion=4.5.6-second");
        second.ShouldBe("PackageVersion=4.5.6-second");
        secondBuild.ShouldNotContain("Regenerating", customMessage: "a different version is not a generation input");
        File.ReadAllText(BuildInfoFile).ShouldBe(buildInfo, "the committed manifest doesn't change with the version");
    }

    [Fact]
    public void PackageVersion_DefaultsToTheProjectVersion_AndIsNull_WhenNotStamped()
    {
        Assert.SkipUnless(HasPython, "Python 3 not found.");
        WriteProject();

        BuildAndRun("Version=7.8.9").Run.ShouldBe("PackageVersion=7.8.9");
        BuildAndRun("MavlinkStampPackageVersion=false").Run.ShouldBe("PackageVersion=<null>");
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
