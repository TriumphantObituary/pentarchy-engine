using System;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class PageMutationJournalTests
{
    [Fact]
    public void Rollback_Should_RestoreActiveSlotsAndVacateNewlyAllocatedSlots()
    {
        using var registry = new WorldStateRegistry(pageCount: 2);
        using var journal = new PageMutationJournal(capacity: 16);
        Assert.True(journal.IsCacheLineAligned);

        uint pageId = registry.RentPage(entityId: 100, pageTypeMode: 0);
        registry.CommitAttribute(pageId, 0, new AttributeTuple("HP", 100.0));
        registry.CommitAttribute(pageId, 1, new AttributeTuple("MP", 50.0)); // Untouched neighbor

        // Record slot 0 (active) and slot 2 (vacant) prior to rogue writes
        journal.RecordSlot(registry, pageId, slotIndex: 0);
        journal.RecordSlot(registry, pageId, slotIndex: 2);
        Assert.Equal(2, journal.Count);

        registry.CommitAttribute(pageId, 0, new AttributeTuple("HP", 0.0));
        registry.CommitAttribute(pageId, 2, new AttributeTuple("Corrupted", 999.0));

        int restored = journal.Rollback(registry);

        Assert.Equal(2, restored);
        Assert.True(journal.IsEmpty);
        Assert.Equal(100.0, registry.FetchAttribute(pageId, 0).Value);
        Assert.Equal(50.0, registry.FetchAttribute(pageId, 1).Value);
        Assert.False(registry.TryFetchAttribute(pageId, 2, out _));
    }

    [Fact]
    public void Rollback_Should_ReplayMultipleWritesToSameSlotInReverseOrder()
    {
        using var registry = new WorldStateRegistry(pageCount: 1);
        using var journal = new PageMutationJournal(capacity: 8);

        uint pageId = registry.RentPage(entityId: 200, pageTypeMode: 0);
        registry.CommitAttribute(pageId, 0, new AttributeTuple("Gold", 10.0));

        journal.RecordSlot(registry, pageId, 0); // Captures 10.0
        registry.CommitAttribute(pageId, 0, new AttributeTuple("Gold", 20.0));

        journal.RecordSlot(registry, pageId, 0); // Captures 20.0
        registry.CommitAttribute(pageId, 0, new AttributeTuple("Gold", 999.0));

        int restored = journal.Rollback(registry);

        Assert.Equal(2, restored);
        Assert.Equal(10.0, registry.FetchAttribute(pageId, 0).Value);
    }

    [Fact]
    public void Rollback_Should_SkipEntriesWhosePageGenerationChanged()
    {
        using var registry = new WorldStateRegistry(pageCount: 1);
        using var journal = new PageMutationJournal(capacity: 4);

        uint pageId = registry.RentPage(entityId: 1, pageTypeMode: 0);
        registry.CommitAttribute(pageId, 0, new AttributeTuple("Old", 1.0));
        journal.RecordSlot(registry, pageId, 0);

        // Recycle the page and rent it to a new entity (bumping PageGeneration)
        registry.RecyclePage(pageId);
        uint newPageId = registry.RentPage(entityId: 2, pageTypeMode: 0);
        registry.CommitAttribute(newPageId, 0, new AttributeTuple("New", 55.0));

        int restored = journal.Rollback(registry);

        Assert.Equal(0, restored);
        Assert.Equal(55.0, registry.FetchAttribute(newPageId, 0).Value);
    }

    [Fact]
    public void Commit_Should_ResetJournalAndEnforceCapacityExhaustion()
    {
        using var registry = new WorldStateRegistry(pageCount: 1);
        using var journal = new PageMutationJournal(capacity: 1);

        uint pageId = registry.RentPage(entityId: 1, pageTypeMode: 0);
        Assert.True(journal.TryRecordSlot(registry, pageId, 0));
        Assert.False(journal.TryRecordSlot(registry, pageId, 1));
        Assert.Throws<InvalidOperationException>(() => journal.RecordSlot(registry, pageId, 1));

        journal.Commit();
        Assert.True(journal.IsEmpty);
        Assert.True(journal.TryRecordSlot(registry, pageId, 1));
    }

    [Fact]
    public void Dispose_Should_PreventSubsequentOperations()
    {
        using var registry = new WorldStateRegistry(pageCount: 1);
        var journal = new PageMutationJournal(capacity: 2);
        journal.Dispose();

        Assert.Throws<ObjectDisposedException>(() => journal.Commit());
        Assert.Throws<ObjectDisposedException>(() => journal.Rollback(registry));
        Assert.Throws<ObjectDisposedException>(() => journal.TryRecordSlot(registry, 0, 0));
    }
}
