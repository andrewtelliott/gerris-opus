using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Syntax.Injection;

/// <summary>
/// Maps ranges between a host document and the projection of its embedded segments: the projected text is the
/// segments' host texts concatenated in order. Segments are non-empty, sorted and disjoint (for example the
/// <see cref="EmbeddedRegion.Range"/> values of one grammar from <see cref="EmbeddedRegionFinder"/>).
/// <para>
/// A host range maps when one segment contains it entirely, an empty range included; the projected range is then the
/// same text. Anything else is unmapped: a position in a gap or past the last segment, a range that crosses a gap, or
/// one that crosses from one segment into the next, even where the two are adjacent. Projected ranges map back the
/// same way. Lookups are binary searches, so mapping costs O(log n) time and no allocation.
/// </para>
/// </summary>
public sealed class EmbeddedRangeMap
{
    private readonly TextRange[] _segments;

    /// <summary>The host offset at which each segment starts, for binary search.</summary>
    private readonly int[] _hostStarts;

    /// <summary>The projected offset at which each segment starts; <c>_projectedStarts[i]</c> plus the segment's length is the next one.</summary>
    private readonly int[] _projectedStarts;

    private EmbeddedRangeMap(TextRange[] segments, int[] hostStarts, int[] projectedStarts)
    {
        _segments = segments;
        _hostStarts = hostStarts;
        _projectedStarts = projectedStarts;
    }

    /// <summary>Total length of the projection, in UTF-16 code units.</summary>
    public int ProjectedLength { get; private init; }

    /// <summary>The segments in host order.</summary>
    public IReadOnlyList<TextRange> Segments => _segments;

    /// <summary>Builds the map; the segments must be non-empty, sorted and disjoint, otherwise <see cref="ErrorCodes.InvalidArgument"/>.</summary>
    public static OperationResult<EmbeddedRangeMap> Create(IReadOnlyList<TextRange> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var copy = new TextRange[segments.Count];
        var hostStarts = new int[segments.Count];
        var projectedStarts = new int[segments.Count];
        var projected = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.IsEmpty)
            {
                return OperationResult<EmbeddedRangeMap>.Failure(ErrorCodes.InvalidArgument, $"Segment {i} is empty.");
            }

            if (i > 0 && segment.Start < segments[i - 1].End)
            {
                return OperationResult<EmbeddedRangeMap>.Failure(ErrorCodes.InvalidArgument,
                    $"Segment {i} {segment} does not start after segment {i - 1} {segments[i - 1]}.");
            }

            copy[i] = segment;
            hostStarts[i] = segment.Start;
            projectedStarts[i] = projected;
            projected += segment.Length;
        }

        return OperationResult.Success(new EmbeddedRangeMap(copy, hostStarts, projectedStarts) { ProjectedLength = projected });
    }

    /// <summary>The projected range of a host range; false when no segment contains it.</summary>
    public bool TryToProjected(TextRange host, out TextRange projected)
    {
        var index = LastAtOrBefore(_hostStarts, host.Start);
        if (index < 0 || host.End > _segments[index].End)
        {
            projected = default;
            return false;
        }

        var offset = _projectedStarts[index] - _segments[index].Start;
        projected = TextRange.FromBounds(host.Start + offset, host.End + offset);
        return true;
    }

    /// <summary>The host range of a projected range; false when no segment contains it.</summary>
    public bool TryToHost(TextRange projected, out TextRange host)
    {
        var index = LastAtOrBefore(_projectedStarts, projected.Start);
        if (index < 0 || projected.End > _projectedStarts[index] + _segments[index].Length)
        {
            host = default;
            return false;
        }

        var offset = _segments[index].Start - _projectedStarts[index];
        host = TextRange.FromBounds(projected.Start + offset, projected.End + offset);
        return true;
    }

    /// <summary>The projected offset of a host offset; false when no segment contains it (see <see cref="TryToProjected(TextRange, out TextRange)"/>).</summary>
    public bool TryToProjected(int hostOffset, out int projected)
    {
        var mapped = TryToProjected(TextRange.Caret(hostOffset), out var range);
        projected = range.Start;
        return mapped;
    }

    /// <summary>The host offset of a projected offset; false when no segment contains it.</summary>
    public bool TryToHost(int projectedOffset, out int host)
    {
        var mapped = TryToHost(TextRange.Caret(projectedOffset), out var range);
        host = range.Start;
        return mapped;
    }

    /// <summary>Index of the last of the sorted <paramref name="starts"/> that is at most <paramref name="offset"/>, or -1.</summary>
    private static int LastAtOrBefore(int[] starts, int offset)
    {
        var low = 0;
        var high = starts.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (starts[middle] <= offset)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }
}
