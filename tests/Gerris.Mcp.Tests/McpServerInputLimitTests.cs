using System.Text;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Mcp.Tests;

[TestClass]
public sealed class McpServerInputLimitTests
{
    [TestMethod]
    public async Task Create_LineWithoutNewlineBeyondTheLimit_FailsTheServerInsteadOfBufferingIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        var input = new EndlessBytesStream(64L * 1024 * 1024);
        var server = McpServerFactory.Create(session, McpToolTable.CreateRegistry(), input, Stream.Null);

        await Assert.ThrowsAsync<IOException>(() => server.RunAsync(cts.Token));

        Assert.IsLessThan(32L * 1024 * 1024, input.Consumed, "The server read far past the line limit before failing.");
    }

    [TestMethod]
    public async Task Create_DeeplyNestedArguments_AreAParseErrorAndTheServerKeepsRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        var nested = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_workspace","arguments":{"x":""" + new string('[', 100000) + new string(']', 100000) + "}}}\n";
        var output = new MemoryStream();
        var server = McpServerFactory.Create(session, McpToolTable.CreateRegistry(), new MemoryStream(Encoding.UTF8.GetBytes(nested)), output);

        await server.RunAsync(cts.Token);

        Assert.Contains("-32700", Encoding.UTF8.GetString(output.ToArray()));
    }

    /// <summary>An input that yields 'a' bytes and never a newline, up to <paramref name="total"/> bytes.</summary>
    private sealed class EndlessBytesStream(long total) : Stream
    {
        private long _left = total;

        public long Consumed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Fill(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Fill(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, _left);
            buffer[..n].Fill((byte)'a');
            _left -= n;
            Consumed += n;
            return n;
        }
    }
}
