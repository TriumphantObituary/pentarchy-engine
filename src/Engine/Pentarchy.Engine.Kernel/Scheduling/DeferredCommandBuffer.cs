using System;
using System.Buffers.Binary;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Kernel.Routing;

namespace Pentarchy.Engine.Kernel.Scheduling;

/// <summary>
/// Fixed-capacity, zero-GC unmanaged command buffer for Slow Bus workers.
/// Buffers generation-checked 32-byte primitive writes in an AlignedNativeSlab
/// and drains them deterministically into the Live registry at frame start.
/// </summary>
public sealed class DeferredCommandBuffer : IDisposable
{
    public const int EntrySize = 48;

    private const int PageIdOffset = 0;         // 4B: uint
    private const int SlotIndexOffset = 4;      // 1B: byte
    private const int PageTypeModeOffset = 5;   // 1B: byte
    private const int PageGenOffset = 6;        // 2B: ushort
    private const int SlotGenOffset = 8;        // 1B: byte
    private const int PayloadOffset = 16;       // 32B: serialized primitive

    private readonly AlignedNativeSlab _slab;
    private readonly int _capacity;
    private readonly object _sync = new();
    private int _count;
    private bool _disposed;

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_sync)
            {
                return _count;
            }
        }
    }

    public bool IsCacheLineAligned => !_disposed && _slab.IsAligned64;

    public DeferredCommandBuffer(int capacity = 256)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Command buffer capacity must be greater than zero.");
        }

        _capacity = capacity;
        _slab = new AlignedNativeSlab(checked((nuint)capacity * EntrySize), AlignedNativeSlab.CacheLineSize);
    }

    public bool TryEnqueueAttribute(RoutingRegister register, byte expectedSlotGeneration, AttributeTuple attribute)
    {
        if (!register.IsValid || register.PageTypeMode != 0)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[MemoryPage.SlotSize];
        return attribute.TrySerialize(payload) && TryEnqueueRaw(register, expectedSlotGeneration, payload);
    }

    public bool TryEnqueueTag(RoutingRegister register, byte expectedSlotGeneration, MetadataTag tag)
    {
        if (!register.IsValid || register.PageTypeMode != 1)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[MemoryPage.SlotSize];
        return tag.TrySerialize(payload) && TryEnqueueRaw(register, expectedSlotGeneration, payload);
    }

    public bool TryEnqueueEdge(RoutingRegister register, byte expectedSlotGeneration, GraphEdge edge)
    {
        if (!register.IsValid || register.PageTypeMode != 2)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[MemoryPage.SlotSize];
        return edge.TrySerialize(payload) && TryEnqueueRaw(register, expectedSlotGeneration, payload);
    }

    private bool TryEnqueueRaw(RoutingRegister register, byte expectedSlotGeneration, ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (_count >= _capacity)
            {
                return false;
            }

            Span<byte> entry = GetEntrySpan(_count);
            entry.Clear();

            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(PageIdOffset, 4), register.PageId);
            entry[SlotIndexOffset] = register.SlotIndex;
            entry[PageTypeModeOffset] = register.PageTypeMode;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(PageGenOffset, 2), register.PageGeneration);
            entry[SlotGenOffset] = expectedSlotGeneration;
            payload.CopyTo(entry.Slice(PayloadOffset, MemoryPage.SlotSize));

            _count++;
            return true;
        }
    }

    /// <summary>
    /// Drains all buffered commands into the Live registry in FIFO order using generation-checked TryCommit*.
    /// Stale commands (whose PageGeneration or SlotGeneration changed) are rejected cleanly.
    /// </summary>
    public void DrainTo(WorldStateRegistry liveRegistry, out int appliedCount, out int rejectedCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(liveRegistry);

        appliedCount = 0;
        rejectedCount = 0;

        lock (_sync)
        {
            for (int i = 0; i < _count; i++)
            {
                ReadOnlySpan<byte> entry = GetEntrySpan(i);
                uint pageId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(PageIdOffset, 4));
                byte slotIndex = entry[SlotIndexOffset];
                byte mode = entry[PageTypeModeOffset];
                ushort expectedPageGen = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(PageGenOffset, 2));
                byte expectedSlotGen = entry[SlotGenOffset];
                ReadOnlySpan<byte> payload = entry.Slice(PayloadOffset, MemoryPage.SlotSize);

                if (pageId >= (uint)liveRegistry.Capacity ||
                    liveRegistry.GetPage(pageId).PageTypeMode != mode)
                {
                    rejectedCount++;
                    continue;
                }

                bool committed = mode switch
                {
                    0 when AttributeTuple.TryDeserialize(payload, out AttributeTuple attr) =>
                        liveRegistry.TryCommitAttribute(pageId, slotIndex, expectedPageGen, expectedSlotGen, attr),
                    1 when MetadataTag.TryDeserialize(payload, out MetadataTag tag) =>
                        liveRegistry.TryCommitTag(pageId, slotIndex, expectedPageGen, expectedSlotGen, tag),
                    2 when GraphEdge.TryDeserialize(payload, out GraphEdge edge) =>
                        liveRegistry.TryCommitEdge(pageId, slotIndex, expectedPageGen, expectedSlotGen, edge),
                    _ => false
                };

                if (committed)
                {
                    appliedCount++;
                }
                else
                {
                    rejectedCount++;
                }
            }

            if (_count > 0)
            {
                _slab.AsSpan(_count * EntrySize).Clear();
                _count = 0;
            }
        }
    }

    private Span<byte> GetEntrySpan(int index) =>
        _slab.AsSpan(_capacity * EntrySize).Slice(index * EntrySize, EntrySize);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_sync)
        {
            _count = 0;
        }
        _slab.Dispose();
    }
}
