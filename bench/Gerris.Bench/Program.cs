using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Gerris.Bench;

// External-process benchmark harness (docs/benchmarks/methodology.md).
//   launch [--runs N] [--settle-ms N] [--marker TEXT] [--label L] [--json FILE] -- exe [args...]
//   idle   [--settle-ms N] [--window-ms N] [--marker TEXT] [--label L] [--json FILE] -- exe [args...]
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var separator = Array.IndexOf(args, "--");
if (args.Length < 3 || separator < 1 || separator == args.Length - 1)
{
    Console.Error.WriteLine("usage: Gerris.Bench <launch|idle> [options] -- <exe> [args...]");
    return 2;
}

var command = args[0];
var options = ParseOptions(args[1..separator]);
var exe = args[separator + 1];
var exeArgs = args[(separator + 2)..];
var marker = options.GetValueOrDefault("marker", "GERRIS_FIRST_FRAME");
var label = options.GetValueOrDefault("label", Path.GetFileName(exe));
var settleMs = int.Parse(options.GetValueOrDefault("settle-ms", "5000"));
const double MiB = 1024 * 1024;

switch (command)
{
    case "launch":
    {
        var runs = int.Parse(options.GetValueOrDefault("runs", "20"));
        var results = new List<LaunchResult>();
        for (var i = 0; i < runs; i++)
        {
            var result = await Harness.LaunchAsync(exe, exeArgs, marker, settleMs, idleWindowMs: 0);
            results.Add(result);
            Console.WriteLine($"run {i + 1,2}: start {result.StartMs,7:F1} ms (in-process {result.InProcessMs,7:F1} ms)  " +
                              $"footprint {result.Root.PhysFootprintBytes / MiB,6:F1} MiB  rss {result.Root.ResidentBytes / MiB,6:F1} MiB  " +
                              $"tree {result.TreeFootprintBytes / MiB,6:F1} MiB / {result.Tree.Count} proc");
        }

        var start = results.Select(r => r.StartMs).ToList();
        var inProcess = results.Select(r => r.InProcessMs).ToList();
        var footprint = results.Select(r => r.Root.PhysFootprintBytes / MiB).ToList();
        var rss = results.Select(r => r.Root.ResidentBytes / MiB).ToList();
        var tree = results.Select(r => r.TreeFootprintBytes / MiB).ToList();
        Console.WriteLine();
        Console.WriteLine("| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        Console.WriteLine($"| {label} | {runs} | {Stats.Median(start):F1} | {Stats.P95(start):F1} | {start[0]:F1} | {Stats.Median(inProcess):F1} | " +
                          $"{Stats.Median(footprint):F1} | {footprint.Max():F1} | {Stats.Median(rss):F1} | {Stats.Median(tree):F1} |");
        WriteJson(options, new { label, command, exe, exeArgs, runs, settleMs, results });
        break;
    }

    case "idle":
    {
        var windowMs = int.Parse(options.GetValueOrDefault("window-ms", "60000"));
        var result = await Harness.LaunchAsync(exe, exeArgs, marker, settleMs, windowMs);
        Console.WriteLine($"| label | settle ms | window ms | CPU % of one core (tree) | CPU % (root) | footprint MiB |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|");
        Console.WriteLine($"| {label} | {settleMs} | {windowMs} | {result.IdleTreeCpuPercent:F3} | {result.IdleRootCpuPercent:F3} | {result.Root.PhysFootprintBytes / MiB:F1} |");
        WriteJson(options, new { label, command, exe, exeArgs, settleMs, windowMs, result });
        break;
    }

    default:
        Console.Error.WriteLine($"unknown command '{command}'");
        return 2;
}

return 0;

static Dictionary<string, string> ParseOptions(string[] raw)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < raw.Length; i++)
    {
        if (!raw[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= raw.Length)
        {
            throw new ArgumentException($"Option '{raw[i]}' needs a value.");
        }

        map[raw[i][2..]] = raw[++i];
    }

    return map;
}

static void WriteJson(Dictionary<string, string> options, object payload)
{
    if (options.TryGetValue("json", out var path))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record LaunchResult(
    double StartMs,
    double InProcessMs,
    string MarkerLine,
    ProcessSample Root,
    IReadOnlyList<ProcessSample> Tree,
    double IdleTreeCpuPercent,
    double IdleRootCpuPercent)
{
    public ulong TreeFootprintBytes => (ulong)Tree.Sum(s => (double)s.PhysFootprintBytes);
}

public static class Harness
{
    public static async Task<LaunchResult> LaunchAsync(string exe, string[] args, string marker, int settleMs, int idleWindowMs, int timeoutMs = 60_000)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var markerSeen = new TaskCompletionSource<(TimeSpan Elapsed, string Line)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new Queue<string>();
        var stopwatch = new Stopwatch();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && line.Contains(marker, StringComparison.Ordinal))
            {
                markerSeen.TrySetResult((stopwatch.Elapsed, line));
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            lock (stderr)
            {
                if (e.Data is { } line)
                {
                    stderr.Enqueue(line);
                    if (stderr.Count > 20)
                    {
                        stderr.Dequeue();
                    }
                }
            }
        };

        stopwatch.Start();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            var finished = await Task.WhenAny(markerSeen.Task, Task.Delay(timeoutMs), process.WaitForExitAsync());
            if (finished != markerSeen.Task)
            {
                string tail;
                lock (stderr)
                {
                    tail = string.Join('\n', stderr);
                }

                throw new InvalidOperationException($"Marker '{marker}' not seen (exited={process.HasExited}). stderr tail:\n{tail}");
            }

            var (elapsed, line) = await markerSeen.Task;
            await Task.Delay(settleMs);
            var tree = MacProcess.SampleTree(process.Id);
            double treeCpu = 0, rootCpu = 0;
            if (idleWindowMs > 0)
            {
                await Task.Delay(idleWindowMs);
                var after = MacProcess.SampleTree(process.Id);
                treeCpu = CpuPercent(tree, after, idleWindowMs);
                rootCpu = CpuPercent(tree.Where(s => s.Pid == process.Id), after.Where(s => s.Pid == process.Id), idleWindowMs);
                tree = after;
            }

            var root = tree.Single(s => s.Pid == process.Id);
            return new LaunchResult(elapsed.TotalMilliseconds, ParseInProcessMs(line), line, root, tree, treeCpu, rootCpu);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
        }
    }

    private static double CpuPercent(IEnumerable<ProcessSample> before, IEnumerable<ProcessSample> after, int windowMs)
    {
        var start = before.ToDictionary(s => s.Pid, s => s.CpuSeconds);
        var delta = after.Sum(s => s.CpuSeconds - start.GetValueOrDefault(s.Pid, 0));
        return delta / (windowMs / 1000.0) * 100.0;
    }

    private static double ParseInProcessMs(string line)
    {
        foreach (var token in line.Split(' '))
        {
            if (token.StartsWith("inprocMs=", StringComparison.Ordinal))
            {
                return double.Parse(token["inprocMs=".Length..], CultureInfo.InvariantCulture);
            }
        }

        return double.NaN;
    }
}

public static class Stats
{
    public static double Median(IReadOnlyList<double> values) => Percentile(values, 0.50);

    public static double P95(IReadOnlyList<double> values) => Percentile(values, 0.95);

    /// <summary>Nearest-rank percentile.</summary>
    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }
}
