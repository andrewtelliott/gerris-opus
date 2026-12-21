using Gerris.Core.Paths;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Codes = Gerris.Tools.Execution.ExecutionDiagnosticCodes;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-204: the execution configuration file round-trips exactly, and every kind of bad input becomes a specific diagnostic.</summary>
[TestClass]
public sealed class ExecutionConfigurationTests
{
    /// <summary>The form the writer produces: reading and writing it must reproduce it byte for byte.</summary>
    private static readonly string Canonical = """
        {
          "version": 1,
          "commands": [
            {
              "id": "build",
              "kind": "build",
              "description": "Build everything (Release)",
              "executable": "dotnet",
              "args": [
                "build",
                "-c",
                "Release",
                "-p:Title=Grüße & 日本語",
                "two words"
              ],
              "workingDirectory": "src/app",
              "env": {
                "DOTNET_NOLOGO": "1",
                "CONNECTION": "Host=db;Port=5432",
                "GREETING": "héllo wörld"
              }
            },
            {
              "id": "unit-tests",
              "kind": "test",
              "executable": "dotnet",
              "args": [],
              "env": {}
            }
          ]
        }
        """.ReplaceLineEndings("\n") + "\n";

    private const string ValidCommand = """ "id": "x", "kind": "build", "executable": "tool" """;

    [TestMethod]
    public void Write_CanonicalFile_RoundTripsByteForByte()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(Canonical, fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        Assert.AreEqual(Canonical, ExecutionConfigurationReader.Write(result.Configuration));
        var build = result.Configuration.Commands[0];
        Assert.AreEqual("build", build.Id);
        Assert.AreEqual(ExecutionCommandKind.Build, build.Kind);
        Assert.AreEqual("Build everything (Release)", build.Description);
        Assert.AreEqual("dotnet", build.Executable);
        CollectionAssert.AreEqual(new[] { "build", "-c", "Release", "-p:Title=Grüße & 日本語", "two words" }, build.Arguments.ToList());
        Assert.AreEqual("src/app", build.WorkingDirectory);
        CollectionAssert.AreEqual(new[] { "DOTNET_NOLOGO", "CONNECTION", "GREETING" }, build.Environment.Keys.ToList(), "Variables keep their file order.");
        Assert.AreEqual("Host=db;Port=5432", build.Environment["CONNECTION"]);
        Assert.AreEqual("héllo wörld", build.Environment["GREETING"]);
        var tests = result.Configuration.Commands[1];
        Assert.AreEqual(ExecutionCommandKind.Test, tests.Kind);
        Assert.IsNull(tests.Description);
        Assert.IsNull(tests.WorkingDirectory);
        Assert.IsEmpty(tests.Arguments);
        Assert.IsEmpty(tests.Environment);
    }

    [TestMethod]
    public void Read_HandWrittenFile_AcceptsCommentsTrailingCommasAndAnyPropertyOrder_AndIsRewrittenCanonically()
    {
        using var fixture = Fixture.Create();
        const string handWritten = """
            // Commands offered by this workspace.
            {
              "commands": [
                {
                  "env": { "CI": "true", }, /* properties may come in any order */
                  "args": ["run", "--project", "src/App", ],
                  "executable": "dotnet",
                  "kind": "run",
                  "id": "start",
                },
              ],
            }
            """;
        var expected = """
            {
              "version": 1,
              "commands": [
                {
                  "id": "start",
                  "kind": "run",
                  "executable": "dotnet",
                  "args": [
                    "run",
                    "--project",
                    "src/App"
                  ],
                  "env": {
                    "CI": "true"
                  }
                }
              ]
            }
            """.ReplaceLineEndings("\n") + "\n";

        var result = ExecutionConfigurationReader.Read(handWritten, fixture.Root);
        var written = ExecutionConfigurationReader.Write(result.Configuration);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        Assert.AreEqual(expected, written);
        Assert.AreEqual(written, ExecutionConfigurationReader.Write(ExecutionConfigurationReader.Read(written, fixture.Root).Configuration));
    }

    [TestMethod]
    [DataRow("build", ExecutionCommandKind.Build)]
    [DataRow("run", ExecutionCommandKind.Run)]
    [DataRow("test", ExecutionCommandKind.Test)]
    [DataRow("clean", ExecutionCommandKind.Clean)]
    [DataRow("restore", ExecutionCommandKind.Restore)]
    [DataRow("custom", ExecutionCommandKind.Custom)]
    public void Kind_IsReadAndWrittenByItsLowerCaseName(string name, ExecutionCommandKind kind)
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(One($"\"id\": \"x\", \"kind\": \"{name}\", \"executable\": \"tool\""), fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        Assert.AreEqual(kind, result.Configuration.Commands.Single().Kind);
        StringAssert.Contains(ExecutionConfigurationReader.Write(result.Configuration), $"\"kind\": \"{name}\"");
    }

    [TestMethod]
    public void Write_ArgumentsAndEnvironmentValues_SurviveVerbatim()
    {
        using var fixture = Fixture.Create();
        string[] arguments =
        [
            "",
            "two words",
            "\"double\" 'single'",
            "$(HOME) && rm -rf *; `x` | y > z",
            "línea\nsiguiente\ttab",
            "strider 🦟 水黾",
            @"C:\path with\backslashes\",
        ];
        var environment = new Dictionary<string, string>
        {
            ["PAIR"] = "a=b=c",
            ["EMPTY"] = "",
            ["TEXT"] = "naïve 🦟 = ok",
        };
        var configuration = new ExecutionConfiguration
        {
            Commands =
            [
                new ExecutionCommand { Id = "odd", Kind = ExecutionCommandKind.Custom, Executable = "/opt/my tools/run", Arguments = arguments, Environment = environment },
            ],
        };

        var written = ExecutionConfigurationReader.Write(configuration);
        var result = ExecutionConfigurationReader.Read(written, fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        var command = result.Configuration.Commands.Single();
        Assert.AreEqual("/opt/my tools/run", command.Executable);
        CollectionAssert.AreEqual(arguments, command.Arguments.ToList());
        CollectionAssert.AreEquivalent(environment.ToList(), command.Environment.ToList());
        Assert.AreEqual(written, ExecutionConfigurationReader.Write(result.Configuration));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" \r\n\t")]
    [DataRow("{}")]
    [DataRow("""{ "version": 1, "commands": [] }""")]
    public void Read_FileWithoutContentOrCommands_IsAnEmptyValidConfiguration(string json)
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(json, fixture.Root);

        Assert.IsTrue(result.IsValid, Describe(result));
        Assert.IsEmpty(result.Configuration.Commands);
        Assert.AreEqual(ExecutionConfiguration.CurrentVersion, result.Configuration.Version);
    }

    public static IEnumerable<object[]> InvalidFiles =>
    [
        ["""{ "commands": [""", Codes.InvalidJson, "$"],
        ["// nothing yet", Codes.InvalidJson, "$"],
        ["""{ "commands": [], "commands": [] }""", Codes.InvalidJson, "$"],
        [One(""" "id": "a", "id": "b", "kind": "build", "executable": "tool" """), Codes.InvalidJson, "$"],
        ["[]", Codes.InvalidType, "$"],
        ["null", Codes.InvalidType, "$"],
        ["""{ "commands": [], "tasks": [] }""", Codes.UnknownProperty, "$.tasks"],
        // The file cannot declare itself trusted: trust is not part of the schema.
        ["""{ "commands": [], "trusted": true }""", Codes.UnknownProperty, "$.trusted"],
        ["""{ "version": 2, "commands": [] }""", Codes.UnsupportedVersion, "$.version"],
        ["""{ "version": "1", "commands": [] }""", Codes.InvalidType, "$.version"],
        ["""{ "version": 1.5, "commands": [] }""", Codes.InvalidType, "$.version"],
        ["""{ "commands": { "build": {} } }""", Codes.InvalidType, "$.commands"],
        ["""{ "commands": ["dotnet build"] }""", Codes.InvalidType, "$.commands[0]"],
    ];

    [TestMethod]
    [DynamicData(nameof(InvalidFiles))]
    public void Read_InvalidFile_YieldsOneSpecificDiagnosticAndNoCommands(string json, string code, string path)
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(json, fixture.Root);

        AssertSingleDiagnostic(result, code, path);
        Assert.IsEmpty(result.Configuration.Commands);
    }

    public static IEnumerable<object[]> InvalidCommands =>
    [
        // Identifiers.
        [""" "kind": "build", "executable": "tool" """, Codes.MissingProperty, ".id"],
        [""" "id": "Build All", "kind": "build", "executable": "tool" """, Codes.InvalidId, ".id"],
        [""" "id": "", "kind": "build", "executable": "tool" """, Codes.InvalidId, ".id"],
        [""" "id": "-leading", "kind": "build", "executable": "tool" """, Codes.InvalidId, ".id"],
        [""" "id": "a/b", "kind": "build", "executable": "tool" """, Codes.InvalidId, ".id"],
        [$"\"id\": \"{new string('a', 65)}\", \"kind\": \"build\", \"executable\": \"tool\"", Codes.InvalidId, ".id"],
        [""" "id": 7, "kind": "build", "executable": "tool" """, Codes.InvalidType, ".id"],

        // Kind.
        [""" "id": "x", "executable": "tool" """, Codes.MissingProperty, ".kind"],
        [""" "id": "x", "kind": "deploy", "executable": "tool" """, Codes.InvalidKind, ".kind"],
        [""" "id": "x", "kind": "Build", "executable": "tool" """, Codes.InvalidKind, ".kind"],
        [""" "id": "x", "kind": 0, "executable": "tool" """, Codes.InvalidType, ".kind"],

        // Executable.
        [""" "id": "x", "kind": "build" """, Codes.MissingProperty, ".executable"],
        [""" "id": "x", "kind": "build", "executable": "" """, Codes.EmptyExecutable, ".executable"],
        [""" "id": "x", "kind": "build", "executable": "  " """, Codes.EmptyExecutable, ".executable"],
        [""" "id": "x", "kind": "build", "executable": "to\u0000ol" """, Codes.NulCharacter, ".executable"],
        [""" "id": "x", "kind": "build", "executable": ["dotnet", "build"] """, Codes.InvalidType, ".executable"],

        // Arguments: an array of strings, never a command line.
        [ValidCommand + """, "args": "build -c Release" """, Codes.ArgumentsNotArray, ".args"],
        [ValidCommand + """, "args": { "0": "build" } """, Codes.ArgumentsNotArray, ".args"],
        [ValidCommand + """, "args": ["build", 3] """, Codes.InvalidType, ".args[1]"],
        [ValidCommand + """, "args": [null] """, Codes.InvalidType, ".args[0]"],
        [ValidCommand + """, "args": ["ok", ["nested"]] """, Codes.InvalidType, ".args[1]"],
        [ValidCommand + """, "args": ["a\u0000b"] """, Codes.NulCharacter, ".args[0]"],

        // Environment.
        [ValidCommand + """, "env": ["A=1"] """, Codes.InvalidType, ".env"],
        [ValidCommand + """, "env": "A=1" """, Codes.InvalidType, ".env"],
        [ValidCommand + """, "env": { "": "1" } """, Codes.InvalidEnvironmentName, ".env"],
        [ValidCommand + """, "env": { "A=B": "1" } """, Codes.InvalidEnvironmentName, ".env"],
        [ValidCommand + """, "env": { "A\u0000": "1" } """, Codes.InvalidEnvironmentName, ".env"],
        [ValidCommand + """, "env": { "PORT": 8080 } """, Codes.InvalidType, ".env.PORT"],
        [ValidCommand + """, "env": { "UNSET": null } """, Codes.InvalidType, ".env.UNSET"],
        [ValidCommand + """, "env": { "A": "x\u0000y" } """, Codes.NulCharacter, ".env.A"],

        // Working directory: workspace-relative, '/'-separated, inside the root.
        [ValidCommand + """, "workingDirectory": "/tmp" """, Codes.AbsoluteWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "C:\\build" """, Codes.AbsoluteWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "c:/build" """, Codes.AbsoluteWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "\\\\server\\share\\build" """, Codes.AbsoluteWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": ".." """, Codes.WorkingDirectoryOutsideWorkspace, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "../outside" """, Codes.WorkingDirectoryOutsideWorkspace, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "src/../../outside" """, Codes.WorkingDirectoryOutsideWorkspace, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "src\\app" """, Codes.InvalidWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "src/a?b" """, Codes.InvalidWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": "build.sh" """, Codes.InvalidWorkingDirectory, ".workingDirectory"],
        [ValidCommand + """, "workingDirectory": 3 """, Codes.InvalidType, ".workingDirectory"],

        // Anything else.
        [ValidCommand + """, "description": 5 """, Codes.InvalidType, ".description"],
        [ValidCommand + """, "description": null """, Codes.InvalidType, ".description"],
        [ValidCommand + """, "shell": true """, Codes.UnknownProperty, ".shell"],
        [ValidCommand + """, "trusted": true """, Codes.UnknownProperty, ".trusted"],
        [ValidCommand + """, "console": "pty" """, Codes.InvalidConsole, ".console"],
        [ValidCommand + """, "console": 1 """, Codes.InvalidType, ".console"],
    ];

    [TestMethod]
    [DynamicData(nameof(InvalidCommands))]
    public void Read_InvalidCommand_YieldsOneSpecificDiagnosticAndIsLeftOut(string command, string code, string property)
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(One(command), fixture.Root);

        AssertSingleDiagnostic(result, code, "$.commands[0]" + property);
        Assert.IsEmpty(result.Configuration.Commands);
    }

    [TestMethod]
    public void Read_ArgumentsAsCommandLine_ExplainsThatNoShellIsInvolved()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(One(ValidCommand + """, "args": "build -c Release" """), fixture.Root);

        StringAssert.Contains(result.Diagnostics.Single().Message, "shell");
    }

    [TestMethod]
    public void Read_DuplicateId_KeepsTheFirstCommandAndReportsTheLater()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(
            """
            { "commands": [
              { "id": "build", "kind": "build", "executable": "first" },
              { "id": "build", "kind": "run", "executable": "second" }
            ] }
            """,
            fixture.Root);

        AssertSingleDiagnostic(result, Codes.DuplicateId, "$.commands[1].id");
        Assert.AreEqual("first", result.Configuration.Commands.Single().Executable);
    }

    [TestMethod]
    public void Read_OneBadCommand_ReportsAllItsProblemsAndKeepsTheOthers()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(
            """
            { "commands": [
              { "id": "a", "kind": "build", "executable": "tool" },
              { "id": "Bad Id", "kind": "nope", "executable": "tool", "args": "x y", "workingDirectory": "../.." },
              { "id": "c", "kind": "test", "executable": "tool" }
            ] }
            """,
            fixture.Root);

        Assert.IsFalse(result.IsValid);
        CollectionAssert.AreEquivalent(
            new[]
            {
                $"{Codes.InvalidId} $.commands[1].id",
                $"{Codes.InvalidKind} $.commands[1].kind",
                $"{Codes.ArgumentsNotArray} $.commands[1].args",
                $"{Codes.WorkingDirectoryOutsideWorkspace} $.commands[1].workingDirectory",
            },
            result.Diagnostics.Select(d => $"{d.Code} {d.Path}").ToList());
        CollectionAssert.AreEqual(new[] { "a", "c" }, result.Configuration.Commands.Select(c => c.Id).ToList());
    }

    [TestMethod]
    [DataRow("src/app")]
    [DataRow("artifacts/not-built-yet")]
    [DataRow("src/./app/../app")]
    [DataRow(".")]
    [DataRow("")]
    public void Read_WorkingDirectoryInsideTheRoot_IsAcceptedAsWritten(string directory)
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(One(ValidCommand + $", \"workingDirectory\": \"{directory}\""), fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        Assert.AreEqual(directory, result.Configuration.Commands.Single().WorkingDirectory);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [DataRow("escape")]
    [DataRow("escape/deeper")]
    [DataRow("src/up/outside")]
    public void Read_WorkingDirectoryLeavingTheRootThroughALink_IsRejected(string directory)
    {
        using var fixture = Fixture.Create();
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/escape"), fixture.Temp.PathOf("outside"));
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/src/up"), "../..");

        var result = ExecutionConfigurationReader.Read(One(ValidCommand + $", \"workingDirectory\": \"{directory}\""), fixture.Root);

        AssertSingleDiagnostic(result, Codes.WorkingDirectoryOutsideWorkspace, "$.commands[0].workingDirectory");
        Assert.IsEmpty(result.Configuration.Commands);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Read_WorkingDirectoryThroughALinkStayingInside_IsAccepted()
    {
        using var fixture = Fixture.Create();
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/alias"), fixture.Temp.PathOf("proj/src"));

        var result = ExecutionConfigurationReader.Read(One(ValidCommand + """, "workingDirectory": "alias/app" """), fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
    }

    [TestMethod]
    public void Load_WithoutAConfigurationFile_IsAnEmptyValidConfiguration()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Load(fixture.Root);

        Assert.IsTrue(result.IsValid, Describe(result));
        Assert.IsEmpty(result.Configuration.Commands);
    }

    [TestMethod]
    public void Load_ReadsTheWorkspaceFile()
    {
        using var fixture = Fixture.Create();
        fixture.Temp.WriteText("proj/" + ExecutionConfiguration.FilePath, Canonical);

        var result = ExecutionConfigurationReader.Load(fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        Assert.AreEqual(Canonical, ExecutionConfigurationReader.Write(result.Configuration));
    }

    [TestMethod]
    public void Load_OversizedFile_IsRejectedUnread()
    {
        using var fixture = Fixture.Create();
        fixture.Temp.WriteText("proj/" + ExecutionConfiguration.FilePath, Canonical + new string(' ', ExecutionConfigurationReader.MaxFileBytes));

        var result = ExecutionConfigurationReader.Load(fixture.Root);

        AssertSingleDiagnostic(result, Codes.TooLarge, "$");
        Assert.IsEmpty(result.Configuration.Commands);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Load_FileThatIsALinkToOutsideTheWorkspace_IsNotRead()
    {
        using var fixture = Fixture.Create();
        var outside = fixture.Temp.WriteText("outside/execution.json", Canonical);
        fixture.Temp.CreateDirectory("proj/.gerris");
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/" + ExecutionConfiguration.FilePath), outside);

        var result = ExecutionConfigurationReader.Load(fixture.Root);

        AssertSingleDiagnostic(result, Codes.Unreadable, "$");
        Assert.IsEmpty(result.Configuration.Commands);
    }

    [TestMethod]
    public void Read_IntegratedTerminalConsole_ParsesAndRoundTripsWithoutCapturedDefault()
    {
        using var fixture = Fixture.Create();

        var result = ExecutionConfigurationReader.Read(One(ValidCommand + """, "console": "integratedTerminal" """), fixture.Root);

        Assert.IsEmpty(result.Diagnostics, Describe(result));
        var command = result.Configuration.Commands.Single();
        Assert.AreEqual(ExecutionConsole.IntegratedTerminal, command.Console);
        StringAssert.Contains(ExecutionConfigurationReader.Write(result.Configuration), "\"console\": \"integratedTerminal\"");
        Assert.AreEqual(ExecutionConsole.Captured, ExecutionConfigurationReader.Read(One(ValidCommand), fixture.Root).Configuration.Commands.Single().Console);
        StringAssert.DoesNotMatch(ExecutionConfigurationReader.Write(ExecutionConfigurationReader.Read(One(ValidCommand), fixture.Root).Configuration), new System.Text.RegularExpressions.Regex("console"));
    }

    private static string One(string command) => "{ \"commands\": [ { " + command + " } ] }";

    private static string Describe(ExecutionConfigurationResult result) => string.Join(Environment.NewLine, result.Diagnostics);

    private static void AssertSingleDiagnostic(ExecutionConfigurationResult result, string code, string path)
    {
        Assert.HasCount(1, result.Diagnostics, Describe(result));
        Assert.AreEqual(code, result.Diagnostics[0].Code, Describe(result));
        Assert.AreEqual(path, result.Diagnostics[0].Path);
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            Temp = temp;
            Root = root;
        }

        public TempWorkspace Temp { get; }

        public WorkspaceRoot Root { get; }

        /// <summary>temp/proj (the workspace, with src/app and a build.sh file) next to temp/outside.</summary>
        public static Fixture Create()
        {
            var temp = TempWorkspace.Create();
            temp.CreateDirectory("proj/src/app");
            temp.WriteText("proj/build.sh", "#!/bin/sh");
            temp.CreateDirectory("outside/deeper");
            return new Fixture(temp, WorkspaceRoot.Open(temp.PathOf("proj")).Value);
        }

        public void Dispose() => Temp.Dispose();
    }
}
