using System.Text;
using System.Text.Unicode;

namespace Gerris.Fixtures;

internal sealed record PlannedFile(string RelativePath, Action<Stream> WriteContent);

/// <summary>Directories (ancestors of every file, sorted) and files of one fixture.</summary>
internal sealed record FixturePlan(IReadOnlyList<string> Directories, IReadOnlyList<PlannedFile> Files)
{
    public static FixturePlan FromFiles(IReadOnlyList<PlannedFile> files)
    {
        var directories = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = file.RelativePath;
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            {
                directories.Add(path[..slash]);
            }
        }

        return new FixturePlan([.. directories], files);
    }
}

internal static class FixturePlans
{
    public static FixturePlan For(FixtureKind kind) => kind switch
    {
        FixtureKind.EmptyWorkspace => FixturePlan.FromFiles([]),
        FixtureKind.MixedWebSolution => FixturePlan.FromFiles(MixedWebSolution.Files()),
        FixtureKind.LargeFile => FixturePlan.FromFiles(
            [new PlannedFile(FixtureGenerator.LargeFileName, s => LargeFileContent.Write(s, FixtureGenerator.LargeFileBytes))]),
        FixtureKind.HundredThousandFileTree => FixturePlan.FromFiles(HundredThousandTree.Files()),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown fixture kind."),
    };

    internal static void WriteUtf8(Stream stream, string text)
    {
        var normalized = text.ReplaceLineEndings("\n");
        stream.Write(Encoding.UTF8.GetBytes(normalized));
    }
}

/// <summary>Deterministic xorshift64* generator; never seeded from time.</summary>
internal struct XorShift64(ulong seed)
{
    private ulong _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;

    public uint Next()
    {
        _state ^= _state >> 12;
        _state ^= _state << 25;
        _state ^= _state >> 27;
        return (uint)((_state * 0x2545F4914F6CDD1DUL) >> 32);
    }
}

/// <summary>ASCII C#-like text of an exact byte length, LF line endings.</summary>
internal static class LargeFileContent
{
    private static readonly string[] Words =
    [
        "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel",
        "india", "juliett", "kilo", "lima", "mike", "november", "oscar", "papa",
        "quebec", "romeo", "sierra", "tango", "uniform", "victor", "whiskey", "xray",
        "yankee", "zulu", "strider", "water", "gerris", "buffer", "parser", "token",
    ];

    private const int MaxLine = 160;

    public static void Write(Stream stream, long totalBytes)
    {
        var rng = new XorShift64(0x2545F4914F6CDD1DUL);
        var buffer = new byte[1 << 16];
        var used = 0;
        long remaining = totalBytes;
        long lineNumber = 0;
        Span<byte> line = stackalloc byte[MaxLine];

        while (remaining > MaxLine)
        {
            var length = FormatLine(line, ref rng, lineNumber++);
            Append(stream, buffer, ref used, line[..length]);
            remaining -= length;
        }

        // Final line pads to the exact requested size and still ends with LF.
        line.Clear();
        var tail = (int)remaining;
        if (tail >= 3)
        {
            line[0] = (byte)'/';
            line[1] = (byte)'/';
            line[2..(tail - 1)].Fill((byte)'x');
            line[tail - 1] = (byte)'\n';
        }
        else
        {
            line[..tail].Fill((byte)'\n');
        }

        Append(stream, buffer, ref used, line[..tail]);
        stream.Write(buffer, 0, used);
    }

    private static void Append(Stream stream, byte[] buffer, ref int used, ReadOnlySpan<byte> data)
    {
        if (used + data.Length > buffer.Length)
        {
            stream.Write(buffer, 0, used);
            used = 0;
        }

        data.CopyTo(buffer.AsSpan(used));
        used += data.Length;
    }

    private static int FormatLine(Span<byte> line, ref XorShift64 rng, long n)
    {
        var kind = rng.Next() % 8;
        string W(ref XorShift64 r) => Words[r.Next() % (uint)Words.Length];
        bool ok;
        int written;
        switch (kind)
        {
            case 0:
                ok = Utf8.TryWrite(line, $"namespace Gerris.Bench.N{n % 997};\n", out written);
                break;
            case 1:
                ok = Utf8.TryWrite(line, $"public static class C{n} {{\n", out written);
                break;
            case 2:
            {
                var a = rng.Next() % 100000;
                var b = rng.Next() % 1000;
                var w1 = W(ref rng);
                var w2 = W(ref rng);
                ok = Utf8.TryWrite(line, $"    public static int Value{n} => {a} + {b}; // {w1} {w2}\n", out written);
                break;
            }
            case 3:
            {
                var w1 = W(ref rng);
                var w2 = W(ref rng);
                var w3 = W(ref rng);
                var w4 = W(ref rng);
                var w5 = W(ref rng);
                ok = Utf8.TryWrite(line, $"    // {w1} {w2} {w3} {w4} {w5}\n", out written);
                break;
            }
            case 4:
                ok = Utf8.TryWrite(line, $"\n", out written);
                break;
            case 5:
            {
                var w1 = W(ref rng);
                var a = rng.Next() % 1000;
                var w2 = W(ref rng);
                var w3 = W(ref rng);
                ok = Utf8.TryWrite(line, $"    {w1}.Invoke({a}, \"{w2} {w3}\");\n", out written);
                break;
            }
            case 6:
                ok = Utf8.TryWrite(line, $"}}\n", out written);
                break;
            default:
            {
                var w1 = W(ref rng);
                var a = rng.Next() % 10000;
                var b = rng.Next() % 10000;
                var c = rng.Next() % 10000;
                ok = Utf8.TryWrite(line, $"    var {w1}{n % 100} = new[] {{ {a}, {b}, {c} }};\n", out written);
                break;
            }
        }

        if (!ok)
        {
            throw new InvalidOperationException("Line template exceeded the maximum line length.");
        }

        return written;
    }
}

/// <summary>
/// 100,000 files: src/moduleNN/pkgNN/fNN.ext (10 × 100 × 90 = 90,000) plus
/// node_modules/depNNN/fileNN.js (100 × 100 = 10,000) so exclusion rules have something to skip.
/// </summary>
internal static class HundredThousandTree
{
    private static readonly string[] Extensions = ["cs", "ts", "json", "md", "css", "txt"];

    public static IReadOnlyList<PlannedFile> Files()
    {
        var files = new List<PlannedFile>(100_000);
        var index = 0;
        for (var a = 0; a < 10; a++)
        {
            for (var b = 0; b < 100; b++)
            {
                for (var c = 0; c < 90; c++)
                {
                    var path = $"src/module{a:00}/pkg{b:00}/f{c:00}.{Extensions[c % Extensions.Length]}";
                    var i = index++;
                    files.Add(new PlannedFile(path, s => FixturePlans.WriteUtf8(s, Content(path, i))));
                }
            }
        }

        for (var d = 0; d < 100; d++)
        {
            for (var e = 0; e < 100; e++)
            {
                var path = $"node_modules/dep{d:000}/file{e:00}.js";
                var i = index++;
                files.Add(new PlannedFile(path, s => FixturePlans.WriteUtf8(s, Content(path, i))));
            }
        }

        return files;
    }

    private static string Content(string path, int index)
    {
        var token = (uint)index * 2654435761u % 1000;
        return Path.GetExtension(path) switch
        {
            ".cs" => $"// {path}\nnamespace Fixture.Tree;\n\npublic static class File{index}\n{{\n    public const int Token = {token}; // gerris-token-{token}\n}}\n",
            ".ts" => $"// {path}\nexport const file{index} = {{ token: {token}, name: \"gerris-token-{token}\" }};\n",
            ".json" => $"{{\n  \"file\": \"{path}\",\n  \"index\": {index},\n  \"token\": \"gerris-token-{token}\"\n}}\n",
            ".md" => $"# File {index}\n\nPath `{path}` carries gerris-token-{token}.\n",
            ".css" => $"/* {path} */\n.file-{index} {{ color: #{token:x3}; }} /* gerris-token-{token} */\n",
            ".js" => $"// {path}\nmodule.exports = {{ token: {token}, name: 'gerris-token-{token}' }};\n",
            _ => $"{path}\ngerris-token-{token}\n",
        };
    }
}
