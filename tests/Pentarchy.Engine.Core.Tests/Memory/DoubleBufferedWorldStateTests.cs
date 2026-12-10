using System;
using System.Text;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class DoubleBufferedWorldStateTests
{
    [Fact]
    public void SyncStandby_Should_AdvanceEpochsAndSyncDirtyPages()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 8, arena);

        Assert.Equal(1UL, world.LiveEpoch);
        Assert.Equal(0UL, world.StandbyEpoch);

        uint pageId = world.Live.RentPage(entityId: 101, pageTypeMode: 0);
        world.Live.CommitAttribute(pageId, 0, new AttributeTuple("HP", 100.0));

        int reclaimed = world.SyncStandby();

        Assert.Equal(0, reclaimed);
        Assert.Equal(1UL, world.StandbyEpoch);
        Assert.Equal(2UL, world.LiveEpoch);
        Assert.Equal(100.0, world.Standby.FetchAttribute(pageId, 0).Value);
    }

    [Fact]
    public void RetiredBlob_Should_RemainReadableUntilStandbySyncReclaimsIt()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);

        byte[] initialPayload = Encoding.UTF8.GetBytes("Frame 1 Dialog");
        BlobHandle oldHandle = arena.Allocate(initialPayload);

        // Initial sync so Standby is at epoch 1
        world.SyncStandby();

        // During LiveEpoch 2, retire oldHandle while a Slow Bus reader is still on StandbyEpoch 1
        world.RetireBlob(oldHandle);
        Assert.Equal(1, arena.PendingRetirementCount);

        Span<byte> readBuf = stackalloc byte[64];
        using (var reader = world.AcquireStandbyRead())
        {
            Assert.Equal(1UL, reader.Epoch);
            Assert.Equal(1, world.ActiveStandbyReaders);

            // Sync must be blocked while reader lease is active
            Assert.False(world.TrySyncStandby(out _));
            Assert.Throws<InvalidOperationException>(() => world.SyncStandby());

            // Old blob is still readable by the Slow Bus reader
            Assert.True(arena.TryRead(oldHandle, readBuf, out int written));
            Assert.Equal(initialPayload, readBuf.Slice(0, written).ToArray());
        }

        Assert.Equal(0, world.ActiveStandbyReaders);

        // Once reader finishes, SyncStandby advances StandbyEpoch to 2 and reclaims oldHandle
        int reclaimed = world.SyncStandby();
        Assert.Equal(1, reclaimed);
        Assert.Equal(0, arena.PendingRetirementCount);
        Assert.Equal(2, arena.AvailableBlocks);
        Assert.False(arena.TryRead(oldHandle, readBuf, out _));
    }

    [Fact]
    public void Arena_ReclaimUpTo_Should_OnlyReclaimUpToSafeEpoch()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);

        BlobHandle h1 = arena.Allocate(Encoding.UTF8.GetBytes("E1"));
        BlobHandle h2 = arena.Allocate(Encoding.UTF8.GetBytes("E2"));
        BlobHandle h3 = arena.Allocate(Encoding.UTF8.GetBytes("E3"));

        arena.Retire(h1, epoch: 1);
        arena.Retire(h2, epoch: 2);
        arena.Retire(h3, epoch: 5);

        Assert.Equal(2, arena.ReclaimUpTo(safeEpoch: 2));
        Assert.Equal(1, arena.PendingRetirementCount);
        Assert.Equal(3, arena.AvailableBlocks);

        Assert.Equal(1, arena.ReclaimUpTo(safeEpoch: 5));
        Assert.Equal(0, arena.PendingRetirementCount);
        Assert.Equal(4, arena.AvailableBlocks);
    }

    [Fact]
    public void Dispose_Should_RespectOwnsBlobArenaFlag()
    {
        var ownedArena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        var world = new DoubleBufferedWorldState(pageCount: 2, ownedArena, ownsBlobArena: true);

        world.Dispose();

        Assert.Throws<ObjectDisposedException>(() => ownedArena.Allocate(new byte[] { 1 }));
        Assert.Throws<ObjectDisposedException>(() => world.AcquireStandbyRead());
    }
}
