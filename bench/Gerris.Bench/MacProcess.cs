using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Gerris.Bench;

/// <summary>Per-process resource sample from proc_pid_rusage (RUSAGE_INFO_V4).</summary>
public readonly record struct ProcessSample(int Pid, string Name, ulong PhysFootprintBytes, ulong ResidentBytes, ulong LifetimeMaxFootprintBytes, double CpuSeconds);

/// <summary>macOS process inspection. phys_footprint is the value Activity Monitor shows as "Memory".</summary>
public static class MacProcess
{
    private const int RusageInfoV4 = 4;

    // rusage_info_v4: 16-byte uuid then uint64 fields; indices below are in ulong units.
    private const int UserTimeIndex = 2;
    private const int SystemTimeIndex = 3;
    private const int ResidentIndex = 8;
    private const int PhysFootprintIndex = 9;
    private const int LifetimeMaxFootprintIndex = 30;

    [DllImport("/usr/lib/libproc.dylib")]
    private static extern int proc_pid_rusage(int pid, int flavor, [Out] ulong[] buffer);

    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern int mach_timebase_info(out MachTimebase info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MachTimebase
    {
        public uint Numer;
        public uint Denom;
    }

    private static readonly double TicksToSeconds = ComputeTicksToSeconds();

    private static double ComputeTicksToSeconds()
    {
        mach_timebase_info(out var timebase);
        return timebase.Numer / (double)timebase.Denom / 1e9;
    }

    public static ProcessSample? Sample(int pid)
    {
        var buffer = new ulong[48];
        if (proc_pid_rusage(pid, RusageInfoV4, buffer) != 0)
        {
            return null;
        }

        string name;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }

        var cpu = (buffer[UserTimeIndex] + buffer[SystemTimeIndex]) * TicksToSeconds;
        return new ProcessSample(pid, name, buffer[PhysFootprintIndex], buffer[ResidentIndex], buffer[LifetimeMaxFootprintIndex], cpu);
    }

    /// <summary>The process and all live descendants (pgrep -P recursion).</summary>
    public static List<ProcessSample> SampleTree(int rootPid)
    {
        var samples = new List<ProcessSample>();
        var pending = new Queue<int>([rootPid]);
        while (pending.Count > 0)
        {
            var pid = pending.Dequeue();
            if (Sample(pid) is { } sample)
            {
                samples.Add(sample);
            }

            foreach (var child in Children(pid))
            {
                pending.Enqueue(child);
            }
        }

        return samples;
    }

    public static IEnumerable<int> Children(int pid)
    {
        var psi = new ProcessStartInfo("/usr/bin/pgrep") { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-P");
        psi.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var pgrep = Process.Start(psi)!;
        var output = pgrep.StandardOutput.ReadToEnd();
        pgrep.WaitForExit();
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
    }
}
