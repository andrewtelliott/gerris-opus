using System.Globalization;
using System.Text.Json;

namespace Gerris.Bench;

/// <summary>
/// Compares two result documents written by <c>launch</c>, <c>idle</c> or <c>typing</c> (see <see cref="Report"/>).
/// A pair is compared only when scenario, command, machine, runtime and build kind all match and neither run is
/// <c>invalid</c>; otherwise the result is "not comparable" and exits 2. A metric regresses when it grows beyond
/// max(relative × baseline, absolute floor). A metric missing from either document is a failure, never skipped.
/// Budget misses (candidate above its own target) are always printed and do not change the exit code.
/// </summary>
public static class Compare
{
    /// <summary>Exit code: every metric within tolerance.</summary>
    public const int Ok = 0;

    /// <summary>Exit code: at least one metric regressed or is missing.</summary>
    public const int Regression = 1;

    /// <summary>Exit code: the runs cannot be compared, or a document could not be read.</summary>
    public const int NotComparable = 2;

    /// <summary>Growth allowed before a metric counts as regressed: the larger of a fraction of the baseline and an absolute floor.</summary>
    public sealed record Tolerance(double Relative, double AbsoluteFloor);

    private static readonly Tolerance Milliseconds = new(0.10, 1.0);
    private static readonly Tolerance Keystroke = new(0.10, 0.5);
    private static readonly Tolerance Mebibytes = new(0.05, 2.0);
    private static readonly Tolerance CpuPercent = new(0.25, 0.1);

    /// <summary>Fields that must match exactly; a missing field also refuses the comparison.</summary>
    private static readonly string[] IdentityFields =
    [
        "scenario", "command", "machine.os", "machine.arch", "machine.cores", "machine.cpu", "machine.memoryBytes",
        "machine.runtime", "machine.rid", "machine.configuration",
    ];

    private static readonly Dictionary<string, (string Path, Tolerance Tolerance)[]> Metrics = new(StringComparer.Ordinal)
    {
        ["launch"] =
        [
            ("samples.firstFrameMs.median", Milliseconds),
            ("samples.firstFrameMs.p95", Milliseconds),
            ("samples.footprintMiB.median", Mebibytes),
            ("samples.rssMiB.median", Mebibytes),
            ("samples.treeFootprintMiB.median", Mebibytes),
        ],
        ["idle"] =
        [
            ("samples.treeCpuPercent", CpuPercent),
            ("samples.rootCpuPercent", CpuPercent),
        ],
        ["typing"] =
        [
            ("samples.keystrokeMs.median", Keystroke),
            ("samples.keystrokeMs.p95", Keystroke),
        ],
    };

    /// <summary>Budget checks: the candidate's metric against the target recorded in the same document.</summary>
    private static readonly Dictionary<string, (string Metric, string Target)[]> Budgets = new(StringComparer.Ordinal)
    {
        ["launch"] =
        [
            ("samples.firstFrameMs.median", "target.firstFrameMs"),
            ("samples.firstFrameMs.p95", "target.firstFrameMs"),
            ("samples.footprintMiB.median", "target.footprintMiB"),
        ],
        ["idle"] = [("samples.treeCpuPercent", "target.cpuPercentOfOneCore")],
        ["typing"] = [("samples.keystrokeMs.p95", "target.keystrokeP95Ms")],
    };

    /// <summary>Runs the comparison, writing the report to <paramref name="output"/>, and returns the exit code.</summary>
    public static int Run(string baselinePath, string candidatePath, TextWriter output)
    {
        using var baseline = Read(baselinePath, output);
        using var candidate = Read(candidatePath, output);
        if (baseline is null || candidate is null)
        {
            return NotComparable;
        }

        var refusal = Refusal(baseline.RootElement, candidate.RootElement);
        if (refusal is not null)
        {
            output.WriteLine($"not comparable: {refusal}");
            return NotComparable;
        }

        var root = baseline.RootElement;
        var command = Text(root, "command")!;
        if (!Metrics.TryGetValue(command, out var rules))
        {
            output.WriteLine($"not comparable: unknown command '{command}'");
            return NotComparable;
        }

        output.WriteLine($"scenario {Text(root, "scenario")} ({command}) on {Text(root, "machine.cpu")}, {Text(root, "machine.runtime")}, {Text(root, "machine.configuration")}");
        output.WriteLine("| metric | baseline | candidate | delta | allowed | result |");
        output.WriteLine("|---|---:|---:|---:|---:|---|");

        var regressions = 0;
        foreach (var (path, tolerance) in rules)
        {
            var before = Number(root, path);
            var after = Number(candidate.RootElement, path);
            if (before is null || after is null)
            {
                output.WriteLine($"| {path} | {Show(before)} | {Show(after)} | - | - | MISSING (fail) |");
                regressions++;
                continue;
            }

            var delta = after.Value - before.Value;
            var allowed = Math.Max(tolerance.Relative * Math.Abs(before.Value), tolerance.AbsoluteFloor);
            var result = Math.Abs(delta) <= allowed ? "noise" : delta > 0 ? "REGRESSION" : "improvement";
            if (result == "REGRESSION")
            {
                regressions++;
            }

            output.WriteLine($"| {path} | {Show(before)} | {Show(after)} | {delta:+0.###;-0.###;0} | {allowed:0.###} | {result} |");
        }

        foreach (var (metric, target) in Budgets[command])
        {
            var value = Number(candidate.RootElement, metric);
            var limit = Number(candidate.RootElement, target);
            if (value is not null && limit is not null && value.Value > limit.Value)
            {
                output.WriteLine($"BUDGET MISS {metric} = {Show(value)} > {target} {Show(limit)}");
            }
        }

        output.WriteLine(regressions == 0 ? "result: no regression" : $"result: {regressions} regressed or missing metric(s)");
        return regressions == 0 ? Ok : Regression;
    }

    /// <summary>The first reason the two documents are not comparable, or null when they are.</summary>
    private static string? Refusal(JsonElement baseline, JsonElement candidate)
    {
        foreach (var field in IdentityFields)
        {
            var before = Text(baseline, field);
            var after = Text(candidate, field);
            if (before is null || after is null)
            {
                return $"{field} is missing from one of the runs";
            }

            if (before != after)
            {
                return $"{field} differs ('{before}' vs '{after}')";
            }
        }

        var configuration = Text(baseline, "machine.configuration");
        if (configuration != "Release")
        {
            return $"build kind is '{configuration}', only Release runs are compared";
        }

        foreach (var verdict in new[] { Text(baseline, "verdict"), Text(candidate, "verdict") })
        {
            if (verdict is null)
            {
                return "verdict is missing from one of the runs";
            }

            if (verdict == "invalid")
            {
                return "an invalid run (machine busy at start or end) cannot be compared";
            }
        }

        return null;
    }

    private static JsonDocument? Read(string path, TextWriter output)
    {
        try
        {
            return JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            output.WriteLine($"not comparable: cannot read '{path}': {exception.Message}");
            return null;
        }
    }

    private static JsonElement? Find(JsonElement root, string path)
    {
        var current = root;
        foreach (var part in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }

        return current;
    }

    private static double? Number(JsonElement root, string path) =>
        Find(root, path) is { ValueKind: JsonValueKind.Number } element ? element.GetDouble() : null;

    private static string? Text(JsonElement root, string path) =>
        Find(root, path) is { } element ? element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText() : null;

    private static string Show(double? value) => value is null ? "missing" : value.Value.ToString("0.###", CultureInfo.InvariantCulture);
}
