using System.Text;

namespace Gerris.Tools.Execution;

/// <summary>Values a call sets explicitly, the highest-precedence layer. Null means the call does not set that part.</summary>
/// <param name="Arguments">When not null, replaces the arguments of every lower layer, even with an empty list.</param>
/// <param name="Environment">Variables set on top of every lower layer.</param>
public sealed record LaunchOverrides(IReadOnlyList<string>? Arguments = null, IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// What a process is started with. <see cref="Arguments"/> and <see cref="Environment"/> hold the real values; they must
/// never be displayed or logged. <see cref="Overridden"/> lists the variables the launch layers set (inherited variables
/// are not listed), so <see cref="Display"/> can show the launch-specific part of the environment only.
/// </summary>
public sealed record MergedLaunch(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, IReadOnlyList<string> Overridden)
{
    /// <summary>The displayable form: secret-named variables and arguments are redacted (see <see cref="SecretRedaction"/>).</summary>
    public LaunchDisplay Display()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Overridden)
        {
            variables[name] = SecretRedaction.IsSecretName(name) ? SecretRedaction.Placeholder : Environment[name];
        }

        return new LaunchDisplay(SecretRedaction.RedactArguments(Arguments), variables);
    }
}

/// <summary>The redacted, displayable form of a <see cref="MergedLaunch"/>, safe for status output and logs.</summary>
public sealed record LaunchDisplay(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// Merges a launch from its layers. Precedence, lowest to highest:
/// <list type="number">
/// <item>the inherited environment (the host's own process environment);</item>
/// <item>the launch profile (<see cref="LaunchProfile"/>);</item>
/// <item>the execution configuration command (<see cref="ExecutionCommand"/>);</item>
/// <item>the explicit call (<see cref="LaunchOverrides"/>).</item>
/// </list>
/// Environment variables are merged one name at a time: a higher layer replaces the value of a name a lower layer set, and
/// names are compared case-insensitively on Windows only. Arguments are replaced as a whole: the highest layer that supplies
/// arguments wins, and a layer supplies arguments when its list is non-empty (the explicit call also when its list is empty).
/// </summary>
public static class LaunchMerge
{
    public static MergedLaunch Merge(IReadOnlyDictionary<string, string> inherited, LaunchProfile? profile, ExecutionCommand? command, LaunchOverrides? overrides)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(inherited.Count, comparer);
        foreach (var (name, value) in inherited)
        {
            environment[name] = value;
        }

        var overridden = new List<string>();
        var names = new HashSet<string>(comparer);
        Apply(profile?.Environment);
        Apply(command?.Environment);
        Apply(overrides?.Environment);

        IReadOnlyList<string> arguments = [];
        if (profile is { Arguments.Count: > 0 })
        {
            arguments = profile.Arguments;
        }

        if (command is { Arguments.Count: > 0 })
        {
            arguments = command.Arguments;
        }

        if (overrides?.Arguments is { } explicitArguments)
        {
            arguments = explicitArguments;
        }

        return new MergedLaunch(arguments, environment, overridden);

        void Apply(IReadOnlyDictionary<string, string>? layer)
        {
            if (layer is null)
            {
                return;
            }

            foreach (var (name, value) in layer)
            {
                environment[name] = value;
                if (names.Add(name))
                {
                    overridden.Add(name);
                }
            }
        }
    }
}

/// <summary>
/// Name-based redaction for anything displayed or logged. A name is secret when it contains a marker such as TOKEN,
/// SECRET, PASSWORD or CONNECTIONSTRING, ignoring case and separators. Redaction is for display only: the launched process
/// always receives the real values.
/// </summary>
public static class SecretRedaction
{
    public const string Placeholder = "<redacted>";

    private static readonly string[] Markers = ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "KEY", "CONNECTIONSTRING", "CREDENTIAL"];

    /// <summary>True when the variable or option name contains a secret marker (letters and digits only, upper-cased).</summary>
    public static bool IsSecretName(string name)
    {
        var normalized = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                normalized.Append(char.ToUpperInvariant(c));
            }
        }

        var text = normalized.ToString();
        foreach (var marker in Markers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Redacts arguments that carry a secret: <c>NAME=value</c> (or <c>--name=value</c>) where NAME is secret keeps the name and
    /// replaces the value; a secret option (<c>--password</c>) redacts the argument that follows it.
    /// </summary>
    public static IReadOnlyList<string> RedactArguments(IReadOnlyList<string> arguments)
    {
        var result = new string[arguments.Count];
        var redactNext = false;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var isOption = IsOption(argument);
            if (redactNext && !isOption)
            {
                result[i] = Placeholder;
                redactNext = false;
                continue;
            }

            redactNext = false;
            var equals = argument.IndexOf('=');
            if (equals >= 0)
            {
                result[i] = IsSecretName(argument[..equals].TrimStart('-', '/')) ? argument[..(equals + 1)] + Placeholder : argument;
            }
            else
            {
                result[i] = argument;
                redactNext = isOption && IsSecretName(argument.TrimStart('-', '/'));
            }
        }

        return result;
    }

    private static bool IsOption(string argument) => argument.Length > 0 && (argument[0] is '-' or '/');
}
