using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Gerris.Fixtures;

/// <summary>Benchmark fixtures defined by G-002.</summary>
public enum FixtureKind
{
    EmptyWorkspace,
    MixedWebSolution,
    LargeFile,
    HundredThousandFileTree,
}

/// <summary>
/// Deterministic identity of a fixture: entry counts, total file bytes and a SHA-256 over the
/// ordinal-sorted entry list (path, length, per-file SHA-256).
/// </summary>
public sealed record FixtureManifest(int FileCount, int DirectoryCount, long TotalBytes, string ContentHash);

/// <summary>Generates benchmark fixtures. Same kind always yields the same bytes on every OS.</summary>
public static class FixtureGenerator
{
    /// <summary>"100 MB" is defined as 100 MiB.</summary>
    public const long LargeFileBytes = 100L * 1024 * 1024;

    public const string LargeFileName = "large-100mib.cs";

    /// <summary>The LargeFile content generator at any size: deterministic ASCII C#-like text, LF endings.</summary>
    public static void WriteSourceText(Stream stream, long bytes) => LargeFileContent.Write(stream, bytes);

    public static FixtureManifest Generate(FixtureKind kind, string targetDirectory)
    {
        if (Directory.Exists(targetDirectory) && Directory.EnumerateFileSystemEntries(targetDirectory).Any())
        {
            throw new IOException($"Fixture target '{targetDirectory}' must be empty or absent.");
        }

        Directory.CreateDirectory(targetDirectory);
        var plan = FixturePlans.For(kind);
        var records = new ConcurrentBag<ManifestRecord>();

        foreach (var directory in plan.Directories)
        {
            Directory.CreateDirectory(ToFullPath(targetDirectory, directory));
            records.Add(ManifestRecord.Directory(directory));
        }

        Parallel.ForEach(plan.Files, file =>
        {
            var fullPath = ToFullPath(targetDirectory, file.RelativePath);
            using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            using var hashing = new HashingStream(stream);
            file.WriteContent(hashing);
            hashing.Flush();
            records.Add(ManifestRecord.File(file.RelativePath, hashing.Length, hashing.HashHex()));
        });

        return ManifestRecord.Summarize(records);
    }

    /// <summary>Computes the manifest the generator would write, without touching the disk.</summary>
    public static FixtureManifest ComputeManifest(FixtureKind kind)
    {
        var plan = FixturePlans.For(kind);
        var records = new ConcurrentBag<ManifestRecord>();
        foreach (var directory in plan.Directories)
        {
            records.Add(ManifestRecord.Directory(directory));
        }

        Parallel.ForEach(plan.Files, file =>
        {
            using var hashing = new HashingStream(Stream.Null);
            file.WriteContent(hashing);
            records.Add(ManifestRecord.File(file.RelativePath, hashing.Length, hashing.HashHex()));
        });

        return ManifestRecord.Summarize(records);
    }

    /// <summary>Reads the manifest of an existing directory tree (used to prove disk content matches the plan).</summary>
    public static FixtureManifest ReadManifest(string directory)
    {
        var root = Path.GetFullPath(directory);
        var records = new ConcurrentBag<ManifestRecord>();
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            records.Add(ManifestRecord.Directory(ToRelative(root, dir)));
        }

        Parallel.ForEach(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories), path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var hashing = new HashingStream(Stream.Null);
            stream.CopyTo(hashing);
            records.Add(ManifestRecord.File(ToRelative(root, path), hashing.Length, hashing.HashHex()));
        });

        return ManifestRecord.Summarize(records);
    }

    private static string ToFullPath(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private sealed record ManifestRecord(string Path, bool IsDirectory, long Length, string Hash)
    {
        public static ManifestRecord Directory(string path) => new(path, true, 0, string.Empty);

        public static ManifestRecord File(string path, long length, string hash) => new(path, false, length, hash);

        public static FixtureManifest Summarize(IEnumerable<ManifestRecord> records)
        {
            var sorted = records.OrderBy(r => r.Path, StringComparer.Ordinal).ToList();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int files = 0, directories = 0;
            long bytes = 0;
            foreach (var record in sorted)
            {
                var line = record.IsDirectory ? $"D {record.Path}\n" : $"F {record.Path} {record.Length} {record.Hash}\n";
                hash.AppendData(Encoding.UTF8.GetBytes(line));
                if (record.IsDirectory)
                {
                    directories++;
                }
                else
                {
                    files++;
                    bytes += record.Length;
                }
            }

            return new FixtureManifest(files, directories, bytes, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
    }

    /// <summary>Write-only pass-through stream that counts and hashes everything written.</summary>
    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public string HashHex() => Convert.ToHexStringLower(_hash.GetHashAndReset());

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            _length += buffer.Length;
            inner.Write(buffer);
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
