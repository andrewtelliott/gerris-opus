using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Recovery;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Tests;

/// <summary>
/// Scripted dialogs. Each answer is queued by the test; an empty queue answers as a dismissed dialog (null, Cancel, no).
/// <see cref="Asked"/> records every prompt in order so a test can assert that nothing was asked.
/// </summary>
internal sealed class FakeShellDialogs : IShellDialogs
{
    public Queue<string?> OpenPicks { get; } = new();

    public Queue<string?> SavePicks { get; } = new();

    public Queue<string?> FolderPicks { get; } = new();

    public Queue<CloseDecision> CloseAnswers { get; } = new();

    public Queue<bool> OverwriteAnswers { get; } = new();

    public Queue<RecoveryDecision> RecoveryAnswers { get; } = new();

    /// <summary>"open", "save-as:&lt;name&gt;", "close:&lt;name&gt;", "overwrite", "error:&lt;message&gt;".</summary>
    public List<string> Asked { get; } = [];

    public Task<string?> PickFileToOpenAsync()
    {
        Asked.Add("open");
        return Task.FromResult(OpenPicks.Count > 0 ? OpenPicks.Dequeue() : null);
    }

    public Task<string?> PickFileToSaveAsync(string suggestedName)
    {
        Asked.Add($"save-as:{suggestedName}");
        return Task.FromResult(SavePicks.Count > 0 ? SavePicks.Dequeue() : null);
    }

    public Task<string?> PickFolderAsync()
    {
        Asked.Add("open-folder");
        return Task.FromResult(FolderPicks.Count > 0 ? FolderPicks.Dequeue() : null);
    }

    public Task<CloseDecision> AskCloseAsync(string documentName)
    {
        Asked.Add($"close:{documentName}");
        return Task.FromResult(CloseAnswers.Count > 0 ? CloseAnswers.Dequeue() : CloseDecision.Cancel);
    }

    public Task<bool> ConfirmOverwriteAsync(string message)
    {
        Asked.Add("overwrite");
        return Task.FromResult(OverwriteAnswers.Count > 0 && OverwriteAnswers.Dequeue());
    }

    public Task<RecoveryDecision> AskRecoveryAsync(IReadOnlyList<string> files)
    {
        Asked.Add($"recovery:{string.Join(",", files)}");
        return Task.FromResult(RecoveryAnswers.Count > 0 ? RecoveryAnswers.Dequeue() : RecoveryDecision.Later);
    }

    public Task ShowErrorAsync(string message)
    {
        Asked.Add($"error:{message}");
        return Task.CompletedTask;
    }
}
