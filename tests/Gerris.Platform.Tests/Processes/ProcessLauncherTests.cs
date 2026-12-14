using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Processes;

/// <summary>G-025: argument arrays reach the child literally; no shell is involved.</summary>
[TestClass]
public sealed class ProcessLauncherTests
{
    private static readonly string[] HostileArguments =
    [
        "hello world", "a&&b", "a;b", "a|b", "$(touch pwned)", "`touch pwned`", "> redirected.txt", "<input", "*", "?", "~",
        "%PATH%", "$HOME", "'single quoted'", "\"double quoted\"", "", " ", "trailing\\", "\\\"escaped\\\"", "line1\nline2",
        "tab\there", "--flag=value with spaces", "ünïcødé 😀", "-", "--", "#comment", "!history",
    ];

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_ArgumentsWithSpacesAndShellMetacharacters_ArriveLiterally()
    {
        using var workspace = TempWorkspace.Create();
        var spec = new ProcessSpec(FakeProcess.ExecutablePath, ["argv", .. HostileArguments], workspace.Root);

        using var process = ProcessLauncher.Start(spec).Value;
        process.StandardInput.Close();
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        var received = JsonSerializer.Deserialize(stdout, PlatformTestJson.Default.StringArray);

        Assert.AreEqual(0, process.ExitCode);
        CollectionAssert.AreEqual(HostileArguments, received);
        Assert.IsEmpty(Directory.GetFileSystemEntries(workspace.Root), "A shell interpreted the arguments (redirection or substitution created files).");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_WorkingDirectoryAndEnvironmentOverrides_AreApplied()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("marker.txt", "here");
        var environment = new Dictionary<string, string?> { ["GERRIS_TEST_VALUE"] = "a b;c", ["HOME"] = null };
        var spec = new ProcessSpec(FakeProcess.ExecutablePath, ["pwd", "env:GERRIS_TEST_VALUE", "env:HOME"], workspace.Root, environment);

        using var process = ProcessLauncher.Start(spec).Value;
        process.StandardInput.Close();
        var lines = (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await process.WaitForExitAsync();

        Assert.IsTrue(File.Exists(Path.Combine(lines[0], "marker.txt")), $"Child ran in '{lines[0]}', not the requested directory.");
        Assert.AreEqual("a b;c", lines[1]);
        Assert.AreEqual("<unset>", lines[2]);
    }

    [TestMethod]
    public void Start_MissingExecutableOrWorkingDirectory_ReturnsNotFoundWithoutThrowing()
    {
        var missingExecutable = ProcessLauncher.Start(ProcessSpec.Create("gerris-no-such-program-xyz"));
        var missingDirectory = ProcessLauncher.Start(new ProcessSpec(FakeProcess.ExecutablePath, [], "/definitely/not/here"));

        Assert.AreEqual(ErrorCodes.NotFound, missingExecutable.Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, missingDirectory.Error!.Code);
    }

    [TestMethod]
    public void Resolve_BareNameOnPath_FindsExecutableAndIgnoresNonExecutableFiles()
    {
        using var workspace = TempWorkspace.Create();
        var binA = workspace.CreateDirectory("binA");
        var binB = workspace.CreateDirectory("binB");
        workspace.WriteText("binA/tool", "not executable");
        var executable = workspace.WriteText("binB/tool", "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var resolved = ExecutableLocator.Resolve("tool", new Dictionary<string, string?> { ["PATH"] = binA + Path.PathSeparator + binB });

        Assert.AreEqual(OperatingSystem.IsWindows() ? Path.Combine(binA, "tool") : executable, resolved);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class PlatformTestJson : System.Text.Json.Serialization.JsonSerializerContext;
