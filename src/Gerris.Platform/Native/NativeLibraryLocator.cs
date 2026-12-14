using System.Runtime.InteropServices;
using Gerris.Core.Results;

namespace Gerris.Platform.Native;

/// <summary>A runtime identifier split into its OS family and CPU architecture (e.g. osx-arm64, win-x64).</summary>
public sealed record RuntimeTarget(string Rid, string Os, Architecture Architecture)
{
    public static RuntimeTarget Current { get; } = Parse(RuntimeInformation.RuntimeIdentifier);

    public static RuntimeTarget Parse(string rid)
    {
        var dash = rid.LastIndexOf('-');
        if (dash <= 0)
        {
            throw new ArgumentException($"'{rid}' is not an <os>-<arch> runtime identifier.", nameof(rid));
        }

        var architecture = rid[(dash + 1)..] switch
        {
            "x64" => Architecture.X64,
            "arm64" => Architecture.Arm64,
            "x86" => Architecture.X86,
            "arm" => Architecture.Arm,
            var other => throw new ArgumentException($"Unsupported architecture '{other}' in '{rid}'.", nameof(rid)),
        };
        return new RuntimeTarget(rid, rid[..dash], architecture);
    }

    /// <summary>Platform file name of a native library: lib{n}.dylib, {n}.dll or lib{n}.so.</summary>
    public string FileName(string libraryName) => Os switch
    {
        "osx" => $"lib{libraryName}.dylib",
        "win" => $"{libraryName}.dll",
        _ => $"lib{libraryName}.so",
    };

    public BinaryFormat ExpectedFormat => Os switch
    {
        "osx" => BinaryFormat.MachO,
        "win" => BinaryFormat.PortableExecutable,
        _ => BinaryFormat.Elf,
    };
}

/// <summary>
/// Finds the native library that matches a runtime target, probing <c>runtimes/{rid}/native/</c> and then each probe
/// directory itself. Candidates are verified by header: a binary for another OS or CPU is reported with an actionable
/// error instead of failing later inside the loader (this machine has no Rosetta, so an x64 dylib cannot load).
/// </summary>
public sealed class NativeLibraryLocator(IReadOnlyList<string> probeDirectories)
{
    public static NativeLibraryLocator ForApplication { get; } = new([AppContext.BaseDirectory]);

    public OperationResult<string> Resolve(string libraryName, RuntimeTarget? target = null)
    {
        target ??= RuntimeTarget.Current;
        var fileName = target.FileName(libraryName);
        var probed = new List<string>();
        var rejected = new List<string>();
        foreach (var directory in probeDirectories)
        {
            foreach (var candidate in new[] { Path.Combine(directory, "runtimes", target.Rid, "native", fileName), Path.Combine(directory, fileName) })
            {
                probed.Add(candidate);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var info = NativeBinary.Inspect(candidate);
                if (info.Format == target.ExpectedFormat && info.Architectures.Contains(target.Architecture))
                {
                    return OperationResult.Success(candidate);
                }

                rejected.Add(info.Format == BinaryFormat.Unknown
                    ? $"'{candidate}' is not a recognized native binary"
                    : $"'{candidate}' is a {info.Format} binary for {Describe(info.Architectures)}, but {target.Rid} needs {target.ExpectedFormat} for {target.Architecture}");
            }
        }

        return rejected.Count > 0
            ? OperationResult<string>.Failure(ErrorCodes.Unsupported,
                $"No compatible '{fileName}' for {target.Rid}: {string.Join("; ", rejected)}. Install a {target.Architecture} build of '{libraryName}'.")
            : OperationResult<string>.Failure(ErrorCodes.NotFound,
                $"'{fileName}' for {target.Rid} was not found. Probed: {string.Join(", ", probed)}.");
    }

    private static string Describe(IReadOnlyList<Architecture> architectures) =>
        architectures.Count == 0 ? "an unknown CPU" : string.Join("+", architectures);
}
