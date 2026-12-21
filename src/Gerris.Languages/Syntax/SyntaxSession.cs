using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Syntax;

/// <summary>
/// G-102: schedules the syntax parses of one document. At most one parse runs at a time; a newer request cancels the
/// running parse, and a result for a version older than the newest request is discarded, never published. The newest
/// completed tree is the session's current tree and is what <see cref="RequestAsync"/> leases.
/// </summary>
/// <remarks>
/// The session keeps the chain of changes made since the current tree. A parse reparses incrementally through the whole
/// chain, one change at a time, so a burst of edits that supersedes parses still ends in one tree equal to a fresh
/// parse. The chain is used only while every change continues the previous one and it holds at most
/// <see cref="MaxChainLength"/> changes; otherwise the text is parsed from scratch.
/// Parses run on the thread pool, so a caller on the UI thread is never blocked by a parse.
/// </remarks>
public sealed class SyntaxSession : IDisposable
{
    /// <summary>The most changes an incremental parse reparses through; a longer chain is parsed from scratch.</summary>
    internal const int MaxChainLength = 64;

    private readonly SyntaxParser _parser;
    private readonly string _grammarId;
    private readonly Func<DocumentVersion, OperationResult<SyntaxTree>, Task>? _completionGate;
    private readonly object _lock = new();
    private readonly List<TaskCompletionSource<OperationResult<SyntaxLease>>> _waiters = [];
    private readonly List<ChainStep> _chain = [];

    private DocumentVersion _requested;
    private TextSnapshot? _requestedText;
    private SharedSyntaxTree? _current;
    private bool _chainBroken;
    private CancellationTokenSource? _inFlight;
    private (DocumentVersion Version, OperationError Error)? _failure;
    private bool _disposed;

    /// <summary>Creates a session for one document parsed with <paramref name="grammarId"/>.</summary>
    /// <param name="parser">The parser used for every parse of this session; it is not disposed by the session.</param>
    /// <param name="grammarId">The grammar id, e.g. <c>c-sharp</c>.</param>
    public SyntaxSession(SyntaxParser parser, string grammarId)
        : this(parser, grammarId, completionGate: null)
    {
    }

    /// <summary>Test seam: <paramref name="completionGate"/> is awaited after each native parse returns and before its result is considered.</summary>
    internal SyntaxSession(SyntaxParser parser, string grammarId, Func<DocumentVersion, OperationResult<SyntaxTree>, Task>? completionGate)
    {
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentException.ThrowIfNullOrWhiteSpace(grammarId);
        _parser = parser;
        _grammarId = grammarId;
        _completionGate = completionGate;
    }

    /// <summary>Test observation: the number of parses that started from scratch rather than from the current tree.</summary>
    internal int FullParseCount { get; private set; }

    /// <summary>Test observation: the number of native parses started, from scratch or incremental, by this session's parser.</summary>
    internal int NativeParseCount => _parser.NativeParseCount;

    /// <summary>
    /// Requests a tree of <paramref name="version"/> and completes with a lease of the first published tree whose version is at
    /// least <paramref name="version"/>. Completes immediately when the current tree already qualifies.
    /// </summary>
    /// <param name="version">The version whose text is <paramref name="snapshot"/>.</param>
    /// <param name="snapshot">The text of that version; it must not be released before the request completes.</param>
    /// <param name="change">
    /// The change from the previously requested version to <paramref name="version"/>, or null when it is not known.
    /// Pass every change, so an incremental reparse is possible.
    /// </param>
    /// <param name="cancellationToken">Cancels this request only; the parse it waits for keeps running for newer requests.</param>
    /// <returns>
    /// A lease the caller must dispose, or a failure: <see cref="ErrorCodes.StaleVersion"/> when <paramref name="version"/>
    /// is older than the newest requested version, <see cref="ErrorCodes.Cancelled"/> when cancelled or disposed, or the
    /// parse's own failure (e.g. <see cref="ErrorCodes.LimitExceeded"/>) for a version that failed to parse.
    /// </returns>
    public Task<OperationResult<SyntaxLease>> RequestAsync(DocumentVersion version, TextSnapshot snapshot, DocumentChange? change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (change is null)
        {
            lock (_lock)
            {
                BreakChain();
            }
        }
        else
        {
            Record(change, snapshot);
        }

        return RequestAsync(version, snapshot, cancellationToken);
    }

    /// <summary>
    /// Records one change made to the document without starting a parse. The change extends the chain of changes since the
    /// current tree when it starts where the chain ends; otherwise the chain is broken and the next parse is from scratch.
    /// </summary>
    /// <param name="change">The change; it must be recorded in order, once per version step.</param>
    /// <param name="after">The text of <see cref="DocumentChange.NewVersion"/>.</param>
    public void Record(DocumentChange change, TextSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(after);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_chainBroken && _chain.Count < MaxChainLength && ChainEnd is { } end && change.OldVersion == end)
            {
                _chain.Add(new ChainStep(change, after));
            }
            else
            {
                BreakChain();
            }
        }
    }

    /// <summary>
    /// Requests a tree of <paramref name="version"/> and completes like <see cref="RequestAsync(DocumentVersion, TextSnapshot, DocumentChange?, CancellationToken)"/>,
    /// parsing the changes already recorded with <see cref="Record"/>. The chain must lead to <paramref name="version"/>; otherwise the parse is from scratch.
    /// </summary>
    /// <param name="version">The version whose text is <paramref name="snapshot"/>.</param>
    /// <param name="snapshot">The text of that version; it must not be released before the request completes.</param>
    /// <param name="cancellationToken">Cancels this request only.</param>
    public async Task<OperationResult<SyntaxLease>> RequestAsync(DocumentVersion version, TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (cancellationToken.IsCancellationRequested)
        {
            return CancelledResult();
        }

        TaskCompletionSource<OperationResult<SyntaxLease>> waiter;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (version.Value < _requested.Value)
            {
                return OperationResult<SyntaxLease>.Failure(ErrorCodes.StaleVersion,
                    $"Version {version.Value} is older than the requested version {_requested.Value}.");
            }

            if (version.Value > _requested.Value)
            {
                Schedule(version, snapshot);
            }

            if (_current is { } current && current.Version.Value >= version.Value)
            {
                return LeaseOf(current);
            }

            if (_failure is { } failure && failure.Version.Value >= version.Value)
            {
                return OperationResult<SyntaxLease>.Failure(failure.Error);
            }

            waiter = new TaskCompletionSource<OperationResult<SyntaxLease>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(waiter);
        }

        using var registration = cancellationToken.Register(() => waiter.TrySetResult(CancelledResult()));
        return await waiter.Task.ConfigureAwait(false);
    }

    /// <summary>Cancels the running parse and fails the pending requests with <see cref="ErrorCodes.Cancelled"/>. Leases already handed out stay valid until disposed.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _inFlight?.Cancel();
            _current?.Release();
            _current = null;
            ResolveWaiters(shared: null, new OperationError(ErrorCodes.Cancelled, "The syntax session was disposed."));
        }
    }

    // Caller holds _lock. The chain must lead to the requested version; otherwise the next parse is from scratch.
    private void Schedule(DocumentVersion version, TextSnapshot snapshot)
    {
        if (ChainEnd != version)
        {
            BreakChain();
        }

        _requested = version;
        _requestedText = snapshot;
        if (_inFlight is { } running)
        {
            running.Cancel();
        }
        else
        {
            Start();
        }
    }

    // Caller holds _lock. The version the chain leads to: the last recorded change, else the current tree's version.
    private DocumentVersion? ChainEnd => _chain.Count > 0 ? _chain[^1].Change.NewVersion : _current?.Version;

    // Caller holds _lock. Drops the chain; the next parse is from scratch until a publish or a new chain from the current tree.
    private void BreakChain()
    {
        _chainBroken = true;
        _chain.Clear();
    }

    // Caller holds _lock and no parse is in flight.
    private void Start()
    {
        var version = _requested;
        var cancellation = new CancellationTokenSource();
        _inFlight = cancellation;
        Task<OperationResult<SyntaxTree>> first;
        if (_chainBroken || _current is null)
        {
            FullParseCount++;
            first = _parser.ParseAsync(_grammarId, _requestedText!, cancellation.Token);
        }
        else
        {
            // The chain is never empty here: every request after the current tree adds a step unless the chain is broken.
            // The reparse copies the current tree before it returns, so the tree cannot be disposed under it.
            first = _parser.ReparseAsync(_current.Tree, ChainSteps(_current.Tree), _requestedText!, cancellation.Token);
        }

        // Task.Run keeps the completion off the caller: an already finished parse would otherwise complete inline, under _lock.
        _ = Task.Run(() => FinishAsync(first, version, cancellation));
    }

    // Caller holds _lock. Step i starts from the text before it: the current tree's text for the first step, else the previous step's text.
    private SyntaxChangeStep[] ChainSteps(SyntaxTree current)
    {
        var steps = new SyntaxChangeStep[_chain.Count];
        var before = current.Snapshot;
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i] = new SyntaxChangeStep(_chain[i].Change, before);
            before = _chain[i].Text;
        }

        return steps;
    }

    private async Task FinishAsync(Task<OperationResult<SyntaxTree>> first, DocumentVersion version, CancellationTokenSource cancellation)
    {
        var result = await first.ConfigureAwait(false);
        if (_completionGate is not null)
        {
            await _completionGate(version, result).ConfigureAwait(false);
        }

        lock (_lock)
        {
            Complete(result, version, cancellation);
        }
    }

    // Caller holds _lock.
    private void Complete(OperationResult<SyntaxTree> result, DocumentVersion version, CancellationTokenSource cancellation)
    {
        _inFlight = null;
        cancellation.Dispose();
        if (_disposed)
        {
            DisposeResult(result);
            return;
        }

        if (version.Value < _requested.Value)
        {
            // Superseded: a newer request is waiting, so its parse starts now and this tree is freed at once.
            DisposeResult(result);
            Start();
            return;
        }

        if (!result.IsSuccess)
        {
            _failure = (version, result.Error!);
            ResolveWaiters(shared: null, result.Error!);
            return;
        }

        var previous = _current;
        var shared = new SharedSyntaxTree(result.Value, version);
        _current = shared;
        // Steps up to the published tree are now in it; later recorded steps still lead from it.
        _chain.RemoveAll(step => step.Change.NewVersion.Value <= version.Value);
        _chainBroken = false;
        _requestedText = null;
        _failure = null;
        previous?.Release();
        ResolveWaiters(shared, error: null);
    }

    // Caller holds _lock. Every waiter asked for a version no newer than the outcome, so all are resolved.
    private void ResolveWaiters(SharedSyntaxTree? shared, OperationError? error)
    {
        foreach (var waiter in _waiters)
        {
            if (shared is null)
            {
                waiter.TrySetResult(OperationResult<SyntaxLease>.Failure(error!));
                continue;
            }

            var lease = LeaseOf(shared).Value;
            if (!waiter.TrySetResult(OperationResult.Success(lease)))
            {
                lease.Dispose();
            }
        }

        _waiters.Clear();
    }

    private static void DisposeResult(OperationResult<SyntaxTree> result)
    {
        if (result.IsSuccess)
        {
            result.Value.Dispose();
        }
    }

    private static OperationResult<SyntaxLease> LeaseOf(SharedSyntaxTree shared)
    {
        shared.Retain();
        return OperationResult.Success(new SyntaxLease(shared));
    }

    private static OperationResult<SyntaxLease> CancelledResult() =>
        OperationResult<SyntaxLease>.Failure(ErrorCodes.Cancelled, "The syntax request was cancelled.");

    /// <summary>One change of the chain and the text of the version it leads to.</summary>
    private readonly record struct ChainStep(DocumentChange Change, TextSnapshot Text);
}
