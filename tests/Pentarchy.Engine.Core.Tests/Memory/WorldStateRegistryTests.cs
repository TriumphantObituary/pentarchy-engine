using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class WorldStateRegistryTests
{
    [Fact]
    public void Constructor_Should_AllocateRequestedPageVolumeAndSetDefaults()
    {
        int expectedPages = 4;
        using WorldStateRegistry registry = new WorldStateRegistry(expectedPages);

        Assert.NotNull(registry);
        Assert.Equal(expectedPages, registry.Capacity);
        Assert.Equal(expectedPages, registry.AvailablePages);
        Assert.Equal(0UL, registry.GetEntityOwnerOfPage(3));
    }

    [Fact]
    public void Registry_Should_ManagePageOwnershipAndTypologyLifecycle()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(2);
        ulong expectedEntity = 10042;
        byte expectedMode = 1;

        registry.AssignPageToEntity(pageId: 1, expectedEntity, expectedMode);

        Assert.Equal(expectedEntity, registry.GetEntityOwnerOfPage(1));
        Assert.Equal(0UL, registry.GetEntityOwnerOfPage(0));
    }

    [Fact]
    public void RentPageAndReleaseSlot_Should_RecycleEmptyPagesAndAdvancePageGeneration()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 2);
        Assert.Equal(2, registry.AvailablePages);

        ushort initialGen = registry.GetPage(0).PageGeneration;

        uint rentedPageId = registry.RentPage(entityId: 500, pageTypeMode: 0);
        Assert.Equal(0u, rentedPageId);
        Assert.Equal(1, registry.AvailablePages);
        Assert.True(registry.GetPage(rentedPageId).PageGeneration > initialGen);

        registry.CommitAttribute(rentedPageId, slotIndex: 0, new AttributeTuple("HP", 100));
        registry.CommitAttribute(rentedPageId, slotIndex: 1, new AttributeTuple("MP", 50));

        registry.ReleaseSlot(rentedPageId, slotIndex: 0);
        Assert.Equal(1, registry.AvailablePages);

        registry.ReleaseSlot(rentedPageId, slotIndex: 1);
        Assert.Equal(2, registry.AvailablePages);
        Assert.Equal(0UL, registry.GetEntityOwnerOfPage(rentedPageId));
    }

    [Fact]
    public void RentPage_Should_ThrowInvalidOperationException_When_RegistryIsExhausted()
    {
        // L2-EC-019: Verify predictable capacity exhaustion behavior
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 1);
        _ = registry.RentPage(entityId: 1, pageTypeMode: 0);

        Assert.Equal(0, registry.AvailablePages);
        Assert.Throws<InvalidOperationException>(() => registry.RentPage(entityId: 2, pageTypeMode: 0));
    }

    [Fact]
    public void TryCommitAttribute_Should_RejectStaleGenerationsAndAcceptCurrentGenerations()
    {
        // L2-EC-002 & L2-EC-005: Generation-checked commits reject stale Slow Bus / deferred writes
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 1);
        uint pageId = registry.RentPage(entityId: 42, pageTypeMode: 0);
        MemoryPage page = registry.GetPage(pageId);

        ushort currentPageGen = page.PageGeneration;
        byte currentSlotGen = page.GetSlotGeneration(0);

        bool committed = registry.TryCommitAttribute(
            pageId,
            slotIndex: 0,
            expectedPageGeneration: currentPageGen,
            expectedSlotGeneration: currentSlotGen,
            attribute: new AttributeTuple("Stamina", 75.0));

        Assert.True(committed);
        Assert.Equal(75.0, registry.FetchAttribute(pageId, 0).Value);

        // Using the old slot generation after release/re-allocation must fail
        registry.ReleaseSlot(pageId, 0);
        bool staleSlotRejected = registry.TryCommitAttribute(
            pageId,
            slotIndex: 0,
            expectedPageGeneration: page.PageGeneration,
            expectedSlotGeneration: currentSlotGen,
            attribute: new AttributeTuple("Stamina", 10.0));

        Assert.False(staleSlotRejected);
    }

    [Fact]
    public void TryFetch_Should_ReturnFalseWithoutThrowing_When_SlotIsVacantOrModeDiffers()
    {
        // L2-EC-023: Non-mutating inspection path for diagnostics/visualizers
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 1);
        registry.AssignPageToEntity(pageId: 0, entityId: 100, pageTypeMode: 0);

        Assert.False(registry.TryFetchAttribute(pageId: 0, slotIndex: 10, out _));
        Assert.False(registry.TryFetchTag(pageId: 0, slotIndex: 0, out _));

        registry.CommitAttribute(pageId: 0, slotIndex: 10, new AttributeTuple("Armor", 25.0));
        Assert.True(registry.TryFetchAttribute(pageId: 0, slotIndex: 10, out AttributeTuple attr));
        Assert.Equal("Armor", attr.Key);
        Assert.Equal(25.0, attr.Value);
    }

    [Fact]
    public void SyncDirtyPagesFrom_Should_SynchronizeOnlyModifiedPagesAcrossDoubleBuffers()
    {
        using WorldStateRegistry frontBuffer = new WorldStateRegistry(pageCount: 128);
        using WorldStateRegistry backBuffer = new WorldStateRegistry(pageCount: 128);

        frontBuffer.AssignPageToEntity(pageId: 75, entityId: 999, pageTypeMode: 0);
        frontBuffer.CommitAttribute(pageId: 75, slotIndex: 4, new AttributeTuple("Velocity", 88.5));

        backBuffer.SyncDirtyPagesFrom(frontBuffer);

        AttributeTuple synced = backBuffer.FetchAttribute(pageId: 75, slotIndex: 4);
        Assert.Equal("Velocity", synced.Key);
        Assert.Equal(88.5, synced.Value);
        Assert.Equal(999UL, backBuffer.GetEntityOwnerOfPage(75));
    }

    [Fact]
    public void CommitAndFetch_Should_MaintainDataIntegrityAcrossPageBoundaries()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 3);
        registry.AssignPageToEntity(pageId: 2, entityId: 500, pageTypeMode: 0);

        string key = "Target_Stat";
        double expectedValue = 999.34;
        AttributeTuple inputAttr = new AttributeTuple(key, expectedValue);

        registry.CommitAttribute(pageId: 2, slotIndex: 5, inputAttr);
        AttributeTuple retrievedAttr = registry.FetchAttribute(pageId: 2, slotIndex: 5);

        Assert.Equal(key, retrievedAttr.Key);
        Assert.Equal(expectedValue, retrievedAttr.Value);
    }

    [Fact]
    public void Registry_Should_EnforceStrictPageTypologyIsolation()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(2);
        registry.AssignPageToEntity(pageId: 0, entityId: 777, pageTypeMode: 0);
        registry.AssignPageToEntity(pageId: 1, entityId: 777, pageTypeMode: 1);

        AttributeTuple attribute = new AttributeTuple("Strength", 15.0);
        MetadataTag tag = new MetadataTag("Status:Poisoned");

        Assert.Throws<InvalidOperationException>(() => registry.CommitTag(pageId: 0, slotIndex: 0, tag));
        Assert.Throws<InvalidOperationException>(() => registry.CommitAttribute(pageId: 1, slotIndex: 0, attribute));
    }

    [Fact]
    public void Fetch_Should_ThrowInvalidOperationException_When_SlotIsUnallocated()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(1);
        registry.AssignPageToEntity(pageId: 0, entityId: 100, pageTypeMode: 0);

        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            registry.FetchAttribute(pageId: 0, slotIndex: 15);
        });

        Assert.Contains("Read Violation", exception.Message);
    }

    [Theory]
    [InlineData(3u, 0)]
    [InlineData(0u, -1)]
    [InlineData(0u, 30)]
    public void BoundaryChecks_Should_ThrowArgumentOutOfRangeException_OnLayoutViolation(uint pageId, int slotIndex)
    {
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 3);
        AttributeTuple attr = new AttributeTuple("Fault_Key", 1.0);

        Assert.Throws<ArgumentOutOfRangeException>(() => registry.CommitAttribute(pageId, slotIndex, attr));
    }

    [Fact]
    public void CommitAttribute_Should_CompletelyOverwriteExistingSlotData()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: 1);
        registry.AssignPageToEntity(pageId: 0, entityId: 1, pageTypeMode: 0);

        AttributeTuple initialAttr = new AttributeTuple("VeryLongInitialKey", 111.11);
        AttributeTuple overwritingAttr = new AttributeTuple("TinyKey", 222.22);

        registry.CommitAttribute(pageId: 0, slotIndex: 2, initialAttr);
        registry.CommitAttribute(pageId: 0, slotIndex: 2, overwritingAttr);

        AttributeTuple result = registry.FetchAttribute(pageId: 0, slotIndex: 2);

        Assert.Equal("TinyKey", result.Key);
        Assert.Equal(222.22, result.Value);
    }

    [Fact]
    public void Registry_Should_SuccessfullyRoundTrip_AllPrimitiveVarieties()
    {
        using WorldStateRegistry registry = new WorldStateRegistry(3);
        registry.AssignPageToEntity(pageId: 0, entityId: 888, pageTypeMode: 0);
        registry.AssignPageToEntity(pageId: 1, entityId: 888, pageTypeMode: 1);
        registry.AssignPageToEntity(pageId: 2, entityId: 888, pageTypeMode: 2);

        AttributeTuple expectedAttribute = new AttributeTuple("Mana", 50.0);
        MetadataTag    expectedTag       = new MetadataTag("Zone:Caelum");
        GraphEdge      expectedEdge      = new GraphEdge(55, 66, 1.5, 8);

        registry.CommitAttribute(pageId: 0, slotIndex: 0, expectedAttribute);
        registry.CommitTag(pageId: 1, slotIndex: 14, expectedTag);
        registry.CommitEdge(pageId: 2, slotIndex: 29, expectedEdge);

        Assert.Equal(expectedAttribute, registry.FetchAttribute(pageId: 0, slotIndex: 0));
        Assert.Equal(expectedTag,       registry.FetchTag(pageId: 1, slotIndex: 14));
        Assert.Equal(expectedEdge,      registry.FetchEdge(pageId: 2, slotIndex: 29));
    }

    [Fact]
    public void Dispose_Should_PreventSubsequentOperations()
    {
        WorldStateRegistry registry = new WorldStateRegistry(2);
        registry.AssignPageToEntity(0, 10, 0);
        registry.CommitAttribute(0, 0, new AttributeTuple("HP", 50));

        registry.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = registry.AvailablePages);
        Assert.Throws<ObjectDisposedException>(() => registry.RentPage(1, 0));
        Assert.Throws<ObjectDisposedException>(() => registry.FetchAttribute(0, 0));
    }

    [Fact]
    public async Task Adversarial_ConcurrentDirtyMarking_ShouldNotLoseUpdates()
    {
        // L2-EC-001: High-contention writes across pages 0..63 (same 64-bit dirty word)
        const int pageCount = 64;
        const int workerCount = 16;
        const int rounds = 250;

        using var front = new WorldStateRegistry(pageCount);
        using var back = new WorldStateRegistry(pageCount);

        for (uint p = 0; p < pageCount; p++)
        {
            front.AssignPageToEntity(p, p + 100UL, 0);
        }

        for (int round = 1; round <= rounds; round++)
        {
            var tasks = new List<Task>(workerCount);
            for (int w = 0; w < workerCount; w++)
            {
                int workerId = w;
                tasks.Add(Task.Run(() =>
                {
                    for (uint pageId = (uint)workerId; pageId < pageCount; pageId += (uint)workerCount)
                    {
                        double val = round * 1000.0 + pageId;
                        front.CommitAttribute(pageId, 0, new AttributeTuple("X", val));
                    }
                }));
            }

            await Task.WhenAll(tasks);
            back.SyncDirtyPagesFrom(front);

            for (uint p = 0; p < pageCount; p++)
            {
                double expected = round * 1000.0 + p;
                Assert.Equal(expected, back.FetchAttribute(p, 0).Value);
            }
        }
    }

    [Fact]
    public void Registry_Should_BeCacheLineAlignedAndSupportTryRentAndRecyclePage()
    {
        using var registry = new WorldStateRegistry(pageCount: 2);
        Assert.True(registry.IsCacheLineAligned);
        Assert.True(registry.GetPage(0).IsCacheLineAligned);
        Assert.True(registry.GetPage(1).IsCacheLineAligned);

        Assert.True(registry.TryRentPage(entityId: 10, pageTypeMode: 0, out uint page0));
        Assert.True(registry.TryRentPage(entityId: 20, pageTypeMode: 0, out uint page1));
        Assert.False(registry.TryRentPage(entityId: 30, pageTypeMode: 0, out _));

        registry.CommitAttribute(page0, 0, new AttributeTuple("HP", 100));
        Assert.True(registry.RecyclePage(page0));
        Assert.False(registry.RecyclePage(page0)); // Already free
        Assert.Equal(1, registry.AvailablePages);
        Assert.Equal(0UL, registry.GetEntityOwnerOfPage(page0));
        Assert.True(registry.GetPage(page0).IsEmpty);
    }
}