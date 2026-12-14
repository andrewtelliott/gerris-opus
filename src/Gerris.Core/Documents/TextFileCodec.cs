using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>Decoded document content and the format it was stored in.</summary>
public sealed record DecodedText(TextBuffer Buffer, DocumentFormat Format, NewlineStats Newlines);

/// <summary>
/// Reads and writes document text without ever normalizing it. Encoding is taken from the byte-order mark
/// (UTF-8, UTF-16 LE/BE); content without one must be valid UTF-8. Decoding and encoding are strict: invalid
/// input fails instead of being replaced with U+FFFD, so a bad read can never turn into a lossy save.
/// Line terminators are kept exactly, so an untouched document saves byte-for-byte identical.
/// </summary>
public static class TextFileCodec
{
    public static OperationResult<DecodedText> Read(Stream stream)
    {
        var prefix = new byte[4];
        var prefixLength = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
        var (kind, bomLength, error) = DetectBom(prefix.AsSpan(0, prefixLength));
        if (error is not null)
        {
            return OperationResult<DecodedText>.Failure(ErrorCodes.Unsupported, error);
        }

        var content = new PrefixedStream(prefix.AsMemory(bomLength, prefixLength - bomLength), stream);
        var encoding = StrictEncoding(kind);
        try
        {
            using var reader = new StreamReader(content, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: true);
            var buffer = TextBuffer.Load(reader);
            if (kind is TextEncodingKind.Utf16LittleEndian or TextEncodingKind.Utf16BigEndian && content.BytesRead % 2 != 0)
            {
                return OperationResult<DecodedText>.Failure(ErrorCodes.Unsupported, "UTF-16 content has an odd number of bytes.");
            }

            var stats = NewlineStats.Count(buffer.Snapshot);
            return OperationResult.Success(new DecodedText(buffer, new DocumentFormat(kind, stats.Dominant(DocumentFormat.DefaultNewline)), stats));
        }
        catch (DecoderFallbackException exception)
        {
            return OperationResult<DecodedText>.Failure(ErrorCodes.Unsupported,
                $"Content is not valid {Describe(kind)} (near byte {bomLength + Math.Max(exception.Index, 0)}).");
        }
    }

    /// <summary>
    /// Encodes the snapshot exactly as it is (no newline conversion), with the BOM its format calls for.
    /// Fails, writing nothing further, if the text cannot be represented (an unpaired surrogate).
    /// </summary>
    public static OperationResult<Unit> Write(Stream stream, TextSnapshot snapshot, DocumentFormat format)
    {
        var encoding = StrictEncoding(format.Encoding);
        try
        {
            stream.Write(encoding.GetPreamble());
            var encoder = encoding.GetEncoder();
            var bytes = new byte[encoding.GetMaxByteCount(TextBuffer.LoadChunkChars)];
            foreach (var segment in snapshot.EnumerateSegments(0, snapshot.Length))
            {
                var chars = segment.Span;
                while (!chars.IsEmpty)
                {
                    var take = Math.Min(chars.Length, TextBuffer.LoadChunkChars);
                    var written = encoder.GetBytes(chars[..take], bytes, flush: false);
                    stream.Write(bytes, 0, written);
                    chars = chars[take..];
                }
            }

            stream.Write(bytes, 0, encoder.GetBytes([], bytes, flush: true));
            return OperationResult.Success();
        }
        catch (EncoderFallbackException exception)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument,
                $"The text contains an unpaired surrogate (U+{(int)exception.CharUnknown:X4}) and cannot be saved as {Describe(format.Encoding)}.");
        }
    }

    private static (TextEncodingKind Kind, int BomLength, string? Error) DetectBom(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]) || prefix.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            return (TextEncodingKind.Utf8, 0, "UTF-32 files are not supported.");
        }

        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return (TextEncodingKind.Utf8Bom, 3, null);
        }

        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return (TextEncodingKind.Utf16LittleEndian, 2, null);
        }

        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return (TextEncodingKind.Utf16BigEndian, 2, null);
        }

        return (TextEncodingKind.Utf8, 0, null);
    }

    private static Encoding StrictEncoding(TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
        TextEncodingKind.Utf8Bom => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
        TextEncodingKind.Utf16LittleEndian => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        _ => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
    };

    private static string Describe(TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8 => "UTF-8",
        TextEncodingKind.Utf8Bom => "UTF-8 (BOM)",
        TextEncodingKind.Utf16LittleEndian => "UTF-16 LE",
        _ => "UTF-16 BE",
    };

    /// <summary>Re-reads bytes consumed while sniffing the BOM, then continues with the underlying stream.</summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read;
            if (!_prefix.IsEmpty)
            {
                read = Math.Min(buffer.Length, _prefix.Length);
                _prefix.Span[..read].CopyTo(buffer);
                _prefix = _prefix[read..];
            }
            else
            {
                read = inner.Read(buffer);
            }

            BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
