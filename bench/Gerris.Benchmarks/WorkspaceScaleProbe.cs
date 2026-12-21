using System.Diagnostics;
using Gerris.Bench;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;

namespace Gerris.Benchmarks;

/// <summary>
/// Engine-level scale probe for G-306/G-308: times workspace open, paged listing, folder expand, file-name and content
/// search, and a cancelled search on a real directory tree. Each step prints its wall time and the process physical
/// footprint, so a steady value cannot be mistaken for a peak. Not a microbenchmark: one pass, no warm-up.
/// </summary>
internal static class WorkspaceScaleProbe
{
    private const double MiB = 1024 * 1024;

    public static int Run(string directory)
    {
        var root = WorkspaceRoot.Open(directory);
        if (!root.IsSuccess)
        {
            Console.Error.WriteLine($"open failed: {root.Error}");
            return 1;
        }

        var workspaceRoot = root.Value;
        var exclusions = IgnoreRules.Default(workspaceRoot.Rules);
        var files = new WorkspaceFiles(workspaceRoot, exclusions);
        var documents = new DocumentRegistry(workspaceRoot);
        var search = new WorkspaceSearch(workspaceRoot, exclusions, documents);
        var steps = new List<object>();

        Step(steps, "root list page (limit 5000)", () => files.ListPage(".", WorkspaceFiles.MaxPageSize, null).IsSuccess);

        var firstDirectory = files.ListPage(".", WorkspaceFiles.MaxPageSize, null).Value.Entries
            .FirstOrDefault(e => e.Kind == FileEntryKind.Directory)?.Path.ToString() ?? ".";
        Step(steps, $"expand folder '{firstDirectory}' (limit 5000)", () => files.ListPage(firstDirectory, WorkspaceFiles.MaxPageSize, null).IsSuccess);

        Step(steps, "tree first page (depth 3, limit 5000)", () => files.TreePage(".", 3, WorkspaceFiles.MaxPageSize, null).IsSuccess);

        Step(steps, "walk only: enumerate all files, no match (G-306 split)", () => WorkspaceWalker.Files(workspaceRoot, exclusions).Count() > 0);
        var listed = WorkspaceWalker.Files(workspaceRoot, exclusions).Select(f => f.Path.Name).ToList();
        Step(steps, "match only over in-memory list (cached-index estimate, 'file')", () => listed.Count(n => n.Contains("file", StringComparison.OrdinalIgnoreCase)) >= 0);
        Step(steps, "file-name search 'file' (max 200)", () => search.FindFiles(new FileNameQuery("file"), 200).IsSuccess);

        Step(steps, "content search 'class' (page of 200 files)", () => search.SearchPage(new SearchQuery("class"), 200, null).IsSuccess);

        steps.Add(CancelledSearch(search));

        var report = new
        {
            directory = workspaceRoot.Path.ToString(),
            steps,
            peakWorkingSetMiB = Process.GetCurrentProcess().PeakWorkingSet64 / MiB,
            endFootprintMiB = MacProcess.Sample(Environment.ProcessId)?.PhysFootprintBytes / MiB,
        };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static void Step(List<object> steps, string name, Func<bool> action)
    {
        var stopwatch = Stopwatch.StartNew();
        var ok = action();
        stopwatch.Stop();
        steps.Add(Record(name, stopwatch.Elapsed, ok ? "ok" : "failed"));
    }

    // Cancels a content search 200 ms after it starts and records how long it took to return after the cancel.
    private static object CancelledSearch(WorkspaceSearch search)
    {
        using var cancel = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        var outcome = "completed";
        var task = Task.Run(() => search.SearchPage(new SearchQuery("class"), int.MaxValue, null, cancel.Token));
        Thread.Sleep(200);
        var cancelledAt = stopwatch.Elapsed;
        cancel.Cancel();
        try
        {
            var result = task.GetAwaiter().GetResult();
            outcome = result.IsSuccess ? "completed-before-cancel-took-effect" : $"error:{result.Error?.Code}";
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
        }

        var returned = stopwatch.Elapsed;
        return new
        {
            step = "content search, cancelled at 200 ms",
            outcome,
            cancelDelayMs = Math.Round((returned - cancelledAt).TotalMilliseconds, 1),
            footprintMiB = MacProcess.Sample(Environment.ProcessId)?.PhysFootprintBytes / MiB,
        };
    }

    private static object Record(string name, TimeSpan elapsed, string outcome) => new
    {
        step = name,
        outcome,
        ms = Math.Round(elapsed.TotalMilliseconds, 1),
        footprintMiB = MacProcess.Sample(Environment.ProcessId)?.PhysFootprintBytes / MiB,
    };
}
