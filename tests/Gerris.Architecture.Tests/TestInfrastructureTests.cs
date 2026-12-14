using System.Diagnostics;

namespace Gerris.Architecture.Tests;

/// <summary>G-013: the test runner reports failure through its exit code, so CI and scripts can trust it.</summary>
[TestClass]
public sealed class TestInfrastructureTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="MSTest" Version="4.5.3" />
            <Using Include="Microsoft.VisualStudio.TestTools.UnitTesting" />
          </ItemGroup>
        </Project>
        """;

    private const string FixtureTemplate = """
        [assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

        [TestClass]
        public sealed class FixtureTests
        {
            [TestMethod]
            public void Fixture_Condition_Outcome() => Assert.IsTrue(CONDITION);
        }
        """;

    [TestMethod]
    [TestCategory("Integration")]
    public void DotnetTest_IntentionalFailure_ExitsNonZero_ThenFixedFixtureExitsZero()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gerris-g013-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "Fixture.Tests.csproj"), Project);
            var source = Path.Combine(directory, "FixtureTests.cs");

            File.WriteAllText(source, FixtureTemplate.Replace("CONDITION", "false", StringComparison.Ordinal));
            var failing = RunDotnetTest(directory);
            Assert.AreNotEqual(0, failing.ExitCode, failing.Output);
            StringAssert.Contains(failing.Output, "Failed Fixture_Condition_Outcome");

            File.WriteAllText(source, FixtureTemplate.Replace("CONDITION", "true", StringComparison.Ordinal));
            var passing = RunDotnetTest(directory);
            Assert.AreEqual(0, passing.ExitCode, passing.Output);
            StringAssert.Contains(passing.Output, "Passed Fixture_Condition_Outcome");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (int ExitCode, string Output) RunDotnetTest(string directory)
    {
        var psi = new ProcessStartInfo(DotnetHost())
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "test", "--logger", "console;verbosity=normal", "-p:TreatWarningsAsErrors=false" })
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderr.Result);
    }

    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? host
            : Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.Combine(Repo.Root, ".dotnet"), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
}
