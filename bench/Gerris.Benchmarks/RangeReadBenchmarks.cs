using BenchmarkDotNet.Attributes;
using Gerris.Core.Text;

namespace Gerris.Benchmarks;

/// <summary>G-037: allocation of range reads must track the slice size, not the document size.</summary>
[MemoryDiagnoser]
public class RangeReadBenchmarks
{
    private TextSnapshot _snapshot = null!;

    [Params(1_048_576, 104_857_600)]
    public int DocumentBytes { get; set; }

    [Params(16, 4096, 262_144)]
    public int SliceChars { get; set; }

    [GlobalSetup]
    public void Setup() => _snapshot = TextBuffer.FromText(SourceText.Create(DocumentBytes)).Snapshot;

    [Benchmark(Description = "GetText(middle, slice)")]
    public int GetText() => _snapshot.GetText(_snapshot.Length / 2, SliceChars).Length;

    [Benchmark(Description = "EnumerateSegments(middle, slice)")]
    public int Segments()
    {
        var total = 0;
        foreach (var segment in _snapshot.EnumerateSegments(_snapshot.Length / 2, SliceChars))
        {
            total += segment.Length;
        }

        return total;
    }
}
