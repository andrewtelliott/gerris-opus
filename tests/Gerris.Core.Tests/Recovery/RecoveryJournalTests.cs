using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Recovery;
using Gerris.Core.Results;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Core.Tests.Recovery;

/// <summary>
/// G-094: an interrupted session's unsaved text is recovered by the next one; caps evict and skip; clean shutdown and
/// cleanup leave no files. A session that is disposed without <see cref="RecoveryJournal.EndSession"/> leaves the
/// journal directory exactly as a crash would.
/// </summary>
[TestClass]
public sealed class RecoveryJournalTests
{
    private static readonly TimeSpan Instant = TimeSpan.FromMilliseconds(1);

    [TestMethod]
    [TestCategory("Integration")]
    public void InterruptedSession_NextSessionRecoversUnsavedTextIntoADirtyDocument()
    {
        using var sandbox = new Sandbox();
        byte[] original = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("one\r\ntwo\r\n")];
        var file = sandbox.WriteBytes("a.txt", original);

        // An emoji and an unpaired surrogate: the journal must hold text that could not even be saved as UTF-8.
        const string Inserted = "1.5 \ud83d\ude00 \udc00\r\n";
        DocumentVersion version;
        string path;
        using (var crashed = new Session(sandbox))
        {
            Assert.IsFalse(crashed.Journal.PreviousSessionInterrupted);
            var open = crashed.OpenTracked("a.txt");
            Edit(open, TextEdit.Insert(5, Inserted));
            Assert.IsEmpty(sandbox.EntryFiles(), "Nothing is written before the quiet period elapses.");
            crashed.Elapse();
            version = open.Document.Version;
            path = open.Location.Absolute.Value;
        }

        using var next = new Session(sandbox);
        Assert.IsTrue(next.Journal.PreviousSessionInterrupted);
        var entry = next.Journal.Recoverable.Single();
        Assert.AreEqual(path, entry.Path);
        Assert.AreEqual(version, entry.Version);
        Assert.AreEqual(new DocumentFormat(TextEncodingKind.Utf8Bom, NewlineKind.CrLf), entry.Format);

        var recovered = next.Journal.Recover(entry, next.Registry);

        Assert.IsTrue(recovered.IsSuccess, recovered.Error?.ToString());
        var document = recovered.Value.Document.Document;
        Assert.AreEqual("one\r\n" + Inserted + "two\r\n", document.Snapshot.GetText());
        Assert.IsTrue(document.IsDirty, "Recovered text is unsaved text.");
        Assert.IsFalse(recovered.Value.ChangedOnDisk);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(file), "Recovery must not write the file.");
        Assert.IsEmpty(next.Journal.Recoverable);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void RecoveredText_IsJournaledByTheRecoveringSession_SoASecondCrashStillHasIt()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "saved\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        using (var recovering = new Session(sandbox))
        {
            Assert.IsTrue(recovering.Journal.Recover(recovering.Journal.Recoverable.Single(), recovering.Registry).IsSuccess);
            Assert.HasCount(1, sandbox.EntryFiles(), "The old entry is replaced by this session's, not kept beside it.");
        } // crashes again before any debounce elapsed

        using var third = new Session(sandbox);
        Assert.AreEqual("unsaved saved\n", third.Journal.ReadText(third.Journal.Recoverable.Single()).Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Snapshots_WaitForAQuietPeriod_ButNoLongerThanTheMaximumDelay()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "x");
        var limits = new RecoveryLimits { QuietPeriod = TimeSpan.FromMilliseconds(1000), MaxDelay = TimeSpan.FromMilliseconds(2500) };
        using (var session = new Session(sandbox, limits))
        {
            var open = session.OpenTracked("a.txt");
            Edit(open, TextEdit.Insert(0, "a"));
            session.Time.Advance(TimeSpan.FromMilliseconds(900));
            Edit(open, TextEdit.Insert(0, "b"));
            session.Time.Advance(TimeSpan.FromMilliseconds(900));
            Assert.IsEmpty(sandbox.EntryFiles(), "An edit inside the quiet period restarts it.");
            session.Time.Advance(TimeSpan.FromMilliseconds(100));
            var file = sandbox.EntryFiles().Single();
            var firstSnapshot = File.ReadAllBytes(file);

            // Typing every 800 ms never leaves a full quiet period...
            for (var i = 0; i < 3; i++)
            {
                Edit(open, TextEdit.Insert(0, "c"));
                session.Time.Advance(TimeSpan.FromMilliseconds(800));
            }

            CollectionAssert.AreEqual(firstSnapshot, File.ReadAllBytes(file), "2400 ms into the burst nothing new is written yet.");
            session.Time.Advance(TimeSpan.FromMilliseconds(100));
            CollectionAssert.AreNotEqual(firstSnapshot, File.ReadAllBytes(file), "...so the maximum delay forces the snapshot.");
        }

        using var next = new Session(sandbox);
        Assert.AreEqual("cccbax", next.Journal.ReadText(next.Journal.Recoverable.Single()).Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void SavedUndoneOrClosedDocument_LosesItsEntry()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("saved.txt", "s");
        sandbox.WriteFile("undone.txt", "u");
        sandbox.WriteFile("closed.txt", "c");
        using (var session = new Session(sandbox))
        {
            var saved = session.OpenTracked("saved.txt");
            var undone = session.OpenTracked("undone.txt");
            var closed = session.OpenTracked("closed.txt");
            foreach (var open in new[] { saved, undone, closed })
            {
                Edit(open, TextEdit.Insert(0, "dirty "));
            }

            session.Elapse();
            Assert.HasCount(3, sandbox.EntryFiles());

            Assert.IsTrue(session.Registry.Save(saved.Id).IsSuccess);
            session.Time.Advance(Instant);
            Assert.HasCount(2, sandbox.EntryFiles(), "A saved document needs no entry.");

            Assert.IsTrue(undone.Document.Undo().IsSuccess);
            session.Time.Advance(Instant);
            Assert.HasCount(1, sandbox.EntryFiles(), "Undoing back to the saved content makes the document clean.");

            Assert.IsTrue(session.Registry.Close(closed.Id, DirtyClosePolicy.Discard).IsSuccess);
            session.Time.Advance(Instant);
            Assert.IsEmpty(sandbox.EntryFiles(), "Deliberately discarded changes must not be offered after a crash.");
        }

        using var next = new Session(sandbox);
        Assert.IsTrue(next.Journal.PreviousSessionInterrupted);
        Assert.IsEmpty(next.Journal.Recoverable);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void EntryCap_EvictsTheLeastRecentlyWrittenEntry()
    {
        using var sandbox = new Sandbox();
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
        {
            sandbox.WriteFile(name, name);
        }

        using (var session = new Session(sandbox, new RecoveryLimits { MaxEntries = 2 }))
        {
            var a = session.OpenTracked("a.txt");
            var b = session.OpenTracked("b.txt");
            var c = session.OpenTracked("c.txt");
            foreach (var open in new[] { a, b, c })
            {
                Edit(open, TextEdit.Insert(0, "dirty "));
                session.Elapse();
            }

            Assert.HasCount(2, sandbox.EntryFiles());
            var skip = session.Journal.Skipped.Single();
            Assert.AreEqual(RecoverySkipReason.Evicted, skip.Reason);
            Assert.AreEqual(a.Location.Absolute.Value, skip.Path);

            // An evicted document is journaled again with its next edit; b is now the oldest entry.
            Edit(a, TextEdit.Insert(0, "again "));
            session.Elapse();
            Assert.HasCount(2, sandbox.EntryFiles());
            Assert.AreEqual(b.Location.Absolute.Value, session.Journal.Skipped.Single().Path);
        }

        using var next = new Session(sandbox);
        CollectionAssert.AreEquivalent(new[] { "a.txt", "c.txt" }, next.Journal.Recoverable.Select(e => Path.GetFileName(e.Path)).ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void ByteCap_EvictsOldestUntilTheNewEntryFits()
    {
        const long Cap = 20_000;
        using var sandbox = new Sandbox();
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
        {
            sandbox.WriteFile(name, new string('k', 4000)); // about 8 KB per entry: two fit, three do not
        }

        using (var session = new Session(sandbox, new RecoveryLimits { MaxTotalBytes = Cap }))
        {
            var a = session.OpenTracked("a.txt");
            foreach (var open in new[] { a, session.OpenTracked("b.txt"), session.OpenTracked("c.txt") })
            {
                Edit(open, TextEdit.Insert(0, "!"));
                session.Elapse();
            }

            var files = sandbox.EntryFiles();
            Assert.HasCount(2, files);
            var total = files.Sum(f => new FileInfo(f).Length);
            Assert.IsTrue(total <= Cap, $"Entries take {total} bytes; the cap is {Cap}.");
            var skip = session.Journal.Skipped.Single();
            Assert.AreEqual(RecoverySkipReason.Evicted, skip.Reason);
            Assert.AreEqual(a.Location.Absolute.Value, skip.Path);
        }

        using var next = new Session(sandbox);
        CollectionAssert.AreEquivalent(new[] { "b.txt", "c.txt" }, next.Journal.Recoverable.Select(e => Path.GetFileName(e.Path)).ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void OversizedDocument_IsSkippedWithAReason_AndKeepsItsLastSnapshotThatFit()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("big.txt", new string('b', 3000));
        sandbox.WriteFile("small.txt", "s");
        sandbox.WriteFile("grows.txt", "g");
        using (var session = new Session(sandbox, new RecoveryLimits { MaxDocumentBytes = 4096 }))
        {
            var big = session.OpenTracked("big.txt");
            var grows = session.OpenTracked("grows.txt");
            foreach (var open in new[] { big, session.OpenTracked("small.txt"), grows })
            {
                Edit(open, TextEdit.Insert(0, "!"));
            }

            session.Elapse();
            Assert.HasCount(2, sandbox.EntryFiles());
            var skip = session.Journal.Skipped.Single();
            Assert.AreEqual(RecoverySkipReason.DocumentTooLarge, skip.Reason);
            Assert.AreEqual(big.Location.Absolute.Value, skip.Path);

            Edit(grows, TextEdit.Insert(0, new string('g', 3000)));
            session.Elapse();
            Assert.HasCount(2, session.Journal.Skipped);
        }

        using var next = new Session(sandbox);
        var entries = next.Journal.Recoverable.ToDictionary(e => Path.GetFileName(e.Path), e => next.Journal.ReadText(e).Value);
        CollectionAssert.AreEquivalent(new[] { "small.txt", "grows.txt" }, entries.Keys.ToArray());
        Assert.AreEqual("!g", entries["grows.txt"]);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void CleanShutdown_LeavesNothingToRecover()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "saved\n");
        using (var session = new Session(sandbox))
        {
            Edit(session.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            session.Elapse();
            Assert.HasCount(1, sandbox.EntryFiles());

            var ended = session.Journal.EndSession();

            Assert.IsTrue(ended.IsSuccess, ended.Error?.ToString());
            Assert.IsEmpty(sandbox.JournalFiles(), "Neither entries nor the session marker survive a clean shutdown.");
        }

        using var next = new Session(sandbox);
        Assert.IsFalse(next.Journal.PreviousSessionInterrupted);
        Assert.IsEmpty(next.Journal.Recoverable);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void UnresolvedEntries_SurviveLaterSessions_UntilDiscardDeletesTheirFiles()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "a");
        sandbox.WriteFile("b.txt", "b");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "dirty "));
            Edit(crashed.OpenTracked("b.txt"), TextEdit.Insert(0, "dirty "));
            crashed.Elapse();
        }

        using (var undecided = new Session(sandbox))
        {
            Assert.HasCount(2, undecided.Journal.Recoverable);
            Assert.IsTrue(undecided.Journal.EndSession().IsSuccess);
        }

        Assert.HasCount(2, sandbox.EntryFiles(), "A clean shutdown must not discard text nobody decided about.");

        using var deciding = new Session(sandbox);
        var entries = deciding.Journal.Recoverable;
        Assert.HasCount(2, entries);
        Assert.IsTrue(deciding.Journal.Discard(entries[0]).IsSuccess);
        Assert.HasCount(1, sandbox.EntryFiles());
        Assert.AreEqual(ErrorCodes.NotFound, deciding.Journal.Discard(entries[0]).Error!.Code);

        Assert.IsTrue(deciding.Journal.DiscardAll().IsSuccess);
        Assert.IsEmpty(sandbox.EntryFiles());
        Assert.IsEmpty(deciding.Journal.Recoverable);

        Assert.IsTrue(deciding.Journal.EndSession().IsSuccess);
        Assert.IsEmpty(sandbox.JournalFiles());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Recover_UnsavedEditsInCurrentSession_PreservesBothVersions()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "base");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "before "));
            crashed.Elapse();
        }

        using var next = new Session(sandbox);
        var entry = next.Journal.Recoverable.Single();
        var live = next.OpenTracked("a.txt");
        Edit(live, TextEdit.Insert(0, "after "));

        var result = next.Journal.Recover(entry, next.Registry);

        Assert.AreEqual(ErrorCodes.Conflict, result.Error!.Code);
        Assert.AreEqual("after base", live.Document.Snapshot.GetText());
        Assert.AreEqual("before base", next.Journal.ReadText(entry).Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Recover_NewSnapshotExceedsCurrentCap_AnotherCrashKeepsTheOriginalEntry()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "base");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        using (var next = new Session(sandbox, new RecoveryLimits { MaxDocumentBytes = 1 }))
        {
            var entry = next.Journal.Recoverable.Single();
            Assert.IsTrue(next.Journal.Recover(entry, next.Registry).IsSuccess);
            Assert.AreEqual(RecoverySkipReason.DocumentTooLarge, next.Journal.Skipped.Single().Reason);
        }

        using var third = new Session(sandbox);
        Assert.AreEqual("unsaved base", third.Journal.ReadText(third.Journal.Recoverable.Single()).Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void FileDeletedSinceTheCrash_RecoverReportsItAndKeepsTheText()
    {
        using var sandbox = new Sandbox();
        var file = sandbox.WriteFile("gone.txt", "base\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("gone.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        File.Delete(file);
        using var next = new Session(sandbox);
        var entry = next.Journal.Recoverable.Single();

        var recovered = next.Journal.Recover(entry, next.Registry);

        Assert.IsFalse(recovered.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, recovered.Error!.Code);
        Assert.AreEqual("file_missing", recovered.Error!.Details!["reason"]);
        Assert.IsFalse(File.Exists(file), "Recovery must not recreate the file on its own.");
        Assert.HasCount(1, next.Journal.Recoverable);
        Assert.AreEqual("unsaved base\n", next.Journal.ReadText(entry).Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void FileChangedOnDiskSinceTheSnapshot_RecoverKeepsBothAndReportsIt()
    {
        const string External = "rewritten by another program\n";
        using var sandbox = new Sandbox();
        var file = sandbox.WriteFile("a.txt", "base\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        File.WriteAllText(file, External);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        using var next = new Session(sandbox);

        var recovered = next.Journal.Recover(next.Journal.Recoverable.Single(), next.Registry);

        Assert.IsTrue(recovered.IsSuccess, recovered.Error?.ToString());
        Assert.IsTrue(recovered.Value.ChangedOnDisk);
        var document = recovered.Value.Document.Document;
        Assert.AreEqual("unsaved base\n", document.Snapshot.GetText());
        Assert.IsTrue(document.IsDirty);
        Assert.AreEqual(External, File.ReadAllText(file));
        Assert.IsTrue(document.Undo().IsSuccess);
        Assert.AreEqual(External, document.Snapshot.GetText(), "Undo returns to what the other program wrote.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void FileChangedOnDiskSinceTheSnapshot_SaveConflictsUntilTheUserForcesIt()
    {
        const string External = "rewritten by another program\n";
        using var sandbox = new Sandbox();
        var file = sandbox.WriteFile("a.txt", "base\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        File.WriteAllText(file, External);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        using var next = new Session(sandbox);
        var recovered = next.Journal.Recover(next.Journal.Recoverable.Single(), next.Registry);
        Assert.IsTrue(recovered.Value.ChangedOnDisk);
        var id = recovered.Value.Document.Id;

        var refused = next.Registry.Save(id);

        Assert.IsFalse(refused.IsSuccess);
        Assert.AreEqual(ErrorCodes.Conflict, refused.Error!.Code);
        Assert.AreEqual(External, File.ReadAllText(file), "A refused save writes nothing.");

        Assert.IsTrue(next.Registry.Save(id, force: true).IsSuccess);
        Assert.AreEqual("unsaved base\n", File.ReadAllText(file));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void FileChangedOnDiskSinceTheSnapshot_ReloadDiscardingTakesTheFileAndDropsTheRecoveredText()
    {
        const string External = "rewritten by another program\n";
        using var sandbox = new Sandbox();
        var file = sandbox.WriteFile("a.txt", "base\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        File.WriteAllText(file, External);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        using var next = new Session(sandbox);
        var recovered = next.Journal.Recover(next.Journal.Recoverable.Single(), next.Registry);
        var id = recovered.Value.Document.Id;

        var reloaded = next.Registry.Reload(id, discardChanges: true);

        Assert.IsTrue(reloaded.IsSuccess, reloaded.Error?.ToString());
        Assert.AreEqual(External, recovered.Value.Document.Document.Snapshot.GetText());
        Assert.IsFalse(recovered.Value.Document.Document.IsDirty);
        Assert.AreEqual(External, File.ReadAllText(file));
        Assert.IsTrue(next.Registry.Save(id).IsSuccess, "After a reload the file is the document's base again.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void WorkspaceMovedSinceTheCrash_RecoverResolvesTheSameRelativeFile()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "base\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        var moved = Path.Combine(Path.GetDirectoryName(sandbox.WorkspaceDirectory)!, "moved-ws");
        Directory.Move(sandbox.WorkspaceDirectory, moved);
        using var next = new Session(sandbox, workspace: moved);
        var entry = next.Journal.Recoverable.Single();

        var recovered = next.Journal.Recover(entry, next.Registry);

        Assert.IsTrue(recovered.IsSuccess, recovered.Error?.ToString());
        Assert.AreEqual("unsaved base\n", recovered.Value.Document.Document.Snapshot.GetText());
        Assert.EndsWith(Path.Combine("moved-ws", "a.txt"), recovered.Value.Document.Location.Absolute.Value);
        Assert.IsEmpty(next.Journal.Recoverable);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void DamagedEntriesAndUnfinishedWrites_AreDroppedWithoutHidingTheValidEntry()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "saved\n");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "unsaved "));
            crashed.Elapse();
        }

        var valid = sandbox.EntryFiles().Single();
        var crashedFolder = Path.GetDirectoryName(valid)!;
        var bytes = File.ReadAllBytes(valid);
        File.WriteAllBytes(Path.Combine(crashedFolder, "truncated.gerris-recovery"), bytes[..^3]);
        File.WriteAllBytes(Path.Combine(crashedFolder, "garbage.gerris-recovery"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(crashedFolder, "unfinished.gerris-recovery.tmp"), bytes[..10]);

        using var next = new Session(sandbox);

        Assert.AreEqual("unsaved saved\n", next.Journal.ReadText(next.Journal.Recoverable.Single()).Value);
        Assert.AreEqual(Path.GetFileName(valid), Path.GetFileName(sandbox.EntryFiles().Single()));
        Assert.HasCount(2, sandbox.JournalFiles(), "Only the valid entry and the session marker remain.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void RunningJournalsOnOneRoot_EachKeepsItsOwnEntries_AndOnlyAbandonedOnesAreAdopted()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "a");
        sandbox.WriteFile("b.txt", "b");
        var crashed = new Session(sandbox);
        using var running = new Session(sandbox);
        Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "crashed "));
        Edit(running.OpenTracked("b.txt"), TextEdit.Insert(0, "running "));
        crashed.Elapse();
        running.Elapse();
        crashed.Journal.Dispose();

        using var third = new Session(sandbox);

        Assert.AreEqual("crashed a", third.Journal.ReadText(third.Journal.Recoverable.Single()).Value);
        Assert.HasCount(2, sandbox.EntryFiles(), "The running session's entry stays with its own folder.");
        Assert.IsTrue(running.Journal.EndSession().IsSuccess);
        Assert.IsTrue(third.Journal.EndSession().IsSuccess);
        Assert.HasCount(1, sandbox.EntryFiles(), "Only the abandoned entry remains; the running session dropped its own on a clean exit.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void ReadOnlyDirectory_OpenFailsWithPermissionDenied()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(sandbox.JournalDirectory);
        File.SetUnixFileMode(sandbox.JournalDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var opened = RecoveryJournal.Open(sandbox.JournalDirectory);

            Assert.IsFalse(opened.IsSuccess);
            Assert.AreEqual(ErrorCodes.PermissionDenied, opened.Error!.Code);
        }
        finally
        {
            File.SetUnixFileMode(sandbox.JournalDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void DirectoryTurnsReadOnly_SnapshotIsSkippedWithAReason_AndWrittenOnceWritableAgain()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "base\n");
        using var session = new Session(sandbox);
        var open = session.OpenTracked("a.txt");
        var folder = Directory.GetDirectories(sandbox.JournalDirectory).Single();
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Edit(open, TextEdit.Insert(0, "one "));
            session.Elapse();

            Assert.IsEmpty(sandbox.EntryFiles());
            Assert.AreEqual(RecoverySkipReason.WriteFailed, session.Journal.Skipped.Single().Reason);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Edit(open, TextEdit.Insert(0, "two "));
        session.Elapse();

        Assert.HasCount(1, sandbox.EntryFiles());
        Assert.IsEmpty(session.Journal.Skipped);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)] // Windows refuses to delete a directory holding the open marker
    public void DirectoryRemovedWhileRunning_IsRecreatedAndEveryDirtyDocumentJournaledAgain()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteFile("a.txt", "a");
        sandbox.WriteFile("b.txt", "b");
        using (var crashed = new Session(sandbox))
        {
            Edit(crashed.OpenTracked("a.txt"), TextEdit.Insert(0, "dirty "));
            crashed.Elapse();
            Assert.HasCount(1, sandbox.EntryFiles());

            Directory.Delete(sandbox.JournalDirectory, recursive: true);
            Edit(crashed.OpenTracked("b.txt"), TextEdit.Insert(0, "dirty "));
            crashed.Elapse();

            Assert.HasCount(2, sandbox.EntryFiles(), "a.txt did not change, but its unsaved text lost its entry with the directory.");
        }

        using var next = new Session(sandbox);
        Assert.IsTrue(next.Journal.PreviousSessionInterrupted);
        Assert.HasCount(2, next.Journal.Recoverable);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void ConcurrentEditsAndFlushes_LeaveOneCompleteEntryPerDocumentWithItsFinalText()
    {
        const int Documents = 6;
        using var sandbox = new Sandbox();
        var expected = new Dictionary<string, string>();
        using (var crashed = new Session(sandbox))
        {
            var opened = Enumerable.Range(0, Documents).Select(i =>
            {
                sandbox.WriteFile($"f{i}.txt", $"file {i}\n");
                return crashed.OpenTracked($"f{i}.txt");
            }).ToArray();

            Parallel.ForEach(opened, new ParallelOptions { MaxDegreeOfParallelism = Documents }, open =>
            {
                for (var round = 0; round < 20; round++)
                {
                    Edit(open, TextEdit.Insert(0, $"{round} "));
                    crashed.Journal.Flush();
                }
            });

            crashed.Journal.Flush();
            foreach (var open in opened)
            {
                expected[open.Location.Absolute.Value] = open.Document.Snapshot.GetText();
            }
        }

        Assert.HasCount(Documents + 1, sandbox.JournalFiles(), "One entry per document plus the marker; no temporary files.");
        using var next = new Session(sandbox);
        var actual = next.Journal.Recoverable.ToDictionary(e => e.Path, e => next.Journal.ReadText(e).Value);
        Assert.HasCount(Documents, actual);
        foreach (var (path, text) in expected)
        {
            Assert.AreEqual(text, actual[path]);
        }
    }

    private static void Edit(OpenDocument open, params TextEdit[] edits) =>
        Assert.IsTrue(open.Document.ApplyEdits(open.Document.Version, edits).IsSuccess);

    /// <summary>A workspace directory and a (not yet existing) journal directory, removed after the test.</summary>
    private sealed class Sandbox : IDisposable
    {
        private readonly TempWorkspace _temp;

        public Sandbox([CallerMemberName] string owner = "test")
        {
            _temp = TempWorkspace.Create(owner);
            WorkspaceDirectory = _temp.CreateDirectory("ws");
            JournalDirectory = _temp.PathOf("state/recovery");
        }

        public string WorkspaceDirectory { get; }

        public string JournalDirectory { get; }

        public string WriteFile(string name, string content) => _temp.WriteText("ws/" + name, content);

        public string WriteBytes(string name, byte[] content) => _temp.WriteBytes("ws/" + name, content);

        public string[] EntryFiles() => Directory.Exists(JournalDirectory) ? Directory.GetFiles(JournalDirectory, "*.gerris-recovery", SearchOption.AllDirectories) : [];

        public string[] JournalFiles() => Directory.GetFiles(JournalDirectory, "*", SearchOption.AllDirectories);

        public void Dispose() => _temp.Dispose();
    }

    /// <summary>
    /// One run of the application: a registry and a journal on the sandbox, with a fake clock. Disposing it does not
    /// end the session, so the journal directory is left as a crash would leave it.
    /// </summary>
    private sealed class Session : IDisposable
    {
        private readonly RecoveryLimits _limits;

        public Session(Sandbox sandbox, RecoveryLimits? limits = null, string? workspace = null)
        {
            _limits = limits ?? RecoveryLimits.Default;
            Registry = new DocumentRegistry(WorkspaceRoot.Open(workspace ?? sandbox.WorkspaceDirectory).Value);
            var opened = RecoveryJournal.Open(sandbox.JournalDirectory, _limits, Time);
            Assert.IsTrue(opened.IsSuccess, opened.Error?.ToString());
            Journal = opened.Value;
            Registry.Closed += Journal.Untrack;
        }

        public FakeTimeProvider Time { get; } = new();

        public DocumentRegistry Registry { get; }

        public RecoveryJournal Journal { get; }

        public OpenDocument OpenTracked(string relative)
        {
            var open = Registry.Open(relative).Value;
            Journal.Track(open);
            return open;
        }

        /// <summary>Lets the quiet period pass, which writes every pending snapshot.</summary>
        public void Elapse() => Time.Advance(_limits.QuietPeriod);

        public void Dispose() => Journal.Dispose();
    }
}
