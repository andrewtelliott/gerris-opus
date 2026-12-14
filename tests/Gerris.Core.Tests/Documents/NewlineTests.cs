using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-033: newline detection, byte-exact preservation on untouched save, and inserted newlines.</summary>
[TestClass]
public sealed class NewlineTests
{
    public static IEnumerable<object[]> Fixtures =>
    [
        ["lf", "one\ntwo\nthree\n"],
        ["crlf", "one\r\ntwo\r\nthree\r\n"],
        ["cr", "one\rtwo\rthree"],
        ["mixed", "unix\nwindows\r\nmac\rlast line without terminator"],
        ["blank-lines", "\n\r\n\r\n\n\r"],
        ["no-newline", "single line ✓"],
    ];

    [TestMethod]
    [DynamicData(nameof(Fixtures))]
    public void ReadThenWrite_Untouched_ProducesIdenticalBytes(string name, string content)
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText($"{name}.txt", content);
        var original = File.ReadAllBytes(path);

        DecodedText decoded;
        using (var input = File.OpenRead(path))
        {
            decoded = TextFileCodec.Read(input).Value;
        }

        var savedPath = workspace.PathOf($"{name}.saved.txt");
        using (var output = File.Create(savedPath))
        {
            TextFileCodec.Write(output, decoded.Buffer.Snapshot, decoded.Format);
        }

        CollectionAssert.AreEqual(original, File.ReadAllBytes(savedPath), $"{name} was not preserved byte-for-byte");
    }

    [TestMethod]
    [DataRow("a\nb\nc", NewlineKind.Lf, false)]
    [DataRow("a\r\nb\r\nc", NewlineKind.CrLf, false)]
    [DataRow("a\rb\rc", NewlineKind.Cr, false)]
    [DataRow("a\r\nb\r\nc\nd", NewlineKind.CrLf, true)]
    [DataRow("a\nb\nc\r\nd", NewlineKind.Lf, true)]
    public void Read_DetectsDominantNewlineAndMixedness(string content, NewlineKind expected, bool mixed)
    {
        var decoded = TextFileCodec.Read(new MemoryStream(Encoding.UTF8.GetBytes(content))).Value;

        Assert.AreEqual(expected, decoded.Format.Newline);
        Assert.AreEqual(mixed, decoded.Newlines.IsMixed);
    }

    [TestMethod]
    public void Count_CrAndLfSplitAcrossChunks_CountsOneCrlf()
    {
        var text = new string('x', TextBuffer.LoadChunkChars - 1) + "\r\n" + "tail\r";
        var buffer = TextBuffer.FromText(text);
        buffer.Insert(TextBuffer.LoadChunkChars, string.Empty);

        var stats = NewlineStats.Count(buffer.Snapshot);

        Assert.AreEqual(new NewlineStats(0, 1, 1), stats);
    }

    [TestMethod]
    [DataRow("", NewlineKind.CrLf, NewlineKind.CrLf)]
    [DataRow("no breaks", NewlineKind.Lf, NewlineKind.Lf)]
    [DataRow("a\nb\r\n", NewlineKind.CrLf, NewlineKind.CrLf)]
    [DataRow("a\nb\r\n", NewlineKind.Lf, NewlineKind.Lf)]
    [DataRow("a\nb\r\n", NewlineKind.Cr, NewlineKind.Lf)]
    public void Dominant_NoneOrTie_UsesFallbackWhenItIsALeader(string content, NewlineKind fallback, NewlineKind expected)
    {
        var stats = NewlineStats.Count(TextBuffer.FromText(content).Snapshot);

        Assert.AreEqual(expected, stats.Dominant(fallback));
    }

    [TestMethod]
    public void InsertNewline_CrlfDocumentWithMixedLines_InsertsCrlfAndLeavesOtherTerminatorsAlone()
    {
        var decoded = TextFileCodec.Read(new MemoryStream(Encoding.UTF8.GetBytes("a\r\nb\r\nc\nd"))).Value;
        var document = new Document(decoded.Buffer, decoded.Format);

        document.InsertNewline(1);

        Assert.AreEqual("a\r\n\r\nb\r\nc\nd", document.Snapshot.GetText());
        Assert.AreEqual(2, document.Version.Value);
    }

    [TestMethod]
    [DataRow(NewlineKind.Lf, "x\ny")]
    [DataRow(NewlineKind.Cr, "x\ry")]
    public void InsertNewline_FollowsDocumentSetting(NewlineKind setting, string expected)
    {
        var document = new Document(TextBuffer.FromText("xy"), DocumentFormat.Default with { Newline = setting });

        document.InsertNewline(1);

        Assert.AreEqual(expected, document.Snapshot.GetText());
    }
}
