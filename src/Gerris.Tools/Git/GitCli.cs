using System.Globalization;
using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Tools.Git;

/// <summary>
/// What one finished git invocation produced. A non-zero <see cref="ExitCode"/> is data, not a failure: callers
/// decide what it means for their command. Each stream keeps its beginning up to a cap; the matching flag says
/// that later output was dropped.
/// </summary>
public sealed record GitOutput(int ExitCode, string StandardOutput, string StandardError, bool OutputTruncated, bool ErrorTruncated)
{
    /// <summary>
    /// The error for a command whose non-zero exit means failure: <see cref="ErrorCodes.ProviderFailure"/> with
    /// details <c>reason</c> = <see cref="GitCli.GitFailedReason"/>, <c>exit_code</c> and git's own <c>stderr</c>.
    /// </summary>
    public OperationError ToError()
    {
        var stderr = StandardError.Trim();
        var lineEnd = stderr.AsSpan().IndexOfAny('\r', '\n');
        var summary = lineEnd >= 0 ? stderr[..lineEnd] : stderr;
        return new OperationError(
            ErrorCodes.ProviderFailure,
            summary.Length > 0 ? $"git exited with code {ExitCode}: {summary}" : $"git exited with code {ExitCode}.",
            new Dictionary<string, string>
            {
                ["reason"] = GitCli.GitFailedReason,
                ["exit_code"] = ExitCode.ToString(CultureInfo.InvariantCulture),
                ["stderr"] = stderr,
            });
    }
}

/// <summary>
/// The one way Gerris runs the Git command line: an argument array (never a shell), no terminal prompts, no pager,
/// no optional index locks, unquoted UTF-8 paths and English messages, with bounded output and cancellation that
/// ends git and everything it started (hooks, aliases, credential helpers).
/// </summary>
public sealed class GitCli
{
    /// <summary>Default cap on retained standard output, in UTF-16 code units.</summary>
    public const int DefaultMaxOutputChars = 4 * 1024 * 1024;

    /// <summary>Cap on retained standard error, in UTF-16 code units.</summary>
    public const int MaxErrorChars = 16 * 1024;

    /// <summary>Detail <c>reason</c> of the <see cref="ErrorCodes.ProviderUnavailable"/> error when no git executable is found.</summary>
    public const string GitMissingReason = "git_missing";

    /// <summary>Detail <c>reason</c> of <see cref="GitOutput.ToError"/>.</summary>
    public const string GitFailedReason = "git_failed";

    // Command-line -c outranks every user, system and repository setting, so these hold whatever the user configured.
    // Each one either changes the text Gerris parses or runs a user program (fsmonitor, gpg) or prompts.
    private static readonly string[] GlobalArguments =
    [
        "-c", "core.quotepath=false",
        "-c", "i18n.logOutputEncoding=UTF-8",
        "-c", "color.ui=never",
        "-c", "color.diff=never",
        "-c", "color.status=never",
        "-c", "color.branch=never",
        "-c", "diff.noprefix=false",
        "-c", "diff.mnemonicPrefix=false",
        "-c", "diff.relative=false",
        "-c", "log.showSignature=false",
        "-c", "log.mailmap=false",
        "-c", "log.decorate=no",
        "-c", "log.date=iso-strict",
        "-c", "status.relativePaths=false",
        "-c", "status.submoduleSummary=false",
        "-c", "status.showStash=false",
        "-c", "core.fsmonitor=false",
        "-c", "commit.gpgSign=false",
    ];

    private readonly string _executable;
    private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_OPTIONAL_LOCKS"] = "0",
        // git starts no pager process at all for "cat".
        ["GIT_PAGER"] = "cat",
        // Untranslated messages: callers classify failures by git's wording.
        ["LC_ALL"] = "C",
    };

    /// <param name="executable">A program name looked up on PATH, or a path to the git executable.</param>
    /// <param name="environment">
    /// Overrides merged over the parent environment and the defaults above (a null value removes the variable).
    /// A <c>PATH</c> entry also replaces the search path used to find <paramref name="executable"/>.
    /// </param>
    public GitCli(string executable = "git", IReadOnlyDictionary<string, string?>? environment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        _executable = executable;
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                _environment[name] = value;
            }
        }
    }

    /// <summary>
    /// Absolute path of the git executable, or <see cref="ErrorCodes.ProviderUnavailable"/> with detail
    /// <c>reason</c> = <see cref="GitMissingReason"/>.
    /// </summary>
    public OperationResult<string> Locate() =>
        ExecutableLocator.Resolve(_executable, _environment) is { } path
            ? OperationResult.Success(path)
            : OperationResult<string>.Failure(
                ErrorCodes.ProviderUnavailable,
                $"Git executable '{_executable}' was not found. Install Git or configure its path.",
                new Dictionary<string, string> { ["reason"] = GitMissingReason, ["command"] = _executable });

    /// <summary>
    /// Runs <c>git &lt;arguments&gt;</c> in <paramref name="workingDirectory"/> with standard input closed and returns
    /// once git and every process holding its output has ended. Failures: git not found (see <see cref="Locate"/>),
    /// a missing working directory (<see cref="ErrorCodes.NotFound"/>), a start failure, or
    /// <see cref="ErrorCodes.Cancelled"/> after the process tree was terminated.
    /// </summary>
    /// <param name="maxOutputChars">Standard output beyond this many UTF-16 code units is read and discarded.</param>
    public async Task<OperationResult<GitOutput>> RunAsync(
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        int maxOutputChars = DefaultMaxOutputChars,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutputChars, 1);
        var located = Locate();
        if (!located.IsSuccess)
        {
            return OperationResult<GitOutput>.Failure(located.Error);
        }

        var stdout = new CappedText(maxOutputChars);
        var stderr = new CappedText(MaxErrorChars);
        var spec = new ProcessSpec(located.Value, [.. GlobalArguments, .. arguments], workingDirectory, _environment);
        var exit = await ProcessRunner.RunAsync(
            spec,
            chunk => (chunk.Stream == OutputStream.Stdout ? stdout : stderr).Append(chunk.Text),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!exit.IsSuccess)
        {
            return OperationResult<GitOutput>.Failure(exit.Error);
        }

        return exit.Value.Cancelled
            ? OperationResult<GitOutput>.Failure(ErrorCodes.Cancelled, "The git command was cancelled.")
            : OperationResult.Success(new GitOutput(exit.Value.ExitCode, stdout.ToString(), stderr.ToString(), stdout.Truncated, stderr.Truncated));
    }

    /// <summary>
    /// Keeps the first <c>maxChars</c> of a stream and drops the rest, so a parser never sees output with a hole in
    /// it. (<c>BoundedOutputBuffer</c> keeps the newest output instead, which suits logs, not parsing.)
    /// </summary>
    private sealed class CappedText(int maxChars)
    {
        private readonly StringBuilder _text = new();

        public bool Truncated { get; private set; }

        public void Append(string chunk)
        {
            if (Truncated)
            {
                return;
            }

            var room = maxChars - _text.Length;
            if (chunk.Length <= room)
            {
                _text.Append(chunk);
                return;
            }

            Truncated = true;
            if (room > 0 && char.IsHighSurrogate(chunk[room - 1]))
            {
                room--;
            }

            _text.Append(chunk, 0, room);
        }

        public override string ToString() => _text.ToString();
    }
}
