using System;
using System.Text;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class MemoryTelemetryTests
{
    [Fact]
    public void CaptureRegistry_Should_ReportAccurateCountsWithoutClearingDirtyBits()
    {
        using var registry = new WorldStateRegistry(pageCount: 4);
        uint p0 = registry.RentPage(entityId: 10, pageTypeMode: 0);
        registry.CommitAttribute(p0, 0, new AttributeTuple("HP", 100.0));
        registry.CommitAttribute(p0, 1, new AttributeTuple("MP", 50.0));

        RegistryTelemetry stats = MemoryTelemetry.Capture(registry);

        Assert.Equal(4, stats.Capacity);
        Assert.Equal(3, stats.AvailablePages);
        Assert.Equal(1, stats.AllocatedPages);
        Assert.Equal(2, stats.ActiveSlots);
        Assert.Equal(1, stats.DirtyPages);
        Assert.True(stats.IsCacheLineAligned);

        // Non-mutating check: dirty page count must remain 1
        Assert.Equal(1, registry.DirtyPageCount);
    }

    [Fact]
    public void CaptureBlobArena_Should_ReportTierAndRetirementMetrics()
    {
        using var arena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 4));

        BlobHandle h1 = arena.Allocate(Encoding.UTF8.GetBytes("Small"));
        BlobHandle h2 = arena.Allocate(new byte[200]);
        arena.Retire(h1, epoch: 1);

        BlobArenaTelemetry stats = MemoryTelemetry.Capture(arena);
        Assert.Equal(4, stats.TierCount);
        Assert.Equal(16, stats.TotalBlocks);
        Assert.Equal(14, stats.AvailableBlocks);
        Assert.Equal(2, stats.UsedBlocks);
        Assert.Equal(1, stats.PendingRetirements);
        Assert.Equal(4096, stats.MaxPayloadSize);
        Assert.True(stats.IsCacheLineAligned);

        Span<SlabTierTelemetry> tiers = stackalloc SlabTierTelemetry[4];
        int written = MemoryTelemetry.CaptureTiers(arena, tiers);
        Assert.Equal(4, written);
        Assert.Equal(64, tiers[0].BlockSize);
        Assert.Equal(1, tiers[0].UsedBlocks);
        Assert.Equal(256, tiers[1].BlockSize);
        Assert.Equal(1, tiers[1].UsedBlocks);
    }
}
