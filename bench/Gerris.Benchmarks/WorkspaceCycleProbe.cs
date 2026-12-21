using System.Diagnostics;
using System.Text.Json;
using Gerris.Bench;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Search;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;

namespace Gerris.Benchmarks;

/// <summary>
/// Engine-level workspace cycle probe for G-308: each cycle opens the root, opens one document, edits it, lists and
/// searches, closes the document (discarding the edit), and drops the workspace objects. After each cycle the
/// process is collected and its physical footprint is sampled, so a rising trend is retained memory. Open-document
/// count and retained snapshots are recorded as disposal evidence. Engine objects only: no MCP providers, no UI.
/// </summary>
internal static class WorkspaceCycleProbe
{
    private const double MiB = 1024 * 1024;

    public static int Run(string file, int cycles)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var fileName = Path.GetFileName(file);
        var perCycle = new List<object>();
        var footprints = new List<double>();
        for (var i = 1; i <= cycles; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            var root = WorkspaceRoot.Open(directory);
            if (!root.IsSuccess)
            {
                Console.Error.WriteLine($"open failed: {root.Error}");
                return 1;
            }

            var exclusions = IgnoreRules.Default(root.Value.Rules);
            var documents = new DocumentRegistry(root.Value);
            var files = new WorkspaceFiles(root.Value, exclusions);
            var search = new WorkspaceSearch(root.Value, exclusions, documents);

            var opened = documents.Open(fileName);
            if (!opened.IsSuccess)
            {
                Console.Error.WriteLine($"document open failed: {opened.Error}");
                return 1;
            }

            var document = opened.Value.Document;
            var (version, _) = document.Current;
            var edit = document.ApplyEdits(version, [new TextEdit(TextRange.FromStartLength(0, 0), "x")]);
            var listed = files.ListPage(".", WorkspaceFiles.MaxPageSize, null).IsSuccess;
            var searched = search.SearchPage(new SearchQuery("class"), 50, null).IsSuccess;
            var closed = documents.Close(opened.Value.Id, DirtyClosePolicy.Discard).IsSuccess;
            var retainedSnapshots = document.RetainedSnapshots;
            var openAfterClose = documents.OpenDocuments.Count;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            stopwatch.Stop();

            var footprintMiB = MacProcess.Sample(Environment.ProcessId)?.PhysFootprintBytes / MiB ?? double.NaN;
            footprints.Add(footprintMiB);
            perCycle.Add(new
            {
                cycle = i,
                ms = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1),
                edit = edit.IsSuccess ? "ok" : edit.Error?.Code,
                listed,
                searched,
                closed,
                openDocumentsAfterClose = openAfterClose,
                retainedSnapshotsAfterClose = retainedSnapshots,
                footprintMiB,
            });
        }

        var report = new
        {
            file = Path.GetFullPath(file),
            cycles,
            perCycle,
            firstCycleMiB = footprints.FirstOrDefault(),
            lastCycleMiB = footprints.LastOrDefault(),
            minCycleMiB = footprints.Min(),
            maxCycleMiB = footprints.Max(),
        };
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
