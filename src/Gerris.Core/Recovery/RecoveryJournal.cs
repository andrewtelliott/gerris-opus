using System.Runtime.InteropServices;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Recovery;

/// <summary>
/// Bounds of a <see cref="RecoveryJournal"/>. Sizes are entry file sizes (a small header plus two bytes per UTF-16
/// code unit). The caps apply to the running session's entries; entries awaiting recovery are held to the same caps
/// separately, so the directory never exceeds twice these values.
/// </summary>
public sealed record RecoveryLimits
{
    public static RecoveryLimits Default { get; } = new();

    /// <summary>Total size of all entries; the least recently written entries are evicted to stay below it.</summary>
    public long MaxTotalBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Number of entries; the least recently written entries are evicted to stay below it.</summary>
    public int MaxEntries { get; init; } = 64;

    /// <summary>Largest single entry; a document needing more is not journaled.</summary>
    public long MaxDocumentBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>A snapshot is written once edits have been quiet for this long…</summary>
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>…or at the latest this long after the first unwritten edit, so continuous typing cannot starve it.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(10);
}

public enum RecoverySkipReason
{
    /// <summary>The document exceeds <see cref="RecoveryLimits.MaxDocumentBytes"/> (or the total cap).</summary>
    DocumentTooLarge,

    /// <summary>The document's entry was removed to make room for more recently edited documents.</summary>
    Evicted,

    /// <summary>The journal directory could not be written (read-only, full, removed).</summary>
    WriteFailed,
}

/// <summary>Why a dirty tracked document currently has no up-to-date journal entry.</summary>
public sealed record RecoverySkip(string Path, RecoverySkipReason Reason, string Message);

/// <summary>Unsaved text left behind by an interrupted session.</summary>
/// <param name="Path">Canonical absolute path of the document's file.</param>
/// <param name="Version">Document version the snapshot was taken at (in the interrupted session).</param>
/// <param name="TextLength">Length of the unsaved text in UTF-16 code units.</param>
/// <param name="Disk">Disk state the unsaved text was based on (the file as last loaded or saved).</param>
/// <param name="Bytes">Size of the entry file.</param>
public sealed record RecoveryEntry(string Path, DocumentVersion Version, DocumentFormat Format, int TextLength, DateTimeOffset CapturedAt, FileStamp Disk, long Bytes)
{
    internal string FileName { get; init; } = string.Empty;

    /// <summary>Workspace-relative path at capture time; recovery resolves it against the current workspace root.</summary>
    internal string RelativePath { get; init; } = string.Empty;
}

/// <param name="ChangedOnDisk">
/// The file is no longer what the unsaved text was based on. Both survive: the file is untouched and the document
/// holds the recovered text as an undoable edit on top of the file's current content.
/// </param>
public sealed record RecoveredDocument(OpenDocument Document, bool ChangedOnDisk);

/// <summary>
/// Crash recovery for unsaved text. Every tracked dirty document is snapshotted (full text plus path, version and
/// format) into one file of the journal directory, debounced and written atomically on a timer thread; the entry is
/// removed as soon as the document is saved, undone back to its saved content, closed or untracked.
/// <para>
/// Every session lives in its own folder below the journal root, named after the session, holding a session marker
/// that stays open exclusively while the journal lives. Running sessions on one root never see each other's entries.
/// A clean shutdown (<see cref="EndSession"/>) deletes this session's entries and folder, whereas <see cref="Dispose"/>
/// (like a crash) leaves both. <see cref="Open"/> adopts the folders whose marker no running journal holds: their valid
/// entries move into the new session and become <see cref="Recoverable"/>. They stay listed across further sessions
/// until recovered or discarded; a clean shutdown with entries still listed keeps the marker, so they are offered again.
/// </para>
/// <para>
/// Entries are not flushed to stable storage: the journal protects against the process dying, and a file damaged by
/// a power loss fails validation and is dropped. Text is stored as UTF-16 code units in machine byte order, so
/// unpaired surrogates survive and a directory is only valid on the machine that wrote it.
/// </para>
/// </summary>
public sealed class RecoveryJournal : IDisposable
{
    private const string MarkerName = "session.marker";
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string EntryExtension = ".gerris-recovery";
    private const string TempExtension = ".tmp";
    private const uint Magic = 0x314A5247; // "GRJ1"

    private readonly string _directory;
    private readonly string _markerPath;
    private readonly RecoveryLimits _limits;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly string _session;

    /// <summary>Guards tracking and scheduling state. Taken inside document locks, so never held across I/O.</summary>
    private readonly Lock _gate = new();

    /// <summary>Serializes all file operations and entry bookkeeping. Acquired before <see cref="_gate"/>, never after.</summary>
    private readonly Lock _io = new();
    private readonly Dictionary<Document, Tracked> _tracked = new();
    private readonly List<Tracked> _pending = [];
    private readonly List<Tracked> _live = [];
    private readonly List<RecoveryEntry> _recoverable;
    private FileStream _marker;
    private long _firstPendingTimestamp;
    private long _liveBytes;
    private long _sequence;
    private int _nextOrdinal;
    private volatile bool _disposed;

    private RecoveryJournal(string directory, FileStream marker, bool interrupted, List<RecoveryEntry> recoverable, RecoveryLimits limits, TimeProvider time)
    {
        _directory = directory;
        _session = Path.GetFileName(directory);
        _markerPath = Path.Combine(directory, MarkerName);
        _marker = marker;
        PreviousSessionInterrupted = interrupted;
        _recoverable = recoverable;
        _limits = limits;
        _time = time;
        _timer = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True when the previous session on this directory did not end with <see cref="EndSession"/>.</summary>
    public bool PreviousSessionInterrupted { get; }

    /// <summary>Entries left by interrupted sessions and not yet recovered or discarded, oldest first.</summary>
    public IReadOnlyList<RecoveryEntry> Recoverable
    {
        get
        {
            lock (_io)
            {
                return [.. _recoverable];
            }
        }
    }

    /// <summary>Tracked dirty documents that are not (fully) protected right now, with the reason. One per document.</summary>
    public IReadOnlyList<RecoverySkip> Skipped
    {
        get
        {
            lock (_io)
            {
                lock (_gate)
                {
                    return [.. _tracked.Values.Select(t => t.Skip).OfType<RecoverySkip>()];
                }
            }
        }
    }

    /// <summary>
    /// Starts a session in its own folder below <paramref name="root"/> (created when missing), adopting what abandoned
    /// sessions left there. Folders held by running journals are left alone. Fails with <c>permission_denied</c> when
    /// the folder cannot be written; the host then runs without recovery.
    /// </summary>
    public static OperationResult<RecoveryJournal> Open(string root, RecoveryLimits? limits = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        limits ??= RecoveryLimits.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxTotalBytes, 1L);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxDocumentBytes, 1L);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.QuietPeriod, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxDelay, limits.QuietPeriod);

        var full = Path.GetFullPath(root);
        var directory = Path.Combine(full, Guid.NewGuid().ToString("N"));
        FileStream? marker = null;
        try
        {
            Directory.CreateDirectory(directory);
            RestrictToOwner(full, PrivateDirectoryMode);
            RestrictToOwner(directory, PrivateDirectoryMode);
            marker = OpenMarker(Path.Combine(directory, MarkerName));
            var (recoverable, interrupted) = Adopt(full, directory, limits);
            return OperationResult.Success(new RecoveryJournal(directory, marker, interrupted, recoverable, limits, time ?? TimeProvider.System));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            marker?.Dispose();
            return OperationResult<RecoveryJournal>.Failure(OperationError.FromException(exception));
        }
    }

    /// <summary>
    /// Journals <paramref name="open"/> from now on, whenever it is dirty. Idempotent. Cheap: nothing is read or
    /// written on the calling thread.
    /// </summary>
    public void Track(OpenDocument open)
    {
        ArgumentNullException.ThrowIfNull(open);
        Tracked tracked;
        lock (_gate)
        {
            if (_disposed || _tracked.ContainsKey(open.Document))
            {
                return;
            }

            tracked = new Tracked(this, open, $"{_session}-{++_nextOrdinal}{EntryExtension}");
            _tracked.Add(open.Document, tracked);
            tracked.Attach();
        }

        if (open.Document.IsDirty)
        {
            Enqueue(tracked, immediately: false);
        }
    }

    /// <summary>
    /// Stops journaling <paramref name="open"/> and removes its entry (on the timer thread). Call it when the
    /// document was closed; the signature fits a registry's close notification.
    /// </summary>
    public void Untrack(OpenDocument open)
    {
        ArgumentNullException.ThrowIfNull(open);
        Tracked? tracked;
        lock (_gate)
        {
            if (!_tracked.Remove(open.Document, out tracked))
            {
                return;
            }
        }

        tracked.Detach();
        Enqueue(tracked, immediately: true);
    }

    /// <summary>Brings every entry with a pending change up to date now instead of when the debounce timer fires.</summary>
    public void Flush()
    {
        lock (_io)
        {
            Tracked[] batch;
            lock (_gate)
            {
                if (_disposed || _pending.Count == 0)
                {
                    return;
                }

                batch = [.. _pending];
                _pending.Clear();
                foreach (var tracked in batch)
                {
                    tracked.Queued = false;
                }
            }

            Process(batch);
        }
    }

    /// <summary>The unsaved text of <paramref name="entry"/>, e.g. to offer it when its file no longer exists.</summary>
    public OperationResult<string> ReadText(RecoveryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_io)
        {
            if (!_recoverable.Contains(entry))
            {
                return OperationResult<string>.Failure(NotListed(entry));
            }

            try
            {
                using var stream = File.OpenRead(EntryPath(entry.FileName));
                if (ReadHeader(stream) != entry)
                {
                    return OperationResult<string>.Failure(ErrorCodes.InvalidState, $"The recovery entry for '{entry.Path}' is damaged.",
                        new Dictionary<string, string> { ["reason"] = "entry_damaged" });
                }

                return OperationResult.Success(string.Create(entry.TextLength, stream,
                    static (span, source) => source.ReadExactly(MemoryMarshal.AsBytes(span))));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
            {
                return OperationResult<string>.Failure(OperationError.FromException(exception));
            }
        }
    }

    /// <summary>
    /// Opens the entry's file through <paramref name="documents"/> and replaces the document's content with the
    /// unsaved text as one undoable edit, which leaves it dirty; the entry's format is restored too. The document is
    /// then tracked and journaled in this session before the old entry is deleted, so the text is never unprotected.
    /// <para>
    /// When the file is gone the result is <c>not_found</c> (reason <c>file_missing</c>) and the entry is kept:
    /// <see cref="ReadText"/> still returns the text. When the file changed since the snapshot,
    /// <see cref="RecoveredDocument.ChangedOnDisk"/> reports it and undo returns to the file's content.
    /// </para>
    /// </summary>
    public OperationResult<RecoveredDocument> Recover(RecoveryEntry entry, DocumentRegistry documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var text = ReadText(entry);
        if (!text.IsSuccess)
        {
            return OperationResult<RecoveredDocument>.Failure(text.Error);
        }

        var opened = documents.Open(entry.RelativePath);
        if (!opened.IsSuccess)
        {
            return opened.Error.Code == ErrorCodes.NotFound
                ? OperationResult<RecoveredDocument>.Failure(ErrorCodes.NotFound,
                    $"'{entry.Path}' no longer exists; its unsaved text is still in the recovery journal.",
                    new Dictionary<string, string> { ["reason"] = "file_missing" })
                : OperationResult<RecoveredDocument>.Failure(opened.Error);
        }

        var open = opened.Value;
        var document = open.Document;
        var changedOnDisk = open.DiskStamp != entry.Disk;
        var (version, current) = document.Current;
        if (document.IsDirty)
        {
            return OperationResult<RecoveredDocument>.Failure(ErrorCodes.Conflict,
                $"'{entry.Path}' has unsaved changes. Save or discard them before recovering this entry.",
                new Dictionary<string, string> { ["reason"] = "unsaved_changes" });
        }

        var applied = document.ApplyEdits(version, [TextEdit.Replace(0, current.Length, text.Value)]);
        if (!applied.IsSuccess)
        {
            return OperationResult<RecoveredDocument>.Failure(applied.Error);
        }

        document.Format = entry.Format;
        if (changedOnDisk)
        {
            // The text is based on the disk state it was captured against: saving must conflict until the user decides.
            open.DiskStamp = entry.Disk;
        }

        Track(open);
        lock (_io)
        {
            Tracked? tracked;
            lock (_gate)
            {
                _tracked.TryGetValue(document, out tracked);
            }

            if (tracked is not null)
            {
                Process([tracked]);
                // The current session may have a smaller cap or a write failure. Keep the only durable copy.
                if (tracked.HasEntry && tracked.Skip is null)
                {
                    Remove(entry);
                }
            }
        }

        return OperationResult.Success(new RecoveredDocument(open, changedOnDisk));
    }

    /// <summary>Deletes one recoverable entry without restoring it.</summary>
    public OperationResult<Unit> Discard(RecoveryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_io)
        {
            if (!_recoverable.Contains(entry))
            {
                return OperationResult<Unit>.Failure(NotListed(entry));
            }

            return Remove(entry) is { } error ? OperationResult<Unit>.Failure(error) : OperationResult.Success();
        }
    }

    /// <summary>Deletes every recoverable entry; reports the first one that could not be deleted (it stays listed).</summary>
    public OperationResult<Unit> DiscardAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_io)
        {
            OperationError? error = null;
            foreach (var entry in _recoverable.ToArray())
            {
                var failed = Remove(entry);
                error ??= failed;
            }

            return error is null ? OperationResult.Success() : OperationResult<Unit>.Failure(error);
        }
    }

    /// <summary>
    /// Clean shutdown: deletes this session's entries and, unless interrupted sessions' entries are still awaiting
    /// recovery, the session marker, then releases the journal. Has no effect once disposed.
    /// </summary>
    public OperationResult<Unit> EndSession()
    {
        lock (_io)
        {
            if (!Stop())
            {
                return OperationResult.Success();
            }

            OperationError? error = null;
            foreach (var tracked in _live.ToArray())
            {
                var failed = Drop(tracked);
                error ??= failed;
            }

            _marker.Dispose();
            if (error is null && _recoverable.Count == 0)
            {
                error = Delete(_markerPath);
                RemoveIfEmpty(_directory);
            }

            return error is null ? OperationResult.Success() : OperationResult<Unit>.Failure(error);
        }
    }

    /// <summary>
    /// Releases the journal <em>without</em> ending the session: entries and marker stay exactly as a crash would
    /// leave them and the next session offers them for recovery. Orderly exits call <see cref="EndSession"/>.
    /// </summary>
    public void Dispose()
    {
        lock (_io)
        {
            if (Stop())
            {
                _marker.Dispose();
            }
        }
    }

    /// <summary>Stops scheduling and detaches from every document. False when already stopped. Caller holds <see cref="_io"/>.</summary>
    private bool Stop()
    {
        Tracked[] tracked;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _disposed = true;
            tracked = [.. _tracked.Values];
            _tracked.Clear();
            _pending.Clear();
        }

        _timer.Dispose();
        foreach (var each in tracked)
        {
            each.Detach();
        }

        return true;
    }

    /// <summary>
    /// Called from document events, i.e. under the document's write lock: only records the work and arms the timer.
    /// The timer is armed outside <see cref="_gate"/> because a test time provider may run the callback inline.
    /// </summary>
    private void Enqueue(Tracked tracked, bool immediately)
    {
        TimeSpan due;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var now = _time.GetTimestamp();
            if (_pending.Count == 0)
            {
                _firstPendingTimestamp = now;
            }

            if (!tracked.Queued)
            {
                tracked.Queued = true;
                _pending.Add(tracked);
            }

            var remaining = _limits.MaxDelay - _time.GetElapsedTime(_firstPendingTimestamp, now);
            due = immediately || remaining <= TimeSpan.Zero ? TimeSpan.Zero
                : remaining < _limits.QuietPeriod ? remaining
                : _limits.QuietPeriod;
        }

        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Brings the entries of <paramref name="batch"/> in line with their documents. Caller holds <see cref="_io"/>.</summary>
    private void Process(Tracked[] batch)
    {
        OperationError? unavailable = null;
        if (!Directory.Exists(_directory))
        {
            // The directory was removed underneath the session, entries and marker with it: start over there and
            // journal every tracked document again.
            unavailable = Reopen();
            foreach (var tracked in _live)
            {
                tracked.ClearEntry();
            }

            _live.Clear();
            _liveBytes = 0;
            _recoverable.Clear();
            lock (_gate)
            {
                batch = [.. _tracked.Values];
            }
        }

        foreach (var tracked in batch)
        {
            Sync(tracked, unavailable);
        }
    }

    private OperationError? Reopen()
    {
        try
        {
            _marker.Dispose();
            Directory.CreateDirectory(_directory);
            RestrictToOwner(_directory, PrivateDirectoryMode);
            _marker = OpenMarker(_markerPath);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationError.FromException(exception);
        }
    }

    /// <summary>
    /// Writes the document's current text as its entry when it is dirty and the entry is out of date; removes the
    /// entry when the document is clean, closed or no longer tracked. Caller holds <see cref="_io"/>.
    /// </summary>
    private void Sync(Tracked tracked, OperationError? unavailable)
    {
        var open = tracked.Open;
        var document = open.Document;
        if (!tracked.Active || document.IsClosed || !document.IsDirty)
        {
            if (document.IsClosed && tracked.Active)
            {
                lock (_gate)
                {
                    _tracked.Remove(document);
                }

                tracked.Detach();
            }

            Drop(tracked);
            tracked.Skip = null;
            return;
        }

        var point = document.CaptureSavePoint();
        var format = document.Format;
        if (tracked.Version == point.Version && tracked.Format == format)
        {
            return;
        }

        var path = open.Location.Absolute.Value;
        using var header = new MemoryStream();
        using (var writer = new BinaryWriter(header, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(path);
            writer.Write(open.Location.Relative.Value);
            writer.Write(point.Version.Value);
            writer.Write((int)format.Encoding);
            writer.Write((int)format.Newline);
            writer.Write(point.Snapshot.Length);
            writer.Write(_time.GetUtcNow().UtcTicks);
            writer.Write(open.DiskStamp.Length);
            writer.Write(open.DiskStamp.LastWriteTimeUtc.Ticks);
        }

        var bytes = header.Length + (long)point.Snapshot.Length * sizeof(char);
        var limit = Math.Min(_limits.MaxDocumentBytes, _limits.MaxTotalBytes);
        if (bytes > limit)
        {
            // An earlier, smaller snapshot of this document (if any) stays: older unsaved text beats none.
            tracked.Skip = new RecoverySkip(path, RecoverySkipReason.DocumentTooLarge,
                $"The document needs {bytes:N0} bytes in the recovery journal; the limit is {limit:N0}.");
            return;
        }

        var error = unavailable ?? MakeRoom(tracked, bytes) ?? Write(EntryPath(tracked.FileName), header, point.Snapshot);
        if (error is not null)
        {
            tracked.Skip = new RecoverySkip(path, RecoverySkipReason.WriteFailed, error.Message);
            return;
        }

        if (!tracked.HasEntry)
        {
            _live.Add(tracked);
        }

        _liveBytes += bytes - tracked.Bytes;
        tracked.Bytes = bytes;
        tracked.Version = point.Version;
        tracked.Format = format;
        tracked.Sequence = ++_sequence;
        tracked.Skip = null;
    }

    /// <summary>
    /// Evicts the least recently written entries of other documents until <paramref name="incoming"/>'s new entry of
    /// <paramref name="bytes"/> fits both caps (it always fits alone: the caller checked the per-document limit).
    /// </summary>
    private OperationError? MakeRoom(Tracked incoming, long bytes)
    {
        var count = _live.Count + (incoming.HasEntry ? 0 : 1);
        var total = _liveBytes - incoming.Bytes + bytes;
        while (count > _limits.MaxEntries || total > _limits.MaxTotalBytes)
        {
            var oldest = _live.Where(t => !ReferenceEquals(t, incoming)).MinBy(t => t.Sequence)!;
            count--;
            total -= oldest.Bytes;
            if (Drop(oldest) is { } error)
            {
                return error;
            }

            oldest.Skip = new RecoverySkip(oldest.Open.Location.Absolute.Value, RecoverySkipReason.Evicted,
                "The recovery entry was evicted to make room for more recently edited documents.");
        }

        return null;
    }

    /// <summary>Deletes the document's entry, if it has one; on failure the bookkeeping keeps counting it.</summary>
    private OperationError? Drop(Tracked tracked)
    {
        if (!tracked.HasEntry)
        {
            return null;
        }

        if (Delete(EntryPath(tracked.FileName)) is { } error)
        {
            return error;
        }

        _live.Remove(tracked);
        _liveBytes -= tracked.Bytes;
        tracked.ClearEntry();
        return null;
    }

    /// <summary>Deletes a recoverable entry's file and unlists it; on failure it stays listed.</summary>
    private OperationError? Remove(RecoveryEntry entry)
    {
        if (Delete(EntryPath(entry.FileName)) is { } error)
        {
            return error;
        }

        _recoverable.Remove(entry);
        return null;
    }

    private string EntryPath(string fileName) => Path.Combine(_directory, fileName);

    private static OperationError NotListed(RecoveryEntry entry) =>
        new(ErrorCodes.NotFound, $"'{entry.Path}' is not a recoverable entry of this journal (already recovered or discarded?).");

    /// <summary>Exclusive for the journal's lifetime: a second journal (this process or another) cannot open it.</summary>
    private static FileStream OpenMarker(string path)
    {
        var marker = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RestrictToOwner(path, PrivateFileMode);
        return marker;
    }

    /// <summary>
    /// Unsaved text may be secret, so the directory and every file in it are readable and writable by the owner only.
    /// Windows files take their access from the user profile, so there is nothing to set there.
    /// </summary>
    private static void RestrictToOwner(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    /// <summary>
    /// Takes over what abandoned sessions left under <paramref name="root"/>. A folder whose marker no running journal
    /// holds is abandoned: its valid entries move into <paramref name="directory"/>, damaged entries and unfinished
    /// writes are deleted, then its marker and folder go. Folders held by running journals and folders without a marker
    /// (a session that never started, or a clean leftover) are left alone. The root itself counts as a folder: before
    /// per-session folders the marker and entries lived directly in it, so an old root marker is adopted the same way,
    /// and root entries without a marker are clean leftovers. Trimmed to the caps, oldest first.
    /// </summary>
    private static (List<RecoveryEntry> Entries, bool Interrupted) Adopt(string root, string directory, RecoveryLimits limits)
    {
        if (!File.Exists(Path.Combine(root, MarkerName)))
        {
            foreach (var file in Directory.GetFiles(root, "*" + EntryExtension + "*"))
            {
                Delete(file);
            }
        }

        var entries = new List<RecoveryEntry>();
        var interrupted = false;
        foreach (var folder in Directory.GetDirectories(root).Where(f => f != directory).Prepend(root))
        {
            var markerPath = Path.Combine(folder, MarkerName);
            if (!File.Exists(markerPath))
            {
                continue;
            }

            FileStream held;
            try
            {
                held = OpenMarker(markerPath);
            }
            catch (IOException)
            {
                continue;
            }

            using (held)
            {
                interrupted = true;
                foreach (var temp in Directory.GetFiles(folder, "*" + EntryExtension + TempExtension))
                {
                    Delete(temp);
                }

                foreach (var file in Directory.GetFiles(folder, "*" + EntryExtension))
                {
                    if (TryReadHeader(file) is { } entry)
                    {
                        File.Move(file, Path.Combine(directory, Path.GetFileName(file)));
                        entries.Add(entry);
                    }
                    else
                    {
                        Delete(file);
                    }
                }
            }

            Delete(markerPath);
            if (folder != root)
            {
                RemoveIfEmpty(folder);
            }
        }

        entries.Sort((a, b) => a.CapturedAt.CompareTo(b.CapturedAt));
        var total = entries.Sum(e => e.Bytes);
        var evicted = 0;
        while (entries.Count - evicted > limits.MaxEntries || total > limits.MaxTotalBytes)
        {
            total -= entries[evicted].Bytes;
            Delete(Path.Combine(directory, entries[evicted].FileName));
            evicted++;
        }

        entries.RemoveRange(0, evicted);
        return (entries, interrupted);
    }

    /// <summary>Removes a folder that is empty; one that still holds anything (foreign files) stays.</summary>
    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            Directory.Delete(folder);
        }
        catch (IOException)
        {
        }
    }

    private static RecoveryEntry? TryReadHeader(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return ReadHeader(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads and validates an entry header, leaving the stream at the first text byte. Null when the file is not a
    /// complete entry (wrong magic, impossible values, or a text length that disagrees with the file size).
    /// </summary>
    private static RecoveryEntry? ReadHeader(FileStream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic)
        {
            return null;
        }

        var path = reader.ReadString();
        var relative = reader.ReadString();
        var version = reader.ReadInt64();
        var encoding = (TextEncodingKind)reader.ReadInt32();
        var newline = (NewlineKind)reader.ReadInt32();
        var length = reader.ReadInt32();
        var captured = reader.ReadInt64();
        var diskLength = reader.ReadInt64();
        var diskWritten = reader.ReadInt64();
        if (path.Length == 0 || relative.Length == 0 || version < 1 || !Enum.IsDefined(encoding) || !Enum.IsDefined(newline) || length < 0
            || !IsTicks(captured) || !IsTicks(diskWritten) || stream.Length - stream.Position != (long)length * sizeof(char))
        {
            return null;
        }

        return new RecoveryEntry(path, DocumentVersion.FromValue(version), new DocumentFormat(encoding, newline), length,
            new DateTimeOffset(captured, TimeSpan.Zero), new FileStamp(diskLength, new DateTime(diskWritten, DateTimeKind.Utc)), stream.Length)
        {
            FileName = Path.GetFileName(stream.Name),
            RelativePath = relative,
        };
    }

    private static bool IsTicks(long value) => (ulong)value <= (ulong)DateTime.MaxValue.Ticks;

    /// <summary>Writes header and text to a temporary file and renames it over the entry, so an entry is always complete.</summary>
    private static OperationError? Write(string target, MemoryStream header, TextSnapshot text)
    {
        var temp = target + TempExtension;
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                RestrictToOwner(temp, PrivateFileMode);
                header.WriteTo(stream);
                foreach (var segment in text.EnumerateSegments(0, text.Length))
                {
                    stream.Write(MemoryMarshal.AsBytes(segment.Span));
                }
            }

            File.Move(temp, target, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Delete(temp);
            return OperationError.FromException(exception);
        }
    }

    /// <summary>Null when the file is gone afterwards (it may never have existed).</summary>
    private static OperationError? Delete(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationError.FromException(exception);
        }
    }

    /// <summary>One tracked document and what the journal holds for it.</summary>
    private sealed class Tracked(RecoveryJournal journal, OpenDocument open, string fileName)
    {
        private volatile bool _active = true;

        public OpenDocument Open { get; } = open;

        public string FileName { get; } = fileName;

        /// <summary>False once untracked: its entry is removed at the next sync.</summary>
        public bool Active => _active;

        /// <summary>In the pending list (guarded by the journal's gate).</summary>
        public bool Queued { get; set; }

        // Entry bookkeeping below is guarded by the journal's I/O lock.

        /// <summary>Size of the entry file; 0 when there is none.</summary>
        public long Bytes { get; set; }

        public bool HasEntry => Bytes > 0;

        /// <summary>Write order of the entry (eviction takes the smallest).</summary>
        public long Sequence { get; set; }

        public DocumentVersion? Version { get; set; }

        public DocumentFormat? Format { get; set; }

        public RecoverySkip? Skip { get; set; }

        public void Attach()
        {
            Open.Document.Changed += OnChanged;
            Open.Document.DirtyChanged += OnDirtyChanged;
        }

        public void Detach()
        {
            _active = false;
            Open.Document.Changed -= OnChanged;
            Open.Document.DirtyChanged -= OnDirtyChanged;
        }

        public void ClearEntry()
        {
            Bytes = 0;
            Version = null;
            Format = null;
        }

        private void OnChanged(DocumentChange change) => journal.Enqueue(this, immediately: false);

        /// <summary>Saved (or undone back to the saved content): the entry is removed without waiting for the debounce.</summary>
        private void OnDirtyChanged(bool dirty) => journal.Enqueue(this, immediately: !dirty);
    }
}
