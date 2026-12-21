using Avalonia.Controls;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Gerris.Desktop.Recovery;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Dialogs;

/// <summary>
/// The questions the shell asks the user: file pickers and the save/discard/cancel and overwrite prompts. A dismissed
/// dialog always answers "nothing changes": a null path, <see cref="CloseDecision.Cancel"/> or false.
/// </summary>
internal interface IShellDialogs
{
    /// <summary>The file to open, or null when the picker was dismissed.</summary>
    Task<string?> PickFileToOpenAsync();

    /// <summary>The path to save to, or null when the picker was dismissed.</summary>
    Task<string?> PickFileToSaveAsync(string suggestedName);

    /// <summary>The folder to open, or null when the picker was dismissed.</summary>
    Task<string?> PickFolderAsync();

    /// <summary>What to do with a document that has unsaved changes.</summary>
    Task<CloseDecision> AskCloseAsync(string documentName);

    /// <summary>Whether the user agrees to replace what is on disk with the editor's version.</summary>
    Task<bool> ConfirmOverwriteAsync(string message);

    /// <summary>What to do with the recoverable unsaved text of the workspace that just opened; dismissing answers Later.</summary>
    Task<RecoveryDecision> AskRecoveryAsync(IReadOnlyList<string> files);

    /// <summary>Tells the user an action failed; returns once they dismiss it.</summary>
    Task ShowErrorAsync(string message);
}

/// <summary>The real dialogs: the platform file pickers and small modal windows owned by <paramref name="owner"/>.</summary>
internal sealed class WindowShellDialogs(Window owner) : IShellDialogs
{
    public async Task<string?> PickFileToOpenAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open File", AllowMultiple = false });
        return files.Count == 0 ? null : await LocalPathAsync(files[0]);
    }

    public async Task<string?> PickFileToSaveAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save File As", SuggestedFileName = suggestedName });
        return file is null ? null : await LocalPathAsync(file);
    }

    public async Task<string?> PickFolderAsync()
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open Folder", AllowMultiple = false });
        return folders.Count == 0 ? null : await LocalPathAsync(folders[0]);
    }

    public async Task<CloseDecision> AskCloseAsync(string documentName) =>
        await ChooseAsync(
            "Unsaved Changes",
            $"Save changes to '{documentName}' before closing?",
            ("Save", CloseDecision.Save),
            ("Don't Save", CloseDecision.Discard),
            ("Cancel", CloseDecision.Cancel)) ?? CloseDecision.Cancel;

    public async Task<bool> ConfirmOverwriteAsync(string message) =>
        await ChooseAsync("Replace File", message, ("Replace", true), ("Cancel", false)) ?? false;

    public async Task<RecoveryDecision> AskRecoveryAsync(IReadOnlyList<string> files) =>
        await ChooseAsync(
            "Recover Unsaved Changes",
            "Unsaved text from an earlier session was found for:\n\n" + string.Join('\n', files) +
            "\n\nRestore it into the editor, discard it, or decide later?",
            ("Restore", RecoveryDecision.Restore),
            ("Discard", RecoveryDecision.Discard),
            ("Later", RecoveryDecision.Later)) ?? RecoveryDecision.Later;

    public async Task ShowErrorAsync(string message)
    {
        await ChooseAsync("Gerris", message, ("OK", true));
    }

    private async Task<string?> LocalPathAsync(IStorageItem item)
    {
        var path = item.TryGetLocalPath();
        if (path is null)
        {
            await ShowErrorAsync("Only files on this computer can be used.");
        }

        return path;
    }

    /// <summary>Shows a modal window with one button per choice; a dismissed window answers null.</summary>
    private async Task<T?> ChooseAsync<T>(string title, string message, params (string Label, T Value)[] choices)
        where T : struct
    {
        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            MinWidth = 360,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        foreach (var (label, value) in choices)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => dialog.Close(value);
            buttons.Children.Add(button);
        }

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons },
        };
        return await dialog.ShowDialog<T?>(owner);
    }
}
