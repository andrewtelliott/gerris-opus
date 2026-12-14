using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-034: encoding detection and preservation; invalid input fails without touching the file.</summary>
[TestClass]
public sealed class EncodingTests
{
    private const string Content = "Ünïcødé 😀 水黽\r\nline two\nend";

    public static IEnumerable<object[]> Encodings =>
    [
        [TextEncodingKind.Utf8, Array.Empty<byte>(), (Encoding)new UTF8Encoding(false)],
        [TextEncodingKind.Utf8Bom, new byte[] { 0xEF, 0xBB, 0xBF }, (Encoding)new UTF8Encoding(false)],
        [TextEncodingKind.Utf16LittleEndian, new byte[] { 0xFF, 0xFE }, (Encoding)new UnicodeEncoding(false, false)],
        [TextEncodingKind.Utf16BigEndian, new byte[] { 0xFE, 0xFF }, (Encoding)new UnicodeEncoding(true, false)],
    ];

    [TestMethod]
    [DynamicData(nameof(Encodings))]
    public void ReadThenWrite_EachEncoding_DetectsFormatAndRoundTripsBytes(TextEncodingKind kind, byte[] bom, Encoding body)
    {
        using var workspace = TempWorkspace.Create();
        byte[] original = [.. bom, .. body.GetBytes(Content)];
        var path = workspace.WriteBytes("fixture.txt", original);

        var decoded = Read(path).Value;
        using var output = new MemoryStream();
        var written = TextFileCodec.Write(output, decoded.Buffer.Snapshot, decoded.Format);

        Assert.AreEqual(kind, decoded.Format.Encoding);
        Assert.AreEqual(Content, decoded.Buffer.Snapshot.GetText(), "BOM must not leak into the text");
        Assert.IsTrue(written.IsSuccess);
        CollectionAssert.AreEqual(original, output.ToArray());
    }

    [TestMethod]
    [DataRow(new byte[] { 0x61, 0xFF, 0x62 }, DisplayName = "stray 0xFF")]
    [DataRow(new byte[] { 0x61, 0xC0, 0xAF }, DisplayName = "overlong '/'")]
    [DataRow(new byte[] { 0x61, 0xE6, 0xB0 }, DisplayName = "truncated sequence at end")]
    [DataRow(new byte[] { 0xED, 0xA0, 0x80 }, DisplayName = "encoded surrogate")]
    [DataRow(new byte[] { 0xFF, 0xFE, 0x61 }, DisplayName = "UTF-16 odd byte count")]
    [DataRow(new byte[] { 0xFF, 0xFE, 0x3D, 0xD8, 0x61, 0x00 }, DisplayName = "UTF-16 unpaired high surrogate")]
    [DataRow(new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x61, 0x00, 0x00, 0x00 }, DisplayName = "UTF-32 BOM")]
    public void Read_InvalidInput_FailsAndLeavesFileUntouched(byte[] bytes)
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteBytes("bad.txt", bytes);
        var before = File.GetLastWriteTimeUtc(path);

        var result = Read(path);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.Unsupported, result.Error.Code);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        Assert.AreEqual(before, File.GetLastWriteTimeUtc(path));
    }

    [TestMethod]
    [DataRow(TextEncodingKind.Utf8)]
    [DataRow(TextEncodingKind.Utf16LittleEndian)]
    public void Write_UnpairedSurrogateInBuffer_FailsInsteadOfWritingReplacementCharacters(TextEncodingKind kind)
    {
        var buffer = TextBuffer.FromText("a😀b");
        buffer.Delete(1, 1); // leaves a lone low surrogate
        using var output = new MemoryStream();

        var result = TextFileCodec.Write(output, buffer.Snapshot, DocumentFormat.Default with { Encoding = kind });

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.DoesNotContain("EF-BF-BD", BitConverter.ToString(output.ToArray()), "No U+FFFD may be written.");
    }

    [TestMethod]
    public void Read_EmptyAndBomOnlyFiles_YieldEmptyDocumentsWithFormat()
    {
        Assert.AreEqual(TextEncodingKind.Utf8, TextFileCodec.Read(new MemoryStream([])).Value.Format.Encoding);
        var bomOnly = TextFileCodec.Read(new MemoryStream([0xEF, 0xBB, 0xBF])).Value;
        Assert.AreEqual(TextEncodingKind.Utf8Bom, bomOnly.Format.Encoding);
        Assert.AreEqual(0, bomOnly.Buffer.Length);
    }

    private static OperationResult<DecodedText> Read(string path)
    {
        using var stream = File.OpenRead(path);
        return TextFileCodec.Read(stream);
    }
}
