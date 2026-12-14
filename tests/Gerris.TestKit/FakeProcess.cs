using System.Diagnostics;

namespace Gerris.TestKit;

/// <summary>Launch helpers for <c>tests/Gerris.FakeProcess</c> (operation list documented in its Program.cs).</summary>
public static class FakeProcess
{
    /// <summary>Absolute path of the fake process apphost for the current build configuration.</summary>
    public static string ExecutablePath { get; } = Path.Combine(
        RepoPaths.Root, "tests", "Gerris.FakeProcess", "bin", RepoPaths.Configuration, "net10.0",
        OperatingSystem.IsWindows() ? "gerris-fake-process.exe" : "gerris-fake-process");

    /// <summary>Start info with all three standard streams redirected and the operations as literal arguments.</summary>
    public static ProcessStartInfo StartInfo(params string[] operations)
    {
        var psi = new ProcessStartInfo(ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var operation in operations)
        {
            psi.ArgumentList.Add(operation);
        }

        return psi;
    }
}

/// <summary>Repository locations resolved from the running test assembly.</summary>
public static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    /// <summary>Build configuration of the running test assembly (its output is bin/&lt;Configuration&gt;/net10.0).</summary>
    public static string Configuration { get; } =
        new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent!.Name;

    /// <summary>The dotnet host used to run builds and framework-dependent tools from tests.</summary>
    public static string DotnetHost { get; } =
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? host
            : Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.Combine(Root, ".dotnet"), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Gerris.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (Gerris.slnx) not found.");
    }
}
