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
/// trimmed first. A pure insertion or deletion needs no search. Otherwise the middle is compared with Myers' algorithm,
/// which costs O((N+M)·D) for D edits; when D exceeds <see cref="MaxEdits"/> the middle is reported as all removed
/// lines followed by all added lines. That script is valid but not minimal. Applying it to the old text always yields
/// the new text.
/// </summary>
public static class LineDiff
{
    /// <summary>Largest combined length, in UTF-16 code units, of the two texts being compared.</summary>
    public const int MaxChars = 8 * 1024 * 1024;

    /// <summary>Most edits the search explores before it falls back to replacing the whole middle block.</summary>
    public const int MaxEdits = 512;

    /// <summary>
    /// The changed lines that turn <paramref name="before"/> into <paramref name="after"/>. Fails with
    /// <c>limit_exceeded</c> only when the texts are longer than <see cref="MaxChars"/> together.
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

        var n = a.Count - prefix - suffix;
        var m = b.Count - prefix - suffix;
        var changes = new List<DiffLine>();
        if (n == 0 || m == 0 || !Myers(a, prefix, n, b, prefix, m, changes))
        {
            AppendRun(a, prefix, n, DiffKind.Removed, changes);
            AppendRun(b, prefix, m, DiffKind.Added, changes);
        }

        return OperationResult.Success<IReadOnlyList<DiffLine>>(changes);
    }

    // Finds the shortest edit script of a[aOff..aOff+n) against b[bOff..bOff+m) and appends its changes to `output`
    // in document order. Returns false, appending nothing, when no script with at most MaxEdits edits exists.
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

        var script = new List<DiffLine>(found);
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
                script.Add(new DiffLine(DiffKind.Added, bOff + py, b[bOff + py - 1]));
                py--;
            }
            else
            {
                script.Add(new DiffLine(DiffKind.Removed, aOff + px, a[aOff + px - 1]));
                px--;
            }
        }

        script.Reverse();
        output.AddRange(script);
        return true;
    }

    // Appends lines[offset..offset+count) as changes of one kind, numbered within their own text.
    private static void AppendRun(List<string> lines, int offset, int count, DiffKind kind, List<DiffLine> output)
    {
        for (var i = 0; i < count; i++)
        {
            output.Add(new DiffLine(kind, offset + i + 1, lines[offset + i]));
        }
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
