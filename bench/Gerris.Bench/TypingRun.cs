namespace Gerris.Bench;

/// <summary>One typing run: per-keystroke milliseconds and whether the app reached the end of the script.</summary>
internal sealed record TypingRun(List<double> Milliseconds, bool Done, int ExitCode, string? Error);
