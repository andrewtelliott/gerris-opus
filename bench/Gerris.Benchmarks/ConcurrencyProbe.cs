using System.Diagnostics;
using Gerris.Bench;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;

namespace Gerris.Benchmarks;

/// <summary>
/// Engine-level concurrency probe for G-309: one writer applies edits to an open document while reader threads run
/// the same searches and listings an agent query would. Every 10th edit deliberately uses a stale version, which must
/// fail with <see cref="ErrorCodes.StaleVersion"/>; every other edit must succeed. The document is checked against the
/// successful edit count at the end. Reports p95 edit latency with and without readers. No MCP transport, no UI.
/// </summary>
internal static class ConcurrencyProbe
{
    public static int Run(string file, int readers, int edits)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var root = WorkspaceRoot.Open(directory);
        if (!root.IsSuccess)
        {
            Console.Error.WriteLine($"open failed: {root.Error}");
            return 1;
        }

        var exclusions = IgnoreRules.Default(root.Value.Rules);
        var documents = new DocumentRegistry(root.Value);
        var search = new WorkspaceSearch(root.Value, exclusions, documents);
        var opened = documents.Open(Path.GetFileName(file));
        if (!opened.IsSuccess)
        {
            Console.Error.WriteLine($"document open failed: {opened.Error}");
            return 1;
        }

        var document = opened.Value.Document;
        var baseline = Measure(document, edits, readers: 0, search);
        var contended = Measure(document, edits, readers, search);

        var report = new
        {
            file = Path.GetFullPath(file),
            readers,
            editsPerPass = edits,
            withoutReaders = baseline,
            withReaders = contended,
        };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static object Measure(Document document, int edits, int readers, WorkspaceSearch search)
    {
        using var stop = new CancellationTokenSource();
        var completedQueries = 0;
        var readerTasks = Enumerable.Range(0, readers).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                search.SearchPage(new SearchQuery("class"), 50, null, stop.Token);
                Interlocked.Increment(ref completedQueries);
            }
        })).ToArray();
        // Start the writer only once every reader is running a query loop, so edits are measured under load.
        while (readers > 0 && Volatile.Read(ref completedQueries) < readers)
        {
            Thread.Yield();
        }

        var latencies = new List<double>(edits);
        var expectedSuccesses = 0;
        var staleExpected = 0;
        var staleRejected = 0;
        var unexpected = 0;
        var before = document.Current.Snapshot.Length;
        var previous = document.Current.Version;
        for (var i = 0; i < edits; i++)
        {
            var current = document.Current.Version;
            var useStale = i % 10 == 9;
            var version = useStale ? previous : current;
            var stopwatch = Stopwatch.StartNew();
            var result = document.ApplyEdits(version, [new TextEdit(TextRange.FromStartLength(0, 0), "x")]);
            stopwatch.Stop();
            if (useStale)
            {
                staleExpected++;
                if (!result.IsSuccess && result.Error?.Code == ErrorCodes.StaleVersion)
                {
                    staleRejected++;
                }
                else
                {
                    unexpected++;
                }
            }
            else
            {
                latencies.Add(stopwatch.Elapsed.TotalMilliseconds);
                if (result.IsSuccess)
                {
                    expectedSuccesses++;
                    previous = current;
                }
                else
                {
                    unexpected++;
                }
            }
        }

        stop.Cancel();
        Task.WhenAll(readerTasks).GetAwaiter().GetResult();
        var queries = Volatile.Read(ref completedQueries);
        var after = document.Current.Snapshot.Length;
        return new
        {
            edits = latencies.Count,
            staleEdits = staleExpected,
            staleRejected,
            unexpected,
            lengthGrewByExactlySuccesses = after - before == expectedSuccesses,
            readerQueries = queries,
            editP50Ms = Math.Round(Stats.Median(latencies), 3),
            editP95Ms = Math.Round(Stats.P95(latencies), 3),
        };
    }
}
