using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Text;
using Gerris.Engine;
using Gerris.Core.Documents;
using Gerris.Languages.Lsp;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// G-289: an idle language server is shut down through the engine after <c>languageServer.idleTimeoutMinutes</c>, while
/// its document keeps the unsaved text, and the next completion starts a server again.
/// </summary>
[TestClass]
public sealed class LanguageIdleEngineTests
{
    [TestMethod]
    public async Task IdleSweep_UnsavedEditPastDeadline_ShutsServerDownAndKeepsDocumentText()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp);
        temp.WriteText("data/settings.json", """{ "languageServer": { "idleTimeoutMinutes": 1 } }""");
        var clock = new ManualClock();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data"), Time: clock));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value.Document;
        var path = AbsolutePath.FromOs(temp.PathOf("proj/a.demo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        Assert.IsTrue((await LanguageFeatures.CompleteAsync(session, document, path, 3, timeout.Token)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "q")]).IsSuccess);

        // One sweep fires inside this window (the first deadline is one minute after the last request).
        clock.Advance(TimeSpan.FromSeconds(90));
        await engine.LanguageSessions.LastSweep;

        Assert.IsFalse(session.IsRunning);
        Assert.AreEqual("qlet x", document.Snapshot.GetText());
    }

    [TestMethod]
    public async Task Complete_AfterIdleShutdown_StartsServerAgainWithUnsavedDocument()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp);
        temp.WriteText("data/settings.json", """{ "languageServer": { "idleTimeoutMinutes": 1 } }""");
        var clock = new ManualClock();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data"), Time: clock));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value.Document;
        var path = AbsolutePath.FromOs(temp.PathOf("proj/a.demo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        Assert.IsTrue((await LanguageFeatures.CompleteAsync(session, document, path, 3, timeout.Token)).IsSuccess);
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "q")]).IsSuccess);
        clock.Advance(TimeSpan.FromSeconds(90));
        await engine.LanguageSessions.LastSweep;
        Assert.IsFalse(session.IsRunning);

        var completion = await LanguageFeatures.CompleteAsync(session, document, path, 4, timeout.Token);

        Assert.IsTrue(completion.IsSuccess, completion.Error?.Message);
        Assert.IsTrue(session.IsRunning);
        Assert.AreEqual("qlet x", document.Snapshot.GetText());
    }

    private static void WriteUserLanguage(TempWorkspace temp)
    {
        var server = $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [\"lsp:demoItem\"] }}";
        temp.WriteText("data/languages/demo.json", $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"]{server} }}");
        temp.WriteText("data/languages/demo.tmLanguage.json", """{ "scopeName": "source.demo", "patterns": [] }""");
    }

    // A clock whose timers fire synchronously, in due order, when Advance moves time past them.
    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state, _now + dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset target;
            lock (_gate)
            {
                target = _now + by;
            }

            while (NextDueBy(target) is { } timer)
            {
                timer.Fire();
            }

            lock (_gate)
            {
                _now = target;
            }
        }

        private ManualTimer? NextDueBy(DateTimeOffset limit)
        {
            lock (_gate)
            {
                return _timers.Where(timer => timer.Due <= limit).OrderBy(timer => timer.Due).FirstOrDefault();
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state, DateTimeOffset due, TimeSpan period) : ITimer
        {
            public DateTimeOffset Due { get; private set; } = due;

            public void Fire()
            {
                lock (clock._gate)
                {
                    clock._now = Due;
                    if (period > TimeSpan.Zero)
                    {
                        Due += period;
                    }
                    else
                    {
                        clock._timers.Remove(this);
                    }
                }

                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => clock.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
