using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Gerris.TestKit;

namespace Gerris.Headless.Tests;

/// <summary>
/// G-294: the macOS arm64 package from <c>scripts/package-macos.sh</c>, run the way a user gets it: unzipped into a temp
/// folder, started with PATH and HOME reduced to system folders, and with no build tools reachable. Opt-in: macOS only,
/// with <c>GERRIS_PACKAGE_TEST=1</c>, because the NativeAOT publishes take minutes. The package is built once per run.
/// </summary>
[TestClass]
public sealed class PackagedMacBundleTests
{
    private const string OptIn = "GERRIS_PACKAGE_TEST";
    private static readonly Lazy<Task<string>> Package = new(BuildPackageAsync);

    [TestMethod]
    public async Task Desktop_UnzippedBundleShowsFirstFrameLoadsBundledGrammarAndLeavesNothingRunning()
    {
        RequireOptIn();
        using var temp = TempWorkspace.Create();
        var app = await ExtractAsync(temp);
        var sample = temp.PathOf("sample.json");
        File.WriteAllText(sample, "{\n  \"a\": [1, 2]\n}\n");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        using var process = Process.Start(Info(Path.Combine(app, "Contents", "MacOS", "Gerris"), [sample], temp))!;
        try
        {
            string? firstFrame;
            using (var firstFrameCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                firstFrameCts.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    firstFrame = await ReadUntilAsync(process.StandardOutput, line => line.StartsWith("GERRIS_FIRST_FRAME ", StringComparison.Ordinal), firstFrameCts.Token);
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                {
                    firstFrame = null;
                }
            }

            if (firstFrame is null)
            {
                // No window server session (a shell started by a service, for example): the app exits or stalls with
                // one of these native errors instead of drawing. Anything else is a real failure.
                await StopAsync(process);
                var stderr = await process.StandardError.ReadToEndAsync(cts.Token);
                if (stderr.Contains("was not able to start the RenderTimer", StringComparison.Ordinal)
                    || stderr.Contains("sandbox_extension_issue_file_to_process", StringComparison.Ordinal))
                {
                    Assert.Inconclusive("No window server session: the app cannot draw from this shell. Run from a logged-in macOS session.");
                }

                Assert.Fail($"The desktop app did not show its first frame: {stderr}");
            }

            var grammar = await WaitForLoadedAsync(process.Id, "libtree-sitter-json.dylib", cts.Token);
            Assert.IsTrue(grammar.EndsWith("/Gerris.app/Contents/MacOS/libtree-sitter-json.dylib", StringComparison.Ordinal), grammar);
        }
        finally
        {
            await StopAsync(process);
        }

        var leftover = await RunAsync(Info("/usr/bin/pgrep", ["-f", app], temp), cts.Token);
        Assert.AreEqual(1, leftover.ExitCode, $"Processes still running from the bundle: {leftover.Output}");
    }

    [TestMethod]
    public async Task Bundle_SealedWithAdHocSignatureVerifiesStrictly()
    {
        RequireOptIn();
        using var temp = TempWorkspace.Create();
        var app = await ExtractAsync(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var verify = await RunAsync(Info("/usr/bin/codesign", ["--verify", "--strict", app], temp), cts.Token);
        Assert.AreEqual(0, verify.ExitCode, verify.Output);
    }

    [TestMethod]
    public async Task Headless_UnzippedBundleAnswersHelpAndMcpInitializeThenExitsWithZero()
    {
        RequireOptIn();
        using var temp = TempWorkspace.Create();
        var app = await ExtractAsync(temp);
        var headless = Path.Combine(app, "Contents", "MacOS", "gerris-headless");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        var help = await RunAsync(Info(headless, ["--help"], temp), cts.Token);
        Assert.AreEqual(0, help.ExitCode, help.Output);
        StringAssert.Contains(help.Output, "--stdio");

        using var process = Process.Start(Info(headless, ["--workspace", temp.Root, "--profile", "readonly", "--stdio"], temp))!;
        try
        {
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"package-test\",\"version\":\"1\"}}}".AsMemory(), cts.Token);
            await process.StandardInput.FlushAsync(cts.Token);
            var reply = await process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.IsNotNull(reply);

            using var json = JsonDocument.Parse(reply);
            Assert.AreEqual(1, json.RootElement.GetProperty("id").GetInt32());
            _ = json.RootElement.GetProperty("result").GetProperty("serverInfo");
        }
        finally
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync(cts.Token);
        }

        Assert.AreEqual(0, process.ExitCode);
    }

    [TestMethod]
    public async Task Bundle_PlistVersionMatchesHeadlessVersionAndNoticesCoverEveryLockedPackage()
    {
        RequireOptIn();
        using var temp = TempWorkspace.Create();
        var app = await ExtractAsync(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var plist = Path.Combine(app, "Contents", "Info.plist");
        var version = await RunAsync(Info("/usr/bin/plutil", ["-extract", "CFBundleShortVersionString", "raw", "-o", "-", plist], temp), cts.Token);
        Assert.AreEqual(0, version.ExitCode, version.Output);
        var headlessVersion = await RunAsync(Info(Path.Combine(app, "Contents", "MacOS", "gerris-headless"), ["--version"], temp), cts.Token);
        Assert.AreEqual(0, headlessVersion.ExitCode, headlessVersion.Output);
        Assert.AreEqual(version.Output.Trim(), headlessVersion.Output.Trim().Split('+')[0]);

        var notices = await File.ReadAllTextAsync(Path.Combine(app, "Contents", "Resources", "THIRD-PARTY-NOTICES.txt"), cts.Token);
        Assert.IsFalse(notices.Contains("NO LICENSE METADATA", StringComparison.Ordinal), "A bundled package has no licence metadata.");
        foreach (var (id, resolved) in LockedPackages(RepoRoot()))
        {
            StringAssert.Contains(notices, $"{id} {resolved}: ", id);
        }
        StringAssert.Contains(notices, "Microsoft.NETCore.App.Runtime.NativeAOT.osx-arm64 ");
    }

    /// <summary>Builds the package once (the zip path), or fails the test with the script's output.</summary>
    private static async Task<string> BuildPackageAsync()
    {
        var root = RepoRoot();
        var info = new ProcessStartInfo("/bin/bash", [Path.Combine(root, "scripts", "package-macos.sh")])
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var output = process.StandardOutput.ReadToEndAsync(cts.Token);
        var error = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);
        var text = await output + await error;
        Assert.AreEqual(0, process.ExitCode, text);

        var zips = Directory.GetFiles(Path.Combine(root, "artifacts", "package"), "Gerris-*-macos-arm64.zip");
        Assert.AreEqual(1, zips.Length, text);
        return zips[0];
    }

    /// <summary>Unzips the package into the temp folder with <c>ditto</c>, the tool that unpacks it for a user.</summary>
    private static async Task<string> ExtractAsync(TempWorkspace temp)
    {
        var zip = await Package.Value;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var extract = await RunAsync(Info("/usr/bin/ditto", ["-x", "-k", zip, temp.Root], temp), cts.Token);
        Assert.AreEqual(0, extract.ExitCode, extract.Output);
        return Path.Combine(temp.Root, "Gerris.app");
    }

    private static void RequireOptIn()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable(OptIn) != "1")
        {
            Assert.Inconclusive($"Packaging tests run on macOS with {OptIn}=1 (the NativeAOT publishes take minutes).");
        }
    }

    /// <summary>
    /// A process started with the system folders only: PATH without the repository's .dotnet and .nuget, HOME and the user
    /// data folder inside the temp folder.
    /// </summary>
    private static ProcessStartInfo Info(string file, IEnumerable<string> args, TempWorkspace temp)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = temp.Root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";
        info.Environment["HOME"] = temp.Root;
        info.Environment["GERRIS_DATA_DIRECTORY"] = Path.Combine(temp.Root, "data");
        return info;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo info, CancellationToken cancellationToken)
    {
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await error);
    }

    private static async Task<string?> ReadUntilAsync(StreamReader reader, Func<string, bool> match, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (match(line))
            {
                return line;
            }
        }

        return null;
    }

    /// <summary>
    /// Waits until the process maps a library with this file name and returns its path. The grammar loads when the first
    /// file is highlighted, which can follow the first frame, so this is a bounded poll of <c>lsof</c>.
    /// </summary>
    private static async Task<string> WaitForLoadedAsync(int pid, string fileName, CancellationToken cancellationToken)
    {
        var pidArg = pid.ToString(CultureInfo.InvariantCulture);
        while (true)
        {
            var lsof = await RunAsync(new ProcessStartInfo("/usr/sbin/lsof", ["-p", pidArg, "-Fn"]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }, cancellationToken);
            var hit = lsof.Output.Split('\n').FirstOrDefault(line => line.StartsWith('n') && line.EndsWith("/" + fileName, StringComparison.Ordinal));
            if (hit is not null)
            {
                return hit[1..];
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    /// <summary>Closes the process: a graceful exit within 10 seconds, otherwise killed.</summary>
    private static async Task StopAsync(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private static IEnumerable<(string Id, string Version)> LockedPackages(string root)
    {
        foreach (var lock_ in new[] { "src/Gerris.Desktop/packages.lock.json", "src/Gerris.Headless/packages.lock.json" })
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, lock_)));
            foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
            {
                foreach (var package in framework.Value.EnumerateObject())
                {
                    if (package.Value.GetProperty("type").GetString() != "Project")
                    {
                        yield return (package.Name, package.Value.GetProperty("resolved").GetString()!);
                    }
                }
            }
        }
    }

    /// <summary>The directory holding <c>Gerris.slnx</c>, found from the test assembly's folder.</summary>
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Gerris.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root (Gerris.slnx) was not found.");
    }
}
