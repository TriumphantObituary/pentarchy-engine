using System;
using System.Collections.Generic;
using System.Numerics;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Kernel.Routing;

/// <summary>
/// Kernel-level directory mapping logical EntityIds to their owned MemoryPages across
/// typology lanes (0 = Attributes, 1 = Metadata, 2 = Graph), handling automatic page renting
/// and directory pruning when pages recycle back into WorldStateRegistry.
/// </summary>
public sealed class EntityStateDirectory
{
    private const int ModeCount = 3;

    private readonly WorldStateRegistry _registry;
    private readonly Dictionary<ulong, List<TrackedPage>[]> _entityPages = new();
    private readonly Dictionary<uint, ulong> _pageOwners = new();

    private readonly record struct TrackedPage(uint PageId, ushort PageGeneration);

    public int TrackedEntityCount => _entityPages.Count;
    public int TrackedPageCount => _pageOwners.Count;

    public EntityStateDirectory(WorldStateRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <summary>
    /// Registers a page that was manually assigned on the underlying registry via AssignPageToEntity.
    /// </summary>
    public void RegisterExistingPage(uint pageId)
    {
        MemoryPage page = _registry.GetPage(pageId);
        ulong owner = page.EntityId;
        if (owner == 0)
        {
            throw new InvalidOperationException($"Page {pageId} has no assigned EntityId (owner is 0).");
        }

        if (page.PageGeneration == 0)
        {
            throw new InvalidOperationException($"Page {pageId} has an uninitialized PageGeneration (0).");
        }

        List<TrackedPage> lane = GetOrCreateLane(owner, page.PageTypeMode);
        for (int i = 0; i < lane.Count; i++)
        {
            if (lane[i].PageId == pageId)
            {
                lane[i] = new TrackedPage(pageId, page.PageGeneration);
                _pageOwners[pageId] = owner;
                return;
            }
        }

        lane.Add(new TrackedPage(pageId, page.PageGeneration));
        _pageOwners[pageId] = owner;
    }

    /// <summary>
    /// Finds an available slot on one of the entity's existing pages for the requested typology mode,
    /// or rents a new page from WorldStateRegistry if none have capacity.
    /// </summary>
    public RoutingRegister AcquireSlot(ulong entityId, byte pageTypeMode, out byte slotGeneration)
    {
        if (entityId == 0)
        {
            throw new ArgumentException("EntityId 0 is reserved for unowned pages.", nameof(entityId));
        }

        if (pageTypeMode >= ModeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageTypeMode), "PageTypeMode must be 0, 1, or 2.");
        }

        List<TrackedPage> lane = GetOrCreateLane(entityId, pageTypeMode);

        // Scan existing tracked pages backwards-safe so stale/recycled entries can be pruned in-place
        for (int i = lane.Count - 1; i >= 0; i--)
        {
            TrackedPage entry = lane[i];
            MemoryPage page = _registry.GetPage(entry.PageId);

            // Prune if the page was recycled or reassigned behind the directory's back
            if (page.PageGeneration != entry.PageGeneration ||
                page.EntityId != entityId ||
                page.PageTypeMode != pageTypeMode)
            {
                lane.RemoveAt(i);
                if (_pageOwners.TryGetValue(entry.PageId, out ulong recordedOwner) && recordedOwner == entityId)
                {
                    _pageOwners.Remove(entry.PageId);
                }
                continue;
            }

            if (TryFindFirstFreeSlot(page.AllocationMask, out int freeSlot))
            {
                slotGeneration = page.GetSlotGeneration(freeSlot);
                return new RoutingRegister(entry.PageId, (byte)freeSlot, pageTypeMode, entry.PageGeneration);
            }
        }

        // All owned pages for this mode are full (or none exist yet): rent a fresh page
        uint newPageId = _registry.RentPage(entityId, pageTypeMode);
        MemoryPage newPage = _registry.GetPage(newPageId);

        lane.Add(new TrackedPage(newPageId, newPage.PageGeneration));
        _pageOwners[newPageId] = entityId;

        slotGeneration = newPage.GetSlotGeneration(0);
        return new RoutingRegister(newPageId, slotIndex: 0, pageTypeMode, newPage.PageGeneration);
    }

    /// <summary>
    /// Releases a slot via WorldStateRegistry and prunes the page from directory tracking
    /// if the page became empty and was automatically recycled.
    /// </summary>
    public void ReleaseSlot(RoutingRegister register)
    {
        if (!register.IsValid)
        {
            throw new ArgumentException("Cannot release an invalid RoutingRegister.", nameof(register));
        }

        MemoryPage page = _registry.GetPage(register.PageId);
        if (page.PageGeneration != register.PageGeneration)
        {
            throw new InvalidOperationException(
                $"Stale register release blocked: expected PageGeneration {register.PageGeneration}, active is {page.PageGeneration}.");
        }

        ulong owner = page.EntityId;
        byte mode = page.PageTypeMode;

        _registry.ReleaseSlot(register.PageId, register.SlotIndex);

        // If the page emptied and auto-recycled, remove it from the entity's directory lane
        if (page.IsEmpty || page.EntityId == 0)
        {
            PrunePageFromOwner(owner, mode, register.PageId);
        }
    }

    /// <summary>
    /// Releases all active slots and pages owned by an entity, returning pages to the registry free pool.
    /// Optional callback receives each active (pageTypeMode, slotData) before the slot is zeroed so
    /// blob-backed slots can reclaim their BlobHandles cleanly.
    /// </summary>
    public void ReleaseEntity(ulong entityId, Action<byte, ReadOnlySpan<byte>>? onBeforeSlotReleased = null)
    {
        if (!_entityPages.TryGetValue(entityId, out List<TrackedPage>[]? lanes))
        {
            return;
        }

        for (byte mode = 0; mode < ModeCount; mode++)
        {
            List<TrackedPage> lane = lanes[mode];
            for (int i = lane.Count - 1; i >= 0; i--)
            {
                TrackedPage entry = lane[i];
                MemoryPage page = _registry.GetPage(entry.PageId);

                if (page.PageGeneration == entry.PageGeneration && page.EntityId == entityId)
                {
                    for (int slot = 0; slot < MemoryPage.MaxSlots; slot++)
                    {
                        if (page.IsSlotActive(slot))
                        {
                            onBeforeSlotReleased?.Invoke(mode, page.GetSlotReadOnlySpan(slot));
                            _registry.ReleaseSlot(entry.PageId, slot);
                        }
                    }
                }

                _pageOwners.Remove(entry.PageId);
            }
            lane.Clear();
        }

        _entityPages.Remove(entityId);
    }

    /// <summary>
    /// Copies all valid active RoutingRegisters for a given entity and mode into the caller-provided span,
    /// avoiding managed array allocations on Fast Bus scans.
    /// </summary>
    public int GetActiveRegisters(ulong entityId, byte pageTypeMode, Span<RoutingRegister> destination)
    {
        if (pageTypeMode >= ModeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageTypeMode), "PageTypeMode must be 0, 1, or 2.");
        }

        if (!_entityPages.TryGetValue(entityId, out List<TrackedPage>[]? lanes))
        {
            return 0;
        }

        int written = 0;
        List<TrackedPage> lane = lanes[pageTypeMode];

        for (int i = 0; i < lane.Count; i++)
        {
            TrackedPage entry = lane[i];
            MemoryPage page = _registry.GetPage(entry.PageId);
            if (page.PageGeneration != entry.PageGeneration || page.EntityId != entityId)
            {
                continue;
            }

            uint mask = page.AllocationMask;
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                if (slot < MemoryPage.MaxSlots)
                {
                    if (written >= destination.Length)
                    {
                        return written;
                    }

                    destination[written++] = new RoutingRegister(entry.PageId, (byte)slot, pageTypeMode, entry.PageGeneration);
                }

                mask &= mask - 1;
            }
        }

        return written;
    }

    /// <summary>
    /// Copies tracked entity IDs into the caller-provided span without allocating.
    /// </summary>
    public int GetTrackedEntityIds(Span<ulong> destination)
    {
        int written = 0;
        foreach (ulong entityId in _entityPages.Keys)
        {
            if (written >= destination.Length)
            {
                break;
            }

            destination[written++] = entityId;
        }

        return written;
    }

    private List<TrackedPage> GetOrCreateLane(ulong entityId, byte pageTypeMode)
    {
        if (!_entityPages.TryGetValue(entityId, out List<TrackedPage>[]? lanes))
        {
            lanes = new List<TrackedPage>[ModeCount];
            for (int m = 0; m < ModeCount; m++)
            {
                lanes[m] = new List<TrackedPage>(capacity: 2);
            }
            _entityPages[entityId] = lanes;
        }

        return lanes[pageTypeMode];
    }

    private void PrunePageFromOwner(ulong owner, byte mode, uint pageId)
    {
        _pageOwners.Remove(pageId);

        if (owner == 0 || !_entityPages.TryGetValue(owner, out List<TrackedPage>[]? lanes))
        {
            return;
        }

        List<TrackedPage> lane = lanes[mode];
        for (int i = lane.Count - 1; i >= 0; i--)
        {
            if (lane[i].PageId == pageId)
            {
                lane.RemoveAt(i);
                break;
            }
        }

        if (lanes[0].Count == 0 && lanes[1].Count == 0 && lanes[2].Count == 0)
        {
            _entityPages.Remove(owner);
        }
    }

    private static bool TryFindFirstFreeSlot(uint allocationMask, out int slotIndex)
    {
        // Invert active bits across the 30 valid slots (bits 0..29)
        const uint validSlotsMask = (1u << MemoryPage.MaxSlots) - 1u;
        uint freeMask = (~allocationMask) & validSlotsMask;
        if (freeMask == 0)
        {
            slotIndex = -1;
            return false;
        }

        slotIndex = BitOperations.TrailingZeroCount(freeMask);
        return true;
    }
}