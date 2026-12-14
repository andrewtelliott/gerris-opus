using Gerris.Core.Text;

namespace Gerris.Core.Documents;

public enum NewlineKind
{
    Lf,
    CrLf,
    Cr,
}

/// <summary>On-disk text encoding of a document; preserved on save.</summary>
public enum TextEncodingKind
{
    Utf8,
    Utf8Bom,
    Utf16LittleEndian,
    Utf16BigEndian,
}

/// <summary>Line terminator counts of a text, with the terminator new lines should use.</summary>
public sealed record NewlineStats(int Lf, int CrLf, int Cr)
{
    public int Total => Lf + CrLf + Cr;

    public bool IsMixed => (Lf > 0 ? 1 : 0) + (CrLf > 0 ? 1 : 0) + (Cr > 0 ? 1 : 0) > 1;

    /// <summary>The most frequent terminator; <paramref name="fallback"/> when there is none or a tie for first place.</summary>
    public NewlineKind Dominant(NewlineKind fallback)
    {
        var max = Math.Max(Lf, Math.Max(CrLf, Cr));
        if (max == 0)
        {
            return fallback;
        }

        var leaders = new List<NewlineKind>(3);
        if (Lf == max)
        {
            leaders.Add(NewlineKind.Lf);
        }

        if (CrLf == max)
        {
            leaders.Add(NewlineKind.CrLf);
        }

        if (Cr == max)
        {
            leaders.Add(NewlineKind.Cr);
        }

        return leaders.Count == 1 ? leaders[0] : leaders.Contains(fallback) ? fallback : leaders[0];
    }

    /// <summary>Counts terminators by scanning the snapshot's chunks (vectorized search, no full-text copy).</summary>
    public static NewlineStats Count(TextSnapshot snapshot)
    {
        int lf = 0, crlf = 0, cr = 0;
        var pendingCr = false;
        foreach (var segment in snapshot.EnumerateSegments(0, snapshot.Length))
        {
            var span = segment.Span;
            var index = 0;
            if (pendingCr && span.Length > 0)
            {
                if (span[0] == '\n')
                {
                    crlf++;
                    index = 1;
                }
                else
                {
                    cr++;
                }

                pendingCr = false;
            }

            while (index < span.Length)
            {
                var found = span[index..].IndexOfAny('\r', '\n');
                if (found < 0)
                {
                    break;
                }

                var at = index + found;
                if (span[at] == '\n')
                {
                    lf++;
                    index = at + 1;
                }
                else if (at + 1 < span.Length)
                {
                    if (span[at + 1] == '\n')
                    {
                        crlf++;
                        index = at + 2;
                    }
                    else
                    {
                        cr++;
                        index = at + 1;
                    }
                }
                else
                {
                    pendingCr = true;
                    index = at + 1;
                }
            }
        }

        return new NewlineStats(lf, crlf, cr + (pendingCr ? 1 : 0));
    }
}

/// <summary>How a document is stored on disk and which terminator it inserts. Preserved by save.</summary>
public sealed record DocumentFormat(TextEncodingKind Encoding, NewlineKind Newline)
{
    /// <summary>Terminator for new documents and for documents without any line break.</summary>
    public static NewlineKind DefaultNewline => OperatingSystem.IsWindows() ? NewlineKind.CrLf : NewlineKind.Lf;

    public static DocumentFormat Default { get; } = new(TextEncodingKind.Utf8, DefaultNewline);

    public string NewlineText => Newline switch
    {
        NewlineKind.CrLf => "\r\n",
        NewlineKind.Cr => "\r",
        _ => "\n",
    };
}
