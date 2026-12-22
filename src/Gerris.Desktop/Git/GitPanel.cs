using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Editing;
using Gerris.Engine;
using Gerris.Tools.Git;

namespace Gerris.Desktop.Git;

/// <summary>
/// The Git panel in the bottom region. It shows the shared Git service's state for the current workspace (staged, unstaged,
/// untracked, branches, a bounded diff) and runs its actions as registered "Git" UI commands, so buttons, the palette and
/// tests all reach the same code. Git work runs off the UI thread; results are applied on the UI thread and stale results
/// are dropped. Nothing is changed automatically: every write comes from a user-invoked command.
/// </summary>
internal sealed class GitPanel : DockPanel
{
    public const string RefreshCommand = "gerris.git.refresh";
    public const string StageCommand = "gerris.git.stage";
    public const string UnstageCommand = "gerris.git.unstage";
    public const string CommitCommand = "gerris.git.commit";
    public const string SwitchBranchCommand = "gerris.git.switch-branch";
    public const string CreateBranchCommand = "gerris.git.create-branch";
    public const string TrustFolderCommand = "gerris.workspace.trust-folder";

    /// <summary>Most rows shown per list; the header says how many were hidden.</summary>
    public const int MaxRowsPerGroup = 1000;

    /// <summary>Most diff lines rendered; the rest is replaced by a note.</summary>
    public const int MaxDiffLines = 2000;

    /// <summary>Most files diffed in one request, which bounds the pathspec list handed to git.</summary>
    public const int MaxDiffPaths = 200;

    private const string GitHint = "Open a folder inside a Git repository to see its changes, branches and commits.";
    private const string DiffHint = "Select a changed file to see its diff.";
    private const string NoDiffHint = "No diff: open a folder in a Git repository.";
    private const string NoTextChanges = "No textual changes in the selected files.";
    private const string NewBranchKey = "\u0000new-branch";
    private static readonly GitItem NewBranchItem = new(NewBranchKey, "New branch…");

    private static readonly FontFamily Monospace = new("monospace");
    private static readonly FuncDataTemplate<GitItem> ItemTemplate = new((item, _) => new TextBlock
    {
        Text = item?.Label,
        FontFamily = Monospace,
        TextTrimming = TextTrimming.CharacterEllipsis,
    });

    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    /// <summary>The panels open on each engine, in the order they opened. The Git commands answer for the last one.</summary>
    private static readonly ConditionalWeakTable<GerrisEngine, List<GitPanel>> OpenPanels = new();

    private readonly GerrisEngine _engine;
    private readonly List<GitPanel> _open;
    private readonly CodeEditor _editor;
    private readonly GitCli _git;
    private readonly TextBlock _summary = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock _stagedHeader = new();
    private readonly TextBlock _unstagedHeader = new();
    private readonly TextBlock _untrackedHeader = new();
    private readonly TextBlock _diffNote = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ListBox _staged = ItemList();
    private readonly ListBox _unstaged = ItemList();
    private readonly ListBox _untracked = ItemList();
    private readonly ComboBox _branches = new() { ItemTemplate = ItemTemplate, MinWidth = 180 };
    private readonly ListBox _diff = new()
    {
        ItemTemplate = new FuncDataTemplate<DiffLine>((line, _) => DiffRow(line)),
    };
    private readonly TextBox _commitMessage = new() { AcceptsReturn = true, MinHeight = 60, PlaceholderText = "Commit message" };
    private readonly TextBox _newBranch = new() { PlaceholderText = "New branch name" };
    private readonly StackPanel _newBranchRow = new() { Orientation = Orientation.Horizontal, Spacing = 6, IsVisible = false };

    private Workspace? _workspace;
    private GitView _view = GitView.NoFolder;
    private string? _actionError;
    private string? _watchError;
    private string? _watchedDirectory;
    private GitMetadataWatch? _watch;
    private GitDiffScope _diffScope = GitDiffScope.Unstaged;
    private int _generation;
    private int _diffGeneration;
    private int _applying;
    private bool _refreshQueued;
    private bool _refreshing;
    private bool _refreshAgain;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _diffCts;

    /// <summary>Creates the panel, registers its commands and starts following the current workspace.</summary>
    /// <exception cref="InvalidOperationException">A Git command id is already registered on the engine.</exception>
    public GitPanel(GerrisEngine engine, CodeEditor editor)
    {
        Avalonia.Automation.AutomationProperties.SetName(_commitMessage, "Commit message");
        Avalonia.Automation.AutomationProperties.SetName(_newBranch, "New branch name");
        Avalonia.Automation.AutomationProperties.SetName(_branches, "Branch");
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(editor);
        _engine = engine;
        _editor = editor;
        _git = engine.Git;
        _open = OpenPanels.GetOrCreateValue(engine);
        lock (_open)
        {
            _open.Add(this);
        }

        RegisterCommands();
        _engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        SubscribeWorkspace(_engine.Workspaces.Current);

        Children.Add(BuildHeader());
        Children.Add(BuildBody());
        KeyDown += OnPanelKeyDown;
        QueueRefresh();
    }

    internal Button RefreshButton { get; private set; } = null!;
    internal Button TrustButton { get; private set; } = null!;
    internal Button StageButton { get; private set; } = null!;
    internal Button UnstageButton { get; private set; } = null!;
    internal Button CommitButton { get; private set; } = null!;
    internal Button SwitchButton { get; private set; } = null!;
    internal Button CreateButton { get; private set; } = null!;

    /// <summary>Summary line: branch and ahead/behind counts, or the calm reason Git is unavailable.</summary>
    internal string SummaryText => _summary.Text ?? string.Empty;

    /// <summary>The last action or refresh message shown to the user, empty when none.</summary>
    internal string MessageText => _message.Text ?? string.Empty;

    /// <summary>The staged file keys currently shown, in display order.</summary>
    internal IReadOnlyList<string> StagedKeys => Keys(_staged);

    /// <summary>The unstaged file keys currently shown, in display order.</summary>
    internal IReadOnlyList<string> UnstagedKeys => Keys(_unstaged);

    /// <summary>The untracked file keys currently shown, in display order.</summary>
    internal IReadOnlyList<string> UntrackedKeys => Keys(_untracked);

    /// <summary>The local branch names currently shown, in display order.</summary>
    internal IReadOnlyList<string> BranchKeys =>
        (_branches.ItemsSource as IEnumerable<GitItem> ?? Array.Empty<GitItem>()).Where(item => item.Key != NewBranchKey).Select(item => item.Key).ToList();

    /// <summary>Lines currently shown in the diff pane.</summary>
    internal IReadOnlyList<string> DiffLines => _diff.ItemsSource is IEnumerable<DiffLine> lines ? lines.Select(l => l.Text).ToList() : [];

    /// <summary>Text of the commit message box.</summary>
    internal string CommitMessage
    {
        get => _commitMessage.Text ?? string.Empty;
        set => _commitMessage.Text = value;
    }

    /// <summary>Gets or sets the new-branch name box.</summary>
    internal string NewBranchName
    {
        get => _newBranch.Text ?? string.Empty;
        set => _newBranch.Text = value;
    }

    /// <summary>Raised on the UI thread after every applied refresh or diff, so tests can wait on the signal.</summary>
    internal event Action? Applied;

    /// <summary>Number of refreshes started; tests use it to check that bursts of change events coalesce.</summary>
    internal int RefreshCount { get; private set; }

    /// <summary>True while the panel watches the repository's <c>HEAD</c> and <c>index</c>.</summary>
    internal bool MetadataWatchActive => _watch is not null;

    /// <summary>True once a status for a workspace folder has been applied; the placeholder view for no folder does not count.</summary>
    internal bool StatusLoaded { get; private set; }

    /// <summary>Selects rows by key in a list (test and keyboard helper); unknown keys are ignored.</summary>
    internal void SelectStaged(params string[] keys) => Select(_staged, keys);

    /// <inheritdoc cref="SelectStaged"/>
    internal void SelectUnstaged(params string[] keys) => Select(_unstaged, keys);

    /// <inheritdoc cref="SelectStaged"/>
    internal void SelectUntracked(params string[] keys) => Select(_untracked, keys);

    /// <inheritdoc cref="SelectStaged"/>
    internal void SelectBranch(string key) => _branches.SelectedItem = (_branches.ItemsSource as IEnumerable<GitItem>)?.FirstOrDefault(item => item.Key == key);

    /// <summary>Stops following the workspace and file changes, and releases the Git directory watch.</summary>
    public void Detach()
    {
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        SubscribeWorkspace(null);
        _watch?.Dispose();
        _watch = null;
        _watchedDirectory = null;
        _loadCts?.Cancel();
        _diffCts?.Cancel();
        lock (_open)
        {
            _open.Remove(this);
        }
    }

    /// <summary>
    /// Registers the Git commands once per engine. They outlive a shell window, so each command forwards to the
    /// last panel still open on the engine; when that panel closes, the one before it answers again.
    /// </summary>
    private void RegisterCommands()
    {
        if (_engine.Commands.Find(RefreshCommand) is not null)
        {
            return;
        }
        Register(RefreshCommand, "Git: Refresh");
        Register(StageCommand, "Git: Stage Selected");
        Register(UnstageCommand, "Git: Unstage Selected");
        Register(CommitCommand, "Git: Commit");
        Register(SwitchBranchCommand, "Git: Switch Branch");
        Register(CreateBranchCommand, "Git: Create Branch");
        RegisterTrustCommand(_engine);
    }

    /// <summary>The panel that answers the Git commands for an engine: the last one opened that has not closed.</summary>
    private static GitPanel? ActiveFor(GerrisEngine engine)
    {
        if (!OpenPanels.TryGetValue(engine, out var open))
        {
            return null;
        }
        lock (open)
        {
            return open.Count > 0 ? open[^1] : null;
        }
    }

    private void Register(string id, string title)
    {
        var engine = _engine;
        var registered = _engine.Commands.Register(
            new CommandDescriptor(id, title, "Git", UiOnly: true),
            async (_, _, token) => ActiveFor(engine) is { } panel
                ? await panel.ExecuteCommandAsync(id, token).ConfigureAwait(false)
                : OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "The Git panel is closed."));
        if (!registered.IsSuccess)
        {
            throw new InvalidOperationException(registered.Error.Message);
        }
    }

    private async ValueTask<OperationResult<JsonElement?>> ExecuteCommandAsync(string id, CancellationToken token)
    {
        var request = await _dispatcher.InvokeAsync(() => Capture());
        var outcome = id switch
        {
            StageCommand => await StageAsync(request, token).ConfigureAwait(false),
            UnstageCommand => await UnstageAsync(request, token).ConfigureAwait(false),
            CommitCommand => await CommitAsync(request, token).ConfigureAwait(false),
            SwitchBranchCommand => await SwitchBranchAsync(request, token).ConfigureAwait(false),
            CreateBranchCommand => await CreateBranchAsync(request, token).ConfigureAwait(false),
            _ => OperationResult.Success(),
        };
        await _dispatcher.InvokeAsync(() => { _actionError = outcome.IsSuccess ? null : outcome.Error.Message; });
        await _dispatcher.InvokeAsync(() => RefreshAsync());
        return outcome.IsSuccess
            ? OperationResult.Success<JsonElement?>(null)
            : OperationResult<JsonElement?>.Failure(outcome.Error);
    }

    private Request Capture() => new(
        _view.Root,
        _view.IsRepository,
        _view.Prefix,
        Selected(_unstaged, _untracked),
        Selected(_staged),
        _commitMessage.Text ?? string.Empty,
        SwitchTarget(),
        _newBranch.Text?.Trim() ?? string.Empty,
        _workspace?.Root);

    private async Task<OperationResult<Unit>> StageAsync(Request request, CancellationToken ct)
    {
        if (request.Root is not { } root || !request.IsRepository)
        {
            return NotRepository();
        }
        if (request.Stageable.Count == 0)
        {
            return Empty("Select files to stage.");
        }
        var gate = await TrustGateAsync(root, request, GitTrustedOperation.Stage, ct).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return gate.Error;
        }
        return await GitIndex.StageAsync(_git, root, request.Stageable, ct).ConfigureAwait(false);
    }

    // Unstage only resets index entries: it runs no hooks or filters, so it is not trust-gated.
    private async Task<OperationResult<Unit>> UnstageAsync(Request request, CancellationToken ct)
    {
        if (request.Root is not { } root || !request.IsRepository)
        {
            return NotRepository();
        }
        if (request.Staged.Count == 0)
        {
            return Empty("Select staged files to unstage.");
        }
        return await GitIndex.UnstageAsync(_git, root, request.Staged, ct).ConfigureAwait(false);
    }

    private async Task<OperationResult<Unit>> CommitAsync(Request request, CancellationToken ct)
    {
        if (request.Root is not { } root || !request.IsRepository)
        {
            return NotRepository();
        }
        var result = await GitWorkspaceView.CommitAsync(_git, root, request.Prefix, request.Message, IsTrusted(request), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return result.Error;
        }
        await _dispatcher.InvokeAsync(() => { _commitMessage.Text = string.Empty; });
        return OperationResult.Success();
    }

    private async Task<OperationResult<Unit>> SwitchBranchAsync(Request request, CancellationToken ct)
    {
        if (request.Root is not { } root || !request.IsRepository)
        {
            return NotRepository();
        }
        if (request.Branch is not { } branch)
        {
            return Empty("Select a branch to switch to.");
        }
        var gate = await TrustGateAsync(root, request, GitTrustedOperation.Switch, ct).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return gate.Error;
        }
        var result = await GitBranches.SwitchAsync(_git, root, branch, ct).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            return OperationResult.Success();
        }
        if (result.Error.Details?.GetValueOrDefault("reason") == GitBranchReasons.DirtyConflict)
        {
            return new OperationError(
                result.Error.Code,
                "Switching was refused because local changes would be overwritten. Commit or stash them, then switch. Git said: "
                + result.Error.Message,
                result.Error.Details);
        }
        return result.Error;
    }

    private async Task<OperationResult<Unit>> CreateBranchAsync(Request request, CancellationToken ct)
    {
        if (request.Root is not { } root || !request.IsRepository)
        {
            return NotRepository();
        }
        if (request.NewBranch.Length == 0)
        {
            return Empty("Type a name for the new branch.");
        }
        var gate = await TrustGateAsync(root, request, GitTrustedOperation.CreateBranch, ct).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return gate.Error;
        }
        return await GitBranches.CreateAsync(_git, root, request.NewBranch, ct).ConfigureAwait(false);
    }

    private bool IsTrusted(Request request) => request.Workspace is { } workspace && _engine.IsTrusted(workspace);

    private Task<OperationResult<Unit>> TrustGateAsync(string root, Request request, GitTrustedOperation operation, CancellationToken ct) =>
        GitHooks.RequireTrustAsync(_git, root, IsTrusted(request), operation, ct);

    /// <summary>Registers the shared workspace trust command. It is not tied to the panel, so it works from the palette too.</summary>
    private static void RegisterTrustCommand(GerrisEngine engine)
    {
        var registered = engine.Commands.Register(
            new CommandDescriptor(TrustFolderCommand, "Workspace: Trust This Folder", "Workspace", UiOnly: true),
            (_, _, token) => TrustCurrentFolderAsync(engine, token));
        if (!registered.IsSuccess)
        {
            throw new InvalidOperationException(registered.Error.Message);
        }
    }

    /// <summary>Grants trust to the current folder, then asks any open Git panel to refresh its view.</summary>
    private static async ValueTask<OperationResult<JsonElement?>> TrustCurrentFolderAsync(GerrisEngine engine, CancellationToken token)
    {
        if (engine.Workspaces.Current is not { } workspace)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No folder is open.");
        }
        if (engine.Trust is not { } store)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "Folder trust storage is not available.");
        }
        var granted = await Task.Run(() => store.Grant(workspace.Root), token).ConfigureAwait(false);
        if (!granted.IsSuccess)
        {
            return OperationResult<JsonElement?>.Failure(granted.Error);
        }
        ActiveFor(engine)?.RequestRefresh();
        return OperationResult.Success<JsonElement?>(null);
    }

    /// <summary>Refreshes after the trust state changed. Safe from any thread.</summary>
    internal void RequestRefresh() => _dispatcher.Post(QueueRefresh, DispatcherPriority.Background);

    private void OnWorkspaceChanged(Workspace? workspace)
    {
        SubscribeWorkspace(workspace);
        _generation++;
        QueueRefresh();
    }

    private void SubscribeWorkspace(Workspace? workspace)
    {
        if (_workspace is not null)
        {
            _workspace.FilesChanged -= OnFilesChanged;
        }
        _workspace = workspace;
        if (workspace is not null)
        {
            workspace.FilesChanged += OnFilesChanged;
        }
    }

    // Called on a watcher or workspace thread; marshal to the UI and coalesce into one refresh.
    private void OnFilesChanged(IReadOnlyList<FileChange> _) => _dispatcher.Post(QueueRefresh, DispatcherPriority.Background);

    internal void OnGitMetadataChanged() => _dispatcher.Post(QueueRefresh, DispatcherPriority.Background);

    /// <summary>Schedules one refresh; repeated calls before it runs are absorbed. UI thread only.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued)
        {
            return;
        }
        _refreshQueued = true;
        _dispatcher.Post(() =>
        {
            _refreshQueued = false;
            _ = RefreshAsync();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Loads the view off the UI thread and applies it. A refresh requested while a load runs is not cancelled: it
    /// runs once more after that load, so a stream of changes cannot starve a slow status. UI thread only.
    /// </summary>
    private async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                RefreshCount++;
                var root = _workspace?.Root.Path.Value;
                var workspace = _workspace?.Root;
                var generation = _generation;
                var cts = _loadCts = new CancellationTokenSource();
                GitView view;
                try
                {
                    // No ConfigureAwait: the loop resumes on the UI thread, which owns the refresh state.
                    view = await Task.Run(() => LoadAsync(root, workspace, cts.Token), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (generation == _generation)
                {
                    Apply(view);
                }
            }
            while (_refreshAgain);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task<GitView> LoadAsync(string? root, WorkspaceRoot? workspace, CancellationToken ct)
    {
        if (root is null)
        {
            return GitView.NoFolder;
        }
        var repo = await GitRepository.DetectAsync(_git, root, ct).ConfigureAwait(false);
        switch (repo.State)
        {
            case GitRepositoryState.NotARepository:
                return GitView.Unavailable(root, "Not in a Git repository", GitHint);
            case GitRepositoryState.GitMissing:
                return GitView.Unavailable(root, "Git is not installed", null);
            case GitRepositoryState.Failed:
                return GitView.Unavailable(root, "Git could not answer", repo.Error?.Message);
        }

        var trusted = workspace is not null && _engine.IsTrusted(workspace);
        var status = await GitWorkspaceView.StatusAsync(_git, root, repo.WorkspacePrefix, trusted, ct).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return status.Error.Details?.GetValueOrDefault("reason") == GitHooks.UntrustedReason
                ? GitView.Untrusted(root, status.Error.Message)
                : GitView.Unavailable(root, "Git status failed", status.Error.Message);
        }
        var branches = await GitBranches.ListAsync(_git, root, ct).ConfigureAwait(false);

        var staged = new List<GitItem>();
        var unstaged = new List<GitItem>();
        var untracked = new List<GitItem>();
        var stagedTotal = 0;
        var unstagedTotal = 0;
        var untrackedTotal = 0;
        foreach (var entry in status.Value.Entries)
        {
            if (entry.IsStaged)
            {
                stagedTotal++;
                Add(staged, new GitItem(entry.Path, Label(entry.Index, entry.Path)));
            }
            if (entry.IsUnstaged || entry.Kind == GitStatusEntryKind.Unmerged)
            {
                unstagedTotal++;
                Add(unstaged, new GitItem(entry.Path, Label(entry.Kind == GitStatusEntryKind.Unmerged ? GitFileState.Unmerged : entry.Worktree, entry.Path)));
            }
            if (entry.Kind == GitStatusEntryKind.Untracked)
            {
                untrackedTotal++;
                Add(untracked, new GitItem(entry.Path, "? " + entry.Path));
            }
        }

        var branchItems = new List<GitItem>();
        var branchTotal = 0;
        if (branches.IsSuccess)
        {
            foreach (var branch in branches.Value.Where(b => !b.IsRemote))
            {
                branchTotal++;
                Add(branchItems, new GitItem(branch.Name, (branch.IsCurrent ? "* " : "  ") + branch.Name));
            }
        }

        var head = status.Value.Branch;
        var summary = "Branch: " + (head.Head ?? "unknown");
        if (head.Ahead > 0 || head.Behind > 0)
        {
            summary += $"  ahead {head.Ahead}, behind {head.Behind}";
        }
        return new GitView(
            root,
            true,
            repo.WorkspacePrefix,
            repo.GitDirectory,
            summary,
            branches.IsSuccess ? null : branches.Error.Message,
            new GitGroup(staged, stagedTotal),
            new GitGroup(unstaged, unstagedTotal),
            new GitGroup(untracked, untrackedTotal),
            new GitGroup(branchItems, branchTotal));
    }

    private void Apply(GitView view)
    {
        _view = view;
        _applying++;
        try
        {
            _summary.Text = view.Summary;
            TrustButton.IsVisible = view.NeedsTrust;
            StatusLoaded = view.Root is not null;
            SetNote(_message, _actionError ?? _watchError ?? view.Message ?? CleanMessage(view));
            _stagedHeader.Text = Header("Staged", view.Staged);
            _unstagedHeader.Text = Header("Unstaged", view.Unstaged);
            _untrackedHeader.Text = Header("Untracked", view.Untracked);
            SetItems(_staged, view.Staged.Items);
            SetItems(_unstaged, view.Unstaged.Items);
            SetItems(_untracked, view.Untracked.Items);
            SetBranches(view.Branches.Items);
        }
        finally
        {
            _applying--;
        }
        UpdateActions();
        UpdateWatch(view.GitDirectory);
        ShowDiff(_diffScope, Selected(_diffScope == GitDiffScope.Staged ? _staged : _unstaged));
        Applied?.Invoke();
    }

    private void UpdateWatch(string? gitDirectory)
    {
        if (gitDirectory == _watchedDirectory)
        {
            return;
        }
        _watch?.Dispose();
        _watch = null;
        _watchedDirectory = gitDirectory;
        _watchError = null;
        if (gitDirectory is null)
        {
            return;
        }
        try
        {
            _watch = new GitMetadataWatch(gitDirectory, OnGitMetadataChanged);
        }
        catch (IOException ex)
        {
            _watchError = "Automatic refresh is off: " + ex.Message + " Use Refresh.";
        }
    }

    private void OnSelectionChanged(GitDiffScope scope, ListBox list)
    {
        if (_applying > 0)
        {
            return;
        }
        _diffScope = scope;
        ShowDiff(scope, Selected(list));
    }

    private void OnUntrackedSelectionChanged()
    {
        if (_applying > 0)
        {
            return;
        }
        _diffCts?.Cancel();
        _diffGeneration++;
            SetDiff([], Selected(_untracked).Count == 0 ? DiffHint : "Untracked files have no diff. Stage them to see their changes.");
    }

    private void ShowDiff(GitDiffScope scope, IReadOnlyList<string> paths)
    {
        _diffCts?.Cancel();
        var generation = ++_diffGeneration;
        var root = _view.Root;
        var workspace = _workspace?.Root;
        if (root is null || paths.Count == 0)
        {
            SetDiff([], _view.IsRepository ? DiffHint : NoDiffHint);
            return;
        }
        if (paths.Count > MaxDiffPaths)
        {
            SetDiff([], $"Select at most {MaxDiffPaths} files to diff at once.");
            return;
        }
        var cts = _diffCts = new CancellationTokenSource();
        _ = LoadDiffAsync(root, workspace, scope, paths, generation, cts.Token);
    }

    private async Task LoadDiffAsync(string root, WorkspaceRoot? workspace, GitDiffScope scope, IReadOnlyList<string> paths, int generation, CancellationToken ct)
    {
        List<DiffLine> lines;
        string? note;
        var variant = ActualThemeVariant ?? Application.Current?.ActualThemeVariant ?? ThemeVariant.Light;
        try
        {
            var patch = await Task.Run(
                () => GitWorkspaceView.PatchAsync(_git, root, scope, null, paths, workspace is not null && _engine.IsTrusted(workspace), ct),
                ct).ConfigureAwait(false);
            lines = patch.IsSuccess ? ToDiffLines(patch.Value.Text, variant) : [];
            note = !patch.IsSuccess ? patch.Error.Message : lines.Count == 0 ? NoTextChanges : null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await _dispatcher.InvokeAsync(() =>
        {
            if (generation == _diffGeneration)
            {
                SetDiff(lines, note);
            }
        });
    }

    private void SetDiff(List<DiffLine> lines, string? note)
    {
        _diff.ItemsSource = lines;
        SetNote(_diffNote, note);
        Applied?.Invoke();
    }

    private static TextBlock DiffRow(DiffLine? line)
    {
        var text = new TextBlock { Text = line?.Text, FontFamily = Monospace };
        if (line?.Brush is { } brush)
        {
            // Unchanged lines keep the theme's colour; a null foreground would leave them unpainted.
            text.Foreground = brush;
        }

        return text;
    }

    /// <summary>Turns a patch into coloured lines, capped at <see cref="MaxDiffLines"/> with a note for the rest.</summary>
    private static List<DiffLine> ToDiffLines(string text, ThemeVariant variant)
    {
        var all = text.Split('\n');
        var count = Math.Min(all.Length, MaxDiffLines);
        var lines = new List<DiffLine>(count + 1);
        for (var i = 0; i < count; i++)
        {
            lines.Add(new DiffLine(all[i], BrushFor(all[i], variant)));
        }
        if (all.Length > count)
        {
            lines.Add(new DiffLine($"... {all.Length - count} more lines not shown", Brushes.Gray));
        }
        return lines;
    }

    private static IBrush? BrushFor(string line, ThemeVariant variant) => line switch
    {
        _ when line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) => Brushes.Gray,
        _ when line.StartsWith('+') => DiffPalette.BrushOf(DiffRole.Added, variant),
        _ when line.StartsWith('-') => DiffPalette.BrushOf(DiffRole.Removed, variant),
        _ when line.StartsWith("@@", StringComparison.Ordinal) => DiffPalette.BrushOf(DiffRole.HunkHeader, variant),
        _ => null,
    };

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _editor.Focus();
            e.Handled = true;
        }
    }

    private void OnCommitBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Application.Current?.PlatformSettings is { } platform && e.KeyModifiers == platform.HotkeyConfiguration.CommandModifiers)
        {
            Invoke(CommitCommand);
            e.Handled = true;
        }
    }

    private void OnNewBranchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Invoke(CreateBranchCommand);
            e.Handled = true;
        }
    }

    private void Invoke(string commandId) => _ = _engine.Commands.InvokeAsync(commandId, null, CommandContext.Desktop, CancellationToken.None);

    private Control BuildHeader()
    {
        RefreshButton = MakeButton("Refresh", RefreshCommand);
        TrustButton = MakeButton("Trust this folder", TrustFolderCommand);
        TrustButton.IsVisible = false;
        SwitchButton = MakeButton("Switch", SwitchBranchCommand);
        CreateButton = MakeButton("Create", CreateBranchCommand);
        _newBranchRow.Children.Add(_newBranch);
        _newBranchRow.Children.Add(CreateButton);
        var header = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2, Margin = new Thickness(8, 4) };
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _summary, _branches, SwitchButton, RefreshButton, TrustButton } };
        header.Children.Add(top);
        header.Children.Add(_newBranchRow);
        header.Children.Add(_message);
        DockPanel.SetDock(header, Dock.Top);
        return header;
    }

    private Control BuildBody()
    {
        StageButton = MakeButton("Stage", StageCommand);
        UnstageButton = MakeButton("Unstage", UnstageCommand);
        CommitButton = MakeButton("Commit", CommitCommand);
        UpdateActions();

        _commitMessage.KeyDown += OnCommitBoxKeyDown;
        _newBranch.KeyDown += OnNewBranchKeyDown;
        _commitMessage.PropertyChanged += OnTextPropertyChanged;
        _newBranch.PropertyChanged += OnTextPropertyChanged;
        _staged.SelectionChanged += (_, _) => { UpdateActions(); OnSelectionChanged(GitDiffScope.Staged, _staged); };
        _unstaged.SelectionChanged += (_, _) => { UpdateActions(); OnSelectionChanged(GitDiffScope.Unstaged, _unstaged); };
        _untracked.SelectionChanged += (_, _) => { UpdateActions(); OnUntrackedSelectionChanged(); };
        _branches.SelectionChanged += (_, _) =>
        {
            _newBranchRow.IsVisible = _branches.SelectedItem is GitItem { Key: NewBranchKey };
            UpdateActions();
        };

        var changes = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { StageButton, UnstageButton } },
                _stagedHeader, _staged,
                _unstagedHeader, _unstaged,
                _untrackedHeader, _untracked,
            },
        };
        var commit = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                _commitMessage,
                CommitButton,
            },
        };
        _diffNote.Margin = new Thickness(4);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("280,*,260"),
        };
        var left = new ScrollViewer { Content = changes, Padding = new Thickness(8) };
        var middle = new DockPanel();
        DockPanel.SetDock(_diffNote, Dock.Top);
        middle.Children.Add(_diffNote);
        middle.Children.Add(_diff);
        var right = new ScrollViewer { Content = commit, Padding = new Thickness(8) };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(middle);
        grid.Children.Add(right);
        return grid;
    }

    /// <summary>
    /// An action is enabled only when it can act now: a repository, a selection it applies to, or the text it needs.
    /// A click on a disabled action is never silently ignored, because the action shows its reason in the message line.
    /// </summary>
    private void UpdateActions()
    {
        var repository = _view.IsRepository;
        StageButton.IsEnabled = repository && Selected(_unstaged, _untracked).Count > 0;
        UnstageButton.IsEnabled = repository && Selected(_staged).Count > 0;
        CommitButton.IsEnabled = repository && _view.Staged.Total > 0 && !string.IsNullOrWhiteSpace(_commitMessage.Text);
        SwitchButton.IsEnabled = repository && SwitchTarget() is not null;
        CreateButton.IsEnabled = repository && !string.IsNullOrWhiteSpace(_newBranch.Text);
    }

    private void OnTextPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty)
        {
            UpdateActions();
        }
    }

    /// <summary>The branch to switch to: a selected branch other than the current one; null otherwise.</summary>
    private string? SwitchTarget() =>
        _branches.SelectedItem is GitItem { Key: not NewBranchKey } item && !item.Label.StartsWith("* ", StringComparison.Ordinal) ? item.Key : null;

    /// <summary>Replaces the branch choices, keeping "New branch…" selected while the user is naming a branch; otherwise selects the current branch.</summary>
    private void SetBranches(IReadOnlyList<GitItem> items)
    {
        var all = items.Append(NewBranchItem).ToList();
        if (_branches.ItemsSource is IReadOnlyList<GitItem> old && old.SequenceEqual(all))
        {
            return;
        }
        var naming = _branches.SelectedItem is GitItem { Key: NewBranchKey };
        _branches.ItemsSource = all;
        _branches.SelectedItem = naming ? NewBranchItem : items.FirstOrDefault(item => item.Label.StartsWith("* ", StringComparison.Ordinal));
    }

    /// <summary>A text line that is hidden when empty, so an empty panel leaves no blank band.</summary>
    private static void SetNote(TextBlock block, string? text)
    {
        block.Text = text ?? string.Empty;
        block.IsVisible = !string.IsNullOrEmpty(text);
    }

    private static string? CleanMessage(GitView view) =>
        view.IsRepository && view.Staged.Total + view.Unstaged.Total + view.Untracked.Total == 0 ? "Working tree clean." : null;

    private Button MakeButton(string text, string commandId)
    {
        var button = new Button { Content = text, Name = commandId.Replace('.', '-') };
        button.Click += (_, _) => Invoke(commandId);
        return button;
    }

    private static ListBox ItemList(SelectionMode mode = SelectionMode.Multiple | SelectionMode.Toggle) => new()
    {
        SelectionMode = mode,
        ItemTemplate = ItemTemplate,
        MaxHeight = 160,
    };

    private static List<string> Selected(params ListBox[] lists) =>
        lists.SelectMany(list => list.SelectedItems?.OfType<GitItem>().Select(item => item.Key) ?? []).ToList();

    private static IReadOnlyList<string> Keys(ListBox list) =>
        list.ItemsSource is IEnumerable<GitItem> items ? items.Select(item => item.Key).ToList() : [];

    private static void Select(ListBox list, IReadOnlyList<string> keys)
    {
        list.SelectedItems?.Clear();
        if (list.ItemsSource is not IEnumerable<GitItem> items)
        {
            return;
        }
        foreach (var item in items.Where(item => keys.Contains(item.Key)))
        {
            list.SelectedItems?.Add(item);
        }
    }

    private static void SetItems(ListBox list, IReadOnlyList<GitItem> items)
    {
        if (list.ItemsSource is IReadOnlyList<GitItem> old && old.SequenceEqual(items))
        {
            return;
        }
        var keep = Selected(list).ToHashSet();
        list.ItemsSource = items;
        list.SelectedItems?.Clear();
        foreach (var item in items.Where(item => keep.Contains(item.Key)))
        {
            list.SelectedItems?.Add(item);
        }
    }

    private static void Add(List<GitItem> items, GitItem item)
    {
        if (items.Count < MaxRowsPerGroup)
        {
            items.Add(item);
        }
    }

    private static string Label(GitFileState state, string path) => state switch
    {
        GitFileState.Modified => "M " + path,
        GitFileState.Added => "A " + path,
        GitFileState.Deleted => "D " + path,
        GitFileState.Renamed => "R " + path,
        GitFileState.Copied => "C " + path,
        GitFileState.TypeChanged => "T " + path,
        GitFileState.Unmerged => "U " + path,
        _ => "  " + path,
    };

    private static string Header(string title, GitGroup group) =>
        group.Total > group.Items.Count
            ? $"{title} ({group.Total}, showing {group.Items.Count})"
            : $"{title} ({group.Total})";

    private static OperationResult<Unit> NotRepository() =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "This folder is not in a Git repository.");

    private static OperationResult<Unit> Empty(string message) =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, message);

    private sealed record GitItem(string Key, string Label);

    private sealed record GitGroup(IReadOnlyList<GitItem> Items, int Total)
    {
        public static readonly GitGroup Empty = new([], 0);
    }

    private sealed record DiffLine(string Text, IBrush? Brush);

    private sealed record Request(
        string? Root,
        bool IsRepository,
        string? Prefix,
        IReadOnlyList<string> Stageable,
        IReadOnlyList<string> Staged,
        string Message,
        string? Branch,
        string NewBranch,
        WorkspaceRoot? Workspace);

    private sealed record GitView(
        string? Root,
        bool IsRepository,
        string? Prefix,
        string? GitDirectory,
        string Summary,
        string? Message,
        GitGroup Staged,
        GitGroup Unstaged,
        GitGroup Untracked,
        GitGroup Branches,
        bool NeedsTrust = false)
    {
        public static readonly GitView NoFolder = Unavailable(null, "No folder is open", GitHint);

        public static GitView Unavailable(string? root, string summary, string? message) =>
            new(root, false, null, null, summary, message, GitGroup.Empty, GitGroup.Empty, GitGroup.Empty, GitGroup.Empty);

        /// <summary>The workspace's repository runs code that the user has not trusted; the panel offers the trust action.</summary>
        public static GitView Untrusted(string root, string message) =>
            new(root, false, null, null, "Untrusted repository", $"{message} Trusting this folder lets Gerris run its programs, build commands, Git hooks and language servers.", GitGroup.Empty, GitGroup.Empty, GitGroup.Empty, GitGroup.Empty, NeedsTrust: true);
    }
}
