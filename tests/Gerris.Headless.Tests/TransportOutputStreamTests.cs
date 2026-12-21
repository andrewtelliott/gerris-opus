namespace Gerris.Headless.Tests;

/// <summary>G-284: the stdout wrapper reports the first failed write or flush and rethrows it.</summary>
[TestClass]
public sealed class TransportOutputStreamTests
{
    [TestMethod]
    public void Write_InnerWriteThrows_CallsOnFailureAndRethrows()
    {
        var failures = 0;
        var stream = new TransportOutputStream(new FaultyStream(failWrite: true, failFlush: false), () => failures++);

        Assert.ThrowsExactly<IOException>(() => stream.Write([1, 2, 3], 0, 3));
        Assert.AreEqual(1, failures);
    }

    [TestMethod]
    public void WriteSpan_InnerWriteThrows_CallsOnFailureAndRethrows()
    {
        var failures = 0;
        var stream = new TransportOutputStream(new FaultyStream(failWrite: true, failFlush: false), () => failures++);

        Assert.ThrowsExactly<IOException>(() => stream.Write(new byte[] { 1, 2, 3 }.AsSpan()));
        Assert.AreEqual(1, failures);
    }

    [TestMethod]
    public void Flush_InnerFlushThrows_CallsOnFailureAndRethrows()
    {
        var failures = 0;
        var stream = new TransportOutputStream(new FaultyStream(failWrite: false, failFlush: true), () => failures++);

        Assert.ThrowsExactly<IOException>(() => stream.Flush());
        Assert.AreEqual(1, failures);
    }

    [TestMethod]
    public void Write_InnerSucceeds_BytesReachInnerAndOnFailureIsNotCalled()
    {
        var failures = 0;
        var inner = new MemoryStream();
        var stream = new TransportOutputStream(inner, () => failures++);

        stream.Write([1, 2, 3], 0, 3);
        stream.Flush();

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, inner.ToArray());
        Assert.AreEqual(0, failures);
    }

    /// <summary>A write-only stream whose write or flush always throws, as a closed pipe does.</summary>
    private sealed class FaultyStream(bool failWrite, bool failFlush) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (failFlush)
            {
                throw new IOException("The pipe is closed.");
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (failWrite)
            {
                throw new IOException("The pipe is closed.");
            }
        }
    }
}
