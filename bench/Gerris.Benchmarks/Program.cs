using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Gerris.Bench;
using Gerris.Benchmarks;
using Gerris.Core.Text;

// Gerris.Benchmarks:
//   bdn [BenchmarkDotNet args]          microbenchmarks (in-process toolchain)
//   verify                              randomized differential check of the piece tree against a string reference
//   memory <piecetree|avaloniaedit|mirror> <file>   steady memory after loading a file
//   viewport <bytes>                    headless Skia render timings of AvaloniaEdit's TextEditor
//   workspace <dir>                     one-pass engine scale probe on a real tree (G-306)
//   cycles <file> <n>                   repeated open/edit/close engine cycles with footprint per cycle (G-308)
//   engine-cycles <mode> <file> <dataDir> <n> <every> [eventCapacity]  long-run cycles, checkpoints of footprint/managed/threads/child processes/reachable objects (G-308)
//   concurrent <file> <readers> <edits> writer edits with stale-version checks under reader load (G-309)
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
switch (args.FirstOrDefault())
{
    case "bdn":
        var config = DefaultConfig.Instance.AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance)).WithOptions(ConfigOptions.JoinSummary);
        BenchmarkSwitcher.FromAssembly(typeof(EditBenchmarks).Assembly).Run(args[1..], config);
        return 0;
    case "verify":
        return Verify.Run(seed: 1, edits: 20_000);
    case "memory" when args.Length == 3:
        return MemoryProbe.Run(args[1], args[2]);
    case "viewport" when args.Length == 2:
        return ViewportProbe.Run(int.Parse(args[1], CultureInfo.InvariantCulture));
    case "workspace" when args.Length == 2:
        return WorkspaceScaleProbe.Run(args[1]);
    case "concurrent" when args.Length == 4:
        return ConcurrencyProbe.Run(args[1], int.Parse(args[2], CultureInfo.InvariantCulture), int.Parse(args[3], CultureInfo.InvariantCulture));
    case "engine-cycles" when args.Length is 6 or 7:
        return EngineCycleProbe.Run(args[1], args[2], args[3], int.Parse(args[4], CultureInfo.InvariantCulture), int.Parse(args[5], CultureInfo.InvariantCulture),
            args.Length == 7 ? int.Parse(args[6], CultureInfo.InvariantCulture) : 4096);
    case "cycles" when args.Length == 3:
        return WorkspaceCycleProbe.Run(args[1], int.Parse(args[2], CultureInfo.InvariantCulture));
    default:
        Console.Error.WriteLine("usage: Gerris.Benchmarks bdn|verify|memory <kind> <file>|viewport <bytes>|workspace <dir>|cycles <file> <n>|concurrent <file> <readers> <edits>|engine-cycles <mode> <file> <dataDir> <n> <every> [eventCapacity]");
        return 2;
}

internal static class Verify
{
    /// <summary>Random inserts/deletes (CR, LF, CRLF heavy) checked against a StringBuilder reference.</summary>
    public static int Run(int seed, int edits)
    {
        var random = new Random(seed);
        var reference = new StringBuilder();
        var buffer = new TextBuffer();
        string[] alphabet = ["a", "b", "\n", "\r", "\r\n", "xyz", "\n\n", "\r\r"];
        for (var i = 0; i < edits; i++)
        {
            if (reference.Length > 0 && random.Next(4) == 0)
            {
                var start = random.Next(reference.Length);
                var length = Math.Min(random.Next(1, 5), reference.Length - start);
                reference.Remove(start, length);
                buffer.Delete(start, length);
            }
            else
            {
                var offset = random.Next(reference.Length + 1);
                var text = alphabet[random.Next(alphabet.Length)];
                reference.Insert(offset, text);
                buffer.Insert(offset, text);
            }

            if (i % 500 == 0 || i == edits - 1)
            {
                Check(reference.ToString(), buffer.Snapshot, i);
            }
        }

        Console.WriteLine($"verify: {edits} edits OK, final length {buffer.Length}, pieces {buffer.PieceCount}");
        return 0;
    }

    private static void Check(string expected, TextSnapshot snapshot, int step)
    {
        if (snapshot.GetText() != expected)
        {
            throw new InvalidOperationException($"Text mismatch at step {step}");
        }

        var starts = new List<int> { 0 };
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] == '\n' || (expected[i] == '\r' && (i + 1 >= expected.Length || expected[i + 1] != '\n')))
            {
                starts.Add(i + 1);
            }
        }

        if (snapshot.LineCount != starts.Count)
        {
            throw new InvalidOperationException($"Line count {snapshot.LineCount} != {starts.Count} at step {step}");
        }

        for (var line = 0; line < starts.Count; line++)
        {
            if (snapshot.GetLineStart(line) != starts[line])
            {
                throw new InvalidOperationException($"Line {line} start mismatch at step {step}");
            }
        }

        for (var offset = 0; offset <= expected.Length; offset++)
        {
            var expectedLine = starts.FindLastIndex(s => s <= offset);
            if (snapshot.GetLineIndex(offset) != expectedLine)
            {
                throw new InvalidOperationException($"Offset {offset} line mismatch at step {step}");
            }
        }
    }
}

internal static class MemoryProbe
{
    public static int Run(string kind, string path)
    {
        const double MiB = 1024 * 1024;
        var before = MacProcess.Sample(Environment.ProcessId)!.Value;
        var stopwatch = Stopwatch.StartNew();
        TextBuffer? buffer = null;
        TextDocument? document = null;
        switch (kind)
        {
            case "piecetree":
                using (var reader = new StreamReader(path, Encoding.UTF8))
                {
                    buffer = TextBuffer.Load(reader);
                }

                break;
            case "avaloniaedit":
                document = new TextDocument(File.ReadAllText(path, Encoding.UTF8));
                break;
            case "mirror":
                using (var reader = new StreamReader(path, Encoding.UTF8))
                {
                    buffer = TextBuffer.Load(reader);
                }

                document = new TextDocument(buffer.Snapshot.GetText());
                break;
            default:
                throw new ArgumentException($"Unknown kind '{kind}'.");
        }

        var loadMs = stopwatch.Elapsed.TotalMilliseconds;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var heap = GC.GetTotalMemory(forceFullCollection: true);
        var after = MacProcess.Sample(Environment.ProcessId)!.Value;
        var lines = buffer?.Snapshot.LineCount ?? document!.LineCount;
        Console.WriteLine(
            $"| {kind} | {loadMs:F0} | {lines} | {heap / MiB:F1} | {(after.PhysFootprintBytes - before.PhysFootprintBytes) / MiB:F1} | " +
            $"{after.PhysFootprintBytes / MiB:F1} | {after.LifetimeMaxFootprintBytes / MiB:F1} |");
        GC.KeepAlive(buffer);
        GC.KeepAlive(document);
        return 0;
    }
}

internal sealed class ViewportApp : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<ViewportApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Gerris.Benchmarks/")) { Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml") });
    }
}

internal static class ViewportProbe
{
    public static int Run(int bytes)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ViewportApp));
        session.Dispatch(() =>
        {
            var text = SourceText.Create(bytes);
            var document = new TextDocument(text);
            document.UndoStack.SizeLimit = 0;
            var editor = new TextEditor
            {
                Document = document,
                ShowLineNumbers = true,
                FontFamily = new FontFamily("Menlo"),
                FontSize = 13,
            };
            var window = new Window { Width = 1200, Height = 800, Content = editor };
            var stopwatch = Stopwatch.StartNew();
            window.Show();
            window.CaptureRenderedFrame();
            var firstFrame = stopwatch.Elapsed.TotalMilliseconds;

            var random = new Random(7);
            var scroll = new List<double>();
            for (var i = 0; i < 100; i++)
            {
                editor.ScrollToLine(random.Next(1, document.LineCount));
                stopwatch.Restart();
                window.CaptureRenderedFrame();
                scroll.Add(stopwatch.Elapsed.TotalMilliseconds);
            }

            var edit = new List<double>();
            var top = editor.TextArea.TextView.GetDocumentLineByVisualTop(editor.TextArea.TextView.ScrollOffset.Y);
            for (var i = 0; i < 100; i++)
            {
                stopwatch.Restart();
                document.Insert(top.Offset, "x");
                window.CaptureRenderedFrame();
                edit.Add(stopwatch.Elapsed.TotalMilliseconds);
            }

            Console.WriteLine($"| {bytes / 1048576.0:F0} MiB | {document.LineCount} | {firstFrame:F1} | {Gerris.Bench.Stats.Median(scroll):F2} | " +
                              $"{Gerris.Bench.Stats.P95(scroll):F2} | {Gerris.Bench.Stats.Median(edit):F2} | {Gerris.Bench.Stats.P95(edit):F2} |");
            window.Close();
        }, CancellationToken.None);
        return 0;
    }
}
