using System.Text.Json;

namespace Gerris.FakeProcess;

/// <summary>
/// The <c>dap:&lt;label&gt;</c> operation: a minimal debug adapter on stdin/stdout with Content-Length framing. It sends
/// <c>initialized</c> after <c>initialize</c> and answers the launch sequence. Once <c>configurationDone</c> arrives it
/// stops at the first line of the last <c>setBreakpoints</c> that named lines, with one local <c>counter</c> (starting
/// at <c>1</c>). <c>setVariable</c> and <c>evaluate</c> read and write that local, <c>continue</c> writes
/// <c>label</c> as stdout output and terminates, and <c>disconnect</c> exits the process.
/// </summary>
internal static class DapMode
{
    public static void Run(Stream input, Stream output, string label)
    {
        var session = new Session(output, label);
        while (LspMode.ReadFrame(input) is { } payload)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "request")
            {
                continue;
            }

            var arguments = root.TryGetProperty("arguments", out var argumentsElement) ? argumentsElement : default;
            if (!session.Handle(root.GetProperty("seq").GetInt32(), root.GetProperty("command").GetString()!, arguments))
            {
                return;
            }
        }
    }

    private sealed class Session(Stream output, string label)
    {
        private const string Capabilities =
            """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true,"supportsEvaluateForHovers":true}""";

        private readonly string _label = label;
        private int _seq;
        private string? _stopPath;
        private int _stopLine;
        private string _counter = "1";

        /// <summary>Handles one request; returns false when the adapter must exit.</summary>
        public bool Handle(int requestSeq, string command, JsonElement arguments)
        {
            switch (command)
            {
                case "initialize":
                    Respond(requestSeq, command, Capabilities);
                    Event("initialized", null);
                    return true;
                case "launch":
                    // The adapter's own pid, so a test can check that the process is gone once the session ends.
                    Respond(requestSeq, command, null);
                    Event("output", $"{{\"category\":\"console\",\"output\":\"pid:{Environment.ProcessId}\\n\"}}");
                    return true;
                case "setBreakpoints":
                {
                    var path = arguments.GetProperty("source").GetProperty("path").GetString();
                    var lines = arguments.GetProperty("breakpoints").EnumerateArray().Select(b => b.GetProperty("line").GetInt32()).ToList();
                    if (lines.Count > 0)
                    {
                        _stopPath = path;
                        _stopLine = lines[0];
                    }

                    var breakpoints = string.Join(',', lines.Select(line => $"{{\"verified\":true,\"line\":{line}}}"));
                    Respond(requestSeq, command, $"{{\"breakpoints\":[{breakpoints}]}}");
                    return true;
                }
                case "configurationDone":
                    Respond(requestSeq, command, null);
                    if (_stopPath is not null)
                    {
                        Event("stopped", """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""");
                    }

                    return true;
                case "threads":
                    Respond(requestSeq, command, """{"threads":[{"id":1,"name":"main"}]}""");
                    return true;
                case "stackTrace":
                {
                    var frames = _stopPath is null
                        ? "[]"
                        : $"[{{\"id\":1,\"name\":\"main\",\"line\":{_stopLine},\"column\":1,\"source\":{{\"name\":{JsonSerializer.Serialize(Path.GetFileName(_stopPath))},\"path\":{JsonSerializer.Serialize(_stopPath)}}}}}]";
                    Respond(requestSeq, command, $"{{\"stackFrames\":{frames},\"totalFrames\":{(_stopPath is null ? 0 : 1)}}}");
                    return true;
                }
                case "scopes":
                    Respond(requestSeq, command, """{"scopes":[{"name":"Locals","variablesReference":2,"expensive":false}]}""");
                    return true;
                case "variables":
                    Respond(requestSeq, command, $"{{\"variables\":[{{\"name\":\"counter\",\"value\":{JsonSerializer.Serialize(_counter)},\"variablesReference\":0}}]}}");
                    return true;
                case "setVariable":
                    _counter = arguments.GetProperty("value").GetString() ?? string.Empty;
                    Respond(requestSeq, command, $"{{\"value\":{JsonSerializer.Serialize(_counter)},\"variablesReference\":0}}");
                    return true;
                case "evaluate":
                    Respond(requestSeq, command, $"{{\"result\":{JsonSerializer.Serialize(_counter)},\"variablesReference\":0}}");
                    return true;
                case "continue":
                    Respond(requestSeq, command, """{"allThreadsContinued":true}""");
                    Event("output", $"{{\"category\":\"stdout\",\"output\":{JsonSerializer.Serialize(_label + "\n")}}}");
                    Event("terminated", null);
                    return true;
                case "disconnect":
                    Respond(requestSeq, command, null);
                    return false;
                default:
                    Respond(requestSeq, command, null);
                    return true;
            }
        }

        private void Respond(int requestSeq, string command, string? body) =>
            LspMode.WriteFrame(output, $"{{\"seq\":{++_seq},\"type\":\"response\",\"request_seq\":{requestSeq},\"success\":true,\"command\":\"{command}\"{(body is null ? string.Empty : $",\"body\":{body}")}}}");

        private void Event(string name, string? body) =>
            LspMode.WriteFrame(output, $"{{\"seq\":{++_seq},\"type\":\"event\",\"event\":\"{name}\"{(body is null ? string.Empty : $",\"body\":{body}")}}}");
    }
}
