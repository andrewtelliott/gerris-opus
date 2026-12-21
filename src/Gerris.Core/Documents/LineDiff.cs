using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>Whether a changed line exists only in the old text (<see cref="Removed"/>) or only in the new (<see cref="Added"/>).</summary>
public enum DiffKind
{
    Added,
    Removed,
}

/// <summary>
/// One changed line. <see cref="Line"/> is 1-based in the text the line belongs to: the old text for a removed line,
/// the new text for an added one.
/// </summary>
public sealed record DiffLine(DiffKind Kind, int Line, string Text);

/// <summary>
/// Line diff of two texts. Only changed lines are returned, in document order. Common leading and trailing lines are
/// trimmed first; the middle is compared with Myers' algorithm, which costs O((N+M)·D) for D edits. Work is bounded by
/// <see cref="MaxEdits"/> and <see cref="MaxChars"/>, so an arbitrary pair of texts cannot make a request expensive.
/// </summary>
public static class LineDiff
{
    /// <summary>Largest combined length, in UTF-16 code units, of the two texts being compared.</summary>
    public const int MaxChars = 8 * 1024 * 1024;

    /// <summary>Most changed lines (removed plus added) the diff may find before it gives up with <c>limit_exceeded</c>.</summary>
    public const int MaxEdits = 512;

    /// <summary>
    /// The changed lines that turn <paramref name="before"/> into <paramref name="after"/>. Fails with
    /// <c>limit_exceeded</c> when the texts are longer than <see cref="MaxChars"/> or differ in more than
    /// <see cref="MaxEdits"/> lines.
    /// </summary>
    public static OperationResult<IReadOnlyList<DiffLine>> Compare(string before, string after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if ((long)before.Length + after.Length > MaxChars)
        {
            return OperationResult<IReadOnlyList<DiffLine>>.Failure(ErrorCodes.LimitExceeded, $"The texts together exceed {MaxChars} characters and cannot be diffed.");
        }

        var a = SplitLines(before);
        var b = SplitLines(after);
        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix])
        {
            suffix++;
        }

        var changes = new List<DiffLine>();
        if (!Myers(a, prefix, a.Count - prefix - suffix, b, prefix, b.Count - prefix - suffix, changes))
        {
            return OperationResult<IReadOnlyList<DiffLine>>.Failure(ErrorCodes.LimitExceeded, $"The texts differ in more than {MaxEdits} lines and cannot be diffed.");
        }

        return OperationResult.Success<IReadOnlyList<DiffLine>>(changes);
    }

    // Finds the shortest edit script of a[aOff..aOff+n) against b[bOff..bOff+m) and appends its changes to `output`
    // in reverse document order. Returns false when no script with at most MaxEdits edits exists.
    private static bool Myers(List<string> a, int aOff, int n, List<string> b, int bOff, int m, List<DiffLine> output)
    {
        var maxD = Math.Min(MaxEdits, n + m);
        var offset = maxD + 1;
        var v = new int[2 * maxD + 3];
        var trace = new List<int[]>(maxD + 1);
        var found = -1;
        for (var d = 0; d <= maxD && found < 0; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[aOff + x] == b[bOff + y])
                {
                    x++;
                    y++;
                }

                v[offset + k] = x;
                if (x >= n && y >= m)
                {
                    found = d;
                    break;
                }
            }

            trace.Add((int[])v.Clone());
        }

        if (found < 0)
        {
            return false;
        }

        var px = n;
        var py = m;
        for (var d = found; d > 0; d--)
        {
            var previous = trace[d - 1];
            var k = px - py;
            var prevK = k == -d || (k != d && previous[offset + k - 1] < previous[offset + k + 1]) ? k + 1 : k - 1;
            var prevX = previous[offset + prevK];
            var prevY = prevX - prevK;
            while (px > prevX && py > prevY)
            {
                px--;
                py--;
            }

            if (prevK == k + 1)
            {
                output.Add(new DiffLine(DiffKind.Added, bOff + py, b[bOff + py - 1]));
                py--;
            }
            else
            {
                output.Add(new DiffLine(DiffKind.Removed, aOff + px, a[aOff + px - 1]));
                px--;
            }
        }

        output.Reverse();
        return true;
    }

    // Lines without their terminators. A final terminator ends the last line rather than starting an empty one.
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>(text.Split('\n'));
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }
}
