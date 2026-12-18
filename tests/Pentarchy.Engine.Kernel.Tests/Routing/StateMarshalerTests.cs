using System;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Kernel.Routing;

namespace Pentarchy.Engine.Kernel.Tests.Routing;

public class StateMarshalerTests
{
    [Fact]
    public void WriteAndReadText_Should_RouteShortInlineAndLongOffHeap()
    {
        using var arena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 8));
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory);

        string shortText = "Tag:Inline"; // <= 32 UTF-8 bytes
        string longText = "This narrative string is definitely longer than thirty-two UTF-8 bytes!";

        RoutingRegister shortReg = marshaler.WriteText(entityId: 101, shortText);
        RoutingRegister longReg = marshaler.WriteText(entityId: 101, longText);

        Assert.True(marshaler.TryReadText(shortReg, out string readShort));
        Assert.True(marshaler.TryReadText(longReg, out string readLong));
        Assert.Equal(shortText, readShort);
        Assert.Equal(longText, readLong);

        // Only the long text should have consumed a blob block
        Assert.Equal(arena.BlockCount - 1, arena.AvailableBlocks);
    }

    [Fact]
    public void UpdateText_WithDoubleBuffer_Should_RetireOldBlobUntilStandbySync()
    {
        using var arena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 4));
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory);

        string initialLong = "Initial long text exceeding 32 bytes for off-heap storage";
        RoutingRegister reg = marshaler.WriteText(entityId: 202, initialLong);

        // Sync epoch 1 so Standby holds the initial state
        world.SyncStandby();

        // Transition off-heap -> inline during LiveEpoch 2
        marshaler.UpdateText(reg, "ShortInline");

        Assert.True(marshaler.TryReadText(reg, out string updated));
        Assert.Equal("ShortInline", updated);

        // Old blob must be retired (not immediately freed) until SyncStandby runs
        Assert.Equal(1, arena.PendingRetirementCount);
        Assert.Equal(arena.BlockCount - 1, arena.AvailableBlocks);

        int reclaimed = world.SyncStandby();
        Assert.Equal(1, reclaimed);
        Assert.Equal(0, arena.PendingRetirementCount);
        Assert.Equal(arena.BlockCount, arena.AvailableBlocks);
    }

    [Fact]
    public void UpdateAttribute_WithJournal_Should_SupportSurgicalRollback()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        using var journal = new PageMutationJournal(capacity: 16);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory, journal);

        RoutingRegister hpReg = marshaler.WriteAttribute(entityId: 303, "HP", 100.0);
        journal.Commit(); // Baseline committed

        // Mutate and then roll back
        marshaler.UpdateAttribute(hpReg, "HP", 15.0);
        Assert.Equal(15.0, world.Live.FetchAttribute(hpReg.PageId, hpReg.SlotIndex).Value);

        int restored = journal.Rollback(world.Live);
        Assert.Equal(1, restored);
        Assert.Equal(100.0, world.Live.FetchAttribute(hpReg.PageId, hpReg.SlotIndex).Value);
    }

    [Fact]
    public void ReleaseEntity_WithDoubleBuffer_Should_RetireBlobsAndPrunePages()
    {
        using var arena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 4));
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory);

        _ = marshaler.WriteText(entityId: 404, "Long off-heap payload that exceeds 32 UTF-8 bytes!");
        _ = marshaler.WriteAttribute(entityId: 404, "Stamina", 50.0);

        Assert.Equal(2, directory.TrackedPageCount);

        marshaler.ReleaseEntity(entityId: 404);

        Assert.Equal(0, directory.TrackedEntityCount);
        Assert.Equal(0, directory.TrackedPageCount);
        Assert.Equal(4, world.Live.AvailablePages);
        Assert.Equal(1, arena.PendingRetirementCount);

        int reclaimed = world.SyncStandby();
        Assert.Equal(1, reclaimed);
        Assert.Equal(arena.BlockCount, arena.AvailableBlocks);
    }

    [Fact]
    public void TryReadText_Should_ReturnFalseForOutOfBoundsOrInvalidRegister()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        using var world = new DoubleBufferedWorldState(pageCount: 2, arena);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory);

        Assert.False(marshaler.TryReadText(default, out _));
        Assert.False(marshaler.TryReadText(new RoutingRegister(pageId: 99, slotIndex: 0, pageTypeMode: 1, pageGeneration: 1), out _));
    }
}
