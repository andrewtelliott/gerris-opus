using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Platform.Processes;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Providers;

/// <summary>
/// G-098: provider commands resolve to a launchable process only from trusted configuration and trusted locations.
/// </summary>
[TestClass]
public sealed class ProviderExecutableResolverTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Resolve_WorkspaceDefinition_IsRefusedUntilTheWorkspaceIsTrustedThenLaunches()
    {
        using var workspace = TempWorkspace.Create();
        var program = WriteProgram(workspace, "tools/provider", "workspace-provider");
        workspace.WriteText(".gerris/languages/demo.json", $$"""
            {
              "id": "demo",
              "extensions": [".demo"],
              "languageServer": { "command": {{Json(Path.GetRelativePath(workspace.Root, program))}}, "args": ["--stdio"] }
            }
            """);
        var registry = LanguageRegistry.Load(new DefinitionDirectory(workspace.PathOf(".gerris/languages"), DefinitionOrigin.Workspace));
        var definition = registry.Detect("main.demo");
        var root = WorkspaceRoot.Open(workspace.Root).Value;

        var untrusted = ProviderExecutableResolver.Resolve(definition.LanguageServer!, definition.Origin, new ProviderWorkspace(root, IsTrusted: false));
        var trusted = ProviderExecutableResolver.Resolve(definition.LanguageServer!, definition.Origin, new ProviderWorkspace(root, IsTrusted: true));

        AssertDenied(untrusted);
        Assert.IsTrue(trusted.IsSuccess, trusted.ToString());
        Assert.AreEqual(root.Resolve(program).Value.Absolute.Value, trusted.Value.Executable);
        Assert.AreEqual(root.Path.Value, trusted.Value.WorkingDirectory);
        CollectionAssert.AreEqual(new[] { "--stdio" }, trusted.Value.Arguments.ToList());
        Assert.AreEqual("workspace-provider", await RunAsync(trusted.Value));
    }

    [TestMethod]
    public void Resolve_UntrustedWorkspaceDefinition_IsRefusedEvenForProgramsOutsideTheWorkspace()
    {
        using var workspace = TempWorkspace.Create();
        using var elsewhere = TempWorkspace.Create();
        var installed = WriteProgram(elsewhere, "bin/provider", "installed");
        var untrusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: false);

        var absolute = ProviderExecutableResolver.Resolve(new ProviderCommand(installed), DefinitionOrigin.Workspace, untrusted);
        var bareName = ProviderExecutableResolver.Resolve(new ProviderCommand("provider"), DefinitionOrigin.Workspace, untrusted, elsewhere.PathOf("bin"));
        var noWorkspace = ProviderExecutableResolver.Resolve(new ProviderCommand(installed), DefinitionOrigin.Workspace, workspace: null);

        AssertDenied(absolute);
        AssertDenied(bareName);
        AssertDenied(noWorkspace);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Resolve_UserConfiguredAbsolutePath_LaunchesWithArgumentsAndEnvironmentInAnUntrustedWorkspace()
    {
        using var workspace = TempWorkspace.Create();
        var untrusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: false);
        var command = new ProviderCommand(
            FakeProcess.ExecutablePath,
            ["out:started", "env:GERRIS_PROVIDER_MODE", "pwd"],
            new Dictionary<string, string> { ["GERRIS_PROVIDER_MODE"] = "stdio mode" });

        var resolved = ProviderExecutableResolver.Resolve(command, DefinitionOrigin.User, untrusted);

        Assert.IsTrue(resolved.IsSuccess, resolved.ToString());
        Assert.AreEqual(FakeProcess.ExecutablePath, resolved.Value.Executable);
        var lines = (await RunAsync(resolved.Value)).Split('\n');
        Assert.AreEqual("started", lines[0]);
        Assert.AreEqual("stdio mode", lines[1]);
        Assert.AreEqual(untrusted.Root.Path.Value, WorkspaceRoot.Open(lines[2]).Value.Path.Value);
    }

    [TestMethod]
    public void Resolve_BareName_SearchesOnlyAbsolutePathEntriesOutsideAnUntrustedWorkspace()
    {
        using var workspace = TempWorkspace.Create();
        using var elsewhere = TempWorkspace.Create();
        WriteProgram(workspace, "bin/provider", "planted");
        var installed = WriteProgram(elsewhere, "bin/provider", "installed");
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var command = new ProviderCommand("provider");
        var plantedFirst = string.Join(Path.PathSeparator, workspace.PathOf("bin"), "bin", ".", elsewhere.PathOf("bin"));
        var plantedOnly = string.Join(Path.PathSeparator, workspace.PathOf("bin"), "bin", ".");

        var skipsPlanted = ProviderExecutableResolver.Resolve(command, DefinitionOrigin.BuiltIn, new ProviderWorkspace(root, IsTrusted: false), plantedFirst);
        var onlyPlanted = ProviderExecutableResolver.Resolve(command, DefinitionOrigin.BuiltIn, new ProviderWorkspace(root, IsTrusted: false), plantedOnly);
        var trusted = ProviderExecutableResolver.Resolve(command, DefinitionOrigin.BuiltIn, new ProviderWorkspace(root, IsTrusted: true), plantedFirst);

        Assert.IsTrue(skipsPlanted.IsSuccess, skipsPlanted.ToString());
        Assert.AreEqual(installed, skipsPlanted.Value.Executable);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, onlyPlanted.Error!.Code);
        Assert.AreEqual("not_found", onlyPlanted.Error.Details!["reason"]);
        Assert.IsTrue(trusted.IsSuccess, trusted.ToString());
        Assert.AreEqual(Path.Combine(workspace.PathOf("bin"), Path.GetFileName(installed)), trusted.Value.Executable);
    }

    [TestMethod]
    public void Resolve_UserCommandPointingIntoAnUntrustedWorkspace_IsRefused()
    {
        using var workspace = TempWorkspace.Create();
        var program = WriteProgram(workspace, "node_modules/.bin/provider", "workspace-provider");
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var untrusted = new ProviderWorkspace(root, IsTrusted: false);

        var relative = ProviderExecutableResolver.Resolve(new ProviderCommand(Path.GetRelativePath(workspace.Root, program)), DefinitionOrigin.User, untrusted);
        var absolute = ProviderExecutableResolver.Resolve(new ProviderCommand(program), DefinitionOrigin.User, untrusted);
        var whenTrusted = ProviderExecutableResolver.Resolve(new ProviderCommand(program), DefinitionOrigin.User, new ProviderWorkspace(root, IsTrusted: true));

        AssertDenied(relative);
        AssertDenied(absolute);
        Assert.IsTrue(whenTrusted.IsSuccess, whenTrusted.ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Resolve_LinkOutsideLeadingIntoAnUntrustedWorkspace_IsRefused()
    {
        using var workspace = TempWorkspace.Create();
        using var elsewhere = TempWorkspace.Create();
        var program = WriteProgram(workspace, "tools/provider", "workspace-provider");
        elsewhere.CreateDirectory("bin");
        File.CreateSymbolicLink(elsewhere.PathOf("bin/provider"), program);
        var untrusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: false);

        var absolute = ProviderExecutableResolver.Resolve(new ProviderCommand(elsewhere.PathOf("bin/provider")), DefinitionOrigin.User, untrusted);
        var onPath = ProviderExecutableResolver.Resolve(new ProviderCommand("provider"), DefinitionOrigin.User, untrusted, elsewhere.PathOf("bin"));

        AssertDenied(absolute);
        AssertDenied(onPath);
    }

    [TestMethod]
    public void Resolve_MissingOrMisplacedExecutable_ReportsWhyWithoutThrowing()
    {
        using var workspace = TempWorkspace.Create();
        using var elsewhere = TempWorkspace.Create();
        WriteProgram(elsewhere, "provider", "outside");
        var trusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: true);
        var outsideRelative = Path.Combine("..", Path.GetFileName(elsewhere.Root), "provider");

        var missingAbsolute = ProviderExecutableResolver.Resolve(new ProviderCommand(workspace.PathOf("no-such-program")), DefinitionOrigin.User, trusted);
        var missingName = ProviderExecutableResolver.Resolve(new ProviderCommand("gerris-no-such-provider"), DefinitionOrigin.User, trusted, elsewhere.Root);
        var escapes = ProviderExecutableResolver.Resolve(new ProviderCommand(outsideRelative), DefinitionOrigin.Workspace, trusted);
        var noWorkspace = ProviderExecutableResolver.Resolve(new ProviderCommand(Path.Combine("tools", "provider")), DefinitionOrigin.User, workspace: null);

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, missingAbsolute.Error!.Code);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, missingName.Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, escapes.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, noWorkspace.Error!.Code);
    }

    private static void AssertDenied(OperationResult<ProcessSpec> result)
    {
        Assert.IsFalse(result.IsSuccess, "An untrusted command resolved to a launchable process.");
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error.Code);
        Assert.AreEqual(ProviderExecutableResolver.WorkspaceUntrusted, result.Error.Details!["reason"]);
    }

    /// <summary>A tiny real program that prints <paramref name="output"/>: a shell script, or a .cmd file on Windows.</summary>
    private static string WriteProgram(TempWorkspace workspace, string relative, string output)
    {
        if (OperatingSystem.IsWindows())
        {
            return workspace.WriteText(relative + ".cmd", $"@echo {output}\r\n");
        }

        var path = workspace.WriteText(relative, $"#!/bin/sh\necho {output}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string Json(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal) + "\"";

    private static async Task<string> RunAsync(ProcessSpec spec)
    {
        using var process = ProcessLauncher.Start(spec).Value;
        process.StandardInput.Close();
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
        return stdout.ReplaceLineEndings("\n").TrimEnd('\n');
    }
}
