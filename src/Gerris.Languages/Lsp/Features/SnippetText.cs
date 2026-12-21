using System.Text;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>A tabstop of a converted snippet: its number and its range in <see cref="ParsedSnippet.Text"/>.</summary>
internal sealed record SnippetPlaceholder(int Index, int Start, int Length);

/// <summary>
/// A snippet converted to plain text. <see cref="Placeholders"/> are the tabstops 1..n in order; <see cref="Caret"/> is
/// the <c>$0</c> position, or the end of the text when there is none.
/// </summary>
internal sealed record ParsedSnippet(string Text, IReadOnlyList<SnippetPlaceholder> Placeholders, int Caret);

/// <summary>
/// Converts LSP snippet syntax (§3.15 <c>insertTextFormat</c> 2) to plain text. It is not a snippet engine: the
/// tabstops, placeholder defaults and the first choice are kept as text, and variables become their default text or
/// nothing. A nested tabstop inside a placeholder default is kept as literal text.
/// </summary>
internal static class SnippetText
{
    /// <summary>Tabstops per snippet; more is a malformed server result.</summary>
    public const int MaxPlaceholders = 256;

    /// <summary>
    /// Converts <paramref name="input"/>. Fails with <see cref="ErrorCodes.ProviderFailure"/> (<c>reason=malformed_snippet</c>)
    /// for an unterminated <c>${</c>, a bad choice list, or more than <see cref="MaxPlaceholders"/> tabstops.
    /// </summary>
    public static OperationResult<ParsedSnippet> Parse(string input)
    {
        var parser = new Parser(input);
        if (!parser.Run())
        {
            return OperationResult<ParsedSnippet>.Failure(
                ErrorCodes.ProviderFailure,
                "The snippet is malformed.",
                new Dictionary<string, string> { ["reason"] = "malformed_snippet" });
        }

        return OperationResult<ParsedSnippet>.Success(parser.Result());
    }

    private sealed class Parser(string input)
    {
        private readonly StringBuilder _text = new(input.Length);
        private readonly List<SnippetPlaceholder> _stops = [];
        private int _pos;
        private int _caret = -1;

        public bool Run()
        {
            while (_pos < input.Length)
            {
                if (!Step())
                {
                    return false;
                }
            }

            return true;
        }

        public ParsedSnippet Result()
        {
            var ordered = _stops.OrderBy(stop => stop.Index).ToList();
            return new ParsedSnippet(_text.ToString(), ordered, _caret < 0 ? _text.Length : _caret);
        }

        private bool Step()
        {
            char c = input[_pos];
            if (c == '\\' && _pos + 1 < input.Length && input[_pos + 1] is '$' or '}' or '\\')
            {
                _text.Append(input[_pos + 1]);
                _pos += 2;
                return true;
            }

            if (c != '$' || _pos + 1 >= input.Length)
            {
                _text.Append(c);
                _pos++;
                return true;
            }

            char next = input[_pos + 1];
            if (char.IsAsciiDigit(next))
            {
                _pos++;
                return AddStop(ReadDigits(), _text.Length, 0);
            }

            if (next == '{')
            {
                _pos += 2;
                return ReadBraced();
            }

            if (IsNameStart(next))
            {
                _pos++;
                ReadName();
                return true;
            }

            _text.Append(c);
            _pos++;
            return true;
        }

        private bool ReadBraced()
        {
            if (_pos < input.Length && char.IsAsciiDigit(input[_pos]))
            {
                int index = ReadDigits();
                if (_pos >= input.Length)
                {
                    return false;
                }

                switch (input[_pos])
                {
                    case '}':
                        _pos++;
                        return AddStop(index, _text.Length, 0);
                    case ':':
                        _pos++;
                        int start = _text.Length;
                        return ReadUntilClose() && AddStop(index, start, _text.Length - start);
                    case '|':
                        _pos++;
                        return ReadChoice(index);
                    default:
                        return false;
                }
            }

            if (_pos >= input.Length || !IsNameStart(input[_pos]))
            {
                return false;
            }

            ReadName();
            if (_pos >= input.Length)
            {
                return false;
            }

            if (input[_pos] == '}')
            {
                _pos++;
                return true;
            }

            if (input[_pos] != ':')
            {
                return false;
            }

            _pos++;
            return ReadUntilClose();
        }

        private bool ReadChoice(int index)
        {
            int start = _text.Length;
            while (_pos < input.Length && input[_pos] is not (',' or '|'))
            {
                if (input[_pos] == '\\' && _pos + 1 < input.Length)
                {
                    _text.Append(input[_pos + 1]);
                    _pos += 2;
                }
                else
                {
                    _text.Append(input[_pos]);
                    _pos++;
                }
            }

            while (_pos < input.Length && input[_pos] != '|')
            {
                _pos += input[_pos] == '\\' ? 2 : 1;
            }

            if (_pos >= input.Length || _pos + 1 >= input.Length || input[_pos + 1] != '}')
            {
                return false;
            }

            _pos += 2;
            return AddStop(index, start, _text.Length - start);
        }

        private bool ReadUntilClose()
        {
            while (_pos < input.Length)
            {
                char c = input[_pos];
                if (c == '\\' && _pos + 1 < input.Length && input[_pos + 1] is '$' or '}' or '\\')
                {
                    _text.Append(input[_pos + 1]);
                    _pos += 2;
                    continue;
                }

                _pos++;
                if (c == '}')
                {
                    return true;
                }

                _text.Append(c);
            }

            return false;
        }

        private int ReadDigits()
        {
            int value = 0;
            while (_pos < input.Length && char.IsAsciiDigit(input[_pos]))
            {
                value = Math.Min(value * 10 + (input[_pos] - '0'), int.MaxValue / 20);
                _pos++;
            }

            return value;
        }

        private void ReadName()
        {
            while (_pos < input.Length && (char.IsAsciiLetterOrDigit(input[_pos]) || input[_pos] == '_'))
            {
                _pos++;
            }
        }

        private bool AddStop(int index, int start, int length)
        {
            if (index == 0)
            {
                _caret = start;
                return true;
            }

            if (_stops.Count >= MaxPlaceholders)
            {
                return false;
            }

            _stops.Add(new SnippetPlaceholder(index, start, length));
            return true;
        }

        private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c == '_';
    }
}
