using Avalonia.Media;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Editing;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Tests;

/// <summary>G-086: highlight spans are painted with the palette's brushes and are not requested again for a palette change.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class SyntaxColorizerTests
{
    [TestMethod]
    public void PaletteChange_PaintsNewBrushWithoutRequestingSpansAgain()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("let x");
            var requests = 0;
            editor.Editor.Colorizer.SetSpans(_ =>
            {
                requests++;
                return [new HighlightSpan(0, 3, HighlightCategory.Keyword)];
            });
            UiSession.Pump();
            var requestsBefore = requests;
            Assert.IsTrue(requestsBefore > 0, "the visible line must be asked for its spans");

            var dark = SyntaxPalette.Create(isDark: true);
            editor.Editor.Colorizer.SetPalette(dark);
            editor.Editor.TextArea.TextView.Redraw();
            UiSession.Pump();

            Assert.AreEqual(requestsBefore, requests);
            Assert.IsTrue(ShowsBrush(editor.Editor, dark.BrushOf(HighlightCategory.Keyword)));
        });
    }

    [TestMethod]
    public void Spans_PaintWithPaletteBrushOfTheirCategory()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("let x");
            var palette = SyntaxPalette.Create(isDark: false);
            editor.Editor.Colorizer.SetPalette(palette);
            editor.Editor.Colorizer.SetSpans(_ => [new HighlightSpan(0, 3, HighlightCategory.Keyword)]);
            editor.Editor.TextArea.TextView.Redraw();
            UiSession.Pump();

            Assert.IsTrue(ShowsBrush(editor.Editor, palette.BrushOf(HighlightCategory.Keyword)));
        });
    }

    [TestMethod]
    public void TextChange_RequestsSpansAgainForTheEditedLine()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("let x");
            var requests = 0;
            editor.Editor.Colorizer.SetSpans(_ =>
            {
                requests++;
                return [];
            });
            UiSession.Pump();
            var requestsBefore = requests;

            editor.Type("y");
            UiSession.Pump();

            Assert.IsTrue(requests > requestsBefore);
        });
    }

    [TestMethod]
    public void Span_RunningPastTheLineEnd_IsClampedAndDoesNotThrow()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("let x\nlet y");
            var palette = SyntaxPalette.Create(isDark: false);
            editor.Editor.Colorizer.SetPalette(palette);
            editor.Editor.Colorizer.SetSpans(_ =>
            [
                new HighlightSpan(0, 999, HighlightCategory.Keyword),
                new HighlightSpan(40, 3, HighlightCategory.String),
            ]);
            editor.Editor.TextArea.TextView.Redraw();

            UiSession.Pump();

            Assert.IsTrue(ShowsBrush(editor.Editor, palette.BrushOf(HighlightCategory.Keyword)));
        });
    }

    /// <summary>True when a visible text run of <paramref name="editor"/> is painted with exactly <paramref name="brush"/>.</summary>
    private static bool ShowsBrush(CodeEditor editor, IBrush brush) =>
        editor.TextArea.TextView.VisualLines.Any(line =>
            line.Elements.Any(element => ReferenceEquals(element.TextRunProperties.ForegroundBrush, brush)));
}
