using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Search;

/// <summary>G-063: filename search ranks exact, prefix, substring; stable and bounded.</summary>
[TestClass]
public sealed class FileNameSearchTests
{
    private static readonly string[] Files =
    [
        "src/App/Program.cs",
        "src/Tool/Program.cs",
        "src/App/ProgramTests.cs",
        "src/App/MyProgram.cs",
        "tests/program.cs.bak",
        "src/Lib/StringUtil.cs",
        "src/Lib/Util.cs",
        "docs/utilities.md",
        "node_modules/pkg/Program.cs",
    ];

    [TestMethod]
    public void FindFiles_ExactNameFirstThenPrefixThenSubstring_InPathOrder()
    {
        using var fixture = Fixture.Create(Files);

        var result = fixture.Find(new FileNameQuery("Program.cs"), 50);

        Assert.AreEqual(
            "Exact src/App/Program.cs; Exact src/Tool/Program.cs; Prefix tests/program.cs.bak; Substring src/App/MyProgram.cs",
            Describe(result));
    }

    [TestMethod]
    public void FindFiles_MatchCase_DistinguishesCase()
    {
        using var fixture = Fixture.Create(Files);

        Assert.AreEqual("Prefix tests/program.cs.bak", Describe(fixture.Find(new FileNameQuery("program.cs", MatchCase: true), 50)));
        Assert.AreEqual("Exact src/Lib/Util.cs; Substring src/Lib/StringUtil.cs", Describe(fixture.Find(new FileNameQuery("Util.cs", MatchCase: true), 50)));
    }

    [TestMethod]
    public void FindFiles_PartialQuery_MatchesAnywhereInNameIgnoringCase()
    {
        using var fixture = Fixture.Create(Files);

        Assert.AreEqual(
            "Prefix docs/utilities.md; Prefix src/Lib/Util.cs; Substring src/Lib/StringUtil.cs",
            Describe(fixture.Find(new FileNameQuery("util"), 50)));
    }

    [TestMethod]
    public void FindFiles_QueryWithSlash_MatchesWorkspacePath()
    {
        using var fixture = Fixture.Create(Files);

        Assert.AreEqual(
            "Prefix src/App/MyProgram.cs; Prefix src/App/Program.cs; Prefix src/App/ProgramTests.cs",
            Describe(fixture.Find(new FileNameQuery("src/app/"), 50)));
    }

    [TestMethod]
    public void FindFiles_BoundedResults_AreStableAndFlagTruncation()
    {
        using var fixture = Fixture.Create([.. Enumerable.Range(0, 40).Select(i => $"d{i % 4}/file{i:00}.txt")]);

        var first = fixture.Find(new FileNameQuery("file"), 5);
        var second = fixture.Find(new FileNameQuery("file"), 5);

        Assert.HasCount(5, first.Matches);
        Assert.IsTrue(first.Truncated);
        Assert.AreEqual(Describe(first), Describe(second));
        Assert.AreEqual("Prefix d0/file00.txt; Prefix d0/file04.txt; Prefix d0/file08.txt; Prefix d0/file12.txt; Prefix d0/file16.txt", Describe(first));
        Assert.IsFalse(fixture.Find(new FileNameQuery("file"), 40).Truncated);
    }

    [TestMethod]
    public void FindFiles_InvalidQueryOrLimit_IsRejected()
    {
        using var fixture = Fixture.Create(Files);

        Assert.AreEqual(ErrorCodes.InvalidArgument, fixture.Workspace.Search.FindFiles(new FileNameQuery(string.Empty), 10).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, fixture.Workspace.Search.FindFiles(new FileNameQuery("a"), 0).Error!.Code);
    }

    private static string Describe(FileNameSearchResult result) => string.Join("; ", result.Matches.Select(m => $"{m.Kind} {m.Path.Value}"));

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, Workspace workspace)
        {
            _temp = temp;
            Workspace = workspace;
        }

        public Workspace Workspace { get; }

        public static Fixture Create(IEnumerable<string> files)
        {
            var temp = TempWorkspace.Create();
            foreach (var file in files)
            {
                temp.WriteText("proj/" + file, "x");
            }

            return new Fixture(temp, new WorkspaceService().Open(temp.PathOf("proj"), watch: false).Value);
        }

        public FileNameSearchResult Find(FileNameQuery query, int max)
        {
            var result = Workspace.Search.FindFiles(query, max);
            Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
            return result.Value;
        }

        public void Dispose() => _temp.Dispose();
    }
}
