using Gerris.Core.Paths;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Paths;

/// <summary>G-023: separators, root boundaries and case behaviour for Unix and Windows path styles.</summary>
[TestClass]
public sealed class AbsolutePathTests
{
    [TestMethod]
    [DataRow("/a/b/../c/./d/", "/a/c/d")]
    [DataRow("//a//b", "/a/b")]
    [DataRow("/..", "/")]
    [DataRow("/a/../../b", "/b")]
    [DataRow(@"/dir/back\slash", @"/dir/back\slash")]
    public void Parse_UnixStyle_NormalizesSegmentsAndKeepsBackslashLiteral(string input, string expected)
    {
        var path = AbsolutePath.Parse(input, PathStyle.Unix);

        Assert.AreEqual(expected, path.Value);
        Assert.AreEqual("/", path.Root);
    }

    [TestMethod]
    [DataRow(@"C:\a\..\b", @"C:\", @"C:\b")]
    [DataRow("c:/Users/me/./src", @"C:\", @"C:\Users\me\src")]
    [DataRow(@"C:\..", @"C:\", @"C:\")]
    [DataRow(@"\\server\share\x\..\y", @"\\server\share\", @"\\server\share\y")]
    [DataRow(@"\\server\share\..\..\z", @"\\server\share\", @"\\server\share\z")]
    [DataRow(@"\\?\D:\long\path", @"D:\", @"D:\long\path")]
    [DataRow(@"\\?\UNC\srv\shr\f.txt", @"\\srv\shr\", @"\\srv\shr\f.txt")]
    public void Parse_WindowsStyle_NormalizesRootsSeparatorsAndDotSegments(string input, string root, string expected)
    {
        var path = AbsolutePath.Parse(input, PathStyle.Windows);

        Assert.AreEqual(root, path.Root);
        Assert.AreEqual(expected, path.Value);
    }

    [TestMethod]
    [DataRow("relative/path", PathStyle.Unix)]
    [DataRow("", PathStyle.Unix)]
    [DataRow("C:relative", PathStyle.Windows)]
    [DataRow(@"\rooted-without-drive", PathStyle.Windows)]
    [DataRow(@"\\server", PathStyle.Windows)]
    [DataRow(@"\\.\pipe\x", PathStyle.Windows)]
    [DataRow("/unix/style", PathStyle.Windows)]
    public void TryParse_NotFullyQualifiedForStyle_IsRejected(string input, PathStyle style)
    {
        Assert.IsFalse(AbsolutePath.TryParse(input, style, out _, out var error));
        Assert.IsNotNull(error);
    }

    [TestMethod]
    [DataRow("/w/proj/src/a.cs", "src/a.cs")]
    [DataRow("/w/proj", "")]
    [DataRow("/w/proj/", "")]
    [DataRow("/w/proj/src/../b.cs", "b.cs")]
    public void TryGetRelativeTo_InsideRoot_ReturnsWorkspacePath(string candidate, string expected)
    {
        var root = AbsolutePath.Parse("/w/proj", PathStyle.Unix);

        Assert.IsTrue(AbsolutePath.Parse(candidate, PathStyle.Unix).TryGetRelativeTo(root, PathRules.Linux, out var relative));
        Assert.AreEqual(expected, relative.Value);
    }

    [TestMethod]
    [DataRow("/w/project/a.cs")]
    [DataRow("/w/proj2")]
    [DataRow("/w")]
    [DataRow("/w/proj/../other/a.cs")]
    [DataRow("/")]
    public void TryGetRelativeTo_SiblingPrefixParentOrEscape_IsOutsideRoot(string candidate)
    {
        var root = AbsolutePath.Parse("/w/proj", PathStyle.Unix);

        Assert.IsFalse(AbsolutePath.Parse(candidate, PathStyle.Unix).TryGetRelativeTo(root, PathRules.Linux, out _));
    }

    [TestMethod]
    public void TryGetRelativeTo_FileSystemRoot_ContainsEverything()
    {
        Assert.IsTrue(AbsolutePath.Parse("/any/where", PathStyle.Unix).TryGetRelativeTo(AbsolutePath.Parse("/", PathStyle.Unix), PathRules.Linux, out var unix));
        Assert.AreEqual("any/where", unix.Value);
        Assert.IsTrue(AbsolutePath.Parse(@"C:\x\y", PathStyle.Windows).TryGetRelativeTo(AbsolutePath.Parse(@"C:\", PathStyle.Windows), PathRules.Windows, out var drive));
        Assert.AreEqual("x/y", drive.Value);
    }

    [TestMethod]
    public void TryGetRelativeTo_WindowsDrivesAndShares_AreSeparateRootsMatchedCaseInsensitively()
    {
        var root = AbsolutePath.Parse(@"C:\Proj", PathStyle.Windows);
        var share = AbsolutePath.Parse(@"\\srv\share", PathStyle.Windows);

        Assert.IsTrue(AbsolutePath.Parse(@"c:\PROJ\Src\A.cs", PathStyle.Windows).TryGetRelativeTo(root, PathRules.Windows, out var relative));
        Assert.AreEqual("Src/A.cs", relative.Value, "Display case of the candidate is preserved.");
        Assert.IsFalse(AbsolutePath.Parse(@"D:\Proj\A.cs", PathStyle.Windows).TryGetRelativeTo(root, PathRules.Windows, out _));
        Assert.IsTrue(AbsolutePath.Parse(@"\\SRV\SHARE\a", PathStyle.Windows).TryGetRelativeTo(share, PathRules.Windows, out _));
        Assert.IsFalse(AbsolutePath.Parse(@"\\srv\share2\a", PathStyle.Windows).TryGetRelativeTo(share, PathRules.Windows, out _));
        Assert.IsFalse(AbsolutePath.Parse("/c/Proj/a", PathStyle.Unix).TryGetRelativeTo(root, PathRules.Windows, out _), "Styles never mix.");
    }

    [TestMethod]
    public void TryGetRelativeTo_CaseDifference_DependsOnVolumeRules()
    {
        var root = AbsolutePath.Parse("/w/Proj", PathStyle.Unix);
        var candidate = AbsolutePath.Parse("/w/proj/a.cs", PathStyle.Unix);

        Assert.IsTrue(candidate.TryGetRelativeTo(root, PathRules.MacOS, out _));
        Assert.IsFalse(candidate.TryGetRelativeTo(root, PathRules.Linux, out _));
    }

    [TestMethod]
    public void FromOs_CurrentPlatformFullPaths_MatchOsNormalization()
    {
        using var workspace = TempWorkspace.Create();
        var nested = workspace.CreateDirectory("a/b");
        var withDots = Path.Combine(nested, "..", ".", "b", "c");
        var osFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(withDots));

        Assert.AreEqual(osFull, AbsolutePath.FromOs(withDots).Value);
    }

    [TestMethod]
    public void Equals_SeparatelyParsedEqualPaths_AreEqualWithSameHash()
    {
        var a = AbsolutePath.Parse("/w/proj/src", PathStyle.Unix);
        var b = AbsolutePath.Parse("/w/proj/./src/", PathStyle.Unix);

        Assert.AreEqual(a, b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());
        Assert.AreNotEqual(a, AbsolutePath.Parse("/w/proj/SRC", PathStyle.Unix));
    }

    [TestMethod]
    public void Probe_TempVolume_CaseRuleMatchesObservedFileSystemBehaviour()
    {
        using var workspace = TempWorkspace.Create();
        var directory = workspace.CreateDirectory("ProbeDir");
        var flippedExists = Directory.Exists(Path.Combine(workspace.Root, "pROBEdIR"));

        var rules = PathRules.Probe(directory);

        Assert.AreEqual(flippedExists ? PathCaseSensitivity.Insensitive : PathCaseSensitivity.Sensitive, rules.Case);
        Assert.AreEqual(PathRules.Default.Style, rules.Style);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void FromOs_WindowsFullPaths_MatchOsNormalization()
    {
        var full = Path.GetFullPath(@"C:\Windows\..\Users\.\Public");

        Assert.AreEqual(Path.TrimEndingDirectorySeparator(full), AbsolutePath.FromOs(@"C:\Windows\..\Users\.\Public").Value);
        Assert.AreEqual(PathCaseSensitivity.Insensitive, PathRules.Probe(@"C:\Windows").Case);
    }
}
