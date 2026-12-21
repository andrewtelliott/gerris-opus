using System.Diagnostics;
using System.Text.Json;
using Gerris.Bench;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Engine;

namespace Gerris.Benchmarks;

/// <summary>
/// Long-run workspace cycle probe for G-308. Each cycle opens a workspace, opens and edits one document, then closes
/// the workspace with discard. Modes: <c>service</c> uses a bare <see cref="WorkspaceService"/> (watchers on);
/// <c>shared</c> reuses one <see cref="GerrisEngine"/> (data directory set, so the recovery journal runs);
/// <c>engine</c> creates and disposes a whole engine every cycle. Every checkpoint collects the process and reports
/// footprint, managed heap, thread count, and how many of the per-cycle <see cref="Workspace"/> and
/// <see cref="Document"/> objects are still reachable. A reachable object after close is a holder to find.
/// </summary>
internal static class EngineCycleProbe
{
    private const double MiB = 1024 * 1024;

    public static int Run(string mode, string file, string dataDirectory, int cycles, int every)
    {
        if (mode is not ("service" or "shared" or "engine"))
        {
            Console.Error.WriteLine("mode must be service, shared or engine");
            return 2;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var fileName = Path.GetFileName(file);
        Directory.CreateDirectory(dataDirectory);
        var service = mode == "service" ? new WorkspaceService() : null;
        var shared = mode == "shared" ? GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: dataDirectory)) : null;
        var workspaces = new List<WeakReference<Workspace>>();
        var documents = new List<WeakReference<Document>>();
        var engines = new List<WeakReference<GerrisEngine>>();
        var checkpoints = new List<object>();
        for (var i = 1; i <= cycles; i++)
        {
            GerrisEngine? engine = null;
            WorkspaceService? cycleService = service;
            if (mode == "engine")
            {
                engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: dataDirectory));
                cycleService = engine.Workspaces;
                engines.Add(new WeakReference<GerrisEngine>(engine));
            }
            else if (mode == "shared")
            {
                cycleService = shared!.Workspaces;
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
            var (version, _) = document.Current;
            document.ApplyEdits(version, [new TextEdit(TextRange.FromStartLength(0, 0), "x")]);
            cycleService.Close(DirtyClosePolicy.Discard);
            engine?.Dispose();

            if (i % every == 0 || i == cycles)
            {
                checkpoints.Add(Checkpoint(i, workspaces, documents, engines));
            }
        }

        shared?.Dispose();
        var report = new { mode, file = Path.GetFullPath(file), cycles, checkpoints };
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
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
            workspacesAlive = alive,
            documentsAlive,
            enginesAlive,
        };
    }
}
