using System.Diagnostics;
using System.Globalization;
using Gerris.Bench;

// External-process benchmark harness (docs/benchmarks/methodology.md). Measures the Gerris process tree only.
//   launch --data-root DIR [--scenario ID] [--runs N] [--settle-ms N] [--target-ms N] [--target-mib N] [--label L] [--json FILE] -- exe [args...]
//   idle   --data-root DIR [--scenario ID] [--settle-ms N] [--window-ms N] [--target-cpu P] [--label L] [--json FILE] -- exe [args...]
//   typing --data-root DIR [--scenario ID] [--runs N] [--keys N] [--file SOURCE] [--target-ms N] [--label L] [--json FILE] -- exe [args...]
//   headless --data-root DIR --workspace DIR [--mode plain|mcp] [--file REL] [--runs N] [--settle-ms N] [--scenario ID] [--label L] [--json FILE] -- gerris-headless
//   mcp-concurrent --data-root DIR --workspace DIR [--file REL] [--duration-ms N] [--scenario ID] [--label L] [--json FILE] -- gerris-headless
//   compare BASELINE.json CANDIDATE.json   (exit 0 ok, 1 regression, 2 not comparable or invalid; see Compare.cs)
// Each run gets a fresh GERRIS_DATA_DIRECTORY under DIR, so the user's profile is never touched. The app is started with
// GERRIS_FIRST_FRAME=1 and the harness reads its line for the first composed frame.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 3 && args[0] == "compare")
{
    return Compare.Run(args[1], args[2], Console.Out);
}

var separator = Array.IndexOf(args, "--");
if (args.Length < 3 || separator < 1 || separator == args.Length - 1)
{
    Console.Error.WriteLine("usage: Gerris.Bench <launch|idle|typing> --data-root DIR [options] -- <exe> [args...] | compare BASELINE CANDIDATE");
    return 2;
}

var command = args[0];
var options = ParseOptions(args[1..separator]);
var exe = args[separator + 1];
var exeArgs = args[(separator + 2)..];
if (!options.TryGetValue("data-root", out var dataRootOption))
{
    Console.Error.WriteLine("--data-root is required: every run needs its own data directory, never the user's profile.");
    return 2;
}

var dataRoot = Path.GetFullPath(dataRootOption);
var scenario = options.GetValueOrDefault("scenario", "ad-hoc");
var label = options.GetValueOrDefault("label", Path.GetFileName(exe));
var settleMs = IntOption(options, "settle-ms", 5000);
var machine = Report.Machine();
var git = Report.Git();
const double MiB = 1024 * 1024;

switch (command)
{
    case "launch":
    {
        var runs = IntOption(options, "runs", 20);
        var targetMs = DoubleOption(options, "target-ms");
        var targetMib = DoubleOption(options, "target-mib");
        var seedSession = options.TryGetValue("seed-session", out var seed) ? Path.GetFullPath(seed) : null;
        var loadBefore = Report.Load1();
        var results = new List<LaunchResult>();
        for (var i = 0; i < runs; i++)
        {
            var result = await Harness.LaunchAsync(exe, exeArgs, Path.Combine(dataRoot, $"run-{i}"), settleMs, idleWindowMs: 0, seedSession: seedSession);
            results.Add(result);
            Console.WriteLine($"run {i + 1,2}: first frame {result.StartMs,7:F1} ms  footprint {result.Root.PhysFootprintBytes / MiB,6:F1} MiB  " +
                              $"rss {result.Root.ResidentBytes / MiB,6:F1} MiB  tree {result.TreeFootprintBytes / MiB,6:F1} MiB / {result.Tree.Count} proc");
        }

        var loadAfter = Report.Load1();
        var start = results.Select(r => r.StartMs).ToList();
        var footprint = results.Select(r => r.Root.PhysFootprintBytes / MiB).ToList();
        var rss = results.Select(r => r.Root.ResidentBytes / MiB).ToList();
        var tree = results.Select(r => r.TreeFootprintBytes / MiB).ToList();
        var meets = Judge(
            (targetMs is null || (Stats.Median(start) <= targetMs && Stats.P95(start) <= targetMs)) &&
            (targetMib is null || Stats.Median(footprint) <= targetMib),
            targetMs is null && targetMib is null);
        var verdict = Report.Verdict(meets, loadBefore, loadAfter);

        Console.WriteLine();
        Console.WriteLine("| label | runs | first frame median ms | first frame p95 ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB | verdict |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---|");
        Console.WriteLine($"| {label} | {runs} | {Stats.Median(start):F1} | {Stats.P95(start):F1} | {Stats.Median(footprint):F1} | {footprint.Max():F1} | " +
                          $"{Stats.Median(rss):F1} | {Stats.Median(tree):F1} | {verdict} |");
        Report.WriteJson(options.GetValueOrDefault("json"), new
        {
            scenario,
            label,
            command,
            verdict,
            official = runs >= 20 && settleMs >= 5000,
            externalProviders = "excluded",
            target = new { firstFrameMs = targetMs, footprintMiB = targetMib },
            samples = new { runs, firstFrameMs = Summary(start), footprintMiB = Summary(footprint), rssMiB = Summary(rss), treeFootprintMiB = Summary(tree) },
            load = new { before = loadBefore, after = loadAfter, cores = Environment.ProcessorCount, invalidAbove = Environment.ProcessorCount * Report.InvalidLoadPerCore },
            settleMs,
            exe,
            exeArgs,
            machine,
            git,
            runs = results,
        });
        break;
    }

    case "idle":
    {
        var windowMs = IntOption(options, "window-ms", 60_000);
        var targetCpu = DoubleOption(options, "target-cpu");
        var loadBefore = Report.Load1();
        var result = await Harness.LaunchAsync(exe, exeArgs, Path.Combine(dataRoot, "run-idle"), settleMs, windowMs);
        var loadAfter = Report.Load1();
        var meets = Judge(targetCpu is null || result.IdleTreeCpuPercent <= targetCpu, targetCpu is null);
        var verdict = Report.Verdict(meets, loadBefore, loadAfter);

        Console.WriteLine("| label | settle ms | window ms | CPU % of one core (tree) | CPU % (root) | footprint MiB | verdict |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---|");
        Console.WriteLine($"| {label} | {settleMs} | {windowMs} | {result.IdleTreeCpuPercent:F3} | {result.IdleRootCpuPercent:F3} | {result.Root.PhysFootprintBytes / MiB:F1} | {verdict} |");
        Report.WriteJson(options.GetValueOrDefault("json"), new
        {
            scenario,
            label,
            command,
            verdict,
            official = settleMs >= 10_000 && windowMs >= 60_000,
            externalProviders = "excluded",
            target = new { cpuPercentOfOneCore = targetCpu },
            samples = new { windowMs, treeCpuPercent = result.IdleTreeCpuPercent, rootCpuPercent = result.IdleRootCpuPercent },
            load = new { before = loadBefore, after = loadAfter, cores = Environment.ProcessorCount, invalidAbove = Environment.ProcessorCount * Report.InvalidLoadPerCore },
            settleMs,
            exe,
            exeArgs,
            machine,
            git,
            run = result,
        });
        break;
    }

    case "typing":
    {
        var runs = IntOption(options, "runs", 3);
        var keys = IntOption(options, "keys", 200);
        var targetMs = DoubleOption(options, "target-ms") ?? 8.0;
        var loadBefore = Report.Load1();
        var samples = new List<double>();
        var perRun = new List<object>();
        var allDone = true;
        for (var i = 0; i < runs; i++)
        {
            var runDirectory = Path.Combine(dataRoot, $"run-{i}");
            if (Directory.Exists(runDirectory))
            {
                Directory.Delete(runDirectory, recursive: true);
            }

            var workspace = Path.Combine(runDirectory, "workspace");
            Directory.CreateDirectory(workspace);
            var file = Path.Combine(workspace, "sample.cs");
            if (options.TryGetValue("file", out var sourceFile))
            {
                // Each run types into its own copy, so the source fixture is never modified.
                File.Copy(Path.GetFullPath(sourceFile), file, overwrite: true);
            }
            else
            {
                File.WriteAllText(file, "class Sample\n{\n    void Run() { }\n}\n");
            }
            var run = await RunTypingAsync(exe, exeArgs, workspace, file, Path.Combine(runDirectory, "data"), keys);
            samples.AddRange(run.Milliseconds);
            allDone &= run.Done;
            perRun.Add(new { run = i + 1, keystrokes = run.Milliseconds.Count, done = run.Done, exitCode = run.ExitCode, error = run.Error, medianMs = Stats.Median(run.Milliseconds), p95Ms = Stats.P95(run.Milliseconds) });
            Console.WriteLine($"run {i + 1,2}: {run.Milliseconds.Count} keystrokes  median {Stats.Median(run.Milliseconds):F3} ms  p95 {Stats.P95(run.Milliseconds):F3} ms  done={run.Done}");
        }

        var loadAfter = Report.Load1();
        var p95 = Stats.P95(samples);
        var meets = allDone && samples.Count > 0 ? p95 <= targetMs : (bool?)false;
        var verdict = Report.Verdict(meets, loadBefore, loadAfter);

        Console.WriteLine();
        Console.WriteLine("| label | runs | keystrokes | median ms | p95 ms | target p95 ms | bound | verdict |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---|---|");
        Console.WriteLine($"| {label} | {runs} | {samples.Count} | {Stats.Median(samples):F3} | {p95:F3} | {targetMs:F1} | lower | {verdict} |");
        Report.WriteJson(options.GetValueOrDefault("json"), new
        {
            scenario,
            label,
            command,
            verdict,
            official = runs >= 3 && keys >= 200,
            externalProviders = "excluded",
            bound = "lower",
            boundMeaning = "render-thread commit of the edit; pixels reach the display later (vsync/compositor, up to one refresh interval)",
            target = new { keystrokeP95Ms = targetMs },
            samples = new { keystrokes = samples.Count, keystrokeMs = Summary(samples) },
            load = new { before = loadBefore, after = loadAfter, cores = Environment.ProcessorCount, invalidAbove = Environment.ProcessorCount * Report.InvalidLoadPerCore },
            exe,
            exeArgs,
            machine,
            git,
            runs = perRun,
        });
        break;
    }

    case "headless":
    {
        if (!options.TryGetValue("workspace", out var workspaceOption))
        {
            Console.Error.WriteLine("--workspace is required for headless");
            return 2;
        }

        var runs = IntOption(options, "runs", 5);
        var withMcp = options.GetValueOrDefault("mode", "plain") == "mcp";
        var file = options.GetValueOrDefault("file", "sample.cs");
        var workspace = Path.GetFullPath(workspaceOption);
        var loadBefore = Report.Load1();
        var results = new List<HeadlessRun>();
        for (var i = 0; i < runs; i++)
        {
            var result = await HeadlessProbes.HeadlessAsync(exe, workspace, Path.Combine(dataRoot, $"run-{i}"), withMcp, file, settleMs);
            results.Add(result);
            Console.WriteLine($"run {i + 1,2}: footprint {result.Root.PhysFootprintBytes / MiB,6:F1} MiB  tree {result.TreeFootprintBytes / MiB,6:F1} MiB / {result.Tree.Count} proc");
        }

        var loadAfter = Report.Load1();
        Report.WriteJson(options.GetValueOrDefault("json"), new
        {
            scenario,
            label,
            command = "headless",
            mode = withMcp ? "mcp" : "plain",
            verdict = Report.Verdict(null, loadBefore, loadAfter),
            samples = new
            {
                runs,
                footprintMiB = Summary(results.Select(r => r.Root.PhysFootprintBytes / MiB).ToList()),
                treeFootprintMiB = Summary(results.Select(r => r.TreeFootprintBytes / MiB).ToList()),
                processes = Summary(results.Select(r => (double)r.Tree.Count).ToList()),
            },
            load = new { before = loadBefore, after = loadAfter, cores = Environment.ProcessorCount, invalidAbove = Environment.ProcessorCount * Report.InvalidLoadPerCore },
            exe,
            machine,
            git,
            runs = results.Select(r => new { rootFootprintMiB = r.Root.PhysFootprintBytes / MiB, treeFootprintMiB = r.TreeFootprintBytes / MiB, processes = r.Tree.Count }),
        });
        break;
    }

    case "mcp-concurrent":
    {
        if (!options.TryGetValue("workspace", out var workspaceOption))
        {
            Console.Error.WriteLine("--workspace is required for mcp-concurrent");
            return 2;
        }

        var durationMs = IntOption(options, "duration-ms", 10_000);
        var file = options.GetValueOrDefault("file", "sample.cs");
        var loadBefore = Report.Load1();
        var result = await HeadlessProbes.ConcurrentMcpAsync(exe, Path.GetFullPath(workspaceOption), Path.Combine(dataRoot, "run-0"), file, TimeSpan.FromMilliseconds(durationMs));
        var loadAfter = Report.Load1();
        Console.WriteLine($"window {result.ElapsedMs:F0} ms: edits {result.EditMs.Count} ok, stale {result.StaleRejected}/{result.StaleAttempts} rejected, " +
                          $"unexpected {result.UnexpectedErrors}; reader {result.ReaderMs.Count} queries, errors {result.ReaderErrors}");
        Report.WriteJson(options.GetValueOrDefault("json"), new
        {
            scenario,
            label,
            command = "mcp-concurrent",
            windowMs = result.ElapsedMs,
            verdict = Report.Verdict(null, loadBefore, loadAfter),
            samples = new
            {
                edits = Summary(result.EditMs),
                staleAttempts = result.StaleAttempts,
                staleRejected = result.StaleRejected,
                unexpectedErrors = result.UnexpectedErrors,
                readerQueries = Summary(result.ReaderMs),
                readerErrors = result.ReaderErrors,
            },
            load = new { before = loadBefore, after = loadAfter, cores = Environment.ProcessorCount, invalidAbove = Environment.ProcessorCount * Report.InvalidLoadPerCore },
            exe,
            machine,
            git,
        });
        break;
    }

    default:
        Console.Error.WriteLine($"unknown command '{command}'");
        return 2;
}

return 0;

// Starts one typing run: the app types <keys> keystrokes into <file> and exits. Samples are the GERRIS_INPUT_MS lines.
static async Task<TypingRun> RunTypingAsync(string exe, string[] exeArgs, string workspace, string file, string dataDirectory, int keys)
{
    var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in exeArgs)
    {
        psi.ArgumentList.Add(arg);
    }

    psi.ArgumentList.Add(workspace);
    psi.Environment["GERRIS_DATA_DIRECTORY"] = dataDirectory;
    psi.Environment["GERRIS_BENCH_INPUT"] = keys.ToString(CultureInfo.InvariantCulture);
    psi.Environment["GERRIS_BENCH_INPUT_FILE"] = file;

    var milliseconds = new List<double>();
    var done = false;
    var error = (string?)null;
    using var process = new Process { StartInfo = psi };
    process.OutputDataReceived += (_, e) =>
    {
        if (e.Data is not { } line)
        {
            return;
        }

        if (line.StartsWith("GERRIS_INPUT_MS ", StringComparison.Ordinal))
        {
            milliseconds.Add(double.Parse(line["GERRIS_INPUT_MS ".Length..], CultureInfo.InvariantCulture));
        }
        else if (line.StartsWith("GERRIS_INPUT_DONE", StringComparison.Ordinal))
        {
            done = true;
        }
        else if (line.StartsWith("GERRIS_INPUT_ERROR", StringComparison.Ordinal))
        {
            error = line;
        }
    };
    process.Start();
    process.BeginOutputReadLine();
    var stderr = process.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    try
    {
        await process.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException)
    {
        process.Kill(entireProcessTree: true);
        error ??= "timed out after 5 minutes";
    }

    var exitCode = process.HasExited ? process.ExitCode : -1;
    _ = await stderr;
    return new TypingRun(milliseconds, done, exitCode, error);
}

// A verdict input: null when the scenario has no target at all, so the verdict reads "no-target".
static bool? Judge(bool meets, bool noTarget) => noTarget ? null : meets;

static object Summary(IReadOnlyList<double> values) => new { count = values.Count, median = Stats.Median(values), p95 = Stats.P95(values) };

static int IntOption(Dictionary<string, string> options, string key, int fallback) =>
    options.TryGetValue(key, out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;

static double? DoubleOption(Dictionary<string, string> options, string key) =>
    options.TryGetValue(key, out var value) ? double.Parse(value, CultureInfo.InvariantCulture) : null;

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

public sealed record LaunchResult(
    double StartMs,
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
    /// <summary>The line the product prints once the first frame with content is composed (see App.axaml.cs).</summary>
    public const string Marker = "GERRIS_FIRST_FRAME";

    /// <summary>
    /// Starts the app with a fresh data directory, waits for the marker, settles, and samples its process tree. The start
    /// time is the wall time from process start to the marker line as read by this harness. A seed session is copied into
    /// the fresh data directory as session.json, so the app restores it at start.
    /// </summary>
    public static async Task<LaunchResult> LaunchAsync(string exe, string[] args, string dataDirectory, int settleMs, int idleWindowMs, int timeoutMs = 60_000, string? seedSession = null)
    {
        if (Directory.Exists(dataDirectory))
        {
            Directory.Delete(dataDirectory, recursive: true);
        }

        if (seedSession is not null)
        {
            Directory.CreateDirectory(dataDirectory);
            File.Copy(seedSession, Path.Combine(dataDirectory, "session.json"));
        }

        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["GERRIS_DATA_DIRECTORY"] = dataDirectory;
        psi.Environment["GERRIS_FIRST_FRAME"] = "1";

        var markerSeen = new TaskCompletionSource<(TimeSpan Elapsed, string Line)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new Queue<string>();
        var stopwatch = new Stopwatch();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && line.StartsWith(Marker, StringComparison.Ordinal))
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

                throw new InvalidOperationException($"Marker '{Marker}' not seen (exited={process.HasExited}). stderr tail:\n{tail}");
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
            return new LaunchResult(elapsed.TotalMilliseconds, line, root, tree, treeCpu, rootCpu);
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
}
