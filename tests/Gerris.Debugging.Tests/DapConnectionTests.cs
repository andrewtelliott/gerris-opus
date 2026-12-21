using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-159: responses and events interleave without lost requests; timeout and disconnect resolve pending operations.
/// </summary>
[TestClass]
public sealed class DapConnectionTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task RequestAsync_WritesSpecificationRequests_NumberedFromOneInWireOrder()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter);

        var threads = connection.RequestAsync("threads");
        var first = await adapter.ReceiveAsync();
        var evaluate = connection.RequestAsync("evaluate", Json("""{"expression":"naïve \"x\"","frameId":7}"""));
        var second = await adapter.ReceiveAsync();
        await adapter.RespondAsync(second, """{"result":"42","variablesReference":0}""");
        await adapter.RespondAsync(first, """{"threads":[]}""");

        Assert.AreEqual("""{"seq":1,"type":"request","command":"threads"}""", first.Raw);
        Assert.AreEqual("""{"seq":2,"type":"request","command":"evaluate","arguments":{"expression":"naïve \"x\"","frameId":7}}""", second.Raw);
        Assert.AreEqual("42", (await evaluate.WaitAsync(Patience)).Value.GetProperty("result").GetString());
        Assert.AreEqual(JsonValueKind.Array, (await threads.WaitAsync(Patience)).Value.GetProperty("threads").ValueKind);
        // Contract: everything the schema requires of a Request is present.
        using var sent = JsonDocument.Parse(second.Raw);
        foreach (var required in DapSpec.Required("ProtocolMessage").Concat(RequiredOf("Request")))
        {
            Assert.IsTrue(sent.RootElement.TryGetProperty(required, out _), $"Request lacks required '{required}'.");
        }
    }

    [TestMethod]
    public async Task Responses_OutOfOrderAndInterleavedWithEvents_ResolveEveryRequestAndKeepEventOrder()
    {
        const int count = 300;
        var adapter = new FakeDebugAdapter();
        var events = new ConcurrentQueue<DapEvent>();
        var lastEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = Connect(adapter, e =>
        {
            events.Enqueue(e);
            if (e.Event == "terminated")
            {
                lastEvent.TrySetResult();
            }
        });

        var requests = Enumerable.Range(0, count)
            .Select(i => Task.Run(() => connection.RequestAsync("evaluate", Json($$"""{"expression":"e{{i}}"}"""))))
            .ToArray();
        var received = new List<FakeRequest>();
        for (var i = 0; i < count; i++)
        {
            received.Add(await adapter.ReceiveAsync("evaluate"));
        }

        var random = new Random(159);
        random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(received));
        for (var i = 0; i < count; i++)
        {
            await adapter.EventAsync("output", $$"""{"output":"line {{i}}"}""");
            await adapter.RespondAsync(received[i], $$"""{"result":{{received[i].Arguments.GetProperty("expression").GetRawText()}},"variablesReference":0}""");
        }

        await adapter.EventAsync("terminated");
        var results = await Task.WhenAll(requests).WaitAsync(Patience);
        await lastEvent.Task.WaitAsync(Patience);

        // No request is lost or answered with another request's body.
        for (var i = 0; i < count; i++)
        {
            Assert.IsTrue(results[i].IsSuccess, results[i].ToString());
            Assert.AreEqual($"e{i}", results[i].Value.GetProperty("result").GetString());
        }

        CollectionAssert.AreEqual(Enumerable.Range(1, count).ToList(), received.Select(r => r.Seq).Order().ToList());
        var delivered = events.ToArray();
        for (var i = 0; i < count; i++)
        {
            Assert.AreEqual("output", delivered[i].Event);
            Assert.AreEqual($"line {i}", delivered[i].Body.GetProperty("output").GetString());
        }

        Assert.AreEqual("terminated", delivered[count].Event);
        Assert.AreEqual(JsonValueKind.Undefined, delivered[count].Body.ValueKind);
    }

    [TestMethod]
    public async Task ResponseHook_RunsBeforeTheNextMessageIsDelivered()
    {
        var adapter = new FakeDebugAdapter();
        var order = new ConcurrentQueue<string>();
        var eventSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = Connect(adapter, e =>
        {
            order.Enqueue($"event:{e.Event}");
            eventSeen.TrySetResult();
        });

        var resumed = connection.RequestAsync("continue", Json("""{"threadId":1}"""), onResponse: r => order.Enqueue($"response:{r.IsSuccess}"));
        var request = await adapter.ReceiveAsync("continue");
        // Both messages reach the client in one packet, the way an adapter reports a breakpoint hit right after resuming.
        var response = $$$"""{"seq":1,"type":"response","request_seq":{{{request.Seq}}},"success":true,"command":"continue","body":{"allThreadsContinued":true}}""";
        const string stopped = """{"seq":2,"type":"event","event":"stopped","body":{"reason":"breakpoint","threadId":1}}""";
        await adapter.SendBytesAsync([.. Frame(response), .. Frame(stopped)]);
        await resumed.WaitAsync(Patience);
        await eventSeen.Task.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "response:True", "event:stopped" }, order.ToArray());
    }

    [TestMethod]
    public async Task Response_FailureWithErrorBody_IsAStructuredError()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter);

        var pending = connection.RequestAsync("evaluate", Json("""{"expression":"x+1"}"""));
        var request = await adapter.ReceiveAsync();
        await adapter.FailAsync(request, "evaluation failed", """
            {"error":{"id":7,"format":"Cannot evaluate {expr}: {_reason} {unknown}","variables":{"expr":"x+1","_reason":"no frame"},"showUser":true,"url":"https://example.test/e7","urlLabel":"More"}}
            """);
        var result = await pending.WaitAsync(Patience);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error.Code);
        Assert.AreEqual("Cannot evaluate x+1: no frame {unknown}", result.Error.Message);
        Assert.AreEqual("request_failed", result.Error.Details!["reason"]);
        Assert.AreEqual("evaluate", result.Error.Details["command"]);
        Assert.AreEqual("evaluation failed", result.Error.Details["adapterMessage"]);
        Assert.AreEqual("7", result.Error.Details["errorId"]);
        Assert.AreEqual("true", result.Error.Details["showUser"]);
        Assert.AreEqual("https://example.test/e7", result.Error.Details["url"]);
    }

    [TestMethod]
    [DataRow("cancelled", ErrorCodes.Cancelled, "cancelled", "cancelled")]
    [DataRow("notStopped", ErrorCodes.InvalidState, "not_stopped", "notStopped")]
    [DataRow("no such thread", ErrorCodes.ProviderFailure, "request_failed", "no such thread")]
    [DataRow(null, ErrorCodes.ProviderFailure, "request_failed", "The debug adapter rejected the 'stackTrace' request.")]
    public async Task Response_FailureMessage_MapsThePredefinedValues(string? message, string code, string reason, string text)
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter);

        var pending = connection.RequestAsync("stackTrace", Json("""{"threadId":1}"""));
        await adapter.FailAsync(await adapter.ReceiveAsync(), message);
        var result = await pending.WaitAsync(Patience);

        Assert.AreEqual(code, result.Error!.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"]);
        Assert.AreEqual(text, result.Error.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequestAsync_Timeout_ResolvesThePendingRequestAndKeepsTheConnectionUsable(bool cancelSupported)
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var connection = Connect(adapter, time: time);
        connection.CancelRequestSupported = cancelSupported;

        var slow = connection.RequestAsync("variables", Json("""{"variablesReference":3}"""), TimeSpan.FromSeconds(5));
        var slowRequest = await adapter.ReceiveAsync("variables");
        time.Advance(TimeSpan.FromSeconds(4.9));
        var stillPending = !slow.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(0.1));
        var timedOut = await slow.WaitAsync(Patience);

        var next = connection.RequestAsync("threads");
        var following = await adapter.ReceiveAsync();
        if (cancelSupported)
        {
            // DAP CancelArguments: requestId is the seq of the request to cancel.
            Assert.AreEqual("cancel", following.Command);
            Assert.AreEqual(slowRequest.Seq, following.Arguments.GetProperty("requestId").GetInt32());
            await adapter.RespondAsync(following);
            following = await adapter.ReceiveAsync();
        }

        // The late answer to the abandoned request must not be taken for the answer to the next one.
        await adapter.RespondAsync(slowRequest, """{"variables":[{"name":"late","value":"1","variablesReference":0}]}""");
        await adapter.RespondAsync(following, """{"threads":[{"id":1,"name":"main"}]}""");
        var answered = await next.WaitAsync(Patience);

        Assert.IsTrue(stillPending);
        Assert.AreEqual(ErrorCodes.Timeout, timedOut.Error!.Code);
        Assert.AreEqual("The debug adapter did not answer 'variables' within 5 s.", timedOut.Error.Message);
        Assert.AreEqual("threads", following.Command);
        Assert.AreEqual("main", answered.Value.GetProperty("threads")[0].GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task RequestAsync_CallerCancels_ResolvesCancelledAndAsksTheAdapterToCancel()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter);
        connection.CancelRequestSupported = true;
        using var cancellation = new CancellationTokenSource();

        var pending = connection.RequestAsync("completions", Json("""{"text":"fo","column":3}"""), cancellationToken: cancellation.Token);
        var request = await adapter.ReceiveAsync("completions");
        await cancellation.CancelAsync();
        var result = await pending.WaitAsync(Patience);
        var cancel = await adapter.ReceiveAsync("cancel");

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.AreEqual($$$"""{"seq":2,"type":"request","command":"cancel","arguments":{"requestId":{{{request.Seq}}}}}""", cancel.Raw);
    }

    [TestMethod]
    public async Task RequestAsync_AdapterStoppedReading_StillTimesOut()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var connection = Connect(adapter, time: time);

        // Far more than the transport buffers: the write cannot finish because the adapter never reads.
        var huge = Json($$"""{"expression":"{{new string('x', 1_000_000)}}"}""");
        var stalled = connection.RequestAsync("evaluate", huge, TimeSpan.FromSeconds(10));
        var queued = connection.RequestAsync("threads", timeout: TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(10));
        var results = await Task.WhenAll(stalled, queued).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Timeout, results[0].Error!.Code);
        Assert.AreEqual(ErrorCodes.Timeout, results[1].Error!.Code);
    }

    [TestMethod]
    [DataRow("exit", "end_of_stream")]
    [DataRow("crash", "io_error")]
    [DataRow("truncated", "unexpected_eof")]
    [DataRow("bad-length", "invalid_header")]
    [DataRow("bad-json", "malformed_message")]
    [DataRow("not-an-object", "malformed_message")]
    [DataRow("no-type", "malformed_message")]
    [DataRow("response-without-success", "malformed_message")]
    [DataRow("trailing-garbage", "malformed_message")]
    [DataRow("nested-beyond-depth", "malformed_message")]
    public async Task Disconnect_AnyCause_ResolvesEveryPendingRequest(string failure, string cause)
    {
        var adapter = new FakeDebugAdapter();
        var closed = new TaskCompletionSource<OperationError>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCount = 0;
        await using var connection = Connect(adapter, onClosed: reason =>
        {
            Interlocked.Increment(ref closeCount);
            closed.TrySetResult(reason);
        });

        var pending = new[] { connection.RequestAsync("threads"), connection.RequestAsync("stackTrace", Json("""{"threadId":1}""")), connection.RequestAsync("continue", Json("""{"threadId":1}"""), onResponse: _ => { }) };
        for (var i = 0; i < pending.Length; i++)
        {
            await adapter.ReceiveAsync();
        }

        switch (failure)
        {
            case "exit":
                adapter.Disconnect();
                break;
            case "crash":
                adapter.Abort();
                break;
            case "truncated":
                await adapter.SendBytesAsync("Content-Length: 80\r\n\r\n{\"seq\":1,"u8.ToArray());
                adapter.Disconnect();
                break;
            case "bad-length":
                await adapter.SendBytesAsync("Content-Length: many\r\n\r\n{}"u8.ToArray());
                break;
            case "bad-json":
                await adapter.SendRawAsync("""{"seq":1,"type":"event","event":"output","body":{"output":}}""");
                break;
            case "not-an-object":
                await adapter.SendRawAsync("""["seq",1]""");
                break;
            case "no-type":
                await adapter.SendRawAsync("""{"seq":1,"event":"stopped"}""");
                break;
            case "response-without-success":
                await adapter.SendRawAsync("""{"seq":1,"type":"response","request_seq":1,"command":"threads"}""");
                break;
            case "nested-beyond-depth":
                await adapter.SendRawAsync("""{"seq":1,"type":"event","event":"output","body":""" + new string('[', 5000) + new string(']', 5000) + "}");
                break;
            case "trailing-garbage":
                await adapter.SendRawAsync("""{"seq":1,"type":"event","event":"output"} {"seq":2}""");
                break;
        }

        var results = await Task.WhenAll(pending).WaitAsync(Patience);
        var reason = await closed.Task.WaitAsync(Patience);
        var afterwards = await connection.RequestAsync("threads").WaitAsync(Patience);

        foreach (var result in results.Append(afterwards))
        {
            Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code, result.ToString());
            Assert.AreEqual("disconnected", result.Error.Details!["reason"]);
            Assert.AreEqual(cause, result.Error.Details["cause"], result.Error.Message);
        }

        Assert.AreEqual(cause, reason.Details!["cause"]);
        Assert.AreSame(reason, connection.CloseReason);
        Assert.AreEqual(1, closeCount);
    }

    [TestMethod]
    public async Task DisposeAsync_WithPendingRequests_ResolvesThemAsCancelled()
    {
        var adapter = new FakeDebugAdapter();
        var connection = Connect(adapter);

        var pending = connection.RequestAsync("threads");
        await adapter.ReceiveAsync();
        await connection.DisposeAsync().AsTask().WaitAsync(Patience);
        var result = await pending.WaitAsync(Patience);
        var afterwards = await connection.RequestAsync("threads").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.AreEqual("closed", result.Error.Details!["cause"]);
        Assert.AreEqual(ErrorCodes.Cancelled, afterwards.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DisposeAsync_WhileARealAdapterProcessStaysSilent_ResolvesPendingRequestsAndReturns()
    {
        // A real child process over stdio pipes that reads nothing and writes nothing, like a hung adapter.
        var started = ProcessLauncher.Start(new ProcessSpec(FakeProcess.ExecutablePath, ["sleep-forever"]));
        Assert.IsTrue(started.IsSuccess, started.ToString());
        using var process = started.Value;
        try
        {
            var connection = new DapConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, _ => { }, _ => { });
            connection.Start();

            var pending = connection.RequestAsync("initialize", Json("""{"adapterID":"fake"}"""));
            await connection.DisposeAsync().AsTask().WaitAsync(Patience);
            var result = await pending.WaitAsync(Patience);

            Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
            Assert.AreEqual("disconnected", result.Error.Details!["reason"]);
        }
        finally
        {
            await process.TerminateTreeAsync();
        }
    }

    [TestMethod]
    public async Task ReverseRequest_IsAnsweredAsUnsupported_WithTheNextClientSeq()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter);

        var first = connection.RequestAsync("threads");
        await adapter.RespondAsync(await adapter.ReceiveAsync(), """{"threads":[]}""");
        await first.WaitAsync(Patience);
        await adapter.SendRawAsync("""{"seq":41,"type":"request","command":"runInTerminal","arguments":{"cwd":"/","args":["sh"]}}""");
        using var answer = JsonDocument.Parse((await adapter.ReceiveRawAsync())!);
        var second = connection.RequestAsync("threads");
        var following = await adapter.ReceiveAsync("threads");
        await adapter.RespondAsync(following, """{"threads":[]}""");

        var root = answer.RootElement;
        Assert.AreEqual("response", root.GetProperty("type").GetString());
        Assert.AreEqual(2, root.GetProperty("seq").GetInt32());
        Assert.AreEqual(41, root.GetProperty("request_seq").GetInt32());
        Assert.IsFalse(root.GetProperty("success").GetBoolean());
        Assert.AreEqual("runInTerminal", root.GetProperty("command").GetString());
        Assert.AreEqual(JsonValueKind.String, root.GetProperty("message").ValueKind);
        // Contract: Response's required properties, and ErrorResponse.body.error is a Message (id + format required).
        foreach (var required in RequiredOf("Response"))
        {
            Assert.IsTrue(root.TryGetProperty(required, out _), $"Response lacks required '{required}'.");
        }

        foreach (var required in DapSpec.Required("Message"))
        {
            Assert.IsTrue(root.GetProperty("body").GetProperty("error").TryGetProperty(required, out _), $"Message lacks required '{required}'.");
        }

        Assert.AreEqual(3, following.Seq);
        Assert.IsTrue((await second.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task UnknownMessageTypes_UnmatchedResponses_AndSeqZero_DoNotDisturbTheConnection()
    {
        var adapter = new FakeDebugAdapter();
        var events = new ConcurrentQueue<DapEvent>();
        await using var connection = Connect(adapter, events.Enqueue);

        // The specification leaves `type` open ("'request', 'response', 'event', etc."), a response can outlive
        // its request, and lldb-dap (recorded 2026-12-14) numbers every message it sends with seq 0.
        await adapter.SendRawAsync("""{"seq":$seq,"type":"telemetry","payload":{"nested":[1,2,{"x":null}]}}""");
        await adapter.SendRawAsync("""{"seq":$seq,"type":"response","request_seq":999,"success":true,"command":"threads"}""");
        await adapter.SendRawAsync("""{"body":{"exitCode":3},"event":"exited","seq":0,"type":"event","futureProperty":{"a":[true]}}""");
        var pending = connection.RequestAsync("threads");
        var request = await adapter.ReceiveAsync();
        await adapter.SendRawAsync($$$"""{"command":"threads","request_seq":{{{request.Seq}}},"seq":0,"success":true,"type":"response","body":{"threads":[]}}""");
        var result = await pending.WaitAsync(Patience);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.IsNull(connection.CloseReason);
        Assert.HasCount(1, events);
        Assert.IsTrue(events.TryPeek(out var exited));
        Assert.AreEqual("exited", exited.Event);
        Assert.AreEqual(3, exited.Body.GetProperty("exitCode").GetInt32());
    }

    [TestMethod]
    public async Task EventHandlerThatThrows_EndsTheConnectionInsteadOfHangingRequests()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = Connect(adapter, _ => throw new InvalidOperationException("handler bug"));

        var pending = connection.RequestAsync("threads");
        await adapter.ReceiveAsync();
        await adapter.EventAsync("stopped", """{"reason":"pause"}""");
        var result = await pending.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Internal, result.Error!.Code);
        Assert.AreEqual("handler_failed", result.Error.Details!["cause"]);
    }

    [TestMethod]
    public async Task ReverseRequest_RunInTerminalAccepted_RepliesWithProcessIdAndTheParsedRequest()
    {
        var adapter = new FakeDebugAdapter();
        RunInTerminalRequest? received = null;
        await using var connection = ConnectWithRunInTerminal(adapter, request =>
        {
            received = request;
            return OperationResult.Success(4242);
        });

        await adapter.SendRawAsync("""{"seq":7,"type":"request","command":"runInTerminal","arguments":{"cwd":"/work","args":["/usr/bin/python3","app.py"],"env":{"KEEP":"1","DROP":null},"title":"App"}}""");
        using var answer = JsonDocument.Parse((await adapter.ReceiveRawAsync())!);

        var root = answer.RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual(7, root.GetProperty("request_seq").GetInt32());
        Assert.AreEqual(4242, root.GetProperty("body").GetProperty("processId").GetInt32());
        Assert.IsNotNull(received);
        CollectionAssert.AreEqual(new[] { "/usr/bin/python3", "app.py" }, received.Arguments.ToArray());
        Assert.AreEqual("/work", received.Cwd);
        Assert.AreEqual("App", received.Title);
        Assert.AreEqual("1", received.Environment["KEEP"]);
        Assert.IsTrue(received.Environment.ContainsKey("DROP"));
        Assert.IsNull(received.Environment["DROP"]);
    }

    [TestMethod]
    public async Task ReverseRequest_RunInTerminalRefused_RepliesWithDapErrorAndKeepsTheSession()
    {
        var adapter = new FakeDebugAdapter();
        await using var connection = ConnectWithRunInTerminal(adapter, _ => OperationResult<int>.Failure(ErrorCodes.OutsideWorkspace, "outside"));

        await adapter.SendRawAsync("""{"seq":8,"type":"request","command":"runInTerminal","arguments":{"cwd":"/etc","args":["sh"]}}""");
        using var refused = JsonDocument.Parse((await adapter.ReceiveRawAsync())!);

        var root = refused.RootElement;
        Assert.IsFalse(root.GetProperty("success").GetBoolean());
        Assert.AreEqual("outside_workspace", root.GetProperty("message").GetString());
        var error = root.GetProperty("body").GetProperty("error");
        Assert.AreEqual("runInTerminal refused: {reason}", error.GetProperty("format").GetString());
        Assert.AreEqual("outside", error.GetProperty("variables").GetProperty("reason").GetString());

        var following = connection.RequestAsync("threads");
        var request = await adapter.ReceiveAsync("threads");
        await adapter.RespondAsync(request, """{"threads":[]}""");
        var result = await following.WaitAsync(Patience);
        Assert.IsTrue(result.IsSuccess, "The connection must keep answering requests after a refusal.");
    }

    [TestMethod]
    public async Task ReverseRequest_RunInTerminalWithoutProgram_RepliesInvalidAndNeverCallsTheHandler()
    {
        var adapter = new FakeDebugAdapter();
        var calls = 0;
        await using var connection = ConnectWithRunInTerminal(adapter, _ =>
        {
            calls++;
            return OperationResult.Success(1);
        });

        await adapter.SendRawAsync("""{"seq":9,"type":"request","command":"runInTerminal","arguments":{"cwd":"/work","args":[]}}""");
        using var answer = JsonDocument.Parse((await adapter.ReceiveRawAsync())!);

        Assert.IsFalse(answer.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual("invalid_argument", answer.RootElement.GetProperty("message").GetString());
        Assert.AreEqual(0, calls);
    }

    private static DapConnection ConnectWithRunInTerminal(
        FakeDebugAdapter adapter,
        Func<RunInTerminalRequest, OperationResult<int>> runInTerminal)
    {
        var connection = new DapConnection(adapter.ClientInput, adapter.ClientOutput, _ => { }, _ => { }, runInTerminal: runInTerminal);
        connection.Start();
        return connection;
    }

    private static DapConnection Connect(
        FakeDebugAdapter adapter,
        Action<DapEvent>? onEvent = null,
        Action<OperationError>? onClosed = null,
        TimeProvider? time = null)
    {
        var connection = new DapConnection(adapter.ClientInput, adapter.ClientOutput, onEvent ?? (_ => { }), onClosed ?? (_ => { }), time);
        connection.Start();
        return connection;
    }

    private static string[] RequiredOf(string message) =>
        [.. DapSpec.Message(message).GetProperty("required").EnumerateArray().Select(e => e.GetString()!)];

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static byte[] Frame(string json) =>
        [.. Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n"), .. Encoding.UTF8.GetBytes(json)];
}
