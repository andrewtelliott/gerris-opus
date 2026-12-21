using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Search;

/// <summary>G-062: streaming workspace search; exclusions and binaries skipped; paging and cancellation.</summary>
[TestClass]
public sealed class WorkspaceSearchTests
{
    [TestMethod]
    public void SearchPage_SkipsExcludedAndBinaryFiles_ReportsMatchesWithPreviews()
    {
        using var fixture = Fixture.Create(
            ("src/App.cs", "class App\n{\n    // TODO: wire up\n}\n"),
            ("src/Lib/Util.cs", "// todo later\n"),
            ("node_modules/pkg/index.js", "// TODO in dependency"),
            ("bin/Debug/App.dll.txt", "TODO in build output"),
            ("README.md", "nothing here"));
        File.WriteAllBytes(fixture.Path("assets/logo.bin"), [.. Encoding.UTF8.GetBytes("TODO"), 0, 1, 2]);

        var page = fixture.Search(new SearchQuery("todo"), maxFiles: 50).Value;

        CollectionAssert.AreEqual(new[] { "src/App.cs", "src/Lib/Util.cs" }, page.Files.Select(f => f.Path.Value).ToArray());
        var hit = page.Files[0].Matches.Single();
        Assert.AreEqual((2, 7, "    // TODO: wire up"), (hit.Line, hit.Column, hit.LineText));
        Assert.AreEqual(1, page.Skipped.Binary);
        Assert.IsNull(page.NextCursor);
        Assert.AreEqual(4, page.FilesScanned, "Excluded trees are never entered: App.cs, Util.cs, README.md, logo.bin.");
    }

    [TestMethod]
    public void SearchPage_LongMatch_KeepsBoundedMatchTextAndFullRange()
    {
        var needle = new string('a', 300);
        using var fixture = Fixture.Create(("long.txt", "x" + needle + "\n"));

        var match = fixture.Search(new SearchQuery(needle), maxFiles: 50).Value.Files.Single().Matches.Single();

        Assert.AreEqual(300, match.Range.Length);
        Assert.AreEqual(new string('a', TextSearch.MaxMatchTextLength), match.MatchText);
    }

    [TestMethod]
    public void SearchPage_MatchCutInsideSurrogatePair_DropsHalfPair()
    {
        // 255 units, then a surrogate pair that straddles the 256-unit bound, then 3 more: the match is 260 units long.
        var needle = new string('a', 255) + "\U0001F600" + "bbb";
        using var fixture = Fixture.Create(("pair.txt", "[" + needle + "]\n"));

        var match = fixture.Search(new SearchQuery(needle), maxFiles: 50).Value.Files.Single().Matches.Single();

        Assert.AreEqual(new string('a', 255), match.MatchText);
    }

    [TestMethod]
    public void SearchPage_Paging_WalksAllHitsOnceInStableOrder()
    {
        var files = Enumerable.Range(0, 23).Select(i => ($"d{i % 3}/f{i:00}.txt", $"line\nneedle {i}\n")).ToArray();
        using var fixture = Fixture.Create(files);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = fixture.Search(new SearchQuery("needle"), maxFiles: 5, cursor).Value;
            seen.AddRange(page.Files.Select(f => f.Path.Value));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(files.Select(f => f.Item1).Order(StringComparer.OrdinalIgnoreCase).ToArray(), seen.ToArray());
        Assert.AreEqual(5, pages);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void SearchPage_StopsAtPageSizeWithoutReadingLaterFiles()
    {
        using var fixture = Fixture.Create(("a.txt", "hit"), ("b.txt", "hit"), ("z/late.txt", "hit"));
        var late = fixture.Path("z/late.txt");
        File.SetUnixFileMode(late, UnixFileMode.None);
        try
        {
            var first = fixture.Search(new SearchQuery("hit"), maxFiles: 2).Value;

            Assert.AreEqual(2, first.FilesScanned, "The page ends at its second hit; later files are not touched.");
            Assert.AreEqual(0, first.Skipped.Unreadable);
            var rest = fixture.Search(new SearchQuery("hit"), maxFiles: 2, first.NextCursor).Value;
            Assert.AreEqual((0, 1, 1), (rest.Files.Count, rest.FilesScanned, rest.Skipped.Unreadable), "Only now is the unreadable file reached.");
        }
        finally
        {
            File.SetUnixFileMode(late, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [TestMethod]
    public void SearchPage_OpenDocument_SearchesUnsavedText()
    {
        using var fixture = Fixture.Create(("a.txt", "old text"));
        var open = fixture.Workspace.Documents.Open("a.txt").Value;
        open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(0, "fresh ")]);

        Assert.AreEqual("a.txt", fixture.Search(new SearchQuery("fresh"), 10).Value.Files.Single().Path.Value);
    }

    [TestMethod]
    public void SearchPage_CancelledOrInvalid_ReturnsTypedErrors()
    {
        using var fixture = Fixture.Create(("a.txt", "x"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.AreEqual(ErrorCodes.Cancelled, fixture.Workspace.Search.SearchPage(new SearchQuery("x"), 10, null, cancellation.Token).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, fixture.Search(new SearchQuery("x"), 10, "garbage!").Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, fixture.Search(new SearchQuery(string.Empty), 10).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, fixture.Search(new SearchQuery("(", IsRegex: true), 10).Error!.Code);
    }

    [TestMethod]
    public void SearchPage_RegexQuery_UsesCompiledPatternAcrossFiles()
    {
        using var fixture = Fixture.Create(("a.cs", "int x = 42;"), ("b.cs", "var y = 7;"), ("c.cs", "no numbers"));

        var page = fixture.Search(new SearchQuery(@"=\s*\d+", IsRegex: true), 10).Value;

        CollectionAssert.AreEqual(new[] { "a.cs", "b.cs" }, page.Files.Select(f => f.Path.Value).ToArray());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, Workspace workspace)
        {
            _temp = temp;
            Workspace = workspace;
        }

        public Workspace Workspace { get; }

        public static Fixture Create(params (string Path, string Text)[] files)
        {
            var temp = TempWorkspace.Create();
            temp.CreateDirectory("proj/assets");
            foreach (var (path, text) in files)
            {
                temp.WriteText("proj/" + path, text);
            }

            return new Fixture(temp, new WorkspaceService().Open(temp.PathOf("proj"), watch: false).Value);
        }

        public string Path(string relative) => _temp.PathOf("proj/" + relative);

        public OperationResult<WorkspaceSearchPage> Search(SearchQuery query, int maxFiles, string? cursor = null) =>
            Workspace.Search.SearchPage(query, maxFiles, cursor);

        public void Dispose() => _temp.Dispose();
    }
}
