using System.Globalization;
using System.Text;

namespace Gerris.Tools.Execution;

/// <summary>
/// Turns build output into <see cref="BuildDiagnostic"/>s, one line at a time. Input may arrive in chunks of any size:
/// a line split across chunks is joined before it is classified, and CR, LF and CRLF all end a line. Blank lines are
/// dropped. A line that no format matches is returned as <see cref="BuildDiagnosticSource.Unrecognized"/> with its text.
/// <para>
/// A problem printed more than once (for example MSBuild prints each error inline and again in its summary) is
/// returned once. Bounds: a line keeps its first <see cref="MaxLineLength"/> characters (an overlong line is returned
/// unrecognised, ending in "…"), and at most <see cref="MaxEntries"/> entries are returned in total; anything after that
/// is dropped and <see cref="Truncated"/> is set. Parsing never throws for any input text and uses no regular expressions.
/// </para>
/// </summary>
public sealed class BuildOutputParser
{
    /// <summary>Characters kept from one output line.</summary>
    public const int MaxLineLength = 4096;

    /// <summary>Entries returned in total, recognised and unrecognised together.</summary>
    public const int MaxEntries = 10_000;

    private const int MaxCodeLength = 32;

    private static readonly (string Prefix, BuildDiagnosticSeverity Severity)[] NpmPrefixes =
    [
        ("npm ERR! ", BuildDiagnosticSeverity.Error),
        ("npm error ", BuildDiagnosticSeverity.Error),
        ("npm WARN ", BuildDiagnosticSeverity.Warning),
        ("npm warn ", BuildDiagnosticSeverity.Warning),
    ];

    /// <summary>
    /// Separators that split a line into "position" and "severity and message". Longer candidates come first, so on the
    /// same index the compiler form wins over the MSBuild form.
    /// </summary>
    private static readonly Separator[] Separators =
    [
        new(": fatal error: ", BuildDiagnosticSeverity.Error, SeparatorForm.Compiler),
        new(": error: ", BuildDiagnosticSeverity.Error, SeparatorForm.Compiler),
        new(": warning: ", BuildDiagnosticSeverity.Warning, SeparatorForm.Compiler),
        new(": error ", BuildDiagnosticSeverity.Error, SeparatorForm.Coded),
        new(": warning ", BuildDiagnosticSeverity.Warning, SeparatorForm.Coded),
        new(" - error ", BuildDiagnosticSeverity.Error, SeparatorForm.Pretty),
        new(" - warning ", BuildDiagnosticSeverity.Warning, SeparatorForm.Pretty),
    ];

    private readonly StringBuilder _line = new();
    private readonly HashSet<BuildDiagnostic> _seen = [];
    private List<BuildDiagnostic>? _pending;
    private int _retained;
    private bool _lineOverflowed;
    private bool _afterCarriageReturn;

    /// <summary>True once an entry was dropped for exceeding <see cref="MaxEntries"/>.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Feeds the next piece of output and returns the entries whose lines were completed by it, in order.</summary>
    public IReadOnlyList<BuildDiagnostic> Append(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        _pending = null;
        var rest = chunk.AsSpan();
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOfAny('\r', '\n');
            var piece = end < 0 ? rest : rest[..end];
            if (!piece.IsEmpty)
            {
                _afterCarriageReturn = false;
                AppendToLine(piece);
            }

            if (end < 0)
            {
                break;
            }

            var terminator = rest[end];
            if (terminator == '\n' && _afterCarriageReturn)
            {
                _afterCarriageReturn = false; // the LF of a CRLF pair that already ended its line
            }
            else
            {
                FinishLine();
                _afterCarriageReturn = terminator == '\r';
            }

            rest = rest[(end + 1)..];
        }

        return _pending ?? [];
    }

    /// <summary>Ends the output: flushes a last line that had no terminator and returns its entry, if any.</summary>
    public IReadOnlyList<BuildDiagnostic> Complete()
    {
        _pending = null;
        FinishLine();
        _afterCarriageReturn = false;
        return _pending ?? [];
    }

    /// <summary>Parses a complete output text in one call.</summary>
    public static IReadOnlyList<BuildDiagnostic> Parse(string output)
    {
        var parser = new BuildOutputParser();
        var entries = new List<BuildDiagnostic>(parser.Append(output));
        entries.AddRange(parser.Complete());
        return entries;
    }

    private void AppendToLine(ReadOnlySpan<char> piece)
    {
        var room = MaxLineLength - _line.Length;
        if (piece.Length <= room)
        {
            _line.Append(piece);
            return;
        }

        _line.Append(piece[..room]);
        _lineOverflowed = true;
    }

    private void FinishLine()
    {
        var overflowed = _lineOverflowed;
        if (_line.Length == 0 && !overflowed)
        {
            return;
        }

        var text = _line.ToString();
        _line.Clear();
        _lineOverflowed = false;

        if (overflowed)
        {
            Retain(Unrecognized(text + "…"));
            return;
        }

        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        Retain(Classify(trimmed) ?? Unrecognized(text));
    }

    private void Retain(BuildDiagnostic entry)
    {
        if (_retained == MaxEntries)
        {
            Truncated = true;
            return;
        }

        if (entry.Source != BuildDiagnosticSource.Unrecognized && !_seen.Add(entry))
        {
            return;
        }

        _retained++;
        (_pending ??= []).Add(entry);
    }

    private static BuildDiagnostic Unrecognized(string text) =>
        new(BuildDiagnosticSource.Unrecognized, null, null, null, null, null, text, null);

    /// <summary>Classifies one trimmed, non-empty line; null when no format matches.</summary>
    private static BuildDiagnostic? Classify(string text)
    {
        if (ParseNpm(text) is { } npm)
        {
            return npm;
        }

        if (FindSeparator(text, out var index, out var separator))
        {
            var prefix = text[..index].TrimEnd();
            var rest = text[(index + separator.Text.Length)..];
            var parsed = separator.Form switch
            {
                SeparatorForm.Compiler => ParseCompiler(prefix, separator.Severity, rest),
                SeparatorForm.Pretty => ParseCoded(prefix, separator.Severity, rest, pretty: true),
                _ => ParseCoded(prefix, separator.Severity, rest, pretty: false),
            };
            if (parsed is not null)
            {
                return parsed;
            }
        }

        // Severity first with no file: "error NU1000: ..." or "warning : ...".
        if (text.StartsWith("error ", StringComparison.Ordinal))
        {
            return ParseCoded(null, BuildDiagnosticSeverity.Error, text["error ".Length..], pretty: false);
        }

        return text.StartsWith("warning ", StringComparison.Ordinal)
            ? ParseCoded(null, BuildDiagnosticSeverity.Warning, text["warning ".Length..], pretty: false)
            : null;
    }

    private static BuildDiagnostic? ParseNpm(string text)
    {
        foreach (var (prefix, severity) in NpmPrefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var message = text[prefix.Length..].Trim();
            if (message.Length == 0)
            {
                return null;
            }

            var code = message.StartsWith("code ", StringComparison.Ordinal) ? message["code ".Length..] : null;
            return new BuildDiagnostic(
                BuildDiagnosticSource.Npm,
                severity,
                null,
                null,
                null,
                code is { Length: > 0 and <= MaxCodeLength } && code.All(char.IsAsciiLetterOrDigit) ? code : null,
                message,
                null);
        }

        return null;
    }

    private static bool FindSeparator(string text, out int index, out Separator separator)
    {
        index = -1;
        separator = default;
        foreach (var candidate in Separators)
        {
            var at = text.IndexOf(candidate.Text, StringComparison.Ordinal);
            if (at >= 0 && (index < 0 || at < index))
            {
                index = at;
                separator = candidate;
            }
        }

        return index >= 0;
    }

    /// <summary>GCC/Clang: <c>file:line[:col]: error: message</c>. The position is required.</summary>
    private static BuildDiagnostic? ParseCompiler(string prefix, BuildDiagnosticSeverity severity, string rest)
    {
        if (!TryParsePrefix(prefix, requirePosition: true, out var file, out var line, out var column))
        {
            return null;
        }

        return new BuildDiagnostic(BuildDiagnosticSource.Compiler, severity, file, line, column, null, rest.Trim(), null);
    }

    /// <summary>
    /// MSBuild and tsc: <c>prefix: error CODE: message [project]</c>. Pretty tsc (<paramref name="pretty"/>) requires its
    /// position. The code is optional for MSBuild (<c>error : message</c>).
    /// </summary>
    private static BuildDiagnostic? ParseCoded(string? prefix, BuildDiagnosticSeverity severity, string rest, bool pretty)
    {
        if (!TryParsePrefix(prefix, pretty, out var file, out var line, out var column))
        {
            return null;
        }

        var colon = rest.IndexOf(':');
        if (colon < 0)
        {
            return null;
        }

        var code = rest[..colon].Trim();
        if (code.Length > 0 && !IsCode(code))
        {
            return null;
        }

        var typeScript = pretty || IsTypeScriptCode(code);
        var message = rest[(colon + 1)..].Trim();
        string? project = null;
        if (!typeScript && message.EndsWith(']'))
        {
            var bracket = message.LastIndexOf(" [", StringComparison.Ordinal);
            if (bracket > 0)
            {
                project = message[(bracket + 2)..^1];
                message = message[..bracket].TrimEnd();
            }
        }

        return new BuildDiagnostic(
            typeScript ? BuildDiagnosticSource.TypeScript : BuildDiagnosticSource.MSBuild,
            severity,
            file,
            line,
            column,
            code.Length == 0 ? null : code,
            message,
            project is { Length: > 0 } ? project : null);
    }

    /// <summary>
    /// The text before the severity. Empty and <c>MSBUILD</c> name no file. Otherwise a parenthesised or colon position
    /// is split off; a prefix without one is the file itself, unless a position is required.
    /// </summary>
    private static bool TryParsePrefix(string? prefix, bool requirePosition, out string? file, out int? line, out int? column)
    {
        file = null;
        line = null;
        column = null;
        if (string.IsNullOrEmpty(prefix) || prefix == "MSBUILD")
        {
            return !requirePosition;
        }

        if (TryParsePosition(prefix, out file, out line, out column))
        {
            return true;
        }

        if (requirePosition)
        {
            return false;
        }

        file = prefix;
        return true;
    }

    /// <summary>
    /// <c>file(line)</c>, <c>file(line,col)</c> or <c>file:line[:col]</c>. Numbers are split off from the right, so a
    /// drive letter (<c>C:\a.cs:3:4</c>) stays part of the file name.
    /// </summary>
    private static bool TryParsePosition(string prefix, out string? file, out int? line, out int? column)
    {
        file = null;
        line = null;
        column = null;
        if (prefix.EndsWith(')'))
        {
            var open = prefix.LastIndexOf('(');
            if (open <= 0)
            {
                return false;
            }

            var inside = prefix.AsSpan(open + 1, prefix.Length - open - 2);
            var comma = inside.IndexOf(',');
            if (!TryNumber(comma < 0 ? inside : inside[..comma], out var lineNumber))
            {
                return false;
            }

            int? columnNumber = null;
            if (comma >= 0)
            {
                if (!TryNumber(inside[(comma + 1)..], out var parsedColumn))
                {
                    return false;
                }

                columnNumber = parsedColumn;
            }

            file = prefix[..open];
            line = lineNumber;
            column = columnNumber;
            return true;
        }

        var last = prefix.LastIndexOf(':');
        if (last <= 0 || !TryNumber(prefix.AsSpan(last + 1), out var lastNumber))
        {
            return false;
        }

        var previous = prefix.AsSpan(0, last).LastIndexOf(':');
        if (previous > 0 && TryNumber(prefix.AsSpan(previous + 1, last - previous - 1), out var lineBeforeColumn))
        {
            file = prefix[..previous];
            line = lineBeforeColumn;
            column = lastNumber;
            return true;
        }

        file = prefix[..last];
        line = lastNumber;
        return true;
    }

    private static bool TryNumber(ReadOnlySpan<char> digits, out int number) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static bool IsCode(string code) => code.Length <= MaxCodeLength && code.All(char.IsAsciiLetterOrDigit);

    private static bool IsTypeScriptCode(string code) =>
        code.Length > 2 && code[0] == 'T' && code[1] == 'S' && code.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    private enum SeparatorForm
    {
        /// <summary>GCC/Clang: the position is required and the message follows the separator.</summary>
        Compiler,

        /// <summary>The position is optional and the rest is <c>CODE: message</c>.</summary>
        Coded,

        /// <summary>Pretty tsc: the position is required and the rest is <c>CODE: message</c>.</summary>
        Pretty,
    }

    private readonly record struct Separator(string Text, BuildDiagnosticSeverity Severity, SeparatorForm Form);
}
