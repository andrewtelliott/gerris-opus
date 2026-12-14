using System.ComponentModel;
using Gerris.Core.Text;
using ModelContextProtocol.Server;

// G-010 prototype: one live buffer shared by MCP STDIO and local Streamable HTTP transports.
//   --stdio            serve MCP over stdin/stdout (logs go to stderr only)
//   --http [--port N]  serve MCP at http://127.0.0.1:N/mcp (N=0 picks a free port; printed to stderr)
var useStdio = args.Contains("--stdio");
var useHttp = args.Contains("--http");
var portIndex = Array.IndexOf(args, "--port");
var port = portIndex >= 0 ? int.Parse(args[portIndex + 1], System.Globalization.CultureInfo.InvariantCulture) : 0;
if (!useStdio && !useHttp)
{
    Console.Error.WriteLine("usage: Gerris.Proto.Headless [--stdio] [--http [--port N]]");
    return 2;
}

if (!useHttp)
{
    var hostBuilder = Host.CreateApplicationBuilder(args);
    ConfigureLogging(hostBuilder.Logging);
    hostBuilder.Services.AddSingleton<LiveDocuments>();
    hostBuilder.Services.AddMcpServer().WithStdioServerTransport().WithTools<DocumentTools>();
    await hostBuilder.Build().RunAsync();
    return 0;
}

var builder = WebApplication.CreateSlimBuilder(args);
ConfigureLogging(builder.Logging);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSingleton<LiveDocuments>();
var mcp = builder.Services.AddMcpServer().WithHttpTransport().WithTools<DocumentTools>();
if (useStdio)
{
    mcp.WithStdioServerTransport();
}

var app = builder.Build();
app.MapMcp("/mcp");
await app.StartAsync();
Console.Error.WriteLine($"GERRIS_MCP_HTTP {app.Urls.First()}/mcp");
await app.WaitForShutdownAsync();
return 0;

static void ConfigureLogging(ILoggingBuilder logging)
{
    logging.ClearProviders();
    logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    logging.SetMinimumLevel(LogLevel.Warning);
}

/// <summary>Authoritative in-memory documents (unsaved state) shared by every transport.</summary>
public sealed class LiveDocuments
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (TextBuffer Buffer, long Version)> _documents = new(StringComparer.Ordinal)
    {
        ["src/demo.cs"] = (TextBuffer.FromText("class Demo\n{\n    int value = 1; // ünïcødé 😀\n}\n"), 1),
    };

    public DocumentRead Read(string path)
    {
        lock (_gate)
        {
            var (buffer, version) = _documents[path];
            return new DocumentRead(path, version, buffer.Snapshot.GetText());
        }
    }

    public EditResult Apply(string path, long expectedVersion, int offset, int length, string text)
    {
        lock (_gate)
        {
            if (!_documents.TryGetValue(path, out var entry))
            {
                return new EditResult(false, 0, "document_not_open");
            }

            if (entry.Version != expectedVersion)
            {
                return new EditResult(false, entry.Version, "stale_version");
            }

            if (offset < 0 || length < 0 || offset + length > entry.Buffer.Length)
            {
                return new EditResult(false, entry.Version, "invalid_range");
            }

            entry.Buffer.Replace(offset, length, text);
            _documents[path] = (entry.Buffer, entry.Version + 1);
            return new EditResult(true, entry.Version + 1, null);
        }
    }
}

public sealed record DocumentRead(string Path, long Version, string Text);

public sealed record EditResult(bool Applied, long Version, string? Error);

[McpServerToolType]
public sealed class DocumentTools(LiveDocuments documents)
{
    [McpServerTool(Name = "read_document"), Description("Read the live (unsaved) text and version of an open document.")]
    public DocumentRead ReadDocument([Description("Workspace-relative path.")] string path) => documents.Read(path);

    [McpServerTool(Name = "apply_edit"), Description("Replace [offset, offset+length) with text if expectedVersion is current.")]
    public EditResult ApplyEdit(string path, long expectedVersion, int offset, int length, string text) =>
        documents.Apply(path, expectedVersion, offset, length, text);

    [McpServerTool(Name = "get_loaded_assemblies"), Description("Diagnostic: names of assemblies loaded in the host process.")]
    public string[] GetLoadedAssemblies() =>
        [.. AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? "?").Order(StringComparer.Ordinal)];
}
