using System.Runtime.CompilerServices;
using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-046: versioned snapshots for background consumers.</summary>
[TestClass]
public sealed class SnapshotLeaseTests
{
    [TestMethod]
    public void CaptureSnapshot_LaterEditsUndoAndReload_DoNotChangeCapturedText()
    {
        var document = new Document(TextBuffer.FromText("line one\nline two\n"), DocumentFormat.Default);
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "# ")]);
        using var snapshot = document.CaptureSnapshot();

        document.ApplyEdits(document.Version, [TextEdit.Replace(2, 4, "LINE"), TextEdit.Delete(11, 9)]);
        document.Undo();
        document.Undo();
        document.ApplyEdits(document.Version, [TextEdit.Insert(document.Snapshot.Length, new string('z', 100_000))]);

        Assert.AreEqual(2, snapshot.Version.Value);
        Assert.AreEqual("# line one\nline two\n", snapshot.Text.GetText());
        Assert.AreEqual(2, snapshot.Text.LineCount - 1);
        Assert.AreNotEqual(snapshot.Version, document.Version);
    }

    [TestMethod]
    public void CaptureSnapshot_DuringConcurrentEdits_TextAlwaysMatchesItsVersion()
    {
        var document = new Document(TextBuffer.FromText(string.Empty), DocumentFormat.Default, undoLimitBytes: 0);
        var captured = new System.Collections.Concurrent.ConcurrentBag<DocumentSnapshot>();

        Parallel.Invoke(
            () =>
            {
                for (var i = 0; i < 2_000; i++)
                {
                    var (version, text) = document.Current;
                    document.ApplyEdits(version, [TextEdit.Insert(text.Length, "x")]);
                }
            },
            () =>
            {
                for (var i = 0; i < 500; i++)
                {
                    captured.Add(document.CaptureSnapshot());
                }
            });

        foreach (var snapshot in captured)
        {
            Assert.AreEqual(snapshot.Version.Value - 1, snapshot.Text.Length, "Each edit appended one char, so length = version - 1.");
            snapshot.Dispose();
        }

        Assert.AreEqual(0, document.RetainedSnapshots);
    }

    [TestMethod]
    public void Dispose_ReleasesTheLeaseSoOldVersionCanBeCollected()
    {
        var document = new Document(TextBuffer.FromText(new string('a', 1 << 20)), DocumentFormat.Default, undoLimitBytes: 0);
        var (lease, weakText) = CaptureAndReplaceEverything(document);
        Assert.AreEqual(1, document.RetainedSnapshots);

        lease.Dispose();
        lease.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.AreEqual(0, document.RetainedSnapshots);
        Assert.IsFalse(weakText.TryGetTarget(out _), "Nothing but the lease referenced the old version's snapshot.");
        Assert.ThrowsExactly<ObjectDisposedException>(() => lease.Text);
        Assert.AreEqual(1, lease.Version.Value, "Version metadata stays readable after release.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (DocumentSnapshot Lease, WeakReference<TextSnapshot> Text) CaptureAndReplaceEverything(Document document)
    {
        var lease = document.CaptureSnapshot();
        var weak = new WeakReference<TextSnapshot>(lease.Text);
        document.ApplyEdits(document.Version, [TextEdit.Replace(0, document.Snapshot.Length, "fresh")]);
        return (lease, weak);
    }
}
