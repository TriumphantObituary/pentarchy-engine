using System;
using System.Numerics;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Immutable, zero-allocation telemetry snapshot for a WorldStateRegistry.
/// </summary>
public readonly record struct RegistryTelemetry(
    int Capacity,
    int AvailablePages,
    int AllocatedPages,
    int ActiveSlots,
    int DirtyPages,
    bool IsCacheLineAligned);

/// <summary>
/// Immutable, zero-allocation telemetry snapshot for a single UnmanagedBlobArena tier.
/// </summary>
public readonly record struct SlabTierTelemetry(
    int BlockSize,
    int BlockCount,
    int AvailableBlocks,
    int UsedBlocks,
    bool IsCacheLineAligned);

/// <summary>
/// Immutable, zero-allocation telemetry snapshot for an UnmanagedBlobArena.
/// </summary>
public readonly record struct BlobArenaTelemetry(
    int TierCount,
    int TotalBlocks,
    int AvailableBlocks,
    int UsedBlocks,
    int PendingRetirements,
    int MaxPayloadSize,
    bool IsCacheLineAligned);

/// <summary>
/// Non-mutating diagnostic probe utilities for Level 3 native memory structures.
/// </summary>
public static class MemoryTelemetry
{
    public static RegistryTelemetry Capture(WorldStateRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        int capacity = registry.Capacity;
        int available = registry.AvailablePages;
        int allocated = capacity - available;
        int activeSlots = 0;

        for (uint pageId = 0; pageId < (uint)capacity; pageId++)
        {
            uint mask = registry.GetPage(pageId).AllocationMask & MemoryPage.ValidSlotMask;
            activeSlots += BitOperations.PopCount(mask);
        }

        return new RegistryTelemetry(
            Capacity: capacity,
            AvailablePages: available,
            AllocatedPages: allocated,
            ActiveSlots: activeSlots,
            DirtyPages: registry.DirtyPageCount,
            IsCacheLineAligned: registry.IsCacheLineAligned);
    }

    public static BlobArenaTelemetry Capture(UnmanagedBlobArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);

        int total = arena.BlockCount;
        int available = arena.AvailableBlocks;

        return new BlobArenaTelemetry(
            TierCount: arena.TierCount,
            TotalBlocks: total,
            AvailableBlocks: available,
            UsedBlocks: total - available,
            PendingRetirements: arena.PendingRetirementCount,
            MaxPayloadSize: arena.MaxPayloadSize,
            IsCacheLineAligned: arena.IsCacheLineAligned);
    }

    public static int CaptureTiers(UnmanagedBlobArena arena, Span<SlabTierTelemetry> destination)
    {
        ArgumentNullException.ThrowIfNull(arena);

        int count = Math.Min(arena.TierCount, destination.Length);
        for (int i = 0; i < count; i++)
        {
            destination[i] = arena.GetTierTelemetry(i);
        }

        return count;
    }
}
