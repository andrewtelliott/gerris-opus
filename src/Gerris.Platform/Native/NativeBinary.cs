using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Gerris.Platform.Native;

public enum BinaryFormat
{
    Unknown,
    MachO,
    PortableExecutable,
    Elf,
}

/// <summary>Format and CPU architectures found in a native binary's header (several for universal Mach-O files).</summary>
public sealed record NativeBinaryInfo(BinaryFormat Format, IReadOnlyList<Architecture> Architectures);

/// <summary>Reads just enough of a Mach-O (thin or universal), PE or ELF header to tell which CPUs it targets.</summary>
public static class NativeBinary
{
    public static NativeBinaryInfo Inspect(string path)
    {
        var header = new byte[512];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        }

        var bytes = header.AsSpan(0, read);
        if (bytes.Length >= 8)
        {
            var magicLe = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            var magicBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (magicLe is 0xFEEDFACF or 0xFEEDFACE)
            {
                return new NativeBinaryInfo(BinaryFormat.MachO, Known(FromMachO(BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]))));
            }

            if (magicBe is 0xCAFEBABE or 0xCAFEBABF)
            {
                var wide = magicBe == 0xCAFEBABF;
                var count = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
                var entrySize = wide ? 32 : 20;
                var architectures = new List<Architecture?>();
                for (var i = 0; i < count && 8 + (i + 1) * entrySize <= bytes.Length; i++)
                {
                    architectures.Add(FromMachO(BinaryPrimitives.ReadUInt32BigEndian(bytes[(8 + i * entrySize)..])));
                }

                return new NativeBinaryInfo(BinaryFormat.MachO, Known([.. architectures]));
            }
        }

        if (bytes.Length >= 0x40 && bytes[0] == 'M' && bytes[1] == 'Z')
        {
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes[0x3C..]);
            if (peOffset > 0 && peOffset + 6 <= bytes.Length && bytes[peOffset] == 'P' && bytes[peOffset + 1] == 'E')
            {
                var machine = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(peOffset + 4)..]);
                Architecture? architecture = machine switch
                {
                    0x8664 => Architecture.X64,
                    0xAA64 => Architecture.Arm64,
                    0x014C => Architecture.X86,
                    0x01C4 => Architecture.Arm,
                    _ => null,
                };
                return new NativeBinaryInfo(BinaryFormat.PortableExecutable, Known(architecture));
            }
        }

        if (bytes.Length >= 20 && bytes[0] == 0x7F && bytes[1] == 'E' && bytes[2] == 'L' && bytes[3] == 'F')
        {
            var machine = bytes[5] == 2 ? BinaryPrimitives.ReadUInt16BigEndian(bytes[18..]) : BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]);
            Architecture? architecture = machine switch
            {
                0x3E => Architecture.X64,
                0xB7 => Architecture.Arm64,
                0x03 => Architecture.X86,
                0x28 => Architecture.Arm,
                _ => null,
            };
            return new NativeBinaryInfo(BinaryFormat.Elf, Known(architecture));
        }

        return new NativeBinaryInfo(BinaryFormat.Unknown, []);
    }

    private static Architecture? FromMachO(uint cpuType) => cpuType switch
    {
        0x01000007 => Architecture.X64,
        0x0100000C => Architecture.Arm64,
        0x00000007 => Architecture.X86,
        0x0000000C => Architecture.Arm,
        _ => null,
    };

    private static Architecture[] Known(params Architecture?[] architectures) =>
        [.. architectures.Where(a => a.HasValue).Select(a => a!.Value)];
}
