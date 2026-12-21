using System.Diagnostics;
using System.Text.Json;
using Gerris.Bench;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Lsp;

namespace Gerris.Benchmarks;

/// <summary>
/// Long-run workspace cycle probe for G-308. Each cycle opens a workspace, opens and edits one document, then closes
/// the workspace with discard. Modes: <c>service</c> uses a bare <see cref="WorkspaceService"/> (watchers on);
/// <c>shared</c> reuses one <see cref="GerrisEngine"/> (data directory set, so the recovery journal runs);
/// <c>engine</c> creates and disposes a whole engine every cycle; <c>lsp</c> reuses one engine and starts the
/// fake language server (<c>gerris-fake-process lsp:</c>) with a completion each cycle, then shuts the workspace's
/// language sessions down before the close. Every checkpoint collects the process and reports footprint, managed
/// heap, thread count, child processes, and how many of the per-cycle objects are still reachable. A reachable object
/// after close is a holder to find.
/// </summary>
internal static class EngineCycleProbe
{
    private const double MiB = 1024 * 1024;
    private const string FakeServerRelative = "tests/Gerris.FakeProcess/bin/Release/net10.0/gerris-fake-process";

    public static int Run(string mode, string file, string dataDirectory, int cycles, int every, int eventCapacity)
    {
        if (mode is not ("service" or "shared" or "engine" or "lsp"))
        {
            Console.Error.WriteLine("mode must be service, shared, engine or lsp");
            return 2;
        }

        var fullFile = Path.GetFullPath(file);
        var folder = Path.GetDirectoryName(fullFile)!;
        var fileName = Path.GetFileName(fullFile);
        Directory.CreateDirectory(dataDirectory);
        if (mode == "lsp" && !WriteDemoLanguage(dataDirectory))
        {
            return 2;
        }

        var options = new EngineOptions(EngineHost.Headless, EventCapacity: eventCapacity, DataDirectory: dataDirectory);
        var service = mode == "service" ? new WorkspaceService() : null;
        var shared = mode is "shared" or "lsp" ? GerrisEngine.Create(options) : null;
        var workspaces = new List<WeakReference<Workspace>>();
        var documents = new List<WeakReference<Document>>();
        var engines = new List<WeakReference<GerrisEngine>>();
        var checkpoints = new List<object>();
        var lingering = 0;
        var serverRunning = 0;
        for (var i = 1; i <= cycles; i++)
        {
            GerrisEngine? engine = null;
            WorkspaceService? cycleService = service;
            if (mode == "engine")
            {
                engine = GerrisEngine.Create(options);
                cycleService = engine.Workspaces;
                engines.Add(new WeakReference<GerrisEngine>(engine));
            }
            else if (shared is not null)
            {
                cycleService = shared.Workspaces;
            }

            var opened = cycleService!.Open(folder);
            if (!opened.IsSuccess)
            {
                Console.Error.WriteLine($"open failed: {opened.Error}");
                return 1;
            }

            var workspace = opened.Value;
            workspaces.Add(new WeakReference<Workspace>(workspace));
            var document = workspace.Documents.Open(fileName).Value.Document;
            documents.Add(new WeakReference<Document>(document));
            if (mode == "lsp")
            {
                UseLanguageServer(shared!, workspace, document, fullFile);
                if (ChildProcessCount() > 0)
                {
                    serverRunning++;
                }
            }

            var (version, _) = document.Current;
            document.ApplyEdits(version, [new TextEdit(TextRange.FromStartLength(0, 0), "x")]);
            if (mode == "lsp")
            {
                shared!.LanguageSessions.CloseWorkspaceAsync(workspace.Root).GetAwaiter().GetResult();
            }

            cycleService.Close(DirtyClosePolicy.Discard);
            engine?.Dispose();
            if (mode == "lsp" && ChildProcessCount() > 0)
            {
                lingering++;
            }

            if (i % every == 0 || i == cycles)
            {
                checkpoints.Add(Checkpoint(i, workspaces, documents, engines));
            }
        }

        shared?.Dispose();
        var report = new { mode, file = fullFile, cycles, eventCapacity, cyclesServerRunning = serverRunning, cyclesWithChildAfterClose = lingering, checkpoints };
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    // Trusts the workspace, asks the fake server for one completion (which starts it), and leaves the server running
    // for the close to stop, as the app does when a workspace closes.
    private static void UseLanguageServer(GerrisEngine engine, Workspace workspace, Document document, string fullFile)
    {
        if (!engine.Trust!.Grant(workspace.Root).IsSuccess)
        {
            throw new InvalidOperationException("trust grant failed");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var path = AbsolutePath.FromOs(fullFile);
        var session = engine.LanguageSessions.GetAsync(workspace.Root, path).GetAwaiter().GetResult().Value;
        var completion = LanguageFeatures.CompleteAsync(session, document, path, 0, timeout.Token).GetAwaiter().GetResult();
        if (!completion.IsSuccess)
        {
            throw new InvalidOperationException($"completion failed: {completion.Error}");
        }
    }

    // Language definition the fake server answers for `.demo` files, written where the engine reads user languages.
    private static bool WriteDemoLanguage(string dataDirectory)
    {
        var server = Path.GetFullPath(FakeServerRelative);
        if (!File.Exists(server))
        {
            Console.Error.WriteLine($"fake language server not built: {server}");
            return false;
        }

        var languages = Path.Combine(dataDirectory, "languages");
        Directory.CreateDirectory(languages);
        var command = JsonSerializer.Serialize(server);
        File.WriteAllText(Path.Combine(languages, "demo.json"),
            $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"], \"languageServer\": {{ \"command\": {command}, \"args\": [\"lsp:demoItem\"] }} }}");
        File.WriteAllText(Path.Combine(languages, "demo.tmLanguage.json"), "{ \"scopeName\": \"source.demo\", \"patterns\": [] }");
        return true;
    }

    // Direct child processes of this probe (language servers, terminals). pgrep exits 1 with no output when there are none.
    private static int ChildProcessCount()
    {
        using var pgrep = Process.Start(new ProcessStartInfo("/usr/bin/pgrep")
        {
            ArgumentList = { "-P", Environment.ProcessId.ToString() },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var output = pgrep.StandardOutput.ReadToEnd();
        pgrep.WaitForExit();
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static object Checkpoint(int cycle, List<WeakReference<Workspace>> workspaces, List<WeakReference<Document>> documents, List<WeakReference<GerrisEngine>> engines)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var managed = GC.GetTotalMemory(forceFullCollection: false) / MiB;
        var alive = workspaces.Count(w => w.TryGetTarget(out _));
        var documentsAlive = documents.Count(d => d.TryGetTarget(out _));
        var enginesAlive = engines.Count(e => e.TryGetTarget(out _));
        var process = Process.GetCurrentProcess();
        return new
        {
            cycle,
            footprintMiB = MacProcess.Sample(Environment.ProcessId)?.PhysFootprintBytes / MiB ?? double.NaN,
            managedMiB = Math.Round(managed, 2),
            threads = process.Threads.Count,
            childProcesses = ChildProcessCount(),
            workspacesAlive = alive,
            documentsAlive,
            enginesAlive,
        };
    }
}
