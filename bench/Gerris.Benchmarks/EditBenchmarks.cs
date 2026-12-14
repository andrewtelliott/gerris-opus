using System.Text;
using AvaloniaEdit.Document;
using BenchmarkDotNet.Attributes;
using Gerris.Core.Text;
using Gerris.Fixtures;

namespace Gerris.Benchmarks;

/// <summary>
/// G-005: localized edits, line lookup and viewport-sized reads. Compares the headless piece tree,
/// AvaloniaEdit's TextDocument, and the "mirror" design (core edit + TextDocument replay).
/// </summary>
[MemoryDiagnoser]
public class EditBenchmarks
{
    private TextBuffer _buffer = null!;
    private TextDocument _document = null!;
    private int _middle;
    private int[] _lines = null!;
    private int _lineCursor;

    [Params(1_048_576, 10_485_760, 104_857_600)]
    public int DocumentBytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var text = SourceText.Create(DocumentBytes);
        _buffer = TextBuffer.FromText(text);
        _document = new TextDocument(text);
        _document.UndoStack.SizeLimit = 0; // measure storage, not AvaloniaEdit's own undo history
        _middle = text.Length / 2;
        var random = new Random(42);
        var lineCount = _buffer.Snapshot.LineCount;
        _lines = Enumerable.Range(0, 1024).Select(_ => random.Next(1, lineCount)).ToArray();
    }

    [Benchmark(Description = "PieceTree: insert+delete 1 char at middle")]
    public void PieceTreeTypeChar()
    {
        _buffer.Insert(_middle, "x");
        _buffer.Delete(_middle, 1);
    }

    [Benchmark(Description = "AvaloniaEdit: insert+delete 1 char at middle")]
    public void AvaloniaEditTypeChar()
    {
        _document.Insert(_middle, "x");
        _document.Remove(_middle, 1);
    }

    [Benchmark(Description = "Mirror: core + TextDocument replay")]
    public void MirrorTypeChar()
    {
        _buffer.Insert(_middle, "x");
        _document.Insert(_middle, "x");
        _buffer.Delete(_middle, 1);
        _document.Remove(_middle, 1);
    }

    [Benchmark(Description = "PieceTree: line start lookup")]
    public int PieceTreeLineStart() => _buffer.Snapshot.GetLineStart(_lines[_lineCursor++ & 1023]);

    [Benchmark(Description = "AvaloniaEdit: GetLineByNumber")]
    public int AvaloniaEditLineStart() => _document.GetLineByNumber(_lines[_lineCursor++ & 1023] + 1).Offset;

    [Benchmark(Description = "PieceTree: read 60-line viewport")]
    public int PieceTreeViewport()
    {
        var snapshot = _buffer.Snapshot;
        var first = _lines[_lineCursor++ & 1023];
        var start = snapshot.GetLineStart(Math.Min(first, snapshot.LineCount - 61));
        var end = snapshot.GetLineStart(Math.Min(first, snapshot.LineCount - 61) + 60);
        return snapshot.GetText(start, end - start).Length;
    }

    [Benchmark(Description = "AvaloniaEdit: read 60-line viewport")]
    public int AvaloniaEditViewport()
    {
        var first = Math.Min(_lines[_lineCursor++ & 1023], _document.LineCount - 61) + 1;
        var start = _document.GetLineByNumber(first).Offset;
        var end = _document.GetLineByNumber(first + 60).Offset;
        return _document.GetText(start, end - start).Length;
    }
}

internal static class SourceText
{
    public static string Create(int bytes)
    {
        using var stream = new MemoryStream(bytes);
        FixtureGenerator.WriteSourceText(stream, bytes);
        return Encoding.ASCII.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}
