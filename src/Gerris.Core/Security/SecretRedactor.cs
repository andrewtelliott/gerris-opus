using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gerris.Core.Results;

namespace Gerris.Core.Security;

/// <summary>
/// Replaces secret values with <see cref="Marker"/> in diagnostics, logs, MCP output and error messages. The secrets are
/// the registered values plus the values of environment variables whose names look secret (token, secret, password,
/// and similar). Each secret is also matched in its URL-escaped and JSON-escaped forms, since those appear in logged
/// URLs and serialized payloads. When several secrets match at one position the longest wins, and the text is scanned
/// once, so a marker is never itself searched for secrets.
/// </summary>
/// <remarks>
/// Values shorter than <see cref="MinSecretLength"/> are ignored: a one-letter "secret" would shred ordinary text.
/// The redactor is immutable and thread-safe.
/// </remarks>
public sealed class SecretRedactor
{
    /// <summary>What a secret is replaced with.</summary>
    public const string Marker = "[redacted]";

    /// <summary>Shortest value that is redacted.</summary>
    public const int MinSecretLength = 6;

    private static readonly string[] SecretNameMarkers = ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "APIKEY", "CREDENTIAL", "CONNECTIONSTRING"];

    private readonly Regex? _pattern;

    /// <param name="secrets">Configured secret values, such as tokens from settings.</param>
    /// <param name="environment">Environment variables; only those whose names look secret contribute values.</param>
    public SecretRedactor(IEnumerable<string> secrets, IEnumerable<KeyValuePair<string, string?>>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in secrets)
        {
            AddForms(forms, secret);
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                if (value is not null && IsSecretName(name))
                {
                    AddForms(forms, value);
                }
            }
        }

        if (forms.Count > 0)
        {
            // Alternation tries branches in order at each position, so longer forms go first.
            var alternatives = forms
                .OrderByDescending(form => form.Length)
                .ThenBy(form => form, StringComparer.Ordinal)
                .Select(Regex.Escape);
            _pattern = new Regex(string.Join('|', alternatives), RegexOptions.CultureInvariant);
        }
    }

    /// <summary>Returns <paramref name="text"/> with every secret replaced; null stays null.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public string? Redact(string? text) => text is null || _pattern is null ? text : _pattern.Replace(text, Marker);

    /// <summary>
    /// Returns <paramref name="text"/> with every secret replaced by <c>*</c> repeated to the secret's UTF-16 length, so
    /// every offset in the returned text matches the original. Use this where callers index into the text they receive.
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public string? Mask(string? text) => text is null || _pattern is null ? text : _pattern.Replace(text, static match => new string('*', match.Length));

    /// <summary>Redacts the message and every detail key and value; the code is not secret and is kept.</summary>
    public OperationError Redact(OperationError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var message = Redact(error.Message);
        if (error.Details is null)
        {
            return error with { Message = message };
        }

        var details = new Dictionary<string, string>(error.Details.Count, StringComparer.Ordinal);
        foreach (var (key, value) in error.Details)
        {
            details[Redact(key)] = Redact(value);
        }

        return error with { Message = message, Details = details };
    }

    /// <summary>
    /// The error for an exception, as <see cref="OperationError.FromException"/> builds it, but with secrets removed from
    /// the whole message before it is cut to its first line, so a multi-line secret cannot leak a fragment.
    /// </summary>
    public OperationError FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var error = OperationError.FromException(exception);
        var redacted = Redact(exception.Message);
        var newline = redacted.AsSpan().IndexOfAny('\r', '\n');
        var firstLine = newline >= 0 ? redacted[..newline] : redacted;
        return error with { Message = $"{exception.GetType().Name}: {firstLine}" };
    }

    private static void AddForms(HashSet<string> forms, string secret)
    {
        if (secret.Length < MinSecretLength)
        {
            return;
        }

        forms.Add(secret);
        forms.Add(Uri.EscapeDataString(secret));
        forms.Add(JsonEncodedText.Encode(secret).ToString());
        forms.Add(JsonEncodedText.Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
    }

    /// <summary>
    /// True when an environment variable name looks like it holds a secret (it contains TOKEN, SECRET, PASSWORD,
    /// APIKEY, PRIVATE_KEY, CREDENTIAL or CONNECTION STRING, in either spelling, case-insensitively). Shared with the
    /// launch-configuration slice so both use one list.
    /// </summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                normalized.Append(char.ToUpperInvariant(c));
            }
        }

        var text = normalized.ToString();
        if (SecretNameMarkers.Any(marker => text.Contains(marker, StringComparison.Ordinal)))
        {
            return true;
        }

        return HasKeyWord(name);
    }

    /// <summary>
    /// True when a word of <paramref name="name"/> is exactly KEY. Words are split at non-alphanumeric separators and at
    /// camel-case boundaries, so API_KEY, ACCESS_KEY_ID and apiKey match while KEYBOARD and MONKEY do not.
    /// </summary>
    private static bool HasKeyWord(string name)
    {
        var wordStart = -1;
        for (var i = 0; i <= name.Length; i++)
        {
            if (i == name.Length || !char.IsAsciiLetterOrDigit(name[i]))
            {
                if (wordStart >= 0 && name.AsSpan(wordStart, i - wordStart).Equals("KEY", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                wordStart = -1;
            }
            else if (wordStart < 0)
            {
                wordStart = i;
            }
            else if (IsCamelBoundary(name, i))
            {
                if (name.AsSpan(wordStart, i - wordStart).Equals("KEY", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                wordStart = i;
            }
        }

        return false;
    }

    private static bool IsCamelBoundary(string name, int i)
    {
        if (!char.IsAsciiLetterUpper(name[i]))
        {
            return false;
        }

        var previous = name[i - 1];
        if (char.IsAsciiLetterLower(previous) || char.IsAsciiDigit(previous))
        {
            return true;
        }

        // APIKey: the upper-case run ends before the last capital, which starts the next word.
        return char.IsAsciiLetterUpper(previous) && i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1]);
    }
}
