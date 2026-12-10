using System;
using System.Text;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class WorldStateSnapshotCodecTests
{
    [Fact]
    public void RegistrySnapshot_Should_RoundTripAndRebuildFreePool()
    {
        using var source = new WorldStateRegistry(pageCount: 4);
        uint p0 = source.RentPage(entityId: 101, pageTypeMode: 0);
        uint p1 = source.RentPage(entityId: 202, pageTypeMode: 1);
        source.CommitAttribute(p0, 3, new AttributeTuple("Speed", 42.5));
        source.CommitTag(p1, 0, new MetadataTag("Role:Scout"));

        int size = WorldStateSnapshotCodec.GetRegistrySnapshotSize(source);
        byte[] buffer = new byte[size];

        Assert.True(WorldStateSnapshotCodec.TryWriteRegistry(source, buffer, out int written));
        Assert.Equal(size, written);

        using var restored = new WorldStateRegistry(pageCount: 4);
        Assert.True(WorldStateSnapshotCodec.TryRestoreRegistry(buffer, restored));

        Assert.Equal(2, restored.AvailablePages);
        Assert.Equal(42.5, restored.FetchAttribute(p0, 3).Value);
        Assert.Equal("Role:Scout", restored.FetchTag(p1, 0).Value);
    }

    [Fact]
    public void RegistrySnapshot_Should_RejectCorruptedChecksumOrMismatchedCapacity()
    {
        using var source = new WorldStateRegistry(pageCount: 2);
        byte[] buffer = new byte[WorldStateSnapshotCodec.GetRegistrySnapshotSize(source)];
        Assert.True(WorldStateSnapshotCodec.TryWriteRegistry(source, buffer, out _));

        // Corrupt one payload byte
        buffer[^1] ^= 0xFF;
        using var target = new WorldStateRegistry(pageCount: 2);
        Assert.False(WorldStateSnapshotCodec.TryRestoreRegistry(buffer, target));

        // Mismatched capacity
        Assert.True(WorldStateSnapshotCodec.TryWriteRegistry(source, buffer, out _));
        using var wrongSizeTarget = new WorldStateRegistry(pageCount: 3);
        Assert.False(WorldStateSnapshotCodec.TryRestoreRegistry(buffer, wrongSizeTarget));
    }

    [Fact]
    public void BlobArenaSnapshot_Should_RoundTripHandlesAndPayloads()
    {
        using var source = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 4));
        byte[] payload = Encoding.UTF8.GetBytes("Persistent off-heap dialog payload");
        BlobHandle handle = source.Allocate(payload);

        int size = WorldStateSnapshotCodec.GetBlobArenaSnapshotSize(source);
        byte[] buffer = new byte[size];

        Assert.True(WorldStateSnapshotCodec.TryWriteBlobArena(source, buffer, out int written));
        Assert.Equal(size, written);

        using var restored = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 4));
        Assert.True(WorldStateSnapshotCodec.TryRestoreBlobArena(buffer, restored));

        Assert.Equal(source.AvailableBlocks, restored.AvailableBlocks);
        Span<byte> readBuf = stackalloc byte[64];
        Assert.True(restored.TryRead(handle, readBuf, out int readLen));
        Assert.Equal(payload, readBuf.Slice(0, readLen).ToArray());

        // Corrupt checksum test
        buffer[^1] ^= 0x01;
        Assert.False(WorldStateSnapshotCodec.TryRestoreBlobArena(buffer, restored));
    }
}
