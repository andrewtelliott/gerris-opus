using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Gerris.Bench;

/// <summary>
/// What every scenario writes beside its numbers: machine, git and build facts, the load average around the run, sample
/// counts and the verdict. Verdicts are <c>pass</c>, <c>fail</c>, <c>invalid</c> (the machine was too busy to judge) or
/// <c>no-target</c>. Only the Gerris process tree is measured; external providers are never part of these numbers.
/// </summary>
public static class Report
{
    /// <summary>A run is <c>invalid</c> when the 1-minute load average exceeds this many runnable tasks per logical core.</summary>
    public const double InvalidLoadPerCore = 0.25;

    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern int getloadavg([Out] double[] loadavg, int count);

    /// <summary>The 1-minute load average, or NaN when the system does not report one.</summary>
    public static double Load1()
    {
        var load = new double[1];
        return getloadavg(load, 1) == 1 ? load[0] : double.NaN;
    }

    /// <summary>The verdict for a run: <c>invalid</c> when the load was above the limit at either end of it, or unknown.</summary>
    public static string Verdict(bool? meetsTargets, double loadBefore, double loadAfter)
    {
        if (meetsTargets is null)
        {
            return "no-target";
        }

        var limit = Environment.ProcessorCount * InvalidLoadPerCore;
        if (double.IsNaN(loadBefore) || double.IsNaN(loadAfter) || Math.Max(loadBefore, loadAfter) > limit)
        {
            return "invalid";
        }

        return meetsTargets.Value ? "pass" : "fail";
    }

    /// <summary>Host and build facts that change the numbers.</summary>
    public static object Machine() => new
    {
        os = RuntimeInformation.OSDescription,
        arch = RuntimeInformation.ProcessArchitecture.ToString(),
        cores = Environment.ProcessorCount,
        cpu = Run("sysctl", "-n", "machdep.cpu.brand_string"),
        memoryBytes = Run("sysctl", "-n", "hw.memsize"),
        runtime = RuntimeInformation.FrameworkDescription,
        rid = RuntimeInformation.RuntimeIdentifier,
        configuration = BuildConfiguration,
    };

    /// <summary>The commit the binaries were built from, and whether the worktree had changes outside it.</summary>
    public static object Git()
    {
        var commit = Run("git", "rev-parse", "--short", "HEAD");
        var dirty = Run("git", "status", "--porcelain") != string.Empty;
        return new { commit, dirty };
    }

    /// <summary>Writes the JSON document to <paramref name="path"/>; nothing is written when no path was given.</summary>
    public static void WriteJson(string? path, object payload)
    {
        if (path is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string BuildConfiguration =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    /// <summary>Standard output of a tool, trimmed; "unknown" when it cannot run. Called outside measured windows only.</summary>
    private static string Run(string tool, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return "unknown";
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : "unknown";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "unknown";
        }
    }
}
