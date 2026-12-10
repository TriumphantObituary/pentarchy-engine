using System;
using System.Buffers.Binary;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Fixed-capacity, zero-GC unmanaged undo journal for surgical slot-level rollback.
/// Records pre-mutation 32-byte slot snapshots in an AlignedNativeSlab and replays
/// them in reverse order on fault containment rollback.
/// </summary>
public sealed unsafe class PageMutationJournal : IDisposable
{
    public const int EntrySize = 48;

    private const int PageIdOffset = 0;          // 4B: uint
    private const int PageGenerationOffset = 4;  // 2B: ushort
    private const int SlotIndexOffset = 6;       // 1B: byte
    private const int WasActiveOffset = 7;       // 1B: byte (0 or 1)
    private const int PayloadOffset = 8;         // 32B: prior slot bytes (8..39), 40..47 reserved padding

    private readonly AlignedNativeSlab _slab;
    private readonly int _capacity;
    private int _count;
    private bool _disposed;

    public int Capacity => _capacity;
    public int Count => _count;
    public bool IsEmpty => _count == 0;
    public bool IsCacheLineAligned => !_disposed && _slab.IsAligned64;

    public PageMutationJournal(int capacity = 256)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Journal capacity must be greater than zero.");
        }

        _capacity = capacity;
        nuint totalBytes = checked((nuint)capacity * EntrySize);
        _slab = new AlignedNativeSlab(totalBytes, AlignedNativeSlab.CacheLineSize);
    }

    /// <summary>
    /// Captures the current state of a slot prior to mutation.
    /// Throws if the journal capacity is exhausted.
    /// </summary>
    public void RecordSlot(WorldStateRegistry registry, uint pageId, int slotIndex)
    {
        if (!TryRecordSlot(registry, pageId, slotIndex))
        {
            throw new InvalidOperationException($"PageMutationJournal capacity ({_capacity} entries) exhausted.");
        }
    }

    /// <summary>
    /// Attempts to capture the current state of a slot prior to mutation without throwing on capacity exhaustion.
    /// </summary>
    public bool TryRecordSlot(WorldStateRegistry registry, uint pageId, int slotIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(registry);

        if (_count >= _capacity)
        {
            return false;
        }

        MemoryPage page = registry.GetPage(pageId);
        bool wasActive = page.IsSlotActive(slotIndex);

        Span<byte> entrySpan = GetEntrySpan(_count);
        entrySpan.Clear();

        BinaryPrimitives.WriteUInt32LittleEndian(entrySpan.Slice(PageIdOffset, 4), pageId);
        BinaryPrimitives.WriteUInt16LittleEndian(entrySpan.Slice(PageGenerationOffset, 2), page.PageGeneration);
        entrySpan[SlotIndexOffset] = (byte)slotIndex;
        entrySpan[WasActiveOffset] = wasActive ? (byte)1 : (byte)0;

        if (wasActive)
        {
            page.GetSlotReadOnlySpan(slotIndex).CopyTo(entrySpan.Slice(PayloadOffset, MemoryPage.SlotSize));
        }

        _count++;
        return true;
    }

    /// <summary>
    /// Discards recorded undo entries after a successful transaction and zero-clears used journal memory.
    /// </summary>
    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_count > 0)
        {
            _slab.AsSpan(_count * EntrySize).Clear();
            _count = 0;
        }
    }

    /// <summary>
    /// Replays recorded slot snapshots in reverse order to restore pre-transaction state.
    /// Skips entries whose PageGeneration no longer matches (ABA safety) and returns the number of restored slots.
    /// </summary>
    public int Rollback(WorldStateRegistry registry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(registry);

        int restored = 0;

        for (int i = _count - 1; i >= 0; i--)
        {
            ReadOnlySpan<byte> entrySpan = GetEntrySpan(i);
            uint pageId = BinaryPrimitives.ReadUInt32LittleEndian(entrySpan.Slice(PageIdOffset, 4));
            ushort expectedPageGen = BinaryPrimitives.ReadUInt16LittleEndian(entrySpan.Slice(PageGenerationOffset, 2));
            int slotIndex = entrySpan[SlotIndexOffset];
            bool wasActive = entrySpan[WasActiveOffset] != 0;

            if (pageId >= (uint)registry.Capacity)
            {
                continue;
            }

            MemoryPage page = registry.GetPage(pageId);
            if (page.PageGeneration != expectedPageGen)
            {
                continue;
            }

            if (wasActive)
            {
                page.AllocateSlot(slotIndex, entrySpan.Slice(PayloadOffset, MemoryPage.SlotSize));
            }
            else
            {
                page.FreeSlot(slotIndex);
            }

            registry.MarkDirty(pageId);
            restored++;
        }

        Commit();
        return restored;
    }

    private Span<byte> GetEntrySpan(int index)
    {
        return _slab.AsSpan(_capacity * EntrySize).Slice(index * EntrySize, EntrySize);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _count = 0;
        _slab.Dispose();
    }
}
