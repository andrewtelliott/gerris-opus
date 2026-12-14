using System.Text;
using Gerris.Core.Output;

namespace Gerris.Core.Tests.Output;

/// <summary>G-028: byte-capped output retention with oldest-first eviction and a truncation marker.</summary>
[TestClass]
public sealed class BoundedOutputBufferTests
{
    [TestMethod]
    public void Snapshot_UnderCap_ReturnsAllOutputWithoutMarker()
    {
        var buffer = new BoundedOutputBuffer(maxBytes: 100);
        buffer.Append("stdout", "hello\n");
        buffer.Append("stderr", "warn\n");

        var snapshot = buffer.Snapshot();

        Assert.IsFalse(snapshot.Truncated);
        Assert.AreEqual("hello\nwarn\n", snapshot.Text);
        CollectionAssert.AreEqual(new[] { "stdout", "stderr" }, snapshot.Entries.Select(e => e.Channel).ToArray());
    }

    [TestMethod]
    public void Append_ExceedingCap_EvictsOldestAndReportsExactTruncatedBytes()
    {
        var buffer = new BoundedOutputBuffer(maxBytes: 10);
        buffer.Append("stdout", "aaaa");
        buffer.Append("stdout", "bbbb");
        buffer.Append("stderr", "cccc");

        var snapshot = buffer.Snapshot();

        Assert.AreEqual(10, buffer.RetainedBytes);
        Assert.AreEqual(2, snapshot.TruncatedBytes);
        Assert.AreEqual(12, snapshot.TotalBytesWritten);
        Assert.AreEqual(BoundedOutputBuffer.TruncationMarker(2) + "aabbbbcccc", snapshot.Text);
        StringAssert.StartsWith(snapshot.Text, "[gerris: 2 bytes of earlier output truncated]");
    }

    [TestMethod]
    public void Append_SingleChunkLargerThanCap_KeepsOnlyItsNewestBytes()
    {
        var buffer = new BoundedOutputBuffer(maxBytes: 8);

        buffer.Append("stdout", "0123456789ABCDEF");

        Assert.AreEqual("89ABCDEF", string.Concat(buffer.Snapshot().Entries.Select(e => e.Text)));
        Assert.AreEqual(8, buffer.Snapshot().TruncatedBytes);
    }

    [TestMethod]
    public void Append_MultibyteText_CapCountsUtf8BytesAndNeverSplitsSurrogatePairs()
    {
        var buffer = new BoundedOutputBuffer(maxBytes: 9);

        buffer.Append("stdout", "😀😀😀");
        var retained = string.Concat(buffer.Snapshot().Entries.Select(e => e.Text));

        Assert.AreEqual("😀😀", retained, "Each emoji is 4 UTF-8 bytes; 9 bytes keep two whole emoji.");
        Assert.IsLessThanOrEqualTo(9, Encoding.UTF8.GetByteCount(retained));
        Assert.AreEqual(4, buffer.Snapshot().TruncatedBytes);
    }

    [TestMethod]
    public void Append_ConcurrentWriters_AccountingStaysConsistent()
    {
        var buffer = new BoundedOutputBuffer(maxBytes: 1000);

        Parallel.For(0, 16, i =>
        {
            for (var j = 0; j < 500; j++)
            {
                buffer.Append(i % 2 == 0 ? "stdout" : "stderr", "0123456789");
            }
        });
        var snapshot = buffer.Snapshot();

        Assert.AreEqual(80_000, snapshot.TotalBytesWritten);
        Assert.AreEqual(1000, buffer.RetainedBytes);
        Assert.AreEqual(79_000, snapshot.TruncatedBytes);
        Assert.AreEqual(1000, Encoding.UTF8.GetByteCount(string.Concat(snapshot.Entries.Select(e => e.Text))));
    }
}
