using System.Text;
using System.Text.RegularExpressions;
using Gerris.Platform.Terminals;

namespace Gerris.Platform.Tests.Terminals;

/// <summary>
/// Reads a pseudo-terminal on its own thread and lets a test wait (bounded) for text to appear, the way a person
/// waits for a prompt before typing.
/// </summary>
internal sealed class TerminalTranscript
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly IPseudoTerminal _terminal;
    private readonly StringBuilder _text = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _grew = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TerminalTranscript(IPseudoTerminal terminal)
    {
        _terminal = terminal;
        new Thread(Pump) { IsBackground = true, Name = "test-terminal-transcript" }.Start();
    }

    /// <summary>Completes when the terminal reports the end of its output.</summary>
    public Task Ended => _ended.Task;

    public string Text
    {
        get
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }
    }

    public void Type(string input) => Assert.IsTrue(_terminal.Write(Encoding.UTF8.GetBytes(input)).IsSuccess, "Terminal input was rejected.");

    /// <summary>Waits until <paramref name="marker"/> appears at or after position <paramref name="from"/>; returns the position just past it.</summary>
    public async Task<int> WaitForAsync(string marker, int from = 0)
    {
        var match = await WaitForMatchAsync(Regex.Escape(marker), from);
        return match.Index + match.Length;
    }

    /// <summary>Waits until the regular expression <paramref name="pattern"/> matches at or after position <paramref name="from"/>.</summary>
    public async Task<Match> WaitForMatchAsync(string pattern, int from = 0)
    {
        var regex = new Regex(pattern, RegexOptions.CultureInvariant);
        using var timeout = new CancellationTokenSource(Limit);
        while (true)
        {
            Task grew;
            bool ended;
            lock (_gate)
            {
                ended = _ended.Task.IsCompleted;
                if (_text.Length >= from && regex.Match(_text.ToString(), from) is { Success: true } match)
                {
                    return match;
                }

                grew = _grew.Task;
            }

            if (ended)
            {
                Assert.Fail($"Terminal output ended before /{pattern}/ matched. Transcript:\n{Text}");
            }

            try
            {
                await Task.WhenAny(grew, _ended.Task).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"/{pattern}/ did not match within {Limit.TotalSeconds:0} s. Transcript:\n{Text}");
            }
        }
    }

    private void Pump()
    {
        var bytes = new byte[4096];
        var chars = new char[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        while (_terminal.Read(bytes) is > 0 and var read)
        {
            var decoded = decoder.GetChars(bytes, 0, read, chars, 0);
            TaskCompletionSource grew;
            lock (_gate)
            {
                _text.Append(chars, 0, decoded);
                grew = _grew;
                _grew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            grew.SetResult();
        }

        _ended.SetResult();
    }
}
