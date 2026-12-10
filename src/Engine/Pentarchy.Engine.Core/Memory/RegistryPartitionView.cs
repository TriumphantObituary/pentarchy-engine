using System;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Lightweight, zero-allocation slice over a disjoint contiguous range of pages
/// within a WorldStateRegistry, enabling lock-free parallel Fast Bus execution.
/// </summary>
public readonly struct RegistryPartitionView
{
    private readonly WorldStateRegistry _registry;

    public uint StartPageId { get; }
    public int PageCount { get; }
    public uint EndPageIdExclusive => StartPageId + (uint)PageCount;

    public RegistryPartitionView(WorldStateRegistry registry, uint startPageId, int pageCount)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        if (pageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount), "Partition page count cannot be negative.");
        }

        ulong end = (ulong)startPageId + (uint)pageCount;
        if (end > (uint)registry.Capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageCount),
                $"Partition [{startPageId}..{end}) exceeds registry capacity ({registry.Capacity}).");
        }

        StartPageId = startPageId;
        PageCount = pageCount;
    }

    public bool Contains(uint pageId) => pageId >= StartPageId && pageId < EndPageIdExclusive;

    public MemoryPage GetPage(uint pageId)
    {
        EnsureInPartition(pageId);
        return _registry.GetPage(pageId);
    }

    public void CommitAttribute(uint pageId, int slotIndex, AttributeTuple attribute)
    {
        EnsureInPartition(pageId);
        _registry.CommitAttribute(pageId, slotIndex, attribute);
    }

    public bool TryCommitAttribute(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        AttributeTuple attribute)
    {
        if (!Contains(pageId))
        {
            return false;
        }

        return _registry.TryCommitAttribute(pageId, slotIndex, expectedPageGeneration, expectedSlotGeneration, attribute);
    }

    public AttributeTuple FetchAttribute(uint pageId, int slotIndex)
    {
        EnsureInPartition(pageId);
        return _registry.FetchAttribute(pageId, slotIndex);
    }

    public bool TryFetchAttribute(uint pageId, int slotIndex, out AttributeTuple attribute)
    {
        if (!Contains(pageId))
        {
            attribute = default;
            return false;
        }

        return _registry.TryFetchAttribute(pageId, slotIndex, out attribute);
    }

    public void CommitTag(uint pageId, int slotIndex, MetadataTag tag)
    {
        EnsureInPartition(pageId);
        _registry.CommitTag(pageId, slotIndex, tag);
    }

    public bool TryFetchTag(uint pageId, int slotIndex, out MetadataTag tag)
    {
        if (!Contains(pageId))
        {
            tag = default;
            return false;
        }

        return _registry.TryFetchTag(pageId, slotIndex, out tag);
    }

    public void CommitEdge(uint pageId, int slotIndex, GraphEdge edge)
    {
        EnsureInPartition(pageId);
        _registry.CommitEdge(pageId, slotIndex, edge);
    }

    public bool TryFetchEdge(uint pageId, int slotIndex, out GraphEdge edge)
    {
        if (!Contains(pageId))
        {
            edge = default;
            return false;
        }

        return _registry.TryFetchEdge(pageId, slotIndex, out edge);
    }

    /// <summary>
    /// Splits a registry's capacity into disjoint partitions written into <paramref name="destination"/>
    /// with zero heap allocations. Returns the number of partitions populated.
    /// </summary>
    public static int ComputePartitions(WorldStateRegistry registry, Span<RegistryPartitionView> destination)
    {
        ArgumentNullException.ThrowIfNull(registry);

        if (destination.IsEmpty || registry.Capacity == 0)
        {
            return 0;
        }

        int partitionCount = Math.Min(destination.Length, registry.Capacity);
        int baseSize = registry.Capacity / partitionCount;
        int remainder = registry.Capacity % partitionCount;

        uint cursor = 0;
        for (int i = 0; i < partitionCount; i++)
        {
            int count = baseSize + (i < remainder ? 1 : 0);
            destination[i] = new RegistryPartitionView(registry, cursor, count);
            cursor += (uint)count;
        }

        return partitionCount;
    }

    private void EnsureInPartition(uint pageId)
    {
        if (!Contains(pageId))
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageId),
                $"Page ID {pageId} is outside partition bounds [{StartPageId}..{EndPageIdExclusive}).");
        }
    }
}
