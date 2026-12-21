using Avalonia.Input;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using CoreDocument = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Tests;

/// <summary>G-088, G-089, G-091: gutter markers, library folding, and what AvaloniaEdit does not provide.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorViewFeaturesTests
{
    /// <summary>Lines 0-7; "class A {" heads lines 1-5 and "void f() {" heads lines 2-4.</summary>
    private const string Code =
        "class A {\n" +
        "    void f() {\n" +
        "        x;\n" +
        "\n" +
        "        y;\n" +
        "    }\n" +
        "}\n" +
        "tail";

    [TestMethod]
    public void Markers_FollowInsertsAndDeletesAboveThem()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("zero\none\ntwo\nthree\nfour");
            var markers = editor.Editor.Markers;
            markers.Replace(MarkerKind.Breakpoint, [3]);
            markers.Replace(MarkerKind.Error, [1, 3, 3, 99, -1]);
            AssertLines(markers, MarkerKind.Breakpoint, 3);
            AssertLines(markers, MarkerKind.Error, 1, 3);

            Insert(editor, 0, "x\ny\n");
            AssertLines(markers, MarkerKind.Breakpoint, 5);
            AssertLines(markers, MarkerKind.Error, 3, 5);
            Assert.AreEqual("three", LineText(editor, 5));

            Delete(editor, 0, 2);
            AssertLines(markers, MarkerKind.Breakpoint, 4);
            AssertLines(markers, MarkerKind.Error, 2, 4);

            // A line break typed at the very start of the marked line pushes the line down; the marker stays on its text.
            Insert(editor, LineStart(editor, 4), "\n");
            AssertLines(markers, MarkerKind.Breakpoint, 5);
            Assert.AreEqual("three", LineText(editor, 5));

            // Typing inside the marked line, breaking it at its end and editing below it do not move the marker.
            Insert(editor, LineStart(editor, 5), ">");
            Insert(editor, LineEnd(editor, 5), "\nbelow");
            Insert(editor, editor.CoreText.Length, "\nlast");
            AssertLines(markers, MarkerKind.Breakpoint, 5);
            AssertLines(markers, MarkerKind.Error, 2, 5);
            Assert.AreEqual(">three", LineText(editor, 5));

            markers.Replace(MarkerKind.Error, []);
            AssertLines(markers, MarkerKind.Error);
            AssertLines(markers, MarkerKind.Breakpoint, 5);
            editor.Close();
        });
    }

    [TestMethod]
    public void Marker_GoesWithItsDeletedLine_AndStaysWhenTheLineIsJoinedOrRewritten()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("zero\none\ntwo\nthree\nfour\nfive");
            var markers = editor.Editor.Markers;
            markers.Replace(MarkerKind.Breakpoint, [1, 3]);
            markers.Replace(MarkerKind.Warning, [2, 4]);
            markers.Replace(MarkerKind.Information, [5]);

            // "one" deleted with the line break behind it: its breakpoint goes, everything below moves up.
            Delete(editor, LineStart(editor, 1), LineStart(editor, 2));
            Assert.AreEqual("zero\ntwo\nthree\nfour\nfive", editor.CoreText);
            AssertLines(markers, MarkerKind.Breakpoint, 2);
            AssertLines(markers, MarkerKind.Warning, 1, 3);
            AssertLines(markers, MarkerKind.Information, 4);

            // "four" deleted with the line break in front of it.
            Delete(editor, LineEnd(editor, 2), LineEnd(editor, 3));
            Assert.AreEqual("zero\ntwo\nthree\nfive", editor.CoreText);
            AssertLines(markers, MarkerKind.Warning, 1);
            AssertLines(markers, MarkerKind.Breakpoint, 2);
            AssertLines(markers, MarkerKind.Information, 3);

            // Backspace at the start of "five" joins it to "three": the text is still there, so is its marker.
            Delete(editor, LineStart(editor, 3) - 1, LineStart(editor, 3));
            Assert.AreEqual("zero\ntwo\nthreefive", editor.CoreText);
            AssertLines(markers, MarkerKind.Information, 2);
            AssertLines(markers, MarkerKind.Breakpoint, 2);

            // Replacing a line's text keeps the line, and its marker.
            editor.Session.Select(new TextSelection(LineStart(editor, 1), LineEnd(editor, 1)));
            Assert.IsTrue(editor.Session.InsertText("TWO"));
            AssertLines(markers, MarkerKind.Warning, 1);

            Delete(editor, 0, editor.CoreText.Length);
            AssertLines(markers, MarkerKind.Warning);
            AssertLines(markers, MarkerKind.Breakpoint);
            AssertLines(markers, MarkerKind.Information);
            Assert.IsEmpty(markers.VisibleGlyphs());
            editor.Close();
        });
    }

    [TestMethod]
    public void HugeDocument_OnlyTheVisibleLinesGetMarkerGlyphs_AtTheirLinePositions()
    {
        const int LineCount = 60_000;
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Concat(Enumerable.Repeat("line\n", LineCount)));
            var markers = editor.Editor.Markers;
            var view = editor.Editor.TextArea.TextView;
            markers.Replace(MarkerKind.Warning, Enumerable.Range(0, LineCount));
            markers.Replace(MarkerKind.Breakpoint, Enumerable.Range(0, LineCount).Where(line => line % 2 == 0));
            Assert.HasCount(LineCount, markers.Lines(MarkerKind.Warning));

            UiSession.Pump();
            view.EnsureVisualLines();
            AssertGlyphsMatchViewport(editor, expectedFirstLine: 0);

            // Scroll far down the way every caret movement does.
            const int Target = 40_000;
            editor.Session.Select(TextSelection.At(LineStart(editor, Target)));
            editor.Editor.TextArea.Caret.BringCaretToView();
            UiSession.Pump();
            view.EnsureVisualLines();
            Assert.IsGreaterThan(0.0, view.VerticalOffset, "the viewport must have scrolled for this check to mean anything");
            var firstVisible = view.VisualLines[0].FirstDocumentLine.LineNumber - 1;
            Assert.IsGreaterThan(Target - 200, firstVisible);
            AssertGlyphsMatchViewport(editor, firstVisible);
            editor.Close();
        });
    }

    [TestMethod]
    public void FoldRanges_ByIndentation_HeadersWithDeeperLinesBelowThem()
    {
        UiSession.Run(() =>
        {
            CollectionAssert.AreEqual(new[] { (0, 5), (1, 4) }, Folds(Code), "the closing braces stay outside their regions");
            CollectionAssert.AreEqual(
                new[] { (0, 2), (1, 2), (5, 6) },
                Folds("def f():\n\tif x:\n\t\treturn 1\n\n\ndef g():\n    pass\n"),
                "blank lines behind a region are not part of it");
            CollectionAssert.AreEqual(new[] { (0, 2) }, Folds("a\n \tx\n    y\nb"), "a tab reaches the next tab stop: both inner lines are at column 4");
            Assert.IsEmpty(Folds("a\nb\n"));
            Assert.IsEmpty(Folds(""));
            Assert.IsEmpty(Folds("    only\n\n"));
        });
    }

    [TestMethod]
    public void FoldAndUnfold_HideAndShowLines_KeepingTextCaretAndMarkers()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Code);
            var area = editor.Editor.TextArea;
            var view = area.TextView;
            var folding = editor.Editor.Folding;
            var selection = new TextSelection(Code.IndexOf("tail", StringComparison.Ordinal), Code.Length);
            editor.Session.Select(selection);
            folding.Update();
            var version = editor.Document.Version;
            Assert.AreEqual(8, VisualLineCount(view));

            Assert.IsFalse(folding.SetFolded(2, true), "'x;' heads no region");
            Assert.IsFalse(folding.SetFolded(7, true));
            Assert.IsFalse(folding.SetFolded(99, true));
            Assert.IsTrue(folding.SetFolded(1, true));

            Assert.AreEqual(5, VisualLineCount(view), "lines 2 to 4 are hidden");
            Assert.AreEqual(2, view.VisualLines[1].FirstDocumentLine.LineNumber);
            Assert.AreEqual(5, view.VisualLines[1].LastDocumentLine.LineNumber, "the header's visual line stands for the hidden lines");
            AssertUntouched(editor, Code, selection, version);

            // An edit above and a recomputation leave the region folded; a marker inside it shows on the header line.
            Assert.IsTrue(editor.Document.ApplyEdits(editor.Document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "// c\n")]).IsSuccess);
            UiSession.Pump();
            folding.Update();
            editor.Editor.Markers.Replace(MarkerKind.Error, [5]);
            var folded = folding.Sections.Single(section => section.IsFolded);
            Assert.AreEqual(LineEnd(editor, 2), folded.StartOffset);
            Assert.AreEqual(LineEnd(editor, 5), folded.EndOffset);
            Assert.AreEqual(6, VisualLineCount(view));
            CollectionAssert.AreEqual(new[] { (2, MarkerKind.Error) }, GlyphLines(editor));

            Assert.IsTrue(folding.SetFolded(2, false));
            Assert.AreEqual(9, VisualLineCount(view));
            CollectionAssert.AreEqual(new[] { (5, MarkerKind.Error) }, GlyphLines(editor));
            AssertLines(editor.Editor.Markers, MarkerKind.Error, 5);
            Assert.IsFalse(folding.Sections.Any(section => section.IsFolded));
            Assert.AreEqual("// c\n" + Code, editor.CoreText);
            Assert.AreEqual(editor.CoreText, editor.ViewText);
            Assert.AreEqual(new TextSelection(selection.Anchor + 5, selection.Caret + 5), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void FoldingARegionAroundTheCaret_MovesTheCaretToTheHeaderLine_AndMovingIntoTheRegionOpensIt()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Code);
            var area = editor.Editor.TextArea;
            var folding = editor.Editor.Folding;
            folding.Update();
            editor.Session.Select(new TextSelection(Code.IndexOf("x;", StringComparison.Ordinal), Code.IndexOf("y;", StringComparison.Ordinal)));
            var version = editor.Document.Version;
            var headerEnd = LineEnd(editor, 1);

            Assert.IsTrue(folding.SetFolded(1, true));
            UiSession.Pump();

            Assert.AreEqual(TextSelection.At(headerEnd), editor.Session.Selection, "the caret is on the visible first line of the region");
            Assert.AreEqual(headerEnd, area.Caret.Offset);
            Assert.IsTrue(area.Selection.IsEmpty);
            Assert.IsTrue(folding.Sections.Single(section => section.StartOffset == headerEnd).IsFolded, "the region stays folded");
            Assert.AreEqual(5, VisualLineCount(area.TextView));
            Assert.AreEqual(Code, editor.CoreText);
            Assert.AreEqual(Code, editor.ViewText);
            Assert.AreEqual(version, editor.Document.Version);

            // The caret moves by document positions: stepping into the hidden text opens the region instead of hiding the caret.
            editor.Press(Key.Right);
            Assert.AreEqual(TextSelection.At(headerEnd + 1), editor.Session.Selection);
            Assert.IsFalse(folding.Sections.Any(section => section.IsFolded));
            Assert.AreEqual(8, VisualLineCount(area.TextView));
            editor.Close();
        });
    }

    [TestMethod]
    public void OpeningAnotherDocument_RebindsFoldingToIt_AndDropsTheOldMarkers()
    {
        const string Other = "if a:\n    b\n    c\nd";
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Code);
            var view = editor.Editor.TextArea.TextView;
            var folding = editor.Editor.Folding;
            var markers = editor.Editor.Markers;
            folding.Update();
            Assert.IsTrue(folding.SetFolded(0, true));
            markers.Replace(MarkerKind.Breakpoint, [6]);
            Assert.AreEqual(3, VisualLineCount(view));

            editor.Editor.Open(new CoreDocument(TextBuffer.FromText(Other), new DocumentFormat(TextEncodingKind.Utf8, NewlineKind.Lf)), LoadMode.Normal);

            Assert.IsFalse(folding.Sections.Any(), "the first document's regions do not carry over");
            AssertLines(markers, MarkerKind.Breakpoint);
            Assert.AreEqual(4, VisualLineCount(view));

            folding.Update();
            markers.Replace(MarkerKind.Warning, [3]);
            Assert.IsTrue(folding.SetFolded(0, true));
            Assert.AreEqual(2, VisualLineCount(view));
            CollectionAssert.AreEqual(new[] { (3, MarkerKind.Warning) }, GlyphLines(editor));
            Assert.AreEqual(Other, editor.ViewText);
            editor.Close();
        });
    }

    /// <summary>
    /// G-088 and the guide half of G-089 are deferred because AvaloniaEdit 12.0.0 has neither feature. If a package
    /// update adds one, this fails and the feature can be switched on instead of built.
    /// </summary>
    [TestMethod]
    public void AvaloniaEdit_ProvidesFolding_ButNoBracketMatchingAndNoIndentationGuides()
    {
        var library = typeof(TextEditor).Assembly;
        Assert.AreSame(library, typeof(FoldingManager).Assembly);
        var names = library.GetExportedTypes().Select(type => type.Name)
            .Concat(typeof(TextEditorOptions).GetProperties().Select(property => property.Name))
            .ToList();

        Assert.IsEmpty(names.Where(name => name.Contains("Bracket", StringComparison.OrdinalIgnoreCase)).ToList(), "bracket matching appeared in AvaloniaEdit: enable it (G-088)");
        Assert.IsEmpty(names.Where(name => name.Contains("Guide", StringComparison.OrdinalIgnoreCase)).ToList(), "indentation guides appeared in AvaloniaEdit: enable them (G-089)");
    }

    private static void Insert(EditorHarness editor, int offset, string text)
    {
        editor.Session.Select(TextSelection.At(offset));
        Assert.IsTrue(editor.Session.InsertText(text));
    }

    private static void Delete(EditorHarness editor, int start, int end)
    {
        editor.Session.Select(new TextSelection(start, end));
        Assert.IsTrue(editor.Session.Backspace());
    }

    private static int LineStart(EditorHarness editor, int line) => editor.Editor.TextArea.Document.GetLineByNumber(line + 1).Offset;

    private static int LineEnd(EditorHarness editor, int line) => editor.Editor.TextArea.Document.GetLineByNumber(line + 1).EndOffset;

    private static string LineText(EditorHarness editor, int line) =>
        editor.Editor.TextArea.Document.GetText(LineStart(editor, line), LineEnd(editor, line) - LineStart(editor, line));

    private static void AssertLines(MarkerMargin markers, MarkerKind kind, params int[] expected) =>
        CollectionAssert.AreEqual(expected, markers.Lines(kind).ToArray(), $"lines with a {kind} marker");

    /// <summary>Lays the view out and counts the lines it shows (every test document fits the window).</summary>
    private static int VisualLineCount(AvaloniaEdit.Rendering.TextView view)
    {
        UiSession.Pump();
        view.EnsureVisualLines();
        return view.VisualLines.Count;
    }

    private static (int Line, MarkerKind Kind)[] GlyphLines(EditorHarness editor)
    {
        UiSession.Pump();
        editor.Editor.TextArea.TextView.EnsureVisualLines();
        return editor.Editor.Markers.VisibleGlyphs().Select(glyph => (glyph.Line, glyph.Kind)).ToArray();
    }

    /// <summary>Every line has a warning and every even line a breakpoint: the glyphs must be exactly those of the lines on screen.</summary>
    private static void AssertGlyphsMatchViewport(EditorHarness editor, int expectedFirstLine)
    {
        var view = editor.Editor.TextArea.TextView;
        var shown = view.VisualLines.Select(line => line.FirstDocumentLine.LineNumber - 1).ToList();
        Assert.AreEqual(expectedFirstLine, shown[0]);
        Assert.IsLessThan(200, shown.Count, "a 600 px window shows a few dozen lines");

        var expected = new List<(int Line, MarkerKind Kind)>();
        foreach (var line in shown)
        {
            if (line % 2 == 0)
            {
                expected.Add((line, MarkerKind.Breakpoint));
            }

            expected.Add((line, MarkerKind.Warning));
        }

        var glyphs = editor.Editor.Markers.VisibleGlyphs();
        CollectionAssert.AreEqual(expected, glyphs.Select(glyph => (glyph.Line, glyph.Kind)).ToList());
        foreach (var glyph in glyphs)
        {
            Assert.AreEqual(view.GetVisualTopByDocumentLine(glyph.Line + 1) - view.VerticalOffset, glyph.Top, 0.01, $"glyph of line {glyph.Line}");
            Assert.IsGreaterThan(-view.DefaultLineHeight, glyph.Top);
            Assert.IsLessThan(view.Bounds.Height + view.DefaultLineHeight, glyph.Top);
        }
    }

    private static void AssertUntouched(EditorHarness editor, string text, TextSelection selection, DocumentVersion version)
    {
        Assert.AreEqual(text, editor.CoreText);
        Assert.AreEqual(text, editor.ViewText);
        Assert.AreEqual(version, editor.Document.Version, "folding is a view state: no core edit");
        Assert.AreEqual(selection, editor.Session.Selection);
        Assert.AreEqual(selection.Caret, editor.Editor.TextArea.Caret.Offset);
    }

    /// <summary>The regions as (header line, last line) pairs, 0-based, checked to run from line end to line end.</summary>
    private static (int Header, int Last)[] Folds(string text)
    {
        var document = new TextDocument(text);
        var folds = FoldRanges.ByIndentation(document, tabSize: 4);
        var lines = new (int Header, int Last)[folds.Count];
        for (var i = 0; i < folds.Count; i++)
        {
            var header = document.GetLineByOffset(folds[i].StartOffset);
            var last = document.GetLineByOffset(folds[i].EndOffset);
            Assert.AreEqual(header.EndOffset, folds[i].StartOffset);
            Assert.AreEqual(last.EndOffset, folds[i].EndOffset);
            lines[i] = (header.LineNumber - 1, last.LineNumber - 1);
        }

        return lines;
    }
}
