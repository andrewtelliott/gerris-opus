using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Gerris.Debugging;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// The call stack: the session's threads and the frames of the selected thread. Frames load in pages of
/// <see cref="FramePageSize"/> and at most <see cref="MaxFrames"/> are listed. Selecting a frame updates
/// <see cref="DebugSelection"/> and opens its source at the frame's line. Results of a refresh that a newer refresh
/// has overtaken are dropped, so a frame from a previous stop is never listed.
/// </summary>
internal sealed class CallStackPanel : DockPanel
{
    /// <summary>Frames requested per page.</summary>
    public const int FramePageSize = 100;

    /// <summary>The most frames the list holds; a deeper stack is shown up to this many.</summary>
    public const int MaxFrames = 1000;

    private readonly DebugSelection _selection;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly ListBox _threads = new() { Name = "CallStackThreads", MaxHeight = 120 };
    private readonly ListBox _frames = new() { Name = "CallStackFrames" };
    private readonly Button _more = new() { Name = "CallStackMore", Content = "Load more frames", IsVisible = false };
    private readonly TextBlock _status = new() { Name = "CallStackStatus", FontSize = 11, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private string _sourceNote = string.Empty;
    private readonly List<FrameRow> _loadedFrames = [];
    private long _refresh;
    private int _threadId;
    private int _nextFrame;
    private bool _suppress;

    /// <summary>Creates the panel. The editor receives the caret when a frame's source is opened.</summary>
    public CallStackPanel(DebugSelection selection, EditorTabs tabs, CodeEditor editor)
    {
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));

        var stack = new StackPanel();
        stack.Children.Add(_threads);
        stack.Children.Add(_frames);
        stack.Children.Add(_more);
        stack.Children.Add(_status);
        Children.Add(stack);

        _threads.SelectionChanged += (_, _) => OnThreadPicked();
        _frames.SelectionChanged += (_, _) => OnFramePicked();
        _more.Click += (_, _) => LoadMoreAsync();
        _selection.Changed += () => _dispatcher.Post(() => Refresh());
    }

    /// <summary>Lists the threads and the selected thread's first page of frames. Nothing is listed when there is no stopped session.</summary>
    public async void Refresh()
    {
        var refresh = Interlocked.Increment(ref _refresh);
        var session = _selection.Session;
        if (session is null || session.State != DebugSessionState.Stopped)
        {
            ShowEmpty(session is null ? "No debug session." : "The program is running.");
            return;
        }

        var threads = await session.ListThreadsAsync();
        if (refresh != _refresh)
        {
            return;
        }

        if (threads.Error is { } threadError)
        {
            ShowEmpty(threadError.Message);
            return;
        }

        _suppress = true;
        _threads.ItemsSource = threads.Value.Select(t => new ThreadRow(t)).ToList();
        _threads.SelectedItem = _threads.ItemsSource.Cast<ThreadRow>().FirstOrDefault(r => r.Thread.Id == _selection.ThreadId);
        _suppress = false;

        var threadId = _selection.ThreadId ?? threads.Value.FirstOrDefault()?.Id;
        if (threadId is null)
        {
            ShowEmpty("The program has no threads.");
            return;
        }

        var page = await session.StackTraceAsync(threadId.Value, 0, FramePageSize);
        if (refresh != _refresh)
        {
            return;
        }

        if (page.Error is { } frameError)
        {
            ShowEmpty(frameError.Message);
            return;
        }

        _threadId = threadId.Value;
        _loadedFrames.Clear();
        _loadedFrames.AddRange(page.Value.Frames.Select(f => new FrameRow(f)));
        _nextFrame = page.Value.StartFrame + page.Value.Frames.Count;
        ShowFrames(page.Value.HasMore);
    }

    /// <summary>Appends the next page of the thread's frames, up to <see cref="MaxFrames"/>.</summary>
    private async void LoadMoreAsync()
    {
        var session = _selection.Session;
        if (session is null || _loadedFrames.Count >= MaxFrames)
        {
            return;
        }

        var refresh = _refresh;
        var page = await session.StackTraceAsync(_threadId, _nextFrame, FramePageSize);
        if (refresh != _refresh)
        {
            return;
        }

        if (page.Error is { } error)
        {
            _status.Text = error.Message;
            return;
        }

        _loadedFrames.AddRange(page.Value.Frames.Select(f => new FrameRow(f)));
        _nextFrame = page.Value.StartFrame + page.Value.Frames.Count;
        ShowFrames(page.Value.HasMore);
    }

    private void ShowFrames(bool hasMore)
    {
        _suppress = true;
        _frames.ItemsSource = _loadedFrames.ToList();
        _frames.SelectedItem = _loadedFrames.FirstOrDefault(r => r.Frame.Handle == _selection.Frame);
        _suppress = false;
        var capped = _loadedFrames.Count >= MaxFrames;
        _more.IsVisible = hasMore && !capped;
        var listStatus = _loadedFrames.Count == 0
            ? "No stack frames."
            : capped && hasMore ? $"Showing the first {MaxFrames} frames." : string.Empty;
        ShowStatus(listStatus);
    }

    /// <summary>Shows the list's status with the note of the last frame selection; both survive the refresh that selecting causes.</summary>
    private void ShowStatus(string listStatus) =>
        _status.Text = string.Join(" ", new[] { listStatus, _sourceNote }.Where(s => s.Length > 0));

    private void OnThreadPicked()
    {
        if (!_suppress && _threads.SelectedItem is ThreadRow row)
        {
            _selection.SelectThread(row.Thread.Id);
        }
    }

    private void OnFramePicked()
    {
        if (_suppress || _frames.SelectedItem is not FrameRow row)
        {
            return;
        }

        if (!_selection.SelectFrame(row.Frame.Handle))
        {
            _sourceNote = "This frame is from an earlier stop. Refresh the stack.";
            ShowStatus(string.Empty);
            return;
        }

        OpenSource(row.Frame);
    }

    /// <summary>Opens the frame's source file and places the caret on its line; frames without a source are skipped.</summary>
    private void OpenSource(DebugStackFrame frame)
    {
        _sourceNote = string.Empty;
        var path = frame.Source?.Path;
        if (string.IsNullOrEmpty(path))
        {
            _sourceNote = "This frame has no source file.";
            ShowStatus(string.Empty);
            return;
        }

        var opened = _tabs.Open(path);
        if (opened.Error is { } error)
        {
            _sourceNote = error.Message;
            ShowStatus(string.Empty);
            return;
        }

        var session = _editor.Session!;
        var line = Math.Max(1, frame.Line ?? 1);
        session.GoTo(Math.Min(line, session.Mirror.Snapshot.LineCount), frame.Column);
        _editor.TextArea.Caret.BringCaretToView();
    }

    private void ShowEmpty(string message)
    {
        _suppress = true;
        _threads.ItemsSource = Array.Empty<ThreadRow>();
        _frames.ItemsSource = Array.Empty<FrameRow>();
        _suppress = false;
        _loadedFrames.Clear();
        _more.IsVisible = false;
        _sourceNote = string.Empty;
        _status.Text = message;
    }

    private sealed record ThreadRow(DebugThread Thread)
    {
        public override string ToString() => $"{Thread.Name ?? "Thread"} ({Thread.Id})";
    }

    private sealed record FrameRow(DebugStackFrame Frame)
    {
        public override string ToString() => Frame.Line is { } line ? $"{Frame.Name}:{line}" : Frame.Name;
    }
}
