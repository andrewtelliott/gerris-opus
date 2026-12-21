using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-305: a document opened in large-file mode skips highlighting, syntax leases and folding, and typing allocates a bounded amount.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class LargeFileModeTests
{
    private static readonly Lazy<GrammarStore> Grammars = new(() => new GrammarStore());

    [TestMethod]
    public void Open_LargeFile_StartsNoHighlightingAndRequestsNoSyntaxLease()
    {
        UiSession.Run(() =>
        {
            var lease = new CountingLease();
            var editor = new EditorHarness(new Document(TextBuffer.FromText("class A\n{\n    void M() { }\n}\n"), DocumentFormat.Default), lease.Highlighting(), LoadMode.LargeFile);
            UiSession.Pump();
            editor.Type("x");
            UiSession.Pump();

            Assert.IsNull(editor.Editor.Highlights);
            Assert.AreEqual(0, lease.Requests);
            editor.Close();
        });
    }

    [TestMethod]
    public void Open_NormalFile_CreatesHighlighter()
    {
        UiSession.Run(() =>
        {
            var lease = new CountingLease();
            var editor = new EditorHarness(new Document(TextBuffer.FromText("class A\n{\n}\n"), DocumentFormat.Default), lease.Highlighting(), LoadMode.Normal);
            UiSession.Pump();

            Assert.IsNotNull(editor.Editor.Highlights);
            editor.Close();
        });
    }

    [TestMethod]
    public void Type_LargeFile_AllocatesUnderCeilingPerKeystroke()
    {
        UiSession.Run(() =>
        {
            var line = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n";
            var sb = new StringBuilder(20 * 1024 * 1024 + line.Length);
            while (sb.Length < 20 * 1024 * 1024) sb.Append(line);
            var editor = new EditorHarness(new Document(TextBuffer.FromText(sb.ToString()), DocumentFormat.Default), mode: LoadMode.LargeFile);
            UiSession.Pump();
            editor.Session.Select(TextSelection.At(0));

            const int keys = 200;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < keys; i++)
            {
                editor.TypeWithoutFrame("a");
                UiSession.Pump();
            }
            var perKey = (GC.GetAllocatedBytesForCurrentThread() - before) / keys;

            // Measured 2.95 MB per keystroke in Release. A transient copy of the 20 MiB text is about 40 MB (UTF-16), so this ceiling catches it.
            Assert.IsLessThan(4L * 1024 * 1024, perKey, $"typing allocated {perKey:N0} bytes per keystroke on a 20 MiB large file");
        });
    }

    private sealed class CountingLease
    {
        private readonly SyntaxParser _parser = new(Grammars.Value);
        private readonly TreeSitterHighlighter _highlighter = new(Grammars.Value);
        private readonly FallbackHighlighter _fallback = new(Grammars.Value);

        public int Requests { get; private set; }

        public EditorHighlighting Highlighting() => new(LeaseAsync, _parser, _highlighter, _fallback, () => null);

        private Task<OperationResult<SyntaxLease>> LeaseAsync(Document document, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(OperationResult<SyntaxLease>.Success(null!));
        }
    }
}
