using System.Runtime.CompilerServices;

// Linked into every *.Tests project by tests/Directory.Build.props (docs/testing.md).
// Method-level parallelism keeps isolation honest: tests that share state fail fast instead of passing by ordering.
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

// Every test process points the per-user folder at its own temp folder unless the caller set it. Hosts started by tests
// inherit the variable, so no test writes the user's profile (G-286). The name is Gerris.Engine's UserDataFolder.EnvironmentVariable;
// Core.Tests does not reference Engine, so the literal is repeated here and checked by UserDataFolderTests.
internal static class TestDataFolder
{
    [ModuleInitializer]
    internal static void Redirect()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GERRIS_DATA_DIRECTORY")))
        {
            Environment.SetEnvironmentVariable(
                "GERRIS_DATA_DIRECTORY",
                Path.Combine(Path.GetTempPath(), "gerris-tests-data", Environment.ProcessId.ToString()));
        }
    }
}
