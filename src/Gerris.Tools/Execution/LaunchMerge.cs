using Gerris.Core.Security;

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
            variables[name] = SecretRedactor.IsSecretName(name)
                ? SecretRedactor.Marker
                : SecretRedaction.RedactUrlUserInfo(Environment[name]);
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
/// A profile's application URLs become <c>ASPNETCORE_URLS</c> at the profile layer.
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
        if (profile is { ApplicationUrls.Count: > 0 })
        {
            // The profile's applicationUrl is its ASPNETCORE_URLS; its own environmentVariables may still override it.
            Apply(new Dictionary<string, string> { ["ASPNETCORE_URLS"] = string.Join(';', profile.ApplicationUrls) });
        }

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
/// Display-only redaction of launch arguments and variables. Names are judged by <see cref="SecretRedactor.IsSecretName"/>,
/// the one shared list; the placeholder is <see cref="SecretRedactor.Marker"/>. Redaction is for display only: the launched
/// process always receives the real values.
/// </summary>
public static class SecretRedaction
{
    /// <summary>
    /// Redacts arguments that carry a secret: <c>NAME=value</c> (or <c>--name=value</c>) where NAME is secret keeps the name and
    /// replaces the value; a secret option without <c>=</c> (<c>--password</c>) redacts the next argument whatever it looks like,
    /// including one starting with <c>-</c>. Every other argument has URL passwords removed (see <see cref="RedactUrlUserInfo"/>).
    /// </summary>
    public static IReadOnlyList<string> RedactArguments(IReadOnlyList<string> arguments)
    {
        var result = new string[arguments.Count];
        var redactNext = false;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (redactNext)
            {
                result[i] = SecretRedactor.Marker;
                redactNext = false;
                continue;
            }

            var equals = argument.IndexOf('=');
            if (equals >= 0 && SecretRedactor.IsSecretName(argument[..equals].TrimStart('-', '/')))
            {
                result[i] = argument[..(equals + 1)] + SecretRedactor.Marker;
                continue;
            }

            result[i] = RedactUrlUserInfo(argument);
            redactNext = equals < 0 && (argument.StartsWith('-') || argument.StartsWith('/'))
                && SecretRedactor.IsSecretName(argument.TrimStart('-', '/'));
        }

        return result;
    }

    /// <summary>
    /// Replaces the password in the userinfo of a URL (<c>https://user:pass@host</c> becomes <c>https://user:[redacted]@host</c>)
    /// anywhere in <paramref name="text"/>. Text without a userinfo password is returned unchanged.
    /// </summary>
    public static string RedactUrlUserInfo(string text)
    {
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return text;
        }

        var start = scheme + 3;
        var end = text.IndexOfAny(['/', '?', '#'], start);
        if (end < 0)
        {
            end = text.Length;
        }

        var at = text.LastIndexOf('@', end - 1, end - start);
        if (at < 0)
        {
            return text;
        }

        var colon = text.IndexOf(':', start, at - start);
        return colon < 0 ? text : text[..(colon + 1)] + SecretRedactor.Marker + text[at..];
    }
}
