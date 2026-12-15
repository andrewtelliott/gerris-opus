using System.Globalization;
using System.Text;
using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>One side (index or working tree) of a status entry: the letters of porcelain's XY field.</summary>
public enum GitFileState
{
    Unmodified,
    Modified,
    TypeChanged,
    Added,
    Deleted,
    Renamed,
    Copied,
    Unmerged,
}

public enum GitStatusEntryKind
{
    /// <summary>Tracked entry changed in the index and/or the working tree (porcelain record <c>1</c>).</summary>
    Changed,

    /// <summary>Renamed or copied entry (record <c>2</c>); <see cref="GitStatusEntry.OriginalPath"/> is set.</summary>
    RenamedOrCopied,

    /// <summary>Merge conflict (record <c>u</c>).</summary>
    Unmerged,
    Untracked,
    Ignored,
}

/// <summary>
/// One path reported by <c>git status</c>. Paths are relative to the repository root with '/' separators, exactly as
/// Git stores them. For <see cref="GitStatusEntryKind.Unmerged"/> entries <see cref="Index"/> is our side and
/// <see cref="Worktree"/> is their side of the conflict (e.g. both <see cref="GitFileState.Unmerged"/> = both
/// modified, <see cref="GitFileState.Deleted"/>/<see cref="GitFileState.Unmerged"/> = deleted by us).
/// </summary>
public sealed record GitStatusEntry(
    GitStatusEntryKind Kind,
    string Path,
    GitFileState Index = GitFileState.Unmodified,
    GitFileState Worktree = GitFileState.Unmodified,
    string? OriginalPath = null,
    int? Similarity = null)
{
    /// <summary>The index differs from HEAD for this path (it would be part of the next commit).</summary>
    public bool IsStaged => Kind is GitStatusEntryKind.Changed or GitStatusEntryKind.RenamedOrCopied && Index != GitFileState.Unmodified;

    /// <summary>The working tree differs from the index for this tracked path.</summary>
    public bool IsUnstaged => Kind is GitStatusEntryKind.Changed or GitStatusEntryKind.RenamedOrCopied && Worktree != GitFileState.Unmodified;
}

/// <summary>
/// Branch headers of a status run. <see cref="Oid"/> is null before the first commit, <see cref="Head"/> is null on a
/// detached HEAD, and <see cref="Ahead"/>/<see cref="Behind"/> are null when there is no upstream or it is gone.
/// </summary>
public sealed record GitBranchStatus(string? Oid, string? Head, string? Upstream, int? Ahead, int? Behind);

public sealed record GitStatus(GitBranchStatus Branch, IReadOnlyList<GitStatusEntry> Entries);

/// <summary>
/// Parses the output of <c>git status --porcelain=v2 -z --branch --untracked-files=all</c> (git-status(1), "Porcelain
/// Format Version 2"). With <c>-z</c> every record ends in NUL and paths are verbatim, so spaces and non-ASCII names
/// need no unquoting. Output that does not follow the format is a <c>provider_failure</c>, never an exception.
/// </summary>
public static class GitStatusParser
{
    /// <summary>The <c>git</c> arguments whose output <see cref="Parse(string)"/> understands.</summary>
    public static IReadOnlyList<string> StatusArguments { get; } = ["status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"];

    private const int MaxRecordPreview = 80;

    /// <summary>Decodes Git's raw output as UTF-8 and parses it.</summary>
    public static OperationResult<GitStatus> Parse(ReadOnlySpan<byte> utf8Output) => Parse(Encoding.UTF8.GetString(utf8Output));

    public static OperationResult<GitStatus> Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length > 0 && output[^1] != '\0')
        {
            return Malformed("unterminated_record", "the last record is not NUL-terminated", output[(output.LastIndexOf('\0') + 1)..]);
        }

        string? oid = null;
        string? head = null;
        string? upstream = null;
        int? ahead = null;
        int? behind = null;
        var entries = new List<GitStatusEntry>();
        var records = output.Split('\0');

        // The final element is the empty remainder after the terminating NUL.
        for (var i = 0; i < records.Length - 1; i++)
        {
            var record = records[i];
            if (record.Length < 3 || record[1] != ' ')
            {
                return Malformed("unknown_record", "unrecognised record", record);
            }

            switch (record[0])
            {
                case '#':
                    var header = record.AsSpan(2);
                    var space = header.IndexOf(' ');
                    var name = space < 0 ? header : header[..space];
                    var value = space < 0 ? default : header[(space + 1)..];
                    switch (name)
                    {
                        case "branch.oid":
                            oid = value is "(initial)" ? null : value.ToString();
                            break;
                        case "branch.head":
                            head = value is "(detached)" ? null : value.ToString();
                            break;
                        case "branch.upstream":
                            upstream = value.ToString();
                            break;
                        case "branch.ab":
                            var separator = value.IndexOf(' ');
                            if (separator < 0
                                || !TryParseCount(value[..separator], '+', out var aheadCount)
                                || !TryParseCount(value[(separator + 1)..], '-', out var behindCount))
                            {
                                return Malformed("invalid_header", "invalid branch.ab header", record);
                            }

                            ahead = aheadCount;
                            behind = behindCount;
                            break;
                        default:
                            // The format requires parsers to ignore headers they do not recognise.
                            break;
                    }

                    break;

                case '1':
                {
                    // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
                    var fields = record.Split(' ', 9);
                    if (fields.Length != 9 || fields[8].Length == 0 || !TryParseStates(fields[1], out var index, out var worktree))
                    {
                        return Malformed("invalid_entry", "invalid changed entry", record);
                    }

                    entries.Add(new GitStatusEntry(GitStatusEntryKind.Changed, fields[8], index, worktree));
                    break;
                }

                case '2':
                {
                    // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path> NUL <origPath>
                    var fields = record.Split(' ', 10);
                    if (fields.Length != 10
                        || fields[9].Length == 0
                        || !TryParseStates(fields[1], out var index, out var worktree)
                        || fields[8].Length < 2
                        || fields[8][0] is not ('R' or 'C')
                        || !TryParseNumber(fields[8].AsSpan(1), out var similarity)
                        || similarity > 100)
                    {
                        return Malformed("invalid_entry", "invalid renamed or copied entry", record);
                    }

                    // records[^1] is the remainder after the last NUL, never an original path.
                    if (i + 2 >= records.Length || records[i + 1].Length == 0)
                    {
                        return Malformed("missing_original_path", "renamed or copied entry has no original path", record);
                    }

                    entries.Add(new GitStatusEntry(GitStatusEntryKind.RenamedOrCopied, fields[9], index, worktree, records[++i], similarity));
                    break;
                }

                case 'u':
                {
                    // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
                    var fields = record.Split(' ', 11);
                    if (fields.Length != 11 || fields[10].Length == 0 || !TryParseStates(fields[1], out var ours, out var theirs))
                    {
                        return Malformed("invalid_entry", "invalid unmerged entry", record);
                    }

                    entries.Add(new GitStatusEntry(GitStatusEntryKind.Unmerged, fields[10], ours, theirs));
                    break;
                }

                case '?':
                    entries.Add(new GitStatusEntry(GitStatusEntryKind.Untracked, record[2..]));
                    break;

                case '!':
                    entries.Add(new GitStatusEntry(GitStatusEntryKind.Ignored, record[2..]));
                    break;

                default:
                    return Malformed("unknown_record", "unrecognised record", record);
            }
        }

        return OperationResult.Success(new GitStatus(new GitBranchStatus(oid, head, upstream, ahead, behind), entries));
    }

    private static bool TryParseStates(string xy, out GitFileState index, out GitFileState worktree)
    {
        index = worktree = GitFileState.Unmodified;
        return xy.Length == 2 && TryParseState(xy[0], out index) && TryParseState(xy[1], out worktree);
    }

    private static bool TryParseState(char letter, out GitFileState state)
    {
        GitFileState? parsed = letter switch
        {
            '.' => GitFileState.Unmodified,
            'M' => GitFileState.Modified,
            'T' => GitFileState.TypeChanged,
            'A' => GitFileState.Added,
            'D' => GitFileState.Deleted,
            'R' => GitFileState.Renamed,
            'C' => GitFileState.Copied,
            'U' => GitFileState.Unmerged,
            _ => null,
        };
        state = parsed.GetValueOrDefault();
        return parsed.HasValue;
    }

    private static bool TryParseCount(ReadOnlySpan<char> text, char sign, out int count)
    {
        count = 0;
        return text.Length > 1 && text[0] == sign && TryParseNumber(text[1..], out count);
    }

    private static bool TryParseNumber(ReadOnlySpan<char> digits, out int number) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static OperationResult<GitStatus> Malformed(string reason, string problem, string record)
    {
        var preview = record.Length > MaxRecordPreview ? record[..MaxRecordPreview] + "…" : record;
        return OperationResult<GitStatus>.Failure(
            ErrorCodes.ProviderFailure,
            $"Git status output could not be parsed: {problem}.",
            new Dictionary<string, string> { ["reason"] = reason, ["record"] = preview });
    }
}
