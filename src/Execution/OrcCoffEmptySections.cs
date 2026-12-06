using System.Buffers.Binary;

namespace Builder.Execution;

/// <summary>
/// Gives every empty data section of a COFF object the JIT links one byte of zeros.
/// <para>
/// A global of no size (Lapila's <c>C_HEAP_MANAGER</c>, a manager with no member variables) gets a section of size zero
/// under <c>-fdata-sections</c>. The JIT's linker on Windows (RuntimeDyld) does not load a section of size zero, so a
/// symbol defined in one resolves to address 0. A program then read a null address where it took the global's address:
/// every Mielia entity crashed in the JIT on Windows when its thread first entered the collector's lock, which
/// allocates through <c>C_HEAP</c> ("This address is zero").
/// </para>
/// <para>
/// A section of uninitialized data has no bytes in the file, only a size, so growing it to one byte changes nothing
/// else in the object. An empty section of initialized data has no bytes either, and becomes uninitialized data of one
/// byte, which reads as the same zeros. Code sections are left alone.
/// </para>
/// </summary>
internal static class OrcCoffEmptySections
{
    private const uint ContainsCode = 0x00000020;
    private const uint ContainsInitializedData = 0x00000040;
    private const uint ContainsUninitializedData = 0x00000080;
    private const int SectionHeaderSize = 40;

    /// <summary>The bigobj header's class identifier, which tells it from an import library's header.</summary>
    private static readonly byte[] BigObjClassId =
    [
        0xC7, 0xA1, 0xBA, 0xD1, 0xEE, 0xBA, 0xA9, 0x4B, 0xAF, 0x20, 0xFA, 0xF6, 0x6A, 0xA4, 0xDC, 0xB8
    ];

    /// <summary>Grows the empty data sections of <paramref name="obj"/> to one byte, in place. Anything but a COFF
    /// object is left alone.</summary>
    internal static void Grow(Span<byte> obj)
    {
        Rewrite(obj: obj, write: true);
    }

    /// <summary>Whether <paramref name="obj"/> is a COFF object with an empty data section.</summary>
    internal static bool HasEmptySections(ReadOnlySpan<byte> obj)
    {
        unsafe
        {
            // Rewrite only writes when asked to, so the read-only view is safe to pass.
            fixed (byte* pointer = obj)
            {
                return Rewrite(obj: new Span<byte>(pointer: pointer, length: obj.Length), write: false);
            }
        }
    }

    private static bool Rewrite(Span<byte> obj, bool write)
    {
        if (!TryReadSections(obj: obj, first: out long first, count: out long count))
        {
            return false;
        }

        bool found = false;
        for (long index = 0; index < count; index++)
        {
            long at = first + (index * SectionHeaderSize);
            if (at + SectionHeaderSize > obj.Length)
            {
                break;
            }

            Span<byte> header = obj.Slice(start: (int)at, length: SectionHeaderSize);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(source: header[16..]);
            uint characteristics = BinaryPrimitives.ReadUInt32LittleEndian(source: header[36..]);
            if (size != 0 || (characteristics & ContainsCode) != 0 ||
                (characteristics & (ContainsInitializedData | ContainsUninitializedData)) == 0)
            {
                continue;
            }

            found = true;
            if (!write)
            {
                return true;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(destination: header[16..], value: 1);
            BinaryPrimitives.WriteUInt32LittleEndian(destination: header[20..], value: 0);
            BinaryPrimitives.WriteUInt32LittleEndian(destination: header[36..],
                value: (characteristics & ~ContainsInitializedData) | ContainsUninitializedData);
        }

        return found;
    }

    /// <summary>Reads where the section headers of a COFF object are, in the regular format or the bigobj one.</summary>
    private static bool TryReadSections(ReadOnlySpan<byte> obj, out long first, out long count)
    {
        first = 0;
        count = 0;
        if (obj.Length < 20)
        {
            return false;
        }

        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(source: obj);
        if (machine == 0 && BinaryPrimitives.ReadUInt16LittleEndian(source: obj[2..]) == 0xFFFF)
        {
            if (obj.Length < 56 || BinaryPrimitives.ReadUInt16LittleEndian(source: obj[4..]) < 2
                                || !obj.Slice(start: 12, length: 16).SequenceEqual(other: BigObjClassId))
            {
                return false;
            }

            first = 56;
            count = BinaryPrimitives.ReadUInt32LittleEndian(source: obj[44..]);
            return true;
        }

        // The machines LLVM's MSVC targets emit: x86-64, AArch64, x86.
        if (machine is not (0x8664 or 0xAA64 or 0x14C))
        {
            return false;
        }

        first = 20 + BinaryPrimitives.ReadUInt16LittleEndian(source: obj[16..]);
        count = BinaryPrimitives.ReadUInt16LittleEndian(source: obj[2..]);
        return true;
    }
}
