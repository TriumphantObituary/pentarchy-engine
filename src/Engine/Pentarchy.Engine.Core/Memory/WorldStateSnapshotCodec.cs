using System;
using System.Buffers.Binary;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Deterministic, zero-GC binary snapshot codec for WorldStateRegistry and UnmanagedBlobArena.
/// Includes little-endian framing headers and CRC32 integrity verification.
/// </summary>
public static class WorldStateSnapshotCodec
{
    public const int HeaderSize = 16;
    private const uint RegistryMagic = 0x50545253; // "SRTP"
    private const uint BlobArenaMagic = 0x50544241; // "ABTP"
    private const int FormatVersion = 1;

    public static int GetRegistrySnapshotSize(WorldStateRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return checked(HeaderSize + (registry.Capacity * MemoryPage.PageSize));
    }

    public static bool TryWriteRegistry(WorldStateRegistry registry, Span<byte> destination, out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(registry);

        int required = GetRegistrySnapshotSize(registry);
        if (destination.Length < required)
        {
            bytesWritten = 0;
            return false;
        }

        Span<byte> payload = destination.Slice(HeaderSize, required - HeaderSize);
        for (int i = 0; i < registry.Capacity; i++)
        {
            registry.GetPage((uint)i).ReadOnlyBufferSpan.CopyTo(payload.Slice(i * MemoryPage.PageSize, MemoryPage.PageSize));
        }

        uint crc = ComputeCrc32(payload);
        WriteHeader(destination, RegistryMagic, FormatVersion, registry.Capacity, crc);

        bytesWritten = required;
        return true;
    }

    public static bool TryRestoreRegistry(ReadOnlySpan<byte> source, WorldStateRegistry destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (!TryValidateHeader(source, RegistryMagic, FormatVersion, out int pageCount, out uint expectedCrc))
        {
            return false;
        }

        if (pageCount != destination.Capacity)
        {
            return false;
        }

        int expectedPayloadBytes = checked(pageCount * MemoryPage.PageSize);
        if (source.Length != HeaderSize + expectedPayloadBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> payload = source.Slice(HeaderSize, expectedPayloadBytes);
        if (ComputeCrc32(payload) != expectedCrc)
        {
            return false;
        }

        for (int i = 0; i < pageCount; i++)
        {
            ReadOnlySpan<byte> pageBytes = payload.Slice(i * MemoryPage.PageSize, MemoryPage.PageSize);
            pageBytes.CopyTo(destination.GetPage((uint)i).BufferSpan);
            destination.MarkDirty((uint)i);
        }

        destination.RebuildFreePoolFromPages();
        return true;
    }

    public static int GetBlobArenaSnapshotSize(UnmanagedBlobArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        return checked(HeaderSize + arena.GetSerializedPayloadSize());
    }

    public static bool TryWriteBlobArena(UnmanagedBlobArena arena, Span<byte> destination, out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(arena);

        int required = GetBlobArenaSnapshotSize(arena);
        if (destination.Length < required)
        {
            bytesWritten = 0;
            return false;
        }

        Span<byte> payload = destination.Slice(HeaderSize, required - HeaderSize);
        arena.WriteSnapshotPayload(payload);

        uint crc = ComputeCrc32(payload);
        WriteHeader(destination, BlobArenaMagic, FormatVersion, arena.TierCount, crc);

        bytesWritten = required;
        return true;
    }

    public static bool TryRestoreBlobArena(ReadOnlySpan<byte> source, UnmanagedBlobArena destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (!TryValidateHeader(source, BlobArenaMagic, FormatVersion, out int tierCount, out uint expectedCrc))
        {
            return false;
        }

        if (tierCount != destination.TierCount)
        {
            return false;
        }

        ReadOnlySpan<byte> payload = source.Slice(HeaderSize);
        if (ComputeCrc32(payload) != expectedCrc)
        {
            return false;
        }

        return destination.TryRestoreSnapshotPayload(payload);
    }

    private static void WriteHeader(Span<byte> destination, uint magic, int version, int itemCount, uint crc32)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), magic);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(4, 4), version);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(8, 4), itemCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), crc32);
    }

    private static bool TryValidateHeader(
        ReadOnlySpan<byte> source,
        uint expectedMagic,
        int expectedVersion,
        out int itemCount,
        out uint crc32)
    {
        itemCount = 0;
        crc32 = 0;

        if (source.Length < HeaderSize)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        int version = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(4, 4));
        if (magic != expectedMagic || version != expectedVersion)
        {
            return false;
        }

        itemCount = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(8, 4));
        crc32 = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(12, 4));
        return itemCount >= 0;
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        const uint polynomial = 0xEDB88320U;
        uint crc = 0xFFFFFFFFU;

        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1U);
                crc = (crc >> 1) ^ (polynomial & mask);
            }
        }

        return ~crc;
    }
}
